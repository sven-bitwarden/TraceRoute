using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>An operation of the generated API clients (<c>crates/bitwarden-api-*</c>): the trait method that calls a route.</summary>
public sealed record ApiOperation(string Host, string Verb, string Template, string Symbol)
{
    public string Route => $"{Verb} {Template}  [{Host}]";
}

/// <summary>
/// Reads the operations from the generated clients: OpenAPI Generator writes <c>/// VERB /template</c> above each
/// trait method, from the server's own route templates.
/// </summary>
public static partial class ApiOperations
{
    public static List<ApiOperation> Find(RustWorkspace workspace)
    {
        var operations = new List<ApiOperation>();
        foreach (var file in workspace.Files.Values)
        {
            if (CratePath().Match(file.Path) is not { Success: true } crate) continue;
            var host = crate.Groups[1].Value switch { "api" => "Api", "identity" => "Identity", var other => other };
            foreach (var method in file.Items.Where(i => i.Kind == "trait").SelectMany(t => t.Children).Where(c => c.Kind == "fn"))
            {
                // the doc comment sits between the previous item and this one
                for (var line = method.Start.Line - 1; line >= 0 && file.Lines[line].TrimStart().StartsWith('/'); line--)
                {
                    if (DocRoute().Match(file.Lines[line]) is { Success: true } route && file.Symbol(method) is { } symbol)
                    {
                        operations.Add(new ApiOperation(host, route.Groups[1].Value, route.Groups[2].Value, symbol));
                        break;
                    }
                }
            }
        }
        return operations;
    }

    /// <summary>A route's identity across the server and the clients: verb, and template with parameter names, constraints and case dropped.</summary>
    public static string Key(string host, string verb, string template) =>
        $"{host} {verb.ToUpperInvariant()} /{Parameter().Replace(template, "{}").Trim('/').ToLowerInvariant()}";

    [GeneratedRegex(@"^crates/bitwarden-api-(\w+)/src/apis/")]
    private static partial Regex CratePath();

    [GeneratedRegex(@"^\s*///\s*([A-Z]+) (/\S*)\s*$")]
    private static partial Regex DocRoute();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Parameter();
}
