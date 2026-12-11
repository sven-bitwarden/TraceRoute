using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// A changed DI registration of a service of the solution's reaches what calls the service, not every request to the
/// hosts that run the registering method (see <see cref="Registrations"/>).
/// </summary>
public sealed class ServiceRegistrationSeed : MemberSeed
{
    public override string Description => "A changed DI registration reaches what calls the registered service.";

    protected override bool Applies(ChangeContext change) => change.Declared is IMethodSymbol;

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult(RegisteredServices(change.Change, change.Model!) switch
        {
            null => null,
            [] => Ignored("only removes registrations of services that are gone"),
            var services => Starts(services.SelectMany(s => Registrations.IsSolutions(s) ? Symbols.CalledOn(s) : [s])),
        });

    /// <summary>
    /// The services a method's changed statements register (all of them, for a method added or removed whole), when each
    /// statement it adds or removes is a DI registration, or a call to a helper that only registers, of a service of the solution's: what calls those services is what the change affects, not every request to the
    /// hosts that run the method. Null otherwise. A removed registration of a type that's gone (the service, or the
    /// implementation of a framework one: #7985's removed authorization handler) adds nothing: the code that called the
    /// service changed too. An authorization handler's registration starts from its requirement type
    /// (see <c>AuthorizationHandlerSite</c>).
    /// </summary>
    static List<INamedTypeSymbol>? RegisteredServices(MemberChange change, SemanticModel model)
    {
        var statements = change is { OldNode: null } or { NewNode: null } // a whole helper added or removed
            ? (change.OldNode ?? change.NewNode) is MethodDeclarationSyntax { Body: { } body }
                ? [.. body.Statements.Where(s => s is not ReturnStatementSyntax { Expression: IdentifierNameSyntax }).Select(s => (s, model))]
                : null
            : MemberDiff.ChangedStatements(change.OldNode, change.NewNode, model);
        if (statements is not { Count: > 0 })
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
            foreach (var (service, implementation) in registered)
            {
                if (service is INamedTypeSymbol named && Registrations.IsSolutions(named))
                {
                    services.Add(named);
                }
                else if (service.Name == "IAuthorizationHandler" && Registrations.RequirementOf(implementation) is { } requirement)
                {
                    services.Add(requirement);
                }
                else if (service is not { TypeKind: TypeKind.Error } && implementation is not { TypeKind: TypeKind.Error } || !statementModel.IsSpeculativeSemanticModel)
                {
                    return null;
                }
            }
        }
        return [.. services.Distinct(SymbolIdentity.Instance).Cast<INamedTypeSymbol>()];
    }
}
