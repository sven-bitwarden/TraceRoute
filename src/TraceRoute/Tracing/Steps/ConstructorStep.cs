using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>A constructor runs for every use of the object: DI constructs most services, and one that breaks breaks every resolution.</summary>
public sealed class ConstructorStep : ImplicitMemberStep
{
    public override string Description => "A constructor runs wherever its object is used: the type's members, or where it comes from when it has none.";

    protected override bool Runs(ISymbol member, StepContext context) => member is IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false };

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Task.FromResult(Symbols.InstanceMembers(context.OwnerOfMember!).ToList() is { Count: > 0 } members
            ? Found(members, onThis: true)
            // Nothing of its own to use (Dapper's InstallationRepository, a ListResponseModel<T> subclass): it's used
            // wherever it comes from, DI or new (#7898, #9142). Its bases' members reached every reader of ResponseModel.Object.
            // An AutoMapper profile runs where its types are mapped (AutoMapperStep), not where it comes from.
            : AutoMapperMaps.IsProfileConstructor(context.Member) ? Found([]) : Found([context.OwnerOfMember!]));
}
