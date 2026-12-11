using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TraceRoute.Analysis;
using TraceRoute.Changes;
using TraceRoute.Tracing;
using TraceRoute.Tracing.Steps;

namespace TraceRoute.Tests;

/// <summary>A stand-in for ASP.NET Core Identity, compiled to disk so its IL can be read, under Identity's assembly name.</summary>
public class FrameworkIlTests
{
    const string Identity = """
        namespace Microsoft.AspNetCore.Identity;
        public interface IUserStore<TUser> : System.IDisposable
        {
            System.Threading.Tasks.Task CreateAsync(TUser user);
            System.Threading.Tasks.Task UpdateAsync(TUser user);
        }
        public class UserManager<TUser>(IUserStore<TUser> store)
        {
            protected IUserStore<TUser> Store => store;
            public virtual async System.Threading.Tasks.Task CreateAsync(TUser user) { await Store.CreateAsync(user); }
            public virtual System.Threading.Tasks.Task DeleteAsync(TUser user) => System.Threading.Tasks.Task.CompletedTask;
            internal System.Threading.Tasks.Task TouchAsync(TUser user) => Store.UpdateAsync(user); // nothing calls it by name
        }
        """;

    const string Users = """
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Identity;
        namespace Core;
        public class User { }
        public interface IUserService { Task CreateAsync(User user); Task DeleteAsync(User user); }
        public class UserStore : IUserStore<User>
        {
            public Task CreateAsync(User user) => Task.CompletedTask;
            public Task UpdateAsync(User user) => Task.CompletedTask;
            public void Dispose() { }
        }
        public class UserService(IUserStore<User> store) : UserManager<User>(store), IUserService
        {
            public override Task DeleteAsync(User user) => Task.CompletedTask;
        }
        """;

    const string Api = """
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Mvc;
        public class Startup { public void ConfigureServices() { _ = new Core.UserService(new Core.UserStore()); } }
        public class UsersController(Core.IUserService users) : ControllerBase
        {
            [HttpPost("users")] public Task Create() => users.CreateAsync(new Core.User());
            [HttpPut("users")] public Task Delete() => users.DeleteAsync(new Core.User());
            [HttpGet("users")] public void Get() { }
        }
        """;

    static readonly Lazy<MetadataReference> IdentityAssembly = new(() =>
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("trace-route-il-").FullName, "Microsoft.Extensions.Identity.Core.dll");
        var emitted = CSharpCompilation.Create("Microsoft.Extensions.Identity.Core", [CSharpSyntaxTree.ParseText(Identity)], TestSolution.FrameworkReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromFile(path);
    });

    [Theory]
    [InlineData("public Task CreateAsync(User user) => Task.CompletedTask;", "POST /users")] // UserManager.CreateAsync calls it, which IUserService runs
    [InlineData("public override Task DeleteAsync(User user) => Task.CompletedTask;", "PUT /users")] // the framework never calls DeleteAsync
    [InlineData("public Task UpdateAsync(User user) => Task.CompletedTask;", "Startup.ConfigureServices")] // only an internal method calls it: as before
    public async Task AMemberIdentityCalls_ReachesWhereTheSolutionCallsTheIdentityMethodsThatCallIt(string member, string reached)
    {
        var report = await AnalyzeAsync(Users.Replace(member, member.Replace("Task.CompletedTask", "Task.Delay(1)")));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(reached, string.Join(", ", impact.Routes.Select(r => r.Route.ToString()).Concat(impact.EntryPoints.Select(e => e.Entry))));
    }

    static async Task<ImpactReport> AnalyzeAsync(string after)
    {
        const string path = "Core/Changed.cs";
        var solution = TestSolution.Create(("Core", path, Users), ("Api", "Api/C.cs", Api), ("Core", "Core/Mvc.cs", TestSolution.MvcStubs));
        foreach (var id in solution.ProjectIds)
        {
            solution = solution.AddMetadataReference(id, IdentityAssembly.Value);
        }
        var head = SolutionLoader.Apply(solution, TestSolution.Root, [new FileVersion(path, after)]);
        var analyzer = new ImpactAnalyzer(solution, head, TestSolution.Root, _ => false, maxDepth: 64);
        return await analyzer.AnalyzeAsync([new(path, path, Users, after)], TextWriter.Null, TestContext.Current.CancellationToken);
    }
}
