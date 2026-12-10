using System.Text.RegularExpressions;

namespace TraceRoute.Analysis;

public static partial class ProjectFilter
{
    /// <summary>Test projects by name (Foo.Test, Foo.IntegrationTests, ...) or by living under a test/ or tests/ folder.</summary>
    /// <param name="projectPath">The project file's full path.</param>
    public static bool IsTest(string projectPath, string repoRoot) =>
        TestName().IsMatch(Path.GetFileNameWithoutExtension(projectPath)) || InTestFolder(Path.GetRelativePath(repoRoot, projectPath));

    /// <summary>Whether a repo-relative path is under a test/ or tests/ folder.</summary>
    public static bool InTestFolder(string path) => path.Split('/', '\\').Any(segment => segment is "test" or "tests");

    /// <summary>
    /// An Aspire app host (<c>Sdk="Aspire.AppHost.Sdk"</c>, or <c>IsAspireHost</c> before Aspire 9) only orchestrates the
    /// services for local development: it holds no endpoint and nothing calls into it.
    /// </summary>
    /// <param name="projectPath">The project file's full path.</param>
    public static bool IsAspireAppHost(string projectPath) =>
        File.Exists(projectPath) && File.ReadAllText(projectPath) is var project
        && (project.Contains("Aspire.AppHost.Sdk", StringComparison.OrdinalIgnoreCase) || AspireHostProperty().IsMatch(project));

    /// <summary>Whether a repo-relative file lives in one of the <paramref name="projects"/> (full project file paths).</summary>
    public static bool Contains(IEnumerable<string> projects, string repoRoot, string path)
    {
        var fullPath = Path.GetFullPath(Path.Combine(repoRoot, path));
        return projects.Any(project => fullPath.StartsWith(Path.GetDirectoryName(project) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"<IsAspireHost>\s*true\s*</IsAspireHost>", RegexOptions.IgnoreCase)]
    private static partial Regex AspireHostProperty();

    [GeneratedRegex(@"\.(Unit|Integration)?Tests?$", RegexOptions.IgnoreCase)]
    private static partial Regex TestName();
}
