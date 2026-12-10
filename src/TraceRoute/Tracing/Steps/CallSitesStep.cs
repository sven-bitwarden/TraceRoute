namespace TraceRoute.Tracing.Steps;

/// <summary>
/// Where code names the member: calls (also through an interface or base it implements or overrides), or for a type,
/// where its instances come from. Each site's caller is whatever the site methodologies say (see <see cref="SiteMethodology"/>).
/// </summary>
public sealed class CallSitesStep : StepMethodology
{
    public override string Description => "Code that names the member: its calls, or where a type's instances come from.";

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        new(await context.Graph.CallersAtSitesAsync(context.Member, anyMention: false, ct));
}
