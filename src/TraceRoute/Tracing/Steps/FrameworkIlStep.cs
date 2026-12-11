using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A member that overrides or implements one of ASP.NET Core Identity's (<c>UserStore.CreateAsync</c> for
/// <c>IUserStore.CreateAsync</c>) runs where the framework calls that member, and the framework's IL says where: inside
/// public framework methods (<c>UserManager.CreateAsync</c>), so its callers are the solution's calls to those. When the
/// IL can't settle it (a path leaves what's indexed, or ends at code nothing calls by name: an internal method, a
/// constructor DI runs, a convention like <c>Invoke</c>), it decides nothing and <see cref="FrameworkCallbackStep"/>
/// keeps the member's type as its caller, as before. Identity only, for now (2026-12-11).
/// </summary>
public sealed class FrameworkIlStep : StepMethodology
{
    static readonly string[] Frameworks = ["Microsoft.Extensions.Identity.", "Microsoft.AspNetCore.Identity"];

    /// <summary>What a member's step found, and whether it settled who calls it on the framework's side.</summary>
    public sealed class Result(IReadOnlyCollection<TraceResult> results, bool decided) : MethodologyResult(results)
    {
        public bool Decided => decided;
    }

    public override string Description => "A member Identity calls runs where the solution calls the Identity methods that call it, read from Identity's IL.";

    public override bool ShouldRun(StepContext context) =>
        context.OwnerOfMember is not null && context.Member is IMethodSymbol { MethodKind: MethodKind.Ordinary } method
        && !method.GetAttributes().Any(a => !FrameworkCalls.IsAnnotation(a))
        && FrameworkContracts(method) is { Count: > 0 } contracts && contracts.All(c => Frameworks.Any(c.ContainingAssembly.Name.StartsWith));

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        var graph = context.Graph;
        if (graph.Solution.GetDocument(context.Member.Locations.First(l => l.IsInSource).SourceTree) is not { } document
            || await document.Project.GetCompilationAsync(ct) is not { } compilation)
        {
            return new Result([], decided: false);
        }
        var callers = new List<ISymbol>();
        foreach (var contract in FrameworkContracts((IMethodSymbol)context.Member))
        {
            var closure = graph.FrameworkIl.CallersOf(MetadataName(contract.ContainingType), contract.Name, contract.ContainingAssembly.Name,
                (type, name) => compilation.GetTypeByMetadataName(type) is { } outside
                    ? Symbols.SelfAndBases(outside).Concat(outside.AllInterfaces).Any(t => t.SpecialType != SpecialType.System_Object && !t.GetMembers(name).IsEmpty)
                    : null);
            if (!closure.Complete)
            {
                return new Result([], decided: false);
            }
            foreach (var member in closure.Members)
            {
                var symbols = await CalledAsAsync(member, compilation, graph.Solution, ct);
                var found = new List<ISymbol>();
                foreach (var symbol in symbols)
                {
                    found.AddRange((await graph.CallersAtSitesAsync(symbol, anyMention: false, ct)).Select(c => c.Symbol));
                }
                // A root nothing in the solution calls: a public method no one calls doesn't run, unless the framework
                // runs it without a call (DI constructing it, a convention).
                if (closure.Roots.Contains(member) && found.Count == 0
                    && (!member.Public || symbols.Count == 0 || member.Name is ".ctor" or ".cctor" or "Invoke" or "InvokeAsync" or "Configure" or "ConfigureServices"))
                {
                    return new Result([], decided: false);
                }
                callers.AddRange(found);
            }
        }
        return new Result([.. callers.Distinct(SymbolIdentity.Instance).Select(c => new Caller(this, c))], decided: true);
    }

    /// <summary>What the member overrides or implements outside the solution.</summary>
    static List<IMethodSymbol> FrameworkContracts(IMethodSymbol method) =>
        [.. Symbols.Contracts(method).OfType<IMethodSymbol>().Where(c => !c.Locations.Any(l => l.IsInSource)).Select(c => c.OriginalDefinition).Distinct(SymbolIdentity.Instance).Cast<IMethodSymbol>()];

    /// <summary>
    /// The symbols the solution calls a framework method by: the method (each overload; a property's for an accessor),
    /// and members of the solution's interfaces that a solution type deriving from its type implements with it
    /// (<c>IUserService.GenerateTwoFactorTokenAsync</c>, which <c>UserService : UserManager&lt;User&gt;</c> inherits).
    /// </summary>
    static async Task<List<ISymbol>> CalledAsAsync(FrameworkIl.MethodKey method, Compilation compilation, Solution solution, CancellationToken ct)
    {
        if (!method.Public || compilation.GetTypeByMetadataName(method.Type) is not { } type)
        {
            return [];
        }
        List<ISymbol> symbols = [.. type.GetMembers(method.Name).Select(m => m is IMethodSymbol { AssociatedSymbol: { } property } ? property : m)];
        if (symbols.Count == 0 || type.TypeKind == TypeKind.Interface)
        {
            return symbols;
        }
        foreach (var derived in await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: ct))
        {
            symbols.AddRange(derived.AllInterfaces.Where(i => i.Locations.Any(l => l.IsInSource)).SelectMany(i => i.GetMembers())
                .Where(m => derived.FindImplementationForInterfaceMember(m) is { } implementation
                            && symbols.Any(s => SymbolIdentity.Instance.Equals(s.OriginalDefinition, implementation.OriginalDefinition))));
        }
        return symbols;
    }

    static string MetadataName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? $"{MetadataName(outer)}+{type.MetadataName}"
        : type.ContainingNamespace is { IsGlobalNamespace: false } ns ? $"{ns.ToDisplayString()}.{type.MetadataName}" : type.MetadataName;
}
