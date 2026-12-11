namespace TraceRoute;

/// <param name="DiffPath">A unified diff to analyze, or "-" for stdin. Null when comparing commits.</param>
/// <param name="JsonPath">Where to write the JSON result, "-" for stdout (instead of the text). Null for text only.</param>
public sealed record Options(
    string? DiffPath,
    string? BaseRef,
    string HeadRef,
    string RepoPath,
    string? SolutionPath,
    bool IncludeTests,
    int MaxDepth,
    bool Verbose,
    string? JsonPath,
    string? RoutesPath = null,
    string? SdkPath = null,
    bool NoCache = false,
    bool AllRoutes = false,
    Tracing.Rules Without = default,
    bool ShowFilteredOut = false)
{
    public const string Usage = """
        Usage:
          trace-route [options] <file.diff | ->      trace a unified diff (- reads stdin)
          trace-route [options] <base> [<head>]      trace the changes between two commits (head defaults to HEAD)
          trace-route --routes <file | -> [<commit>] in an SDK repo: the exports that call these server routes
          trace-route --all-routes                   every route the solution serves, as checked out: the whole suite

        In a Rust workspace (sdk-internal) it lists the wasm and UniFFI exports that reach the change instead of routes.

        Options:
          --repo <dir>        git repository the changes belong to (default: current directory)
          --solution <path>   .sln/.slnx to load (default: the one at the repo root)
          --include-tests     also search test projects for callers and trace changes in them
          --max-depth <n>     how many calls deep to walk (default: 64)
          --no-cache          load the solution with MSBuild even when a cached load matches (see README)
          -v, --verbose       show change kinds and the call chain behind each route
          --json <file>       also write the result as JSON for CI; - writes it to stdout instead of the text
          --sdk <dir>         also list the SDK exports (sdk-internal at <dir>, as checked out) that call the routes found
          --routes <file>     server routes for an SDK repo: TraceRoute's JSON, or "VERB /template  [Host]" lines; - reads stdin
          --without <rules>   switch off rules of the walk (comma-separated, e.g. Serializer,ParameterNarrowing), to measure them
          --show-filtered-out also list, under filteredOut in the JSON, what only steps a narrowing removed reach, and which
                              narrowing removed them (filteredOutBy); the selection itself is unchanged
          -h, --help          show this help
        """;

    /// <returns>Null when help was requested.</returns>
    /// <exception cref="ArgumentException">The arguments don't make sense.</exception>
    public static Options? Parse(string[] args)
    {
        string? repo = null, solution = null, json = null, routes = null, sdk = null;
        var (includeTests, verbose, maxDepth, noCache, allRoutes, showFilteredOut) = (false, false, 64, false, false, false);
        var without = new Tracing.Rules();
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");

            switch (args[i])
            {
                case "-h" or "--help": return null;
                case "--repo": repo = Value(); break;
                case "--solution": solution = Value(); break;
                case "--json": json = Value(); break;
                case "--routes": routes = Value(); break;
                case "--sdk": sdk = Path.GetFullPath(Value()); break;
                case "--include-tests": includeTests = true; break;
                case "--no-cache": noCache = true; break;
                case "--all-routes": allRoutes = true; break;
                case "--show-filtered-out": showFilteredOut = true; break;
                case "-v" or "--verbose": verbose = true; break;
                case "--without":
                    without = Tracing.Rules.Of(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(name =>
                        Tracing.Methodologies.Find(name)
                        ?? throw new ArgumentException($"Unknown methodology {name}; one of: {string.Join(", ", Tracing.Methodologies.All)}.")));
                    break;
                case "--max-depth":
                    maxDepth = int.TryParse(Value(), out var depth) && depth > 0 ? depth : throw new ArgumentException("--max-depth needs a positive number.");
                    break;
                case var flag when flag.StartsWith('-') && flag != "-":
                    throw new ArgumentException($"Unknown option {flag}.");
                default: positional.Add(args[i]); break;
            }
        }

        (string? Diff, string? Base, string Head) changes = positional switch
        {
            [] when routes is not null || allRoutes => (null, null, "HEAD"),
            [var commit] when routes is not null => (null, null, commit),
            ["-"] => ("-", null, "HEAD"),
            [var diff] when File.Exists(diff) => (Path.GetFullPath(diff), null, "HEAD"),
            [var baseRef] => (null, baseRef, "HEAD"),
            [var baseRef, var headRef] => (null, baseRef, headRef),
            _ => throw new ArgumentException("Expected a diff file, or one or two commits."),
        };
        var repoPath = Path.GetFullPath(repo ?? Directory.GetCurrentDirectory());
        return new Options(changes.Diff, changes.Base, changes.Head, repoPath, solution, includeTests, maxDepth, verbose, json, routes, sdk, noCache, allRoutes, without, showFilteredOut);
    }
}
