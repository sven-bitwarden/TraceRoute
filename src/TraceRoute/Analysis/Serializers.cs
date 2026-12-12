using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace TraceRoute.Analysis;

/// <summary>
/// Code that serializes a value (<c>JsonSerializer.Serialize</c>, <c>JsonConvert.SerializeObject</c>): the serializer
/// reads every public property of the value and of the models it holds, whether or not code reads them too
/// (<c>Tokenable.ToToken</c> serializing <c>this</c> runs every tokenable's <c>Valid</c>, #7743). Matched by the static
/// type of what's serialized. An <c>object</c> or unconstrained <c>T</c> is matched where it comes from instead: a
/// method that hands its parameter to a serializer (<c>CoreHelpers.ClassToJsonData(object)</c>) serializes what its
/// callers pass, up to <see cref="WrapperDepth"/> methods out. One that comes from anywhere else isn't matched at all.
/// Deserializing (<c>Deserialize&lt;T&gt;</c>, <c>DeserializeObject&lt;T&gt;</c>) writes them the same way, matched by
/// the type it returns (#8538: new properties of a Send's stored item data, deserialized to read its item id).
/// </summary>
public sealed class Serializers(References references)
{
    const int WrapperDepth = 3;

    static readonly string[] Names =
        ["Serialize", "SerializeAsync", "SerializeToUtf8Bytes", "SerializeToElement", "SerializeToDocument", "SerializeToNode", "SerializeObject",
         "Deserialize", "DeserializeAsync", "DeserializeObject"];

    /// <param name="Caller">The member that serializes.</param>
    /// <param name="Value">The static type of what it serializes.</param>
    /// <param name="OnThis">It serializes <c>this</c>, so it runs as the object being walked.</param>
    sealed record Site(ISymbol Caller, ITypeSymbol Value, bool OnThis);

    Task<List<Site>> Sites => field ??= FindAsync(CancellationToken.None);

    /// <summary>The members that serialize a value that can be a <paramref name="type"/>, or hold one.</summary>
    public async Task<IEnumerable<(ISymbol Caller, bool OnThis)>> OfAsync(INamedTypeSymbol type) =>
        (await Sites).Where(site => Reads(site.Value, type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default))).Select(site => (site.Caller, site.OnThis));

    /// <summary>
    /// Whether serializers always skip the property: <c>[JsonIgnore]</c> on it or on a property it overrides, without a
    /// condition or with <c>Always</c>. Any other condition (<c>WhenWritingNull</c>...) still writes or reads it (#7927).
    /// </summary>
    public static bool Ignore(IPropertySymbol property) =>
        Symbols.Contracts(property).Prepend(property).Any(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "JsonIgnoreAttribute"
            && a.NamedArguments.All(n => n.Key != "Condition" || n.Value.Value is 1))); // JsonIgnoreCondition.Always

    async Task<List<Site>> FindAsync(CancellationToken ct)
    {
        var sites = new List<Site>();
        var wrappers = new List<(IMethodSymbol Method, int Ordinal)>();
        foreach (var document in await references.DocumentsNamingAsync(Names))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var call in (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                         .Where(c => c.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Names.Contains(name)))
            {
                if (model.GetOperation(call, ct) is not IInvocationOperation { TargetMethod.ContainingType.Name: "JsonSerializer" or "JsonConvert" } invocation)
                {
                    continue;
                }
                if (invocation.TargetMethod.Name.StartsWith("Deserialize", StringComparison.Ordinal))
                {
                    Add(model, call, invocation);
                }
                else if (invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "value") is { } argument)
                {
                    Add(model, call, argument.Value);
                }
            }
        }
        for (var depth = 0; depth < WrapperDepth && wrappers.Count > 0; depth++)
        {
            var level = wrappers.Distinct().ToList();
            wrappers.Clear();
            foreach (var (method, ordinal) in level)
            {
                foreach (var (document, position) in await references.SitesAsync(method, [.. Symbols.Contracts(method)], anyMention: false, ct))
                {
                    var model = (await document.GetSemanticModelAsync(ct))!;
                    if ((await document.GetSyntaxRootAsync(ct))!.FindToken(position).Parent?.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call
                        && model.GetOperation(call, ct) is IInvocationOperation invocation
                        && invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal) is { } argument)
                    {
                        Add(model, call, argument.Value);
                    }
                }
            }
        }
        return sites;

        void Add(SemanticModel model, SyntaxNode call, IOperation value)
        {
            while (value is IConversionOperation { IsImplicit: true } conversion)
            {
                value = conversion.Operand;
            }
            if (value.Type is not { } type || Symbols.Member(model.GetEnclosingSymbol(call.SpanStart)) is not { } caller)
            {
                return;
            }
            if (type.SpecialType == SpecialType.System_Object || type is ITypeParameterSymbol { ConstraintTypes.Length: 0 })
            {
                if (value is IParameterReferenceOperation { Parameter: { ContainingSymbol: IMethodSymbol method } parameter })
                {
                    wrappers.Add((method.OriginalDefinition, parameter.Ordinal));
                }
                return;
            }
            sites.Add(new Site(caller, type, value is IInstanceReferenceOperation));
        }
    }

    /// <summary>
    /// Whether serializing a <paramref name="value"/> reads a <paramref name="type"/>'s properties: it can be one (a
    /// subtype, or a base of the solution's), its constraints or type arguments can (<c>List&lt;T&gt;</c>), or a public
    /// property of a model of the solution's holds one. A framework base says nothing: an <c>object</c> in
    /// <c>Dictionary&lt;string, object&gt;</c> matched every type and made most PRs reach every host.
    /// </summary>
    static bool Reads(ITypeSymbol value, INamedTypeSymbol type, HashSet<ITypeSymbol> seen) => seen.Add(value) && value switch
    {
        ITypeParameterSymbol parameter => parameter.ConstraintTypes.Any(c => Reads(c, type, seen)),
        IArrayTypeSymbol array => Reads(array.ElementType, type, seen),
        INamedTypeSymbol named => Symbols.IsBase(type, named) || named.Locations.Any(l => l.IsInSource) && Symbols.IsBase(named, type)
            || named.TypeArguments.Any(a => Reads(a, type, seen))
            || (named.Locations.Any(l => l.IsInSource)
                && Symbols.SelfAndBases(named).SelectMany(t => t.GetMembers()).OfType<IPropertySymbol>()
                    .Any(p => p is { IsStatic: false, DeclaredAccessibility: Accessibility.Public } && !Ignore(p) && Reads(p.Type, type, seen))),
        _ => false,
    };
}
