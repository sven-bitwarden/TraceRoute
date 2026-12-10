using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A type with no origin the rules know, and no framework base to run it: something the rules don't know creates it
/// where code names it (<c>ReadFromJsonAsync&lt;T&gt;()</c>, a delegate type). Each site is decided by the site
/// methodologies, where <see cref="Sites.AnyMentionSite"/> takes what <see cref="Sites.OriginSite"/> would.
/// </summary>
public sealed class MentionsStep : StepMethodology
{
    public override string Description => "A type nothing else reaches: wherever code names it.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(CallSitesStep), typeof(AttributeStep), typeof(ControllerStep), typeof(FrameworkArgumentStep)];

    public override bool ShouldRun(StepContext context) => context.Member is INamedTypeSymbol && !context.FoundAny;

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        new(await context.Graph.CallersAtSitesAsync(context.Member, anyMention: true, ct));
}
