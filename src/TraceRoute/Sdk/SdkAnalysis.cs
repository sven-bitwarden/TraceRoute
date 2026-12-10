using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>
/// The SDK side of the tool (bitwarden/sdk-internal): which wasm and UniFFI exports a Rust change, or a set of server
/// routes, can reach. See AGENTS.md, "SDK".
/// </summary>
public static partial class SdkAnalysis
{
    /// <summary>Whether a repository is a Rust workspace rather than a .NET solution.</summary>
    public static bool IsRustRepo(string repoRoot) => File.Exists(Path.Combine(repoRoot, "Cargo.toml"));

    /// <summary>The exports a change between two commits can reach.</summary>
    public static async Task<SdkReport> TraceChangesAsync(Git git, string repoRoot, string baseRef, string headRef, TextWriter log, CancellationToken cancel)
    {
        var baseCommit = git.Run("rev-parse", $"{baseRef}^{{commit}}").Trim();
        var headCommit = git.Run("rev-parse", $"{headRef}^{{commit}}").Trim();
        var workspace = await LoadAsync(git, repoRoot, baseCommit, log, cancel);
        var tracer = new SdkTracer(workspace);

        var changed = git.Run("diff", "--name-status", "--no-renames", baseCommit, headCommit).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')[^1]).ToList();
        var head = git.ReadFiles(headCommit, changed);
        var baseManifests = workspace.Sources.Where(s => s.Key.EndsWith("Cargo.toml", StringComparison.Ordinal) || s.Key == "Cargo.lock").ToDictionary();
        foreach (var path in changed)
        {
            var old = workspace.Sources.GetValueOrDefault(path);
            var @new = head.GetValueOrDefault(path);
            if (path.EndsWith(".rs", StringComparison.Ordinal) && !TestPath().IsMatch(path))
            {
                var headFile = @new is null ? null : new RustFile(path, @new, null);
                var oldItems = old is null ? [] : workspace.Files.TryGetValue(path, out var baseFile) ? baseFile.Items : RustSource.Parse(old);
                tracer.TraceChanges(RustDiff.Compare(path, oldItems, headFile?.Items ?? []), headFile);
                tracer.TraceImports(path, oldItems, headFile?.Items ?? []);
            }
            else if (NotShipped().IsMatch(path) || Script().IsMatch(path))
            {
                tracer.Ignored("not shipped: tests, documentation, tooling or CI", path);
            }
            else if (Path.GetFileName(path) is "Cargo.toml" or "Cargo.lock")
            {
                Cargo.Trace(path, old ?? "", @new ?? "", baseManifests, workspace, tracer);
            }
            else if (path is "rust-toolchain.toml" or ".cargo/config.toml")
            {
                tracer.WholeBinding("wasm", path, "the toolchain or build configuration changed");
                tracer.WholeBinding("uniffi", path, "the toolchain or build configuration changed");
            }
            else if (BindingCrate().Match(path) is { Success: true } binding)
            {
                tracer.WholeBinding(binding.Groups[1].Value, path, "the binding crate's packaging changed");
            }
            else if (path.EndsWith("uniffi.toml", StringComparison.Ordinal))
            {
                tracer.Trace(path, path, Cargo.CrateSymbols(workspace, Path.GetDirectoryName(path)!));
            }
            else
            {
                tracer.Untraced("not Rust, and not a file the tool knows", path);
            }
        }
        return tracer.Report();
    }

    /// <summary>The exports that can call each route, in the SDK as of <paramref name="commit"/>.</summary>
    public static async Task<(SdkReport Report, int Matched)> TraceRoutesAsync(
        Git git, string repoRoot, string commit, IEnumerable<(string Host, string Verb, string Template)> routes, TextWriter log, CancellationToken cancel)
    {
        var workspace = await LoadAsync(git, repoRoot, git.Run("rev-parse", $"{commit}^{{commit}}").Trim(), log, cancel);
        var operations = ApiOperations.Find(workspace).ToLookup(o => ApiOperations.Key(o.Host, o.Verb, o.Template));
        var tracer = new SdkTracer(workspace);
        var matched = 0;
        foreach (var (host, verb, template) in routes.Distinct())
        {
            var symbols = operations[ApiOperations.Key(host, verb, template)].Select(o => o.Symbol).ToList();
            if (symbols.Count == 0) continue; // the SDK doesn't have a client for it
            matched++;
            tracer.Trace($"{verb} {template}  [{host}]", null, symbols);
        }
        return (tracer.Report(), matched);
    }

    static async Task<RustWorkspace> LoadAsync(Git git, string repoRoot, string commit, TextWriter log, CancellationToken cancel)
    {
        var indexPath = await SdkIndexer.IndexAsync(repoRoot, commit, log, cancel);
        var clock = Stopwatch.StartNew();
        var paths = git.Run("ls-tree", "-r", "--name-only", commit).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".rs", StringComparison.Ordinal) || p.EndsWith("Cargo.toml", StringComparison.Ordinal) || p == "Cargo.lock").ToList();
        var sources = Task.Run(() => git.ReadFiles(commit, paths), cancel);
        var index = ScipIndex.Load(indexPath);
        var workspace = new RustWorkspace(index, await sources);
        log.WriteLine($"  loaded the SDK at {commit[..10]} in {clock.Elapsed.TotalSeconds:0.0} s");
        return workspace;
    }

    [GeneratedRegex(@"(^|/)(tests|benches|examples)/")]
    private static partial Regex TestPath();

    [GeneratedRegex(@"(^|/)(\.[^/]+|docs?|scripts|support|e2e|test-vectors|memory-testing|tests|benches|examples)/|^[^/]+\.(md|png|hbs|json|js|yml|yaml|txt)$|^(about|deny|clippy|rustfmt|bacon)\.toml$|^LICENSE|\.md$|(^|/)\.[^/]+$")]
    private static partial Regex NotShipped();

    [GeneratedRegex(@"\.(sh|py|ps1|bat)$")]
    private static partial Regex Script();

    [GeneratedRegex(@"^crates/bitwarden-(wasm|uniffi)")]
    private static partial Regex BindingCrate();
}
