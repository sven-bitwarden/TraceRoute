using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using TraceRoute.Endpoints;

namespace TraceRoute.Analysis;

/// <summary>
/// Finds where code uses a symbol: call sites that can dispatch to a member, the types named in signatures, string
/// literals that name a database object. Its first filter is an index of every document's identifiers.
/// </summary>
/// <param name="newProperties">The properties (<c>Type.Name</c>) only this side of the change declares.</param>
public sealed partial class References(Solution solution, IReadOnlySet<string> newProperties)
{
    readonly Lazy<Task<ILookup<string, DocumentId>>> _identifiers = new(() => IndexIdentifiersAsync(solution));
    readonly Lazy<ILookup<string, string>> _razorNames = new(() => RazorNames(solution));

    /// <summary>The Razor views and components (full paths) in the solution that use the name. Their compiled code isn't searched.</summary>
    public IEnumerable<string> ViewsNaming(string name) => _razorNames.Value[name];

    /// <summary>
    /// Call sites that can dispatch to <paramref name="symbol"/>. Not <c>SymbolFinder.FindReferencesAsync</c>: its
    /// cascade can't be switched off, and from an override of <c>ToString</c> it searches every <c>ToString</c> in the
    /// solution (3,000+ definitions, 40 s). Instead: the documents that mention the name, binding only those names.
    /// A type's sites are where its instances come from (see <see cref="IsOrigin"/>), or with <paramref name="anyMention"/>
    /// everywhere code names it.
    /// </summary>
    public async Task<IReadOnlyList<(Document Document, int Position)>> SitesAsync(ISymbol symbol, IReadOnlyList<ISymbol> contracts, bool anyMention, CancellationToken ct)
    {
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Conversion } conversion)
        {
            return await ConversionSitesAsync(conversion, contracts, ct);
        }
        if (!SearchedByName(symbol))
        {
            // Operators, indexers and the like: rare, and called without their name, so let Roslyn find them.
            var found = await SymbolFinder.FindReferencesAsync(symbol, solution, ct);
            return [.. found.Where(r => Dispatches(r.Definition, symbol, contracts))
                .SelectMany(r => r.Locations)
                .Select(l => (l.Document, l.Location.SourceSpan.Start))];
        }

        var isConstructor = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor };
        var isType = symbol is INamedTypeSymbol;
        HashSet<string> names = isConstructor
            ? [symbol.ContainingType.Name, Symbols.WithoutSuffix(symbol.ContainingType.Name, "Attribute")]
            : [.. contracts.Prepend(symbol).Select(s => s.Name).Where(name => !name.Contains('.'))]; // explicit implementations are called by their contract's name
        var identifiers = await _identifiers.Value;

        var sites = new ConcurrentBag<(Document, int)>();
        await Parallel.ForEachAsync(names.SelectMany(name => identifiers[name]).Distinct(), ct, async (id, ct) =>
        {
            var document = solution.GetDocument(id)!;
            var root = await document.GetSyntaxRootAsync(ct);
            var model = await document.GetSemanticModelAsync(ct);
            var candidates = isConstructor
                ? root!.DescendantNodes().Where(n => n is BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or AttributeSyntax)
                // A type's sites are where instances come from, including a target-typed new() that doesn't name it.
                : root!.DescendantNodes().Where(n => n is SimpleNameSyntax name
                    ? names.Contains(name.Identifier.ValueText) && !InNameof(name) && (!isType || anyMention || IsOrigin(name, model!, ct))
                    : isType && n is ImplicitObjectCreationExpressionSyntax);
            foreach (var node in candidates)
            {
                var info = model!.GetSymbolInfo(node, ct);
                var called = info.Symbol is { } bound ? [bound] : info.CandidateSymbols;
                if (called.Any(c => Dispatches(node is ImplicitObjectCreationExpressionSyntax && isType ? c.ContainingType : c, symbol, contracts)))
                {
                    sites.Add((document, node.SpanStart));
                }
            }
        });
        return [.. sites];
    }

    /// <summary>
    /// Where a user-defined conversion runs. An implicit one is called without a name (Roslyn's reference search doesn't
    /// find it: #7375, #8908), so every conversion is checked in the documents that name a type of the solution's it
    /// converts between, or a member whose signature holds one: an argument or an assignment converts there without
    /// naming the type.
    /// </summary>
    async Task<IReadOnlyList<(Document Document, int Position)>> ConversionSitesAsync(IMethodSymbol conversion, IReadOnlyList<ISymbol> contracts, CancellationToken ct)
    {
        List<INamedTypeSymbol> types = [.. new[] { conversion.ReturnType, conversion.Parameters[0].Type }.OfType<INamedTypeSymbol>()
            .Where(t => t.Locations.Any(l => l.IsInSource)).Select(t => t.OriginalDefinition)];
        HashSet<string> names = [.. types.Select(t => t.Name)];
        foreach (var project in solution.Projects)
        {
            var compilation = (await project.GetCompilationAsync(ct))!;
            names.UnionWith(compilation.GetSymbolsWithName(_ => true, SymbolFilter.Member, ct)
                .Where(member => Signature(member).Any(t => types.Any(type => Involves(t, type))))
                .Select(member => member is IMethodSymbol { MethodKind: MethodKind.Constructor } ? member.ContainingType.Name : member.Name));
        }
        var identifiers = await _identifiers.Value;
        var sites = new ConcurrentBag<(Document, int)>();
        await Parallel.ForEachAsync(names.SelectMany(name => identifiers[name]).Distinct(), ct, async (id, ct) =>
        {
            var document = solution.GetDocument(id)!;
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var expression in (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<ExpressionSyntax>())
            {
                if (model.GetConversion(expression, ct) is { IsUserDefined: true, MethodSymbol: { } method } && Dispatches(method, conversion, contracts))
                {
                    sites.Add((document, expression.SpanStart));
                }
            }
        });
        return [.. sites.Distinct()];

        static IEnumerable<ITypeSymbol> Signature(ISymbol member) => member switch
        {
            IMethodSymbol method => method.Parameters.Select(p => p.Type).Prepend(method.ReturnType),
            IPropertySymbol property => property.Parameters.Select(p => p.Type).Prepend(property.Type),
            IFieldSymbol field => [field.Type],
            _ => [],
        };

        static bool Involves(ITypeSymbol type, INamedTypeSymbol definition) => type switch
        {
            INamedTypeSymbol named => SymbolIdentity.Instance.Equals(named.OriginalDefinition, definition) || named.TypeArguments.Any(a => Involves(a, definition)),
            IArrayTypeSymbol array => Involves(array.ElementType, definition),
            _ => false,
        };
    }

    /// <summary>
    /// The members whose code is at <paramref name="position"/>: the enclosing member, or for a statement of an EF model
    /// configuration, the queries of the entities it maps (it runs once, for the whole context). The walk decides sites
    /// with its site methodologies instead (see <see cref="Tracing.SiteMethodology"/>).
    /// </summary>
    public async Task<IReadOnlyList<ISymbol>> CallersAtAsync(SemanticModel model, int position, CancellationToken ct)
    {
        var node = (await model.SyntaxTree.GetRootAsync(ct)).FindToken(position).Parent!;
        if (CodeAt(model, node, position, ct).Code is not { } caller)
        {
            return [];
        }
        return EfModel.IsConfiguration(caller) && EfModel.StatementOf(node) is { } statement && await MappedByAsync(statement, model, ct) is { } mapped
            ? mapped
            : [caller];
    }

    /// <summary>
    /// The member whose code is at <paramref name="node"/> (for a field, its first variable), and when that's an instance
    /// property or field, its type: a model holding what's named there.
    /// </summary>
    public static (ISymbol? Code, INamedTypeSymbol? Holder) CodeAt(SemanticModel model, SyntaxNode node, int position, CancellationToken ct)
    {
        var enclosing = model.GetEnclosingSymbol(position, ct);
        INamedTypeSymbol? holder = null;
        if (enclosing is INamedTypeSymbol type && node.FirstAncestorOrSelf<MemberDeclarationSyntax>(m => m is not BaseTypeDeclarationSyntax) is { } member)
        {
            if (member is BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax && !member.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                holder = type;
            }
            enclosing = member is BaseFieldDeclarationSyntax field
                ? model.GetDeclaredSymbol(field.Declaration.Variables[0], ct)
                : model.GetDeclaredSymbol(member, ct);
        }
        return (Symbols.Member(enclosing), holder);
    }

    /// <summary>
    /// The code an EF model configuration statement affects: the <c>DbSet</c>s of the entities it names (or entities
    /// derived from them), and the navigations to those from other entities, which queries reach them through too. Empty
    /// for an index, an entity that's gone, or a property the other side doesn't have: queries only carry its column
    /// along, and the code that uses it is traced itself. Null when it names no entity, so it configures the whole model.
    /// </summary>
    public async Task<IReadOnlyList<ISymbol>?> MappedByAsync(StatementSyntax statement, SemanticModel model, CancellationToken ct)
    {
        if (EfModel.OnlyIndexes(statement) || EfModel.OnlyProperty(statement, model) is { } property && newProperties.Contains(Symbols.Display(property)))
        {
            return [];
        }
        var named = EfModel.TypesIn(statement, model).Where(t => t.TypeKind == TypeKind.Error || t.Locations.Any(l => l.IsInSource)).ToList();
        var sets = await EntitySets;
        var mapped = sets.Where(s => named.Any(t => Symbols.IsBase(t, Entity(s)))).ToList();
        if (mapped.Count == 0)
        {
            return named.Any(t => t.TypeKind == TypeKind.Error) ? [] : null;
        }
        var navigations = sets.Select(Entity).Distinct(SymbolIdentity.Instance).Cast<INamedTypeSymbol>()
            .SelectMany(entity => Symbols.SelfAndBases(entity).SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>())
            .Where(p => p.Locations.Any(l => l.IsInSource) && mapped.Any(s => Symbols.Mentions(p.Type, Entity(s))));
        return [.. mapped, .. navigations];

        static INamedTypeSymbol Entity(IPropertySymbol set) => (INamedTypeSymbol)((INamedTypeSymbol)set.Type).TypeArguments[0];
    }

    /// <summary>Every <c>DbSet&lt;T&gt;</c> property in the solution, where <c>T</c> is a class.</summary>
    Task<List<IPropertySymbol>> EntitySets => field ??= FindEntitySetsAsync();

    async Task<List<IPropertySymbol>> FindEntitySetsAsync()
    {
        var sets = new List<IPropertySymbol>();
        foreach (var document in (await _identifiers.Value)["DbSet"].Select(solution.GetDocument).OfType<Document>())
        {
            var model = (await document.GetSemanticModelAsync())!;
            sets.AddRange((await document.GetSyntaxRootAsync())!.DescendantNodes().OfType<PropertyDeclarationSyntax>()
                .Select(p => model.GetDeclaredSymbol(p)!)
                .Where(p => p.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments: [INamedTypeSymbol] } set
                            && set.ContainingNamespace.ToDisplayString() == "Microsoft.EntityFrameworkCore"));
        }
        return sets;
    }

    /// <summary>
    /// For a type argument in a base list (<c>IUserRepository : IRepository&lt;User, Guid&gt;</c>), the base's members
    /// that take one (<c>IRepository&lt;User, Guid&gt;.CreateAsync(User)</c>): that's where the derived type gets
    /// instances. Its other members only work with what those hand over, and its constructors take services. Empty when it's no type argument, or the base
    /// declares no such member in the solution.
    /// </summary>
    public static List<ISymbol> HandedTo(SemanticModel model, SyntaxNode node, CancellationToken ct)
    {
        if (node.FirstAncestorOrSelf<TypeArgumentListSyntax>()?.Parent is not GenericNameSyntax generic
            || model.GetSymbolInfo(generic, ct).Symbol is not INamedTypeSymbol @base
            || model.GetSymbolInfo(node, ct).Symbol is not ITypeSymbol argument)
        {
            return [];
        }
        return [.. Symbols.SelfAndBases(@base).Concat(@base.AllInterfaces)
            .SelectMany(t => t.GetMembers())
            .Where(m => m is IMethodSymbol { MethodKind: not MethodKind.Constructor, Parameters: var parameters }
                && m.Locations.Any(l => l.IsInSource) && parameters.Any(p => Symbols.Mentions(p.Type, argument)))];
    }

    /// <summary>
    /// What the member named at <paramref name="position"/> is called on: <c>x.Member</c>, <c>x?.Member</c>,
    /// <c>this.Member</c>, or a bare <c>Member(...)</c> call. Anything else (an initializer, a pattern) is unknown, which
    /// never narrows the walk. <c>Parameter</c> is set when the object is one of the calling method's parameters
    /// (<c>query.Run()</c> in <c>GetCountFromQuery(IQuery&lt;T&gt; query)</c>): its callers decide what it is.
    /// </summary>
    public static async Task<(ITypeSymbol? Receiver, bool OnThis, IParameterSymbol? Parameter)> ReceiverAtAsync(SemanticModel model, int position, CancellationToken ct)
    {
        var name = (await model.SyntaxTree.GetRootAsync(ct)).FindToken(position).Parent as SimpleNameSyntax;
        return name?.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access.Expression is ThisExpressionSyntax or BaseExpressionSyntax
                ? (null, true, null)
                : (model.GetTypeInfo(access.Expression, ct).Type, false, ParameterIn(access.Expression)),
            MemberBindingExpressionSyntax when name.Parent.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } conditional =>
                (model.GetTypeInfo(conditional.Expression, ct).Type, false, ParameterIn(conditional.Expression)),
            InvocationExpressionSyntax invocation when invocation.Expression == name => (null, true, null),
            _ => (null, false, null),
        };

        IParameterSymbol? ParameterIn(ExpressionSyntax expression) =>
            expression is IdentifierNameSyntax && model.GetSymbolInfo(expression, ct).Symbol is IParameterSymbol parameter ? parameter : null;
    }

    /// <summary>
    /// The argument for the parameter at <paramref name="ordinal"/> of the call whose name is at
    /// <paramref name="position"/>: its static type (null when unknown, or when there's no argument), and the calling
    /// method's own parameter when it only passes that on. Implicit conversions are looked through.
    /// </summary>
    public static async Task<(ITypeSymbol? Type, IParameterSymbol? PassedOn)> ArgumentAtAsync(SemanticModel model, int position, int ordinal, CancellationToken ct)
    {
        var name = (await model.SyntaxTree.GetRootAsync(ct)).FindToken(position).Parent as SimpleNameSyntax;
        var call = name?.FirstAncestorOrSelf<InvocationExpressionSyntax>(i => i.Expression == name || i.Expression is MemberAccessExpressionSyntax access && access.Name == name
            || i.Expression is MemberBindingExpressionSyntax binding && binding.Name == name);
        if (call is null || model.GetOperation(call, ct) is not IInvocationOperation invocation
            || invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal && !a.IsImplicit)?.Value is not { } value)
        {
            return (null, null);
        }
        while (value is IConversionOperation { IsImplicit: true } conversion)
        {
            value = conversion.Operand;
        }
        return (value.Type, value is IParameterReferenceOperation reference ? reference.Parameter : null);
    }

    /// <summary>
    /// Which documents use each identifier, or each word in a string literal: the cheap first filter for every search.
    /// </summary>
    static async Task<ILookup<string, DocumentId>> IndexIdentifiersAsync(Solution solution)
    {
        var pairs = new ConcurrentBag<(string Name, DocumentId Document)>();
        await Parallel.ForEachAsync(solution.Projects.SelectMany(p => p.Documents), async (document, ct) =>
        {
            var root = await document.GetSyntaxRootAsync(ct);
            foreach (var name in root!.DescendantTokens().SelectMany(Words).Distinct())
            {
                pairs.Add((name, document.Id));
            }
        });
        return pairs.ToLookup(p => p.Name, p => p.Document);
    }

    static IEnumerable<string> Words(SyntaxToken token) =>
        token.IsKind(SyntaxKind.IdentifierToken) ? [token.ValueText]
        : IsText(token) ? SqlName().Matches(token.ValueText).Select(m => m.Value)
        : [];

    static bool IsText(SyntaxToken token) =>
        token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken
            or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken;

    /// <summary>The documents that use one of the identifiers.</summary>
    public async Task<IEnumerable<Document>> DocumentsNamingAsync(IEnumerable<string> names)
    {
        var index = await _identifiers.Value;
        return names.SelectMany(name => index[name]).Distinct().Select(solution.GetDocument).OfType<Document>();
    }

    /// <summary>Whether code outside <paramref name="files"/> (full paths) names one of <paramref name="identifiers"/>.</summary>
    public async Task<bool> NamedOutsideAsync(IEnumerable<string> identifiers, IReadOnlySet<string> files)
    {
        var index = await _identifiers.Value;
        return identifiers.SelectMany(name => index[name]).Any(id => solution.GetDocument(id)?.FilePath is { } path && !files.Contains(path));
    }

    /// <summary>
    /// The members whose string literals name one of the objects, a database object or a mail template:
    /// <c>"[dbo].[User_ReadById]"</c>, <c>"Auth.WelcomeView"</c>, or a template like <c>$"[{Schema}].[{Table}_ReadById]"</c>
    /// that a name ends with. A template belongs to repositories of the name's table (<c>User</c>), so it's narrowed
    /// to those (see <see cref="ForTableAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<ISymbol>> NamedInStringsAsync(IReadOnlyList<string> objects, CancellationToken ct)
    {
        // A key that starts with "_" is a template's suffix; its prefixes are the tables it can stand for.
        var keys = objects
            .SelectMany(name => name.Select((c, i) => c == '_' ? (Key: name[i..], Table: name[..i]) : default).Where(x => x.Key is not null)
                .Prepend((Key: name, Table: (string?)null)))
            .ToLookup(x => x.Key, x => x.Table);
        var identifiers = await _identifiers.Value;
        var users = new ConcurrentBag<ISymbol>();
        await Parallel.ForEachAsync(keys.SelectMany(key => identifiers[key.Key]).Distinct(), ct, async (id, ct) =>
        {
            var document = solution.GetDocument(id)!;
            var root = await document.GetSyntaxRootAsync(ct);
            var model = await document.GetSemanticModelAsync(ct);
            foreach (var token in root!.DescendantTokens().Where(IsText))
            {
                var tables = Words(token).Where(keys.Contains).SelectMany(word => keys[word]).ToList();
                if (tables.Count == 0)
                {
                    continue;
                }
                foreach (var member in await CallersAtAsync(model!, token.SpanStart, ct))
                {
                    foreach (var user in tables.Contains(null) ? [member] : await ForTableAsync(member, tables.OfType<string>().ToHashSet(), ct))
                    {
                        users.Add(user);
                    }
                }
            }
        });
        return [.. users.Distinct(SymbolIdentity.Instance).OrderBy(u => u.ToDisplayString(), StringComparer.Ordinal)];
    }

    /// <summary>
    /// A repository member holding a <c>{Table}</c> template, as the repositories of <paramref name="tables"/> see it.
    /// The table is the repository's entity type (<c>Repository&lt;User, Guid&gt;</c> is <c>User</c>), so a generic base
    /// member becomes <c>Repository&lt;User, Guid&gt;.CreateAsync</c>, which only calls on user repositories reach. Kept
    /// as it is when no repository says which table it is; none when it's abstract and its subclasses name other tables.
    /// </summary>
    async Task<IEnumerable<ISymbol>> ForTableAsync(ISymbol member, HashSet<string> tables, CancellationToken ct)
    {
        var type = member.ContainingType;
        if (!type.IsGenericType)
        {
            var named = Symbols.SelfAndBases(type).SelectMany(t => t.TypeArguments).Select(t => t.Name).Append(type.Name.Replace("Repository", "")).ToList();
            return named.Any(tables.Contains) || !Symbols.SelfAndBases(type).Any(t => t.IsGenericType) ? [member] : [];
        }
        var derived = await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: ct);
        var bases = derived.SelectMany(Symbols.SelfAndBases).Where(b => SymbolIdentity.Instance.Equals(b.OriginalDefinition, type) && b.TypeArguments.Length > 0).ToList();
        var constructed = bases.Where(b => tables.Contains(b.TypeArguments[0].Name))
            .SelectMany(b => b.GetMembers(member.Name).Where(m => SymbolIdentity.Instance.Equals(m.OriginalDefinition, member)))
            .ToList();
        // an abstract one only runs as its subclasses: when each names its table and none is these, the template isn't them (#8427)
        return constructed.Count > 0 || type.IsAbstract && bases.All(b => b.TypeArguments[0] is not ITypeParameterSymbol) ? constructed : [member];
    }

    /// <summary>
    /// The identifiers in the solution's Razor views and components, and the files that use each. Their compiled code
    /// isn't searched, so a member that looks dead may be called from a view.
    /// </summary>
    static ILookup<string, string> RazorNames(Solution solution) =>
        solution.Projects
            .Select(p => Path.GetDirectoryName(p.FilePath))
            .OfType<string>()
            .Distinct()
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .SelectMany(f => Identifier().Matches(File.ReadAllText(f)).Select(m => (Name: m.Value, File: f)).Distinct())
            .ToLookup(x => x.Name, x => x.File);

    [GeneratedRegex(@"\b[A-Za-z_]\w*\b")]
    private static partial Regex Identifier();

    /// <summary>A database object's name in a string: <c>[dbo].[User_ReadById]</c>, <c>dbo.EmailArray</c>, <c>{Table}_Create]</c>; not the words of a message.</summary>
    [GeneratedRegex(@"(?<=[\[.])\w+|\w+(?=\])")]
    private static partial Regex SqlName();

    /// <summary><c>nameof(Index)</c> names a member without calling it: <c>RedirectToAction(nameof(Index))</c> isn't a path.</summary>
    static bool InNameof(SyntaxNode node) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    /// <summary>
    /// Whether a type is named where its instances come from or meet the framework: created (<c>new T</c>), bound or
    /// returned by an endpoint (an action's or handler's signature, a lambda's parameters), held by another model's
    /// public property (serializers and binders don't see private ones), derived from, or registered (<c>typeof(T)</c>, <c>services.AddX&lt;T&gt;()</c>, attributes). Other
    /// mentions (locals, casts, a service method's parameters, a constructor's DI parameters, Dapper's
    /// <c>QueryAsync&lt;T&gt;</c>) only pass an existing object along, and following them made a new column on
    /// <c>User</c> reach nearly every route.
    /// </summary>
    static bool IsOrigin(SimpleNameSyntax name, SemanticModel model, CancellationToken ct)
    {
        for (var node = name.Parent; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case BaseListSyntax or TypeOfExpressionSyntax or BaseObjectCreationExpressionSyntax or AttributeSyntax:
                    return true;
                case TypeArgumentListSyntax { Parent: GenericNameSyntax generic } when IsCall(generic) && Registration().IsMatch(generic.Identifier.ValueText):
                    return true;
                case ParameterSyntax { Parent.Parent: AnonymousFunctionExpressionSyntax } or SimpleLambdaExpressionSyntax:
                    return true;
                case MethodDeclarationSyntax method: // reached from its signature: a body would have stopped at a statement
                    return model.GetDeclaredSymbol(method, ct) is { } declared && IsEndpoint(declared);
                case BasePropertyDeclarationSyntax property:
                    return IsPublic(property) && HoldsOne(property.Type, name);
                case BaseFieldDeclarationSyntax field:
                    return IsPublic(field) && HoldsOne(field.Declaration.Type, name);
                case ParameterSyntax { Parent.Parent: RecordDeclarationSyntax } parameter: // a positional record's property
                    return parameter.Type is { } type && HoldsOne(type, name);
                case StatementSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorDeclarationSyntax
                    or TypeDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Where code names the type in <c>typeof</c> or as a generic method's type argument: how scanning finds what
    /// derives from it (<c>t.IsAssignableTo(typeof(IScene&lt;&gt;))</c>, <c>services.AddAll&lt;IJob&gt;()</c>).
    /// </summary>
    public async Task<IReadOnlyList<(Document Document, int Position)>> NamedAsTypeAsync(INamedTypeSymbol type, CancellationToken ct)
    {
        var sites = new List<(Document, int)>();
        foreach (var document in (await _identifiers.Value)[type.Name].Select(solution.GetDocument).OfType<Document>())
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            sites.AddRange((await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => name.Identifier.ValueText == type.Name
                               && name.Ancestors().Any(a => a is TypeOfExpressionSyntax || a is TypeArgumentListSyntax { Parent: GenericNameSyntax generic } && IsCall(generic))
                               && SymbolIdentity.Instance.Equals(model.GetSymbolInfo(name, ct).Symbol?.OriginalDefinition, type.OriginalDefinition))
                .Select(name => (document, name.SpanStart)));
        }
        return sites;
    }

    /// <summary>
    /// The members whose string literals name <paramref name="name"/> as a whole or as a dotted segment: a mail template
    /// (<c>"OrganizationUserConfirmed"</c>, <c>"AdminConsole.OrganizationInvite"</c>, <c>"Layouts.Full.html"</c>).
    /// </summary>
    public async Task<IReadOnlyList<ISymbol>> NamedAsTextAsync(string name, CancellationToken ct)
    {
        var users = new ConcurrentBag<ISymbol>();
        await Parallel.ForEachAsync(solution.Projects.SelectMany(p => p.Documents), ct, async (document, ct) =>
        {
            if (!(await document.GetTextAsync(ct)).ToString().Contains(name, StringComparison.Ordinal))
            {
                return;
            }
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var token in (await document.GetSyntaxRootAsync(ct))!.DescendantTokens().Where(t => IsText(t) && t.ValueText.Split('.').Contains(name)))
            {
                foreach (var user in await CallersAtAsync(model, token.SpanStart, ct))
                {
                    users.Add(user);
                }
            }
        });
        return [.. users.Distinct(SymbolIdentity.Instance).OrderBy(u => u.ToDisplayString(), StringComparer.Ordinal)];
    }

    /// <summary>
    /// Where code takes an assembly from a type of it (<c>typeof(Program).Assembly</c>, <c>typeof(X).GetTypeInfo().Assembly</c>)
    /// to scan it: <c>BenchmarkSwitcher.FromAssembly</c>, <c>ApplyConfigurationsFromAssembly</c>.
    /// </summary>
    public async Task<IReadOnlyList<(Document Document, int Position)>> AssemblyTakenAsync(IAssemblySymbol assembly, CancellationToken ct)
    {
        var sites = new List<(Document, int)>();
        foreach (var document in (await _identifiers.Value)["Assembly"].Select(solution.GetDocument).OfType<Document>())
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            sites.AddRange((await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Where(access => access.Name.Identifier.ValueText == "Assembly"
                                 && access.Expression.DescendantNodesAndSelf().OfType<TypeOfExpressionSyntax>().FirstOrDefault() is { } typeOf
                                 && model.GetTypeInfo(typeOf.Type, ct).Type?.ContainingAssembly?.Name == assembly.Name)
                .Select(access => (document, access.SpanStart)));
        }
        return sites;
    }

    /// <summary>A generic method being called (<c>services.AddScoped&lt;T&gt;()</c>), not a generic type (<c>UserManager&lt;T&gt;</c>).</summary>
    static bool IsCall(GenericNameSyntax name) =>
        name.Parent is InvocationExpressionSyntax || name.Parent is MemberAccessExpressionSyntax access && access.Name == name;

    /// <summary>Methods that register, configure, map or create a type: <c>AddScoped</c>, <c>UseMiddleware</c>, <c>Get</c>, <c>Deserialize</c>.</summary>
    [GeneratedRegex(@"^(?:Get|Deserialize(?:Async)?|(?:Add|TryAdd|Configure|Use|Map)(?:[A-Z]\w*)?)$")]
    private static partial Regex Registration();

    /// <summary>A controller action, or a public method of a minimal-API handler class (mapped as a method group).</summary>
    static bool IsEndpoint(IMethodSymbol method) =>
        Controllers.IsAction(method)
        || (method.DeclaredAccessibility == Accessibility.Public
            && (method.ContainingType.Name.EndsWith("Handler", StringComparison.Ordinal) || method.ContainingType.Name.EndsWith("Endpoints", StringComparison.Ordinal)));

    static bool IsPublic(MemberDeclarationSyntax member) =>
        member.Modifiers.Any(SyntaxKind.PublicKeyword) || member.Parent is InterfaceDeclarationSyntax;

    /// <summary>Whether a property of this type holds a <paramref name="name"/> itself, maybe nullable, or a collection or array of them.</summary>
    static bool HoldsOne(TypeSyntax type, SimpleNameSyntax name) => type switch
    {
        NullableTypeSyntax nullable => HoldsOne(nullable.ElementType, name),
        ArrayTypeSyntax array => HoldsOne(array.ElementType, name),
        QualifiedNameSyntax qualified => HoldsOne(qualified.Right, name),
        GenericNameSyntax { TypeArgumentList.Arguments: [var element] } generic when Collections.Contains(generic.Identifier.ValueText) => HoldsOne(element, name),
        SimpleNameSyntax simple => simple == name,
        _ => false,
    };

    static readonly HashSet<string> Collections =
        ["IEnumerable", "ICollection", "IList", "List", "IReadOnlyCollection", "IReadOnlyList", "ISet", "HashSet", "ListResponseModel"];

    static bool SearchedByName(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol => true,
        IMethodSymbol m => m.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.Constructor,
        IPropertySymbol p => !p.IsIndexer,
        IEventSymbol or IFieldSymbol => true,
        _ => false,
    };

    /// <summary>Whether a call to <paramref name="called"/> can land on <paramref name="symbol"/>.</summary>
    static bool Dispatches(ISymbol called, ISymbol symbol, IReadOnlyList<ISymbol> contracts)
    {
        called = (called as IMethodSymbol)?.ReducedFrom ?? called;
        return contracts.Prepend(symbol).Any(target => SymbolIdentity.Instance.Equals(target.OriginalDefinition, called.OriginalDefinition)
                                                       && Unifies(target.ContainingType, called.ContainingType));
    }

    /// <summary>Whether a value of type <paramref name="called"/> can be a <paramref name="contract"/>: the same generic type, with type arguments that are equal or still open on either side.</summary>
    static bool Unifies(ITypeSymbol? contract, ITypeSymbol? called) => (contract, called) switch
    {
        (ITypeParameterSymbol or IErrorTypeSymbol, _) or (_, ITypeParameterSymbol or IErrorTypeSymbol) => true,
        (INamedTypeSymbol a, INamedTypeSymbol b) =>
            SymbolIdentity.Instance.Equals(a.OriginalDefinition, b.OriginalDefinition)
            && a.TypeArguments.Zip(b.TypeArguments).All(pair => Unifies(pair.First, pair.Second))
            && (a.ContainingType is null || Unifies(a.ContainingType, b.ContainingType)),
        _ => SymbolIdentity.Instance.Equals(contract, called),
    };
}
