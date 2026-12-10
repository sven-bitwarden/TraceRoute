using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A member of a type that isn't an attribute (those run for what they decorate), and isn't an action or entry point.</summary>
public abstract class ImplicitMemberStep : StepMethodology
{
    public sealed override bool ShouldRun(StepContext context) =>
        context.OwnerOfMember is { } owner && !Symbols.IsAttribute(owner) && Runs(context.Member, context);

    protected abstract bool Runs(ISymbol member, StepContext context);

    protected static bool IsConstructor(ISymbol member) => member is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor };
}
