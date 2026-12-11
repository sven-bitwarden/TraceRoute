using Microsoft.CodeAnalysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A method, or a static field or property, that only a Razor view names (no code calls it) runs wherever the view's
/// host renders views: the entry points of every executable that includes the view's project. Which action renders a
/// view isn't traced. Not a controller action: a view names one to link to it (<c>asp-action</c>), and the request
/// that follows runs it, which is its route (90 of 99 Razor host-wide entries on the tuning set, 2026-12-11).
/// </summary>
public sealed class RazorViewStep : StepMethodology
{
    public override string Description => "A member only a Razor view names runs wherever the view's executables render views.";

    public override IReadOnlyCollection<Type> Dependencies =>
        [typeof(ScanningStep), typeof(SerializerStep), typeof(ConstructorStep), typeof(StaticConstructorStep), typeof(FrameworkCallbackStep), typeof(ReflectionStep)];

    public override bool ShouldRun(StepContext context) =>
        context.Member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true } && !context.FoundAny && !Controllers.IsAction(context.Member);

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Found(await context.Graph.ViewHostsAsync(context.Member.Name, ct));
}
