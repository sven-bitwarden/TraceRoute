using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace TraceRoute.Tracing.Seeds;

/// <summary>A mail template reaches the code that names it: a string (<c>"Auth.WelcomeView"</c>, <c>"OrganizationUserConfirmed"</c>) or a view model of its name.</summary>
public sealed class MailTemplateSeed : SeedMethodology
{
    public override string Description => "A mail template reaches the code that names it.";

    public override bool ShouldRun(ChangeContext change) => change.FileChange is { } file && file.Path.EndsWith(".hbs", StringComparison.OrdinalIgnoreCase);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct)
    {
        var name = Path.GetFileName(change.File).Split('.')[0];
        List<ISymbol> users =
        [
            .. await change.Graph.References.NamedAsTextAsync(name, ct),
            .. await SymbolFinder.FindSourceDeclarationsAsync(change.Graph.Solution, name, ignoreCase: false, SymbolFilter.Type, ct),
        ];
        return users.Count == 0 ? NotTraced("no code names the mail template") : Starts(users);
    }
}
