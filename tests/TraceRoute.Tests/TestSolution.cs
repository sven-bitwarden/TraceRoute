using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TraceRoute.Tests;

/// <summary>Builds in-memory solutions rooted at <see cref="Root"/>, with stub MVC attributes standing in for ASP.NET Core.</summary>
public static class TestSolution
{
    public const string Root = "/repo";

    public const string MvcStubs = """
        namespace Microsoft.AspNetCore.Mvc;

        public abstract class ControllerBase { }
        public sealed class ApiControllerAttribute : System.Attribute { }
        public sealed class NonActionAttribute : System.Attribute { }
        public sealed class RouteAttribute(string template) : System.Attribute { }
        public sealed class ActionNameAttribute(string name) : System.Attribute { }
        public sealed class HttpGetAttribute : System.Attribute { public HttpGetAttribute() { } public HttpGetAttribute(string template) { } }
        public sealed class HttpPostAttribute : System.Attribute { public HttpPostAttribute() { } public HttpPostAttribute(string template) { } }
        public sealed class HttpPutAttribute : System.Attribute { public HttpPutAttribute() { } public HttpPutAttribute(string template) { } }
        public sealed class HttpPatchAttribute : System.Attribute { public HttpPatchAttribute() { } public HttpPatchAttribute(string template) { } }
        """;

    internal static readonly MetadataReference[] FrameworkReferences =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location))
            .Select(p => MetadataReference.CreateFromFile(p)),
    ];

    /// <summary>One project per name; file paths are repo-relative and the project lives in the folder of that name.</summary>
    public static Solution Create(params (string Project, string Path, string Source)[] files) => CreateAt(Root, files);

    /// <summary>Like <see cref="Create"/>, in a repository at <paramref name="root"/>: where tests put files the tool reads from disk.</summary>
    public static Solution CreateAt(string root, params (string Project, string Path, string Source)[] files)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        foreach (var project in files.GroupBy(f => f.Project))
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                id, VersionStamp.Default, project.Key, project.Key, LanguageNames.CSharp,
                filePath: $"{root}/{project.Key}/{project.Key}.csproj",
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: FrameworkReferences));
            foreach (var file in project)
            {
                solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(file.Path), SourceText.From(file.Source), filePath: $"{root}/{file.Path}");
            }
        }

        // Every project sees every other one, so the API project can call into "Core".
        foreach (var project in solution.Projects.ToList())
        {
            solution = solution.WithProjectReferences(project.Id,
                solution.ProjectIds.Where(other => other != project.Id && solution.GetProject(other)!.Name == "Core").Select(other => new ProjectReference(other)));
        }
        return solution;
    }
}
