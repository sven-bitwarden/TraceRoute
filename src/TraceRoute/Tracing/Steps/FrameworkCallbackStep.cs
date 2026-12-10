using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A member the framework calls (an override or implementation of a framework member, one with an attribute) runs wherever the framework gets its type.</summary>
public sealed class FrameworkCallbackStep : ImplicitMemberStep
{
    public override string Description => "A member the framework calls runs wherever its type is used.";

    protected override bool Runs(ISymbol member, StepContext context) => !IsConstructor(member) && FrameworkCalls.Reach(member);

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) => Task.FromResult(Found([context.OwnerOfMember!]));
}
