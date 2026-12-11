using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using TraceRoute.Changes;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// A project file that only adds or removes references reaches nothing: a reference only loads code when something calls
/// it, and that code is traced on its own. A lock file reaches its own executable only when a package it had resolves to
/// another version; added or removed packages, and a library's lock file, reach nothing (each executable's lock file lists
/// what it runs). Otherwise the next seed decides (<see cref="ProjectFileSeed"/>: every executable including the project).
/// </summary>
public sealed class ProjectReferencesSeed : SeedMethodology
{
    static readonly string[] References = ["ProjectReference", "PackageReference", "FrameworkReference", "InternalsVisibleTo"];

    public override string Description => "A project file that only adds or removes references, or a lock file that only adds or removes packages, reaches nothing.";

    public override bool ShouldRun(ChangeContext change) => change.FileChange is { OldText: not null, NewText: not null } file && ChangeSet.IsBuildFile(file.Path);

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct)
    {
        var file = change.FileChange!;
        if (file.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(OnlyReferences(file.OldText!, file.NewText!) ? Ignored("only adds or removes references: the code that uses them is traced") : null);
        }
        if (Resolved(file.OldText!) is not { } before || Resolved(file.NewText!) is not { } after)
        {
            return Task.FromResult<SeedResult?>(null);
        }
        if (!before.Any(p => after.TryGetValue(p.Key, out var version) && version != p.Value))
        {
            return Task.FromResult<SeedResult?>(Ignored("only adds or removes packages: the code that uses them is traced"));
        }
        var project = change.Graph.Hosts.ProjectOf(Path.GetFullPath(Path.Combine(change.Files.RepoRoot, change.File)));
        return Task.FromResult(project?.CompilationOptions?.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication
            ? null
            : Ignored("a library's lock file: each executable's own lock file lists the versions it runs"));
    }

    /// <summary>Whether the two sides differ only in reference items and comments, and no reference on both sides changed.</summary>
    static bool OnlyReferences(string before, string after)
    {
        if (Parse(before) is not { } old || Parse(after) is not { } @new)
        {
            return false;
        }
        var oldReferences = ReferencesOf(old);
        var newReferences = ReferencesOf(@new);
        return oldReferences.All(r => !newReferences.TryGetValue(r.Key, out var element) || element == r.Value)
               && XNode.DeepEquals(Rest(old), Rest(@new));
    }

    static XDocument? Parse(string text)
    {
        try
        {
            return XDocument.Parse(text.TrimStart('﻿'));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    static Dictionary<string, string> ReferencesOf(XDocument project) =>
        project.Descendants().Where(IsReference)
            .GroupBy(e => $"{e.Name.LocalName}:{((string?)e.Attribute("Include") ?? "").Replace('\\', '/').ToLowerInvariant()}")
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(e => e.ToString(SaveOptions.DisableFormatting))));

    /// <summary>The project without its reference items, comments and the item groups that held only those.</summary>
    static XDocument Rest(XDocument project)
    {
        var rest = new XDocument(project);
        rest.DescendantNodes().OfType<XComment>().ToList().ForEach(c => c.Remove());
        rest.Descendants().Where(IsReference).ToList().ForEach(e => e.Remove());
        rest.Descendants("ItemGroup").Where(g => !g.HasElements).ToList().ForEach(g => g.Remove());
        return rest;
    }

    static bool IsReference(XElement element) => References.Contains(element.Name.LocalName);

    /// <summary>Each package's resolved version, by target framework and name; null when the file isn't a lock file.</summary>
    static Dictionary<string, string?>? Resolved(string text)
    {
        try
        {
            using var lockFile = JsonDocument.Parse(text.TrimStart('﻿'));
            if (!lockFile.RootElement.TryGetProperty("dependencies", out var frameworks))
            {
                return null;
            }
            return frameworks.EnumerateObject()
                .SelectMany(framework => framework.Value.EnumerateObject().Select(package => (Key: $"{framework.Name}/{package.Name}",
                    Version: package.Value.TryGetProperty("resolved", out var resolved) ? resolved.GetString() : null)))
                .ToDictionary(p => p.Key, p => p.Version);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
