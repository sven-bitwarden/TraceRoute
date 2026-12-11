using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// An authorization handler's DI registration (<c>AddScoped&lt;IAuthorizationHandler, SecurityTaskAuthorizationHandler&gt;()</c>):
/// ASP.NET runs every registered handler on every check, but an <c>AuthorizationHandler&lt;TRequirement&gt;</c> only acts
/// on requirements of its type, so it runs where one comes from (a policy, an <c>AuthorizeAsync</c> call's argument, an
/// attribute), not wherever its host authorizes. A requirement type of the framework's keeps the registration.
/// </summary>
public sealed class AuthorizationHandlerSite : SiteMethodology
{
    public override string Description => "An authorization handler's registration reaches where its requirement type comes from.";

    public override bool ShouldRun(SiteContext site) => site.TypeUsage && Registrations.IsIn(site.Node, site.Model);

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ISymbol>?>(Symbols.SelfAndBases((INamedTypeSymbol)site.Member)
            .FirstOrDefault(b => b is { Name: "AuthorizationHandler", IsGenericType: true } && b.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Authorization")
            ?.TypeArguments[0] is INamedTypeSymbol requirement && requirement.Locations.Any(l => l.IsInSource) ? [requirement] : null);
}
