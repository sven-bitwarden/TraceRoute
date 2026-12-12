using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// For a type nothing names, the code that names one of its bases from the solution in <c>typeof</c> or a generic
/// call: scanning (<c>typeof(IScene&lt;&gt;)</c>, then registering what implements it) is where its instances come from.
/// Found as an interface of the solution's with members to call (<c>IScene</c>), it's used as one, so what calls
/// that interface is its caller; a base nothing scans for finds nothing, as for a registration (see <see cref="Registrations"/>), not the scanning startup code.
/// A type reflection could find with no base anything scans for comes from code that scans its whole assembly.
/// </summary>
public sealed class ScanningStep : StepMethodology
{
    public override string Description => "A type nothing names runs where code scans for one of its bases or its assembly, or as the interface it's found as.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(MentionsStep)];

    public override bool ShouldRun(StepContext context) => context.Member is INamedTypeSymbol && !context.FoundAny;

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        var type = (INamedTypeSymbol)context.Member;
        var callers = new List<ISymbol>();
        foreach (var @base in Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces).Where(b => b.Locations.Any(l => l.IsInSource)))
        {
            // Only a base code scans for: implementing ITableObject<Guid>, which nothing scans for, made the unnamed
            // OrganizationConnection<T> reach every repository through ITableObject.Id (#7927: 646 false routes).
            if (await context.Graph.References.NamedAsTypeAsync(@base, ct) is not { Count: > 0 } sites)
            {
                continue;
            }
            if (@base.TypeKind == TypeKind.Interface && Registrations.IsSolutions(@base) && Symbols.CalledOn(@base) is [not INamedTypeSymbol, ..] members)
            {
                callers.AddRange(members);
                continue;
            }
            foreach (var (document, position) in sites)
            {
                var model = (await document.GetSemanticModelAsync(ct))!;
                callers.AddRange((await context.Graph.References.CallersAtAsync(model, position, ct)));
            }
        }
        // Nothing scans for a base: code that takes the type's assembly (typeof(Program).Assembly) scans all of it,
        // as BenchmarkDotNet's switcher does for MicroBenchmarks' classes, which only reflection can find.
        if (callers.Count == 0 && CallerGraph.Discoverable(type))
        {
            foreach (var (document, position) in await context.Graph.References.AssemblyTakenAsync(type.ContainingAssembly, ct))
            {
                callers.AddRange(await context.Graph.References.CallersAtAsync((await document.GetSemanticModelAsync(ct))!, position, ct));
            }
        }
        return Found(callers);
    }
}
