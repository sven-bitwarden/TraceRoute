using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// A changed DI registration of a service of the solution's reaches what calls the service, not every request to the
/// hosts that run the registering method (see <see cref="Registrations"/>).
/// </summary>
public sealed class ServiceRegistrationSeed : MemberSeed
{
    public override string Description => "A changed DI registration reaches what calls the registered service.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(EfConfigurationSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is IMethodSymbol;

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult(RegisteredServices(change.Change, change.Model!) switch
        {
            null => null,
            [] => Ignored("only removes registrations of services that are gone"),
            var services => Starts(services.SelectMany(Symbols.CalledOn)),
        });

    /// <summary>
    /// The services a method's changed statements register, when each statement it adds or removes is a DI registration
    /// of a service of the solution's: what calls those services is what the change affects, not every request to the
    /// hosts that run the method. Null otherwise. A removed registration of a type that's gone adds nothing: the code
    /// that called the service changed too.
    /// </summary>
    static List<INamedTypeSymbol>? RegisteredServices(MemberChange change, SemanticModel model)
    {
        if (MemberDiff.ChangedStatements(change.OldNode, change.NewNode, model) is not { Count: > 0 } statements)
        {
            return null;
        }
        var services = new List<INamedTypeSymbol>();
        foreach (var (statement, statementModel) in statements)
        {
            if (Registrations.ServicesIn(statement, statementModel) is not { } registered)
            {
                return null;
            }
            foreach (var service in registered)
            {
                if (service is INamedTypeSymbol named && Registrations.IsSolutions(named))
                {
                    services.Add(named);
                }
                else if (service is not { TypeKind: TypeKind.Error } || !statementModel.IsSpeculativeSemanticModel)
                {
                    return null;
                }
            }
        }
        return [.. services.Distinct(SymbolIdentity.Instance).Cast<INamedTypeSymbol>()];
    }
}
