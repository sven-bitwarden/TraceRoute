using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A member the framework calls (an override or implementation of a framework member, one with an attribute) runs wherever the framework gets its type.</summary>
public sealed class FrameworkCallbackStep : ImplicitMemberStep
{
    public override string Description => "A member the framework calls runs wherever its type is used.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(FrameworkIlStep)];

    /// <summary>Not for a member the framework's IL settled (see <see cref="FrameworkIlStep"/>).</summary>
    protected override bool Runs(ISymbol member, StepContext context) =>
        !IsConstructor(member) && FrameworkCalls.Reach(member) && context.ResultOf<FrameworkIlStep>() is not FrameworkIlStep.Result { Decided: true };

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) => Task.FromResult(Found([context.OwnerOfMember!]));
}
