using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A static constructor runs before any member of its type.</summary>
public sealed class StaticConstructorStep : ImplicitMemberStep
{
    public override string Description => "A static constructor runs before any member of its type.";

    protected override bool Runs(ISymbol member, StepContext context) => member is IMethodSymbol { MethodKind: MethodKind.StaticConstructor };

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Task.FromResult(Found(Symbols.DeclaredMembers(context.OwnerOfMember!).Where(m => !SymbolIdentity.Instance.Equals(m, context.Member))));
}
