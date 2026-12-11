using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace TraceRoute.Analysis;

/// <summary>
/// AutoMapper: a <c>Profile</c>'s constructor says how the types of its <c>CreateMap&lt;TSource, TDestination&gt;</c>
/// calls map, which matters where code maps one (<c>IMapper.Map</c>, <c>ProjectTo</c>), not where <c>AddAutoMapper</c>
/// scans for profiles in startup. A map to or from a generic class's own type parameter
/// (<c>Repository&lt;T, TEntity, TId&gt;.CreateAsync</c>'s <c>Map&lt;TEntity&gt;</c>) is that member as the subclasses
/// passing a mapped type see it.
/// </summary>
public sealed class AutoMapperMaps(Solution solution, References references)
{
    static readonly string[] Names = ["Map", "ProjectTo"];

    /// <param name="Caller">The member that maps.</param>
    /// <param name="Types">The types it maps to or from, generic type arguments and array elements included.</param>
    sealed record Site(ISymbol Caller, List<ITypeSymbol> Types);

    Task<List<Site>> Sites => field ??= FindAsync(CancellationToken.None);

    public static bool IsProfileConstructor(ISymbol member) =>
        member is IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false }
        && Symbols.SelfAndBases(member.ContainingType).Skip(1).Any(t => t is { Name: "Profile", ContainingNamespace.Name: "AutoMapper" });

    /// <summary>The members that map a type the profile <paramref name="constructor"/> maps.</summary>
    public async Task<IReadOnlyList<ISymbol>> MappingAsync(IMethodSymbol constructor, CancellationToken ct)
    {
        var mapped = new HashSet<ISymbol>(await MappedByAsync(constructor, ct), SymbolIdentity.Instance);
        var callers = new List<ISymbol>();
        foreach (var site in await Sites)
        {
            foreach (var type in site.Types)
            {
                if (type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
                    && SymbolIdentity.Instance.Equals(parameter.ContainingSymbol, site.Caller.ContainingType.OriginalDefinition))
                {
                    callers.AddRange(await AsSubclassesSeeItAsync(site.Caller, parameter, mapped, ct));
                }
                else if (mapped.Contains(type.OriginalDefinition))
                {
                    callers.Add(site.Caller);
                }
            }
        }
        return [.. callers.Distinct(SymbolIdentity.Instance)];
    }

    async Task<IEnumerable<ITypeSymbol>> MappedByAsync(IMethodSymbol constructor, CancellationToken ct)
    {
        var types = new List<ITypeSymbol>();
        foreach (var reference in constructor.DeclaringSyntaxReferences)
        {
            if (solution.GetDocument(reference.SyntaxTree) is not { } document)
            {
                continue;
            }
            var model = (await document.GetSemanticModelAsync(ct))!;
            types.AddRange((await reference.GetSyntaxAsync(ct)).DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => model.GetOperation(call, ct))
                .OfType<IInvocationOperation>()
                .Where(invocation => invocation.TargetMethod.Name == "CreateMap")
                .SelectMany(invocation => invocation.TargetMethod.TypeArguments)
                .Select(type => type.OriginalDefinition));
        }
        return types;
    }

    /// <summary>The <paramref name="member"/> of a generic class as each subclass that passes a mapped type for <paramref name="parameter"/> sees it.</summary>
    async Task<IEnumerable<ISymbol>> AsSubclassesSeeItAsync(ISymbol member, ITypeParameterSymbol parameter, HashSet<ISymbol> mapped, CancellationToken ct)
    {
        var generic = member.ContainingType.OriginalDefinition;
        var derived = await SymbolFinder.FindDerivedClassesAsync(generic, solution, transitive: true, cancellationToken: ct);
        return derived.SelectMany(Symbols.SelfAndBases)
            .Where(b => SymbolIdentity.Instance.Equals(b.OriginalDefinition, generic) && mapped.Contains(b.TypeArguments[parameter.Ordinal].OriginalDefinition))
            .SelectMany(b => b.GetMembers(member.Name).Where(m => SymbolIdentity.Instance.Equals(m.OriginalDefinition, member.OriginalDefinition)));
    }

    async Task<List<Site>> FindAsync(CancellationToken ct)
    {
        var sites = new List<Site>();
        foreach (var document in await references.DocumentsNamingAsync(Names))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var call in (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                         .Where(c => c.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Names.Contains(name)))
            {
                if (model.GetOperation(call, ct) is IInvocationOperation { TargetMethod: var method } invocation
                    && method.ContainingNamespace?.ToDisplayString().StartsWith("AutoMapper", StringComparison.Ordinal) == true
                    && Symbols.Member(model.GetEnclosingSymbol(call.SpanStart, ct)) is { } caller)
                {
                    var types = method.TypeArguments.Concat(invocation.Arguments.Select(a => Unconverted(a.Value).Type).OfType<ITypeSymbol>());
                    sites.Add(new Site(caller, [.. types.SelectMany(Flattened)]));
                }
            }
        }
        return sites;

        static IOperation Unconverted(IOperation value) => value is IConversionOperation { IsImplicit: true } conversion ? Unconverted(conversion.Operand) : value;
    }

    static IEnumerable<ITypeSymbol> Flattened(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => Flattened(array.ElementType),
        INamedTypeSymbol { IsGenericType: true } named => named.TypeArguments.SelectMany(Flattened).Prepend(named),
        _ => [type],
    };
}
