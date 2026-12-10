using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A constructor runs for every use of the object: DI constructs most services, and one that breaks breaks every resolution.</summary>
public sealed class ConstructorStep : ImplicitMemberStep
{
    public override string Description => "A constructor runs wherever its object is used: the type's members.";

    protected override bool Runs(ISymbol member, StepContext context) => member is IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false };

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Task.FromResult(Found(Symbols.InstanceMembers(context.OwnerOfMember!), onThis: true));
}
