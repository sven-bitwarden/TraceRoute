using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A public property code does use is still read by the code that serializes its type (see <see cref="Serializers"/>).
/// One nothing calls already reaches every origin of its type (<see cref="ReflectionStep"/>).
/// </summary>
public sealed class SerializerStep : StepMethodology
{
    public override string Description => "A public property code reads is also read where its type is serialized, and written where it is deserialized.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(CallSitesStep)];

    public override bool ShouldRun(StepContext context) =>
        context.OwnerOfMember is { } owner && !Symbols.IsAttribute(owner)
        && context.Member is IPropertySymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } property
        && context.Found<CallSitesStep>() && !Serializers.Ignore(property);

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        new([.. (await context.Graph.Serializers.OfAsync(context.OwnerOfMember!)).Select(site => new Caller(this, site.Caller, OnThis: site.OnThis))]);
}
