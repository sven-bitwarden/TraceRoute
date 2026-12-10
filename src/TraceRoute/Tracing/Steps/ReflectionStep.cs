using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A property or field no code uses is read by reflection (model binding, serialization, configuration) wherever its type is used.</summary>
public sealed class ReflectionStep : ImplicitMemberStep
{
    public override string Description => "A property or field no code uses is read by reflection wherever its type is used.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(CallSitesStep)];

    protected override bool Runs(ISymbol member, StepContext context) =>
        !IsConstructor(member) && !FrameworkCalls.Reach(member)
        && member is IPropertySymbol { IsStatic: false } or IFieldSymbol { IsStatic: false } or IEventSymbol { IsStatic: false }
        && !context.Found<CallSitesStep>();

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) => Task.FromResult(Found([context.OwnerOfMember!]));
}
