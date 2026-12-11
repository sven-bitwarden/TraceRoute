using Microsoft.CodeAnalysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A Quartz job runs only from its scheduler, which no endpoint triggers, so e2e tests can't cover it (the user's decision,
/// 2026-12-11): what creates a job type (its DI registration, the <c>typeof</c> in a schedule) leads nowhere. Its framework
/// registration used to make it reach its host's startup, and so the host's whole suite (#7424, #8427, #8808).
/// </summary>
public sealed class QuartzJobNarrowing : NarrowingMethodology
{
    public override string Description => "Nothing that creates a Quartz job reaches an endpoint.";

    public override bool ShouldRun(StepCandidate step) => step.From.Symbol is INamedTypeSymbol type && EntryPoint.IsQuartzJob(type);

    public override void Run(StepCandidate step) => step.FilterOut(this);
}
