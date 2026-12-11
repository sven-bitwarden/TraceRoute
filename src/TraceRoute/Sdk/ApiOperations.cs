using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>An operation of the generated API clients (<c>crates/bitwarden-api-*</c>): the trait method that calls a route.</summary>
public sealed record ApiOperation(string Host, string Verb, string Template, string Symbol)
{
    public string Route => $"{Verb} {Template}  [{Host}]";
}

/// <summary>
/// Reads the operations from the generated clients: OpenAPI Generator writes <c>/// VERB /template</c> above each
/// trait method, from the server's own route templates. Plus the requests the SDK builds by hand on a client's base
/// path (<c>format!("{}/connect/token", identity_config.base_path)</c>, then <c>.post(url)</c>), whose operation is the
/// function that builds them.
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
        operations.AddRange(workspace.Files.Values.Where(f => !CratePath().IsMatch(f.Path) && !f.IsTestFile).SelectMany(HandWritten));
        return operations;
    }

    /// <summary>
    /// A URL formatted onto a generated client's <c>base_path</c> (the identity client's: Identity; else Api) in a
    /// function that then sends it with <c>.get(</c>/<c>.post(</c>/...: the first such call after it is the verb.
    /// </summary>
    static IEnumerable<ApiOperation> HandWritten(RustFile file)
    {
        foreach (Match url in BaseUrl().Matches(file.Text))
        {
            var chain = file.Chain(PosAt(file.Text, url.Index));
            if (chain.LastOrDefault(i => i.Kind == "fn") is not { } fn || chain.Any(i => i.IsTest)
                || Verb().Match(file.Between(PosAt(file.Text, url.Index + url.Length), fn.End)) is not { Success: true } verb
                || file.Symbol(fn) is not { } symbol)
            {
                continue;
            }
            var host = url.Groups["base"].Value.Contains("identity", StringComparison.Ordinal) ? "Identity" : "Api";
            yield return new ApiOperation(host, verb.Groups[1].Value.ToUpperInvariant(), url.Groups["path"].Value, symbol);
        }
    }

    static Pos PosAt(string text, int index)
    {
        var lineStart = index == 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;
        return new Pos(text.AsSpan(0, lineStart).Count('\n'), index - lineStart);
    }

    /// <summary>The verb and template of a route that stands for every operation of its host (a server host selected whole).</summary>
    public const string WholeHost = "*";

    /// <summary>The operations that call a route: those with its key, or all of its host's for <see cref="WholeHost"/>.</summary>
    public static IEnumerable<ApiOperation> Matching(IEnumerable<ApiOperation> operations, string host, string verb, string template) =>
        verb == WholeHost ? operations.Where(o => o.Host == host) : operations.Where(o => Key(o.Host, o.Verb, o.Template) == Key(host, verb, template));

    /// <summary>A route's identity across the server and the clients: verb, and template with parameter names, constraints and case dropped.</summary>
    public static string Key(string host, string verb, string template) =>
        $"{host} {verb.ToUpperInvariant()} /{Parameter().Replace(template, "{}").Trim('/').ToLowerInvariant()}";

    [GeneratedRegex(@"^crates/bitwarden-api-(\w+)/src/apis/")]
    private static partial Regex CratePath();

    [GeneratedRegex(@"^\s*///\s*([A-Z]+) (/\S*)\s*$")]
    private static partial Regex DocRoute();

    [GeneratedRegex(@"format!\(\s*""\{\}(?<path>/[^""{]*(?:\{\}[^""{]*)*)""\s*,\s*(?<base>[\w.]*\bbase_path)\b")]
    private static partial Regex BaseUrl();

    [GeneratedRegex(@"\.(get|post|put|delete|patch)\(")]
    private static partial Regex Verb();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Parameter();
}
