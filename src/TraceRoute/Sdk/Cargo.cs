using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>
/// Changes to Cargo manifests and the lock file, traced to the crates whose code they can change: a dependency's new
/// version or features reach every item of the crates that depend on it (directly, or through the lock file's closure),
/// since which of its functions they call isn't tracked. An added or removed dependency reaches nothing by itself: only
/// changed code can start or stop using it. Package metadata, lints and dev-dependencies reach nothing; a build profile
/// reaches every export.
/// </summary>
public static partial class Cargo
{
    public static void Trace(string path, string old, string @new, IReadOnlyDictionary<string, string> manifests, RustWorkspace workspace, SdkTracer tracer, RustSeedMethodology seed)
    {
        var crates = new HashSet<string>(StringComparer.Ordinal); // crate folders
        if (path == "Cargo.lock")
        {
            // A workspace crate builds against its lock-file closure: when a package there is replaced by another version
            // or source, its code can change. A new package or an extra version only matters to the changed code that
            // uses it; one that's gone was dropped (feature unification, which the lock file doesn't record).
            var (before, after) = (Closures(old), Closures(@new));
            var members = Members(manifests);
            crates.UnionWith(before.Keys.Intersect(after.Keys).Where(p => members.ContainsKey(p) && Upgraded(before[p], after[p])).Select(p => members[p]));
        }
        else
        {
            var (before, after) = (Sections(old), Sections(@new));
            foreach (var section in before.Keys.Union(after.Keys))
            {
                var (o, n) = (before.GetValueOrDefault(section) ?? [], after.GetValueOrDefault(section) ?? []);
                var lines = o.Except(n).Concat(n.Except(o)).ToList();
                if (lines.Count == 0 || IgnoredSection().IsMatch(section)) continue;
                if (section.StartsWith("profile", StringComparison.Ordinal))
                {
                    tracer.WholeBinding("wasm", path, "a build profile changed");
                    tracer.WholeBinding("uniffi", path, "a build profile changed");
                    continue;
                }
                if (section is "package" or "workspace.package" && lines.All(l => PackageMetadata().IsMatch(l))) continue;
                var dependencies = section.EndsWith("dependencies", StringComparison.Ordinal);
                HashSet<string>? modified = section.Contains("dependencies.") // [dependencies.x]: x's own table
                    ? (before.ContainsKey(section) && after.ContainsKey(section) ? [section[(section.LastIndexOf('.') + 1)..]] : [])
                    : dependencies ? Names(o).Intersect(Names(n)).Where(name => Line(o, name) != Line(n, name)).ToHashSet() : null;
                if (modified is { Count: 0 }) continue; // only added or removed dependencies
                if (path == "Cargo.toml" && modified is not null)
                {
                    crates.UnionWith(manifests.Where(m => m.Key != "Cargo.toml" && Sections(m.Value).Any(s => s.Key.EndsWith("dependencies", StringComparison.Ordinal) && !s.Key.Contains("dev-")
                        && Names(s.Value).Overlaps(modified))).Select(m => Path.GetDirectoryName(m.Key)!));
                }
                else if (path != "Cargo.toml")
                {
                    crates.Add(Path.GetDirectoryName(path)!);
                }
                else
                {
                    tracer.WholeBinding("wasm", path, $"the workspace's [{section}] changed");
                    tracer.WholeBinding("uniffi", path, $"the workspace's [{section}] changed");
                }
            }
        }
        if (crates.Count == 0)
        {
            tracer.Ignored("no dependency of shipped code changed", path);
            return;
        }
        foreach (var crate in crates.Order())
        {
            tracer.Trace($"{path}: {crate}", path, CrateSymbols(workspace, crate), seed);
        }
    }

    /// <summary>Every non-test item of the crate in a folder, as starting points.</summary>
    public static List<string> CrateSymbols(RustWorkspace workspace, string folder) =>
    [
        .. workspace.Files.Values.Where(f => f.Path.StartsWith(folder + "/src/", StringComparison.Ordinal) && !f.IsTestFile)
            .SelectMany(f => f.Items.SelectMany(i => i.Descendants().Prepend(i)).Where(i => i is { IsTest: false, Kind: "fn" or "struct" or "enum" or "trait" or "const" or "static" or "macro" }).Select(f.Symbol))
            .OfType<string>(),
    ];

    /// <summary>
    /// The crate folders linked into a binding: the binding crates (<c>bitwarden-wasm-internal</c>,
    /// <c>bitwarden-uniffi</c>) and the workspace crates they depend on, transitively, dev-dependencies aside.
    /// </summary>
    public static HashSet<string> Shipped(IReadOnlyDictionary<string, string> manifests)
    {
        var members = Members(manifests);
        var shipped = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(members.Where(m => m.Key is "bitwarden-wasm-internal" or "bitwarden-uniffi").Select(m => m.Value));
        while (queue.TryDequeue(out var folder))
        {
            if (!shipped.Add(folder) || !manifests.TryGetValue($"{folder}/Cargo.toml", out var manifest)) continue;
            foreach (var (section, lines) in Sections(manifest).Where(s => s.Key.Contains("dependencies") && !s.Key.Contains("dev-dependencies")))
            {
                var names = section.Contains("dependencies.") ? [section[(section.LastIndexOf('.') + 1)..]] : Names(lines);
                foreach (var name in names) if (members.TryGetValue(name, out var dependency)) queue.Enqueue(dependency);
            }
        }
        return shipped;
    }

    static HashSet<string> Names(IEnumerable<string> lines) => lines.Select(l => l.Split(['=', '.'])[0].Trim().Trim('"')).ToHashSet();

    static string? Line(List<string> lines, string name) => lines.FirstOrDefault(l => l.Split(['=', '.'])[0].Trim().Trim('"') == name);

    /// <summary>Workspace members: package name to folder.</summary>
    static Dictionary<string, string> Members(IReadOnlyDictionary<string, string> manifests) =>
        manifests.Where(m => m.Key.EndsWith("/Cargo.toml", StringComparison.Ordinal) && Sections(m.Value).GetValueOrDefault("package") is { } package)
            .Select(m => (Name: Sections(m.Value)["package"].Select(l => PackageName().Match(l)).FirstOrDefault(x => x.Success)?.Groups[1].Value, Folder: Path.GetDirectoryName(m.Key)!))
            .Where(m => m.Name is not null)
            .DistinctBy(m => m.Name)
            .ToDictionary(m => m.Name!, m => m.Folder);

    /// <summary>A TOML file's lines by section (<c>[a.b]</c> → "a.b"), blank lines and comments dropped; "" holds the lines before any section.</summary>
    static Dictionary<string, List<string>> Sections(string toml)
    {
        var sections = new Dictionary<string, List<string>> { [""] = [] };
        var current = sections[""];
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line.Trim('[', ']').Trim();
                if (!sections.TryGetValue(name, out current!)) sections[name] = current = [];
                continue;
            }
            current.Add(line);
        }
        return sections;
    }

    /// <summary>Whether a package in the closure was replaced: a version or source gone, and a new one of the same name.</summary>
    static bool Upgraded(HashSet<string> before, HashSet<string> after)
    {
        var gone = before.Except(after).Select(id => id.Split(' ')[0]).ToHashSet();
        return after.Except(before).Any(id => gone.Contains(id.Split(' ')[0]));
    }

    /// <summary>
    /// Each workspace package of a Cargo.lock with the packages it builds against, as "name version source". A
    /// dependency names a version only when the name is locked at several.
    /// </summary>
    static Dictionary<string, HashSet<string>> Closures(string text)
    {
        var packages = new List<(string Name, string Version, string Id, bool IsLocal, List<string[]> Dependencies)>();
        foreach (var block in text.Split("[[package]]").Skip(1))
        {
            var fields = LockField().Matches(block).GroupBy(x => x.Groups[1].Value).ToDictionary(g => g.Key, g => g.First().Groups[2].Value);
            if (!fields.TryGetValue("name", out var name)) continue;
            var version = fields.GetValueOrDefault("version", "");
            var dependencies = LockDependencies().Match(block) is { Success: true } d ? Quoted().Matches(d.Groups[1].Value).Select(q => q.Groups[1].Value.Split(' ')).ToList() : [];
            packages.Add((name, version, $"{name} {version} {fields.GetValueOrDefault("source")}", !fields.ContainsKey("source"), dependencies));
        }
        var byName = packages.ToLookup(p => p.Name);
        var closures = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> Closure((string Name, string Version, string Id, bool IsLocal, List<string[]> Dependencies) package)
        {
            if (closures.TryGetValue(package.Id, out var known)) return known;
            var closure = closures[package.Id] = [package.Id];
            foreach (var dependency in package.Dependencies)
            {
                foreach (var match in byName[dependency[0]].Where(p => dependency.Length == 1 || p.Version == dependency[1])) closure.UnionWith(Closure(match));
            }
            return closure;
        }
        return packages.Where(p => p.IsLocal).ToDictionary(p => p.Name, Closure, StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^(lints|workspace\.lints.*|lints\..*|package\.metadata.*|workspace|dev-dependencies|target\..*\.dev-dependencies|badges|\[bench\]|bench|example|test)$")]
    private static partial Regex IgnoredSection();

    [GeneratedRegex(@"^(version|description|readme|keywords|categories|homepage|repository|license(-file)?|authors|exclude|include|publish|documentation)\b")]
    private static partial Regex PackageMetadata();

    [GeneratedRegex(@"^name\s*=\s*""([^""]+)""")]
    private static partial Regex PackageName();

    [GeneratedRegex(@"(?m)^(\w+) = ""([^""]*)""")]
    private static partial Regex LockField();

    [GeneratedRegex(@"dependencies = \[([^\]]*)\]")]
    private static partial Regex LockDependencies();

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex Quoted();
}
