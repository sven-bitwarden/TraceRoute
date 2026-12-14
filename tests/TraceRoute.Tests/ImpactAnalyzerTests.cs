using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TraceRoute.Analysis;
using TraceRoute.Changes;
using TraceRoute.Endpoints;
using TraceRoute.Tracing;
using TraceRoute.Tracing.Narrowings;
using TraceRoute.Tracing.Seeds;
using TraceRoute.Tracing.Sites;
using TraceRoute.Tracing.Steps;

namespace TraceRoute.Tests;

public class ImpactAnalyzerTests
{
    const string CommandBefore = """
        namespace Core;

        public interface IRestoreCommand { Task RestoreAsync(Guid id); }

        public class RestoreCommand : IRestoreCommand
        {
            public Task RestoreAsync(Guid id) => ValidateAsync(id);
            Task ValidateAsync(Guid id) => Task.CompletedTask;
            public void Unused() { }
        }
        """;

    const string Controller = """
        using Core;
        using Microsoft.AspNetCore.Mvc;

        namespace Api;

        [Route("organizations/{orgId}/users")]
        public class UsersController(IRestoreCommand command) : ControllerBase
        {
            [HttpPut("{id}/restore")]
            [HttpPatch("{id}/restore")]
            public async Task RestoreAsync(Guid id)
            {
                Func<Task> run = () => command.RestoreAsync(id); // reached through a lambda
                await run();
            }

            [HttpGet("{id}")]
            public void Get(Guid id) { }
        }
        """;

    const string CommandPath = "Core/RestoreCommand.cs";
    const string ControllerPath = "Api/UsersController.cs";

    static async Task<ImpactReport> AnalyzeAsync(string commandAfter, string controllerAfter = Controller)
    {
        var baseSolution = TestSolution.Create(
            ("Core", CommandPath, CommandBefore),
            ("Api", ControllerPath, Controller),
            ("Api", "Api/Mvc.cs", TestSolution.MvcStubs));

        List<FileChange> files = [new(CommandPath, CommandPath, CommandBefore, commandAfter)];
        if (controllerAfter != Controller)
        {
            files.Add(new(ControllerPath, ControllerPath, Controller, controllerAfter));
        }

        var headSolution = SolutionLoader.Apply(baseSolution, TestSolution.Root, files.Select(f => new FileVersion(f.NewPath!, f.NewText)));
        var analyzer = new ImpactAnalyzer(baseSolution, headSolution, TestSolution.Root, _ => false, maxDepth: 64);
        return await analyzer.AnalyzeAsync(files, TextWriter.Null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PrivateHelper_ChangedBehindAnInterface_RoutesToTheAction()
    {
        var report = await AnalyzeAsync(CommandBefore.Replace("=> Task.CompletedTask", "=> Task.Delay(1)"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("RestoreCommand.ValidateAsync", impact.Change.Display);
        Assert.Equal(
            ["PATCH /organizations/{orgId}/users/{id}/restore", "PUT /organizations/{orgId}/users/{id}/restore"],
            impact.Routes.Select(r => r.Route.ToString()).Order());
        Assert.All(impact.Routes, r =>
        {
            Assert.Equal("UsersController.RestoreAsync", r.Action);
            Assert.Equal("Api", r.Route.Host);
            Assert.Equal(["UsersController.RestoreAsync", "RestoreCommand.RestoreAsync", "RestoreCommand.ValidateAsync"], r.Chain);
        });
    }

    [Fact]
    public async Task MemberWithNoCallers_IsUnrouted()
    {
        var report = await AnalyzeAsync(CommandBefore.Replace("public void Unused() { }", "public void Unused() { _ = 1; }"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("RestoreCommand.Unused", impact.Change.Display);
        Assert.Empty(impact.Routes);
    }

    [Fact]
    public async Task RemovedMember_IsTracedInTheBaseSolution()
    {
        var report = await AnalyzeAsync(CommandBefore
            .Replace("=> ValidateAsync(id);", "=> Task.CompletedTask;")
            .Replace("    Task ValidateAsync(Guid id) => Task.CompletedTask;\n", ""));

        var removed = Assert.Single(report.Impacts, i => i.Change.Kind == ChangeKind.Removed);
        Assert.Equal("RestoreCommand.ValidateAsync", removed.Change.Display);
        Assert.NotEmpty(removed.Routes);
    }

    [Fact]
    public async Task ControllerRouteChange_ImpactsEveryAction()
    {
        var report = await AnalyzeAsync(CommandBefore, Controller.Replace("organizations/{orgId}/users", "orgs/{orgId}/users"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("UsersController", impact.Change.Display);
        Assert.Equal(
            ["GET /orgs/{orgId}/users/{id}", "PATCH /orgs/{orgId}/users/{id}/restore", "PUT /orgs/{orgId}/users/{id}/restore"],
            impact.Routes.Select(r => r.Route.ToString()).Order());
    }

    [Fact]
    public async Task ExcludedFile_IsCountedNotTraced()
    {
        // Excluded projects aren't loaded, so the changed file isn't in either solution.
        var commandAfter = CommandBefore.Replace("{ }", "{ _ = 1; }");
        var solution = TestSolution.Create(("Api", "Api/Mvc.cs", TestSolution.MvcStubs));
        var analyzer = new ImpactAnalyzer(solution, solution, TestSolution.Root, path => path.StartsWith("Core/"), maxDepth: 64);

        var report = await analyzer.AnalyzeAsync(
            [new(CommandPath, CommandPath, CommandBefore, commandAfter)],
            TextWriter.Null,
            TestContext.Current.CancellationToken);

        Assert.Empty(report.Impacts);
        Assert.Equal(1, report.OutOfScope);
    }

    /// <summary>Changes Core/Changed.cs from <paramref name="before"/> to <paramref name="after"/>; the other files stay as they are.</summary>
    static Task<ImpactReport> AnalyzeChangeAsync(string before, string after, params (string Project, string Path, string Source)[] others) =>
        AnalyzeChangeAsync(64, before, after, others);

    static Task<ImpactReport> AnalyzeChangeAsync(int maxDepth, string before, string after, params (string Project, string Path, string Source)[] others) =>
        AnalyzeChangeAsync(maxDepth, default, before, after, others);

    static Task<ImpactReport> AnalyzeChangeAsync(int maxDepth, Rules without, string before, string after, params (string Project, string Path, string Source)[] others) =>
        AnalyzeChangeAsync(maxDepth, without, showFilteredOut: false, before, after, others);

    static async Task<ImpactReport> AnalyzeChangeAsync(
        int maxDepth, Rules without, bool showFilteredOut, string before, string after, params (string Project, string Path, string Source)[] others)
    {
        const string path = "Core/Changed.cs";
        var baseSolution = TestSolution.Create([("Core", path, before), .. others, ("Core", "Core/Mvc.cs", TestSolution.MvcStubs)]); // Core sees ASP.NET, as in a real server
        var headSolution = SolutionLoader.Apply(baseSolution, TestSolution.Root, [new FileVersion(path, after)]);
        var analyzer = new ImpactAnalyzer(baseSolution, headSolution, TestSolution.Root, _ => false, maxDepth, without, showFilteredOut);
        return await analyzer.AnalyzeAsync([new(path, path, before, after)], TextWriter.Null, TestContext.Current.CancellationToken);
    }

    static IEnumerable<string> RoutesOf(ImpactReport report) => report.Impacts.SelectMany(i => i.Routes).Select(r => r.Route.ToString()).Distinct().Order();

    /// <summary>The user's decision (2026-12-11): a route the change deletes is reported, marked, so CI doesn't run its tests.</summary>
    [Fact]
    public async Task RouteTheChangeDeletes_IsMarked_ARouteAnotherActionStillServesIsNot()
    {
        const string before = """
            using Microsoft.AspNetCore.Mvc;
            namespace Core;
            public class ItemsController : ControllerBase
            {
                [HttpGet("items")] public void Get() => Helper();
                [HttpGet("old")] public void Old() => Helper();
                [HttpPost("moved")] public void Moved() { }
                [HttpGet("~/alive")] public void Alive() { }
                void Helper() { }
            }
            public interface IEndpointRouteBuilder { void MapGet(string template, System.Delegate handler); }
            """;
        var after = before.Replace("=> Helper();", "{ }").Replace("    [HttpGet(\"old\")] public void Old() { }\n", "").Replace("Moved()", "MovedAsync()").Replace("    void Helper() { }\n", "")
            .Replace("    [HttpGet(\"~/alive\")] public void Alive() { }\n", "")
            + "public static class InfoEndpoints { public static void MapInfo(this IEndpointRouteBuilder app) => app.MapGet(\"/alive\", () => 1); }"; // #8605

        var report = await AnalyzeChangeAsync(before, after);

        Assert.Equal(["GET /alive", "GET /items", "GET /old", "POST /moved"], RoutesOf(report));
        Assert.Equal(["GET /old"], report.Deleted.Select(r => r.ToString()));
    }

    /// <summary>#8134, #8137: a package's <c>MapVersionEndpoint</c> took over <c>GET /version</c>, which no source shows.</summary>
    [Fact]
    public async Task RouteOfAHostThatStartsCallingAPackagesMapper_IsntMarkedDeleted()
    {
        const string before = """
            using Microsoft.AspNetCore.Mvc;
            namespace Core;
            public class InfoController : ControllerBase { [HttpGet("~/version")] public string GetVersion() => "1"; }
            public static class Endpoints { public static void Map(WebEssentials.IEndpointRouteBuilder app) { } }
            """;
        const string after = """
            using Microsoft.AspNetCore.Mvc;
            using WebEssentials;
            namespace Core;
            public class InfoController : ControllerBase { }
            public static class Endpoints { public static void Map(WebEssentials.IEndpointRouteBuilder app) => app.MapVersionEndpoint(); }
            """;
        var package = Package("WebEssentials", """
            namespace WebEssentials;
            public interface IEndpointRouteBuilder { }
            public static class VersionEndpoint { public static void MapVersionEndpoint(this IEndpointRouteBuilder app) { } }
            """);

        var report = await AnalyzeWithPackageAsync(package, before, after);

        Assert.Contains("GET /version", RoutesOf(report));
        Assert.Empty(report.Deleted);
        Assert.Equal(["GET /version"], (await AnalyzeWithPackageAsync(package, before, after.Replace("=> app.MapVersionEndpoint();", "{ }"))).Deleted.Select(r => r.ToString()));
    }

    [Fact]
    public async Task ToStringOverride_DoesNotReachEveryToStringCall()
    {
        const string before = "namespace Core; public record Token(string Value) { public override string ToString() => Value; }";
        var report = await AnalyzeChangeAsync(before, before.Replace("=> Value;", "=> \"***\";"), ("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public class IdsController : ControllerBase
            {
                [HttpGet("ids/{id}")] public string Get(System.Guid id) => id.ToString() + ((object)id).ToString();
            }
            """));

        var impact = Assert.Single(report.Impacts);
        Assert.Empty(impact.Routes);
        Assert.Equal("nothing names its type, and reflection has nothing to find it by: Token", impact.Note);
    }

    [Fact]
    public async Task GenericInterfaceImplementation_OnlyReachesCallsOnItsOwnTypeArguments()
    {
        const string before = """
            namespace Core;
            public class Widget { } public class Gadget { }
            public interface IRepository<T> { Task ReplaceAsync(T item); }
            public class WidgetRepository : IRepository<Widget> { public Task ReplaceAsync(Widget item) => Task.CompletedTask; }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("=> Task.CompletedTask", "=> Task.Delay(1)"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class ThingsController(IRepository<Widget> widgets, IRepository<Gadget> gadgets) : ControllerBase
            {
                [HttpPut("widgets")] public Task PutWidget() => widgets.ReplaceAsync(new Widget());
                [HttpPut("gadgets")] public Task PutGadget() => gadgets.ReplaceAsync(new Gadget());
            }
            """));

        Assert.Equal(["PUT /widgets"], RoutesOf(report));
    }

    [Fact]
    public async Task GenericBaseClassOverride_OnlyReachesCallsOnItsOwnTypeArguments()
    {
        const string before = """
            namespace Core;
            public class Widget { } public class Gadget { }
            public abstract class Repository<T> { public virtual Task ReplaceAsync(T item) => Task.CompletedTask; }
            public class GadgetRepository : Repository<Gadget> { }
            public class WidgetRepository : Repository<Widget> { public override Task ReplaceAsync(Widget item) => Task.CompletedTask; }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("Widget item) => Task.CompletedTask", "Widget item) => Task.Delay(1)"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class ThingsController(Repository<Widget> widgets, GadgetRepository gadgets) : ControllerBase
            {
                [HttpPut("widgets")] public Task PutWidget() => widgets.ReplaceAsync(new Widget());
                [HttpPut("gadgets")] public Task PutGadget() => gadgets.ReplaceAsync(new Gadget());
            }
            """));

        Assert.Equal(["PUT /widgets"], RoutesOf(report));
    }

    [Fact]
    public async Task OverrideCalledFromItsGenericBase_KeepsTheTypeArgumentsUpTheChain()
    {
        // Repository<T>.UpsertAsync calls ReplaceAsync, so it reaches WidgetRepository's override only as Repository<Widget>.
        const string before = """
            namespace Core;
            public class Widget { } public class Gadget { }
            public interface IRepository<T> { Task UpsertAsync(T item); }
            public abstract class Repository<T> : IRepository<T>
            {
                public Task UpsertAsync(T item) => ReplaceAsync(item);
                public virtual Task ReplaceAsync(T item) => Task.CompletedTask;
            }
            public class GadgetRepository : Repository<Gadget> { }
            public class WidgetRepository : Repository<Widget> { public override Task ReplaceAsync(Widget item) => Task.CompletedTask; }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("Widget item) => Task.CompletedTask", "Widget item) => Task.Delay(1)"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class ThingsController(IRepository<Widget> widgets, IRepository<Gadget> gadgets, GadgetRepository gadgetRepository) : ControllerBase
            {
                [HttpPut("widgets")] public Task PutWidget() => widgets.UpsertAsync(new Widget());
                [HttpPut("gadgets")] public Task PutGadget() => gadgets.UpsertAsync(new Gadget());
                [HttpPost("gadgets")] public Task PostGadget() => gadgetRepository.UpsertAsync(new Gadget());
            }
            """));

        Assert.Equal(["PUT /widgets"], RoutesOf(report));
    }

    [Fact]
    public async Task BaseControllerDeclarationChange_ReachesActionsOnDerivedControllers()
    {
        const string before = """
            using Microsoft.AspNetCore.Mvc;
            namespace Core;
            [Route("billing")]
            public abstract class BaseBillingController : ControllerBase { protected void Handle() { } }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("[Route(\"billing\")]", "[Route(\"billing\"), System.Serializable]"), ("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public class InvoicesController : Core.BaseBillingController { [HttpGet("invoices")] public void List() { } }
            """));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("BaseBillingController", impact.Change.Display);
        Assert.Equal(["GET /billing/invoices"], impact.Routes.Select(r => r.Route.ToString()));
    }

    [Fact]
    public async Task ActionsCallingActions_ReportEveryCallingRoute()
    {
        const string before = "namespace Core; public class Ciphers { public void Delete() { } }";
        var report = await AnalyzeChangeAsync(before, before.Replace("{ }", "{ System.Console.WriteLine(); }"), ("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            [Route("ciphers")]
            public class CiphersController(Core.Ciphers ciphers) : ControllerBase
            {
                [HttpDelete("{id}")] public void Delete(string id) => ciphers.Delete();
                [HttpPost("{id}/delete"), System.Obsolete] public void PostDelete(string id) => Delete(id);
                [HttpPost("delete-many")] public void PostDeleteMany() => DeleteEach();
                void DeleteEach() => Delete("x");
                [HttpGet("deleted")] public string Deleted() => nameof(Delete); // names it, doesn't call it
            }
            """));

        Assert.Equal(["DELETE /ciphers/{id}", "POST /ciphers/{id}/delete", "POST /ciphers/delete-many"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    const string AttributeUsages = """
        using Microsoft.AspNetCore.Mvc;
        [Route("items")]
        public class ItemsController : ControllerBase
        {
            [HttpGet("{id}")] public void Get([Core.InjectItem] string item) { }
            [HttpPut("{id}"), Core.Audited] public void Put(string id) { }
            [HttpGet("plain")] public void Plain() { }
            public object Make() => new Core.InjectItemAttribute(); // creates one: what it hands the instance to can run it
        }
        [Route("logs"), Core.Audited]
        public class LogsController : ControllerBase { [HttpGet] public void List() { } }
        """;

    [Fact]
    public async Task AttributeMemberChange_ReachesTheActionsItDecorates()
    {
        const string before = """
            namespace Core;
            public abstract class BinderAttribute : System.Attribute { public virtual string Source => ""; }
            public sealed class InjectItemAttribute : BinderAttribute { }
            public sealed class AuditedAttribute : BinderAttribute { }
            """;
        var report = await AnalyzeChangeAsync(before,
            before.Replace("InjectItemAttribute : BinderAttribute { }", "InjectItemAttribute : BinderAttribute { public override string Source => \"route\"; }")
                .Replace("AuditedAttribute : BinderAttribute { }", "AuditedAttribute : BinderAttribute { public override string Source => \"audit\"; }"),
            ("Api", "Api/C.cs", AttributeUsages));

        Assert.Equal(["ANY /items", "GET /items/{id}", "GET /logs", "PUT /items/{id}"], RoutesOf(report));
    }

    /// <summary>Api adds its exception filter with <c>new</c> in a model convention, not as <c>[...]</c>: it was dead code (#8684).</summary>
    [Fact]
    public async Task FilterAttributeAddedWithNew_RunsFromTheCodeThatAddsIt()
    {
        const string before = """
            namespace Core;
            public class ErrorFilterAttribute : System.Attribute { public virtual int OnException() => 1; }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("=> 1;", "=> 2;"),
            ("Api", "Api/Startup.cs", "public class Startup { public static System.Collections.Generic.List<object> Filters = new(); public void ConfigureServices() => Filters.Add(new Core.ErrorFilterAttribute()); }"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(["Startup.ConfigureServices"], impact.EntryPoints.Select(e => e.Entry));
        Assert.Empty(impact.Ignored);
    }

    [Fact]
    public async Task AttributeDeclarationChange_ReachesTheActionsItDecorates()
    {
        const string before = """
            namespace Core;
            public sealed class InjectItemAttribute : System.Attribute { }
            public sealed class AuditedAttribute : System.Attribute { }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("public sealed class InjectItemAttribute", "[System.AttributeUsage(System.AttributeTargets.All)] public sealed class InjectItemAttribute"),
            ("Api", "Api/C.cs", AttributeUsages));

        Assert.Equal(["ANY /items", "GET /items/{id}"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task Jobs_AreEntryPoints_AndAMinimalApiHandlersLambdaItsRoute_MappedByItsMethod()
    {
        const string before = "namespace Core; public class Notifier { public Task NotifyAsync() => Task.CompletedTask; }";
        var report = await AnalyzeChangeAsync(before, before.Replace("=> Task.CompletedTask", "=> Task.Delay(1)"),
            ("Jobs", "Jobs/NightlyJob.cs", """
                namespace Quartz { public interface IJob { Task Execute(); } }
                public class NightlyJob(Core.Notifier notifier) : Quartz.IJob { public Task Execute() => notifier.NotifyAsync(); }
                """),
            ("Api", "Api/Endpoints.cs", """
                public interface IEndpointRouteBuilder { void MapPost(string pattern, System.Delegate handler); }
                public static class NotifyEndpoints
                {
                    public static void MapNotify(IEndpointRouteBuilder app) => app.MapPost("/notify", (Core.Notifier n) => n.NotifyAsync());
                }
                """));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(["POST /notify"], RoutesOf(report));
        Assert.Equal(
            ["NightlyJob.Execute [Quartz job, Jobs]", "NotifyEndpoints.MapNotify [minimal API, Api]"],
            impact.EntryPoints.Select(e => $"{e.Entry} [{e.Kind}, {e.Host}]").Order());
        Assert.Null(impact.Note);
    }

    [Fact]
    public async Task OnlyObsolete_ReachesNothing_ButAnObsoleteMemberThatAlsoChangesDoes()
    {
        const string before = """
            namespace Core;
            public abstract class ResponseModel { public string Object { get; set; } = ""; }
            public class Notifier { public Task NotifyAsync() => Task.CompletedTask; public Task PingAsync() => Task.CompletedTask; }
            """;
        var after = before.Replace("public abstract class ResponseModel", "/// <summary>Old.</summary>\n[System.Obsolete(\"Use the new one.\")] public abstract class ResponseModel")
            .Replace("public Task NotifyAsync()", "[System.Obsolete] public Task NotifyAsync()")
            .Replace("public Task PingAsync() => Task.CompletedTask", "[System.Obsolete] public Task PingAsync() => Task.Delay(1)");
        var report = await AnalyzeChangeAsync(before, after, ("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public class ItemModel : Core.ResponseModel { }
            public class ItemsController(Core.Notifier notifier) : ControllerBase
            {
                [HttpGet("items")] public ItemModel Get() => new();
                [HttpPost("items")] public Task Post() => notifier.NotifyAsync();
                [HttpPut("items")] public Task Put() => notifier.PingAsync();
            }
            """));

        Assert.Equal(["PUT /items"], RoutesOf(report));
        Assert.Equal(
            [
                "Notifier.NotifyAsync: only changes [Obsolete], which only changes compiler warnings",
                "Notifier.PingAsync: ",
                "ResponseModel: only changes [Obsolete], which only changes compiler warnings",
            ],
            report.Impacts.Select(i => $"{i.Change.Display}: {i.Note}").Order());
    }

    [Fact]
    public async Task UnroutedChanges_SayWhy()
    {
        const string before = """
            namespace Core;
            public class Command { public Command() { } public void Run() => Helper(); void Helper() { } }
            public class Options { public int Retries { get; set; } }
            """;
        var after = before.Replace("public Command() { }", "public Command() { _ = 1; }").Replace("void Helper() { }", "void Helper() { _ = 1; }")
            .Replace("public class Options", "public sealed class Options");

        var report = await AnalyzeChangeAsync(before, after);

        Assert.Equal(
            [
                "Command..ctor: nothing calls it: Command.Run",
                "Command.Helper: nothing calls it: Command.Run",
                "Options: nothing names its type, and reflection has nothing to find it by: Options",
            ],
            report.Impacts.Select(i => $"{i.Change.Display}: {i.Note}").Order());
    }

    [Fact]
    public async Task TypeNothingNames_IsDeadUnlessReflectionCouldFindIt()
    {
        const string before = """
            namespace Core;
            public class Plain { public int A { get; set; } }
            public class Notifying : System.ComponentModel.INotifyPropertyChanged { public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged; public int A { get; set; } }
            [System.Serializable] public class Marked { public int A { get; set; } }
            public class TagAttribute : System.Attribute { public TagAttribute() { } }
            """;
        var after = before.Replace("public int A { get; set; }", "public int A { get; set; } = 1;").Replace("public TagAttribute() { }", "public TagAttribute() { _ = 1; }");

        var report = await AnalyzeChangeAsync(before, after);

        Assert.Equal(
            [
                "Marked.A: untraced nothing in code names its type (created by reflection?): Marked",
                "Notifying.A: untraced nothing in code names its type (created by reflection?): Notifying",
                "Plain.A: ignored nothing names its type, and reflection has nothing to find it by: Plain",
                "TagAttribute..ctor: ignored nothing applies the attribute",
            ],
            report.Impacts.Select(i => $"{i.Change.Display}: {(i.Untraced.Count > 0 ? "untraced" : "ignored")} {i.Note}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TypeNothingNames_ComesFromWhereCodeScansForItsBase()
    {
        const string before = """
            namespace Core;
            public interface IScene { }
            public class Scene : IScene { public int A { get; set; } }
            public static class Scenes { public static bool IsScene(System.Type type) => type.IsAssignableTo(typeof(IScene)); }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ScenesController : ControllerBase
            {
                [HttpPost("scenes")] public bool Run() => Core.Scenes.IsScene(typeof(int));
                [HttpGet("other")] public void Other() { }
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public int A { get; set; }", "public int A { get; set; } = 1;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["POST /scenes"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task PropertyCodeReads_IsAlsoReadWhereItsTypeIsSerialized_ThroughThisOnABase_ByItsOwnTypesFactoryOnly()
    {
        const string before = """
            namespace Core;
            public abstract class Token
            {
                public abstract bool Valid { get; }
                public string ToToken() => System.Text.Json.JsonSerializer.Serialize(this, GetType());
            }
            public class InviteToken : Token { public override bool Valid => true; }
            public class EmailToken : Token { public override bool Valid => true; }
            public interface IFactory<T> where T : Token { string Protect(T data); }
            public class Factory<T> : IFactory<T> where T : Token { public string Protect(T data) => data.ToToken(); }
            public class Note { public string Text { get; set; } = ""; public System.Collections.Generic.Dictionary<string, object> Meta { get; set; } = new(); }
            public static class Tokens
            {
                public static string Protect<T>(T data) where T : Token => data.ToToken();
                public static bool Check(Token token) => token.Valid;
                public static string Save(Note note) => System.Text.Json.JsonSerializer.Serialize(note);
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("class InviteToken : Token { public override bool Valid => true; }", "class InviteToken : Token { public override bool Valid => false; }"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class TokensController : ControllerBase
            {
                [HttpPost("invite")] public string Invite(IFactory<InviteToken> factory) => factory.Protect(new InviteToken());
                [HttpPost("email")] public string Email(IFactory<EmailToken> factory) => factory.Protect(new EmailToken()); // another token's factory
                [HttpGet("check")] public bool Check(string token) => Tokens.Check(null!);
                [HttpPost("note")] public string Note() => Tokens.Save(new Note());
            }
            """));

        Assert.Equal(["GET /check", "POST /invite"], RoutesOf(report));
    }

    [Fact]
    public async Task PropertyCodeReads_IsAlsoWrittenWhereAModelHoldingItsTypeIsDeserialized()
    {
        const string before = """
            namespace Core;
            public class Metadata { public string Name { get; set; } = ""; }
            public class ItemData { public System.Guid ItemId { get; set; } public Metadata Metadata { get; set; } = new(); }
            public class Other { public int Count { get; set; } }
            public static class Sends
            {
                public static string NameOf(Metadata metadata) => metadata.Name;
                public static System.Guid ItemIdOf(string json) => System.Text.Json.JsonSerializer.Deserialize<ItemData>(json)!.ItemId;
                public static int CountOf(string json) => System.Text.Json.JsonSerializer.Deserialize<Other>(json)!.Count;
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public string Name { get; set; } = \"\";", "public string Name { get; set; } = \"none\";"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class SendsController : ControllerBase
            {
                [HttpGet("name")] public string Name() => Sends.NameOf(null!);
                [HttpPost("validate")] public System.Guid Validate(string json) => Sends.ItemIdOf(json);
                [HttpPost("count")] public int Count(string json) => Sends.CountOf(json);
            }
            """));

        Assert.Equal(["GET /name", "POST /validate"], RoutesOf(report));
    }

    [Theory]
    [InlineData("ItemProfile() { CreateMap<Item, EfItem>(); }", "ItemProfile() { CreateMap<Item, EfItem>().ReverseMap(); }", new[] { "GET /items", "POST /items" }, null)]
    [InlineData("UnusedProfile() { CreateMap<Unused, EfUnused>(); }", "UnusedProfile() { CreateMap<Unused, EfUnused>().ReverseMap(); }", new string[0], "nothing maps the AutoMapper profile's types")]
    public async Task AutoMapperProfile_ReachesWhatMapsItsTypes_AGenericBaseAsTheSubclassesPassingThemSeeIt(string profile, string changed, string[] routes, string? ignored)
    {
        const string before = """
            namespace AutoMapper
            {
                public interface IMappingExpression<TSource, TDestination> { IMappingExpression<TDestination, TSource> ReverseMap(); }
                public class Profile { protected IMappingExpression<TSource, TDestination> CreateMap<TSource, TDestination>() => null!; }
                public interface IMapper { TDestination Map<TDestination>(object source); }
            }
            namespace Core
            {
                using AutoMapper;
                using System.Collections.Generic;
                public class Item { } public class EfItem : Item { }
                public class Other { } public class EfOther : Other { }
                public class Unused { } public class EfUnused : Unused { }
                public class ItemProfile : Profile { public ItemProfile() { CreateMap<Item, EfItem>(); } }
                public class OtherProfile : Profile { public OtherProfile() { CreateMap<Other, EfOther>(); } }
                public class UnusedProfile : Profile { public UnusedProfile() { CreateMap<Unused, EfUnused>(); } }
                public abstract class Repository<T, TEntity>(IMapper mapper) { public TEntity Create(T obj) => mapper.Map<TEntity>(obj!); }
                public class ItemRepository(IMapper mapper) : Repository<Item, EfItem>(mapper) { public List<Item> All() => mapper.Map<List<Item>>(new List<EfItem>()); }
                public class OtherRepository(IMapper mapper) : Repository<Other, EfOther>(mapper) { }
            }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace(profile, changed), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController(ItemRepository items, OtherRepository others) : ControllerBase
            {
                [HttpPost("items")] public void Create() => items.Create(new Item());
                [HttpGet("items")] public object List() => items.All();
                [HttpPost("others")] public void CreateOther() => others.Create(new Other());
            }
            """));

        Assert.Equal(routes, RoutesOf(report));
        Assert.Equal(ignored, report.Impacts.SelectMany(i => i.Ignored).SingleOrDefault()?.Reason);
    }

    /// <summary>
    /// #8001, #8584, #8427: a generic repository calls <c>obj.SetNewId()</c> and reads <c>obj.Id</c> on its own type
    /// parameter, so an entity's members run only in the repositories of that entity (a type parameter constrained by
    /// a generic interface, <c>T : ITableObject&lt;TId&gt;</c>), not in every repository. Also when the walk reaches the
    /// entity's member as the caller of another (<c>SetNewId</c> setting a new <c>Id</c>), so without a known runtime type.
    /// EF's repository reads <c>entity.Id</c> on <c>TEntity</c>, a model that needn't derive from <c>T</c>: substituting
    /// only <c>TEntity</c> left <c>T</c> open, which every repository's <c>Upsert</c> unified with (#8001: 105 false routes).
    /// </summary>
    [Fact]
    public async Task EntityMember_CalledOnAGenericRepositorysTypeParameter_ReachesOnlyThatEntitysRepositories()
    {
        const string before = """
            namespace Core;
            using System;
            public interface ITableObject<T> where T : IEquatable<T> { T Id { get; set; } void SetNewId(); }
            public class Lease : ITableObject<Guid> { public Guid Id { get; set; } public void SetNewId() => Id = NewId(); Guid NewId() => Guid.NewGuid(); }
            public class Event : ITableObject<Guid> { public Guid Id { get; set; } public void SetNewId() => Id = Guid.Empty; }
            public interface IRepository<T, TId> where TId : IEquatable<TId> where T : class, ITableObject<TId> { void Create(T obj); void Upsert(T obj); }
            public interface IEventRepository : IRepository<Event, Guid> { void CreateEvent(Event e); }
            public interface ILeaseReplacer { void ReplaceLease(); }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("public class Lease : ITableObject<Guid> { public Guid Id { get; set; }", "public class Lease : ITableObject<Guid> { public Guid Id { get; set; } = Guid.Empty;"),
            ("Infrastructure", "Infrastructure/Repositories.cs", """
                namespace Infrastructure;
                using System;
                using Core;
                public abstract class Repository<T, TId> : IRepository<T, TId> where TId : IEquatable<TId> where T : class, ITableObject<TId>
                {
                    public virtual void Create(T obj) => obj.SetNewId();
                    public void Upsert(T obj) => Create(obj);
                }
                public class EventRepository : Repository<Event, Guid>, IEventRepository { public void CreateEvent(Event e) => base.Create(e); }
                public class LeaseRepository : Repository<Lease, Guid> { }
                // EF's shape: the entity's member is called on TEntity, a model deriving from the core entity.
                public class EfLease : Lease { }
                public class EfEvent : ITableObject<Guid> { public Guid Id { get; set; } public void SetNewId() { } }
                public abstract class EfRepository<T, TEntity, TId> : IRepository<T, TId> where TId : IEquatable<TId> where T : class, ITableObject<TId> where TEntity : class, ITableObject<TId>, new()
                {
                    public void Create(T obj) { }
                    public void Replace() => new TEntity().SetNewId();
                    public void Upsert(T obj) { if (new TEntity().Id.Equals(default(TId))) Create(obj); }
                }
                public class EfLeaseRepository : EfRepository<Lease, EfLease, Guid>, ILeaseReplacer { public void ReplaceLease() => Replace(); }
                public class EfEventRepository : EfRepository<Event, EfEvent, Guid> { }
                """),
            ("Api", "Api/C.cs", """
                using System;
                using Core;
                using Microsoft.AspNetCore.Mvc;
                public class C : ControllerBase
                {
                    [HttpPost("events")] public void Events(IEventRepository events) => events.CreateEvent(new Event());
                    [HttpPost("leases")] public void Leases(IRepository<Lease, Guid> leases) => leases.Create(new Lease());
                    [HttpPut("leases")] public void Replace(ILeaseReplacer leases) => leases.ReplaceLease();
                    [HttpPatch("leases")] public void Upsert(IRepository<Lease, Guid> leases) => leases.Upsert(new Lease());
                    [HttpPut("events")] public void UpsertEvent(IEventRepository events) => events.Upsert(new Event());
                }
                """));

        Assert.Equal(["PATCH /leases", "POST /leases", "PUT /leases"], RoutesOf(report));
    }

    /// <summary>#7927: a property ignored only when null is still serialized.</summary>
    [Theory]
    [InlineData("JsonIgnore", "GET /reset")]
    [InlineData("JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)", "GET /reset")]
    [InlineData("JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)", "GET /reset, PUT /policy")]
    public async Task SerializingWrapper_ReadsWhatItsCallersPass_ConstrainedOrConcrete_ButNotJsonIgnored(string ignore, string shownRoutes)
    {
        var before = """
            namespace Core;
            public interface IPolicyData { }
            public class ResetData : IPolicyData
            {
                public bool AutoEnroll { get; set; }
                [System.Text.Json.Serialization.IGNORE] public bool Shown => AutoEnroll;
            }
            public class Other { public int Count { get; set; } }
            public static class Json { public static string Write(object value) => System.Text.Json.JsonSerializer.Serialize(value); }
            public class Policy
            {
                public string Data { get; set; } = "";
                public void SetData<T>(T data) where T : IPolicyData => Data = Json.Write(data);
            }
            """.Replace("IGNORE", ignore);
        const string controller = """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class PoliciesController : ControllerBase
            {
                [HttpPut("policy")] public void Put() => new Policy().SetData<ResetData>(null!); // no ResetData comes from here: only the serializer reads it
                [HttpGet("reset")] public bool Get(ResetData data) => data.AutoEnroll && data.Shown;
                [HttpPost("other")] public string Other() => Json.Write(new Other());
            }
            """;

        var autoEnroll = await AnalyzeChangeAsync(before, before.Replace("public bool AutoEnroll { get; set; }", "public bool AutoEnroll { get; set; } = true;"), ("Api", "Api/C.cs", controller));
        var shown = await AnalyzeChangeAsync(before, before.Replace("Shown => AutoEnroll;", "Shown => !AutoEnroll;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /reset", "PUT /policy"], RoutesOf(autoEnroll));
        Assert.Equal(shownRoutes, string.Join(", ", RoutesOf(shown)));
    }

    [Fact]
    public async Task CallOnAParameter_ReachesOnlyCallersThatCanPassTheWalkedType_ThroughMethodsPassingItOn()
    {
        const string before = """
            namespace Core;
            public interface IQuery<T> { T Run(); }
            public class CipherQuery : IQuery<string> { public string Run() => "a"; }
            public class OtherQuery : IQuery<string> { public string Run() => "o"; }
            public class CountQuery : IQuery<int> { public int Run() => 1; }
            public class Repository
            {
                public T Execute<T>(IQuery<T> query) => query.Run();
                public T Forward<T>(IQuery<T> query) => Execute(query);
                public string Cipher() => Execute(new CipherQuery());
                public int Count() => Execute(new CountQuery());
                public string Other() { var query = new OtherQuery(); return Forward(query); }
                public string Any(IQuery<string> query) => Forward(query);
            }
            """;
        const string controller = """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class QueriesController : ControllerBase
            {
                [HttpGet("cipher")] public string Cipher() => new Repository().Cipher();
                [HttpGet("count")] public int Count() => new Repository().Count();
                [HttpGet("other")] public string Other() => new Repository().Other();
                [HttpGet("any")] public string Any() => new Repository().Any((IQuery<string>)new OtherQuery()); // statically any query
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("""Run() => "a";""", """Run() => "b";"""), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /any", "GET /cipher"], RoutesOf(report));
    }

    [Fact]
    public async Task EachRoute_RecordsTheRulesItsPathsTake_AndSwitchingOneOffChangesWhatTheyFind()
    {
        const string before = """
            namespace Core;
            public interface IQuery { int Run(); }
            public class CipherQuery : IQuery { public int Run() => 1; public int Size { get; set; } }
            public class CountQuery : IQuery { public int Run() => 2; }
            public static class Repository
            {
                public static int Execute(IQuery query) => query.Run();
                public static int Cipher() => Execute(new CipherQuery());
                public static int Direct() => new CipherQuery().Run();
                public static int Count() => Execute(new CountQuery());
                public static string Json() => System.Text.Json.JsonSerializer.Serialize(new CipherQuery());
            }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class QueriesController : ControllerBase
            {
                [HttpGet("cipher")] public int Cipher() => Core.Repository.Cipher();
                [HttpGet("direct")] public int Direct() => Core.Repository.Direct() + new Core.CipherQuery().Size;
                [HttpGet("count")] public int Count() => Core.Repository.Count();
                [HttpGet("json")] public string Json() => Core.Repository.Json();
            }
            """;
        var after = before.Replace("public int Run() => 1; public int Size { get; set; }", "public int Run() => 3; public int Size { get; set; } = 1;");

        Task<ImpactReport> Analyze(params Type[] without) => AnalyzeChangeAsync(64, Rules.Of(without.Select(Methodologies.Of)), before, after, ("Api", "Api/C.cs", controller));
        var all = await Analyze();
        var needs = all.Impacts.SelectMany(i => i.Routes).GroupBy(r => r.Route.ToString())
            .ToDictionary(g => g.Key, g => g.Aggregate(Rules.All, (rules, r) => rules.And(r.Needs)).ToString());

        Assert.Equal("ChangedMember, Dispatch, Call", needs["GET /cipher"]); // query.Run() through the interface, on a parameter that gets a CipherQuery
        Assert.Equal("ChangedMember, Call", needs["GET /direct"]); // Run and Size both reached by plain calls
        Assert.Equal("ChangedMember, Serializer, Call", needs["GET /json"]); // Size is read where a CipherQuery is serialized
        Assert.False(needs.ContainsKey("GET /count"));
        Assert.Equal(["GET /cipher", "GET /count", "GET /direct", "GET /json"], RoutesOf(await Analyze(typeof(ParameterNarrowing))));
        Assert.Equal(["GET /direct", "GET /json"], RoutesOf(await Analyze(typeof(DispatchSite))));
        Assert.Equal(["GET /cipher", "GET /direct"], RoutesOf(await Analyze(typeof(SerializerStep))));
    }

    [Fact]
    public async Task ShowingFilteredOut_ListsWhatOnlyANarrowingsRemovedStepsReach_AndKeepsTheSelection()
    {
        const string before = """
            namespace Core;
            public interface IQuery { int Run(); }
            public class CipherQuery : IQuery { public int Run() => 1; }
            public class CountQuery : IQuery { public int Run() => 2; }
            public static class Repository
            {
                public static int Execute(IQuery query) => query.Run();
                public static int Cipher() => Execute(new CipherQuery());
                public static int Count() => Execute(new CountQuery());
            }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class QueriesController : ControllerBase
            {
                [HttpGet("cipher")] public int Cipher() => Core.Repository.Cipher();
                [HttpGet("count")] public int Count() => Core.Repository.Count();
            }
            """;
        var after = before.Replace("public int Run() => 1;", "public int Run() => 3;");

        var plain = await AnalyzeChangeAsync(64, default, showFilteredOut: false, before, after, ("Api", "Api/C.cs", controller));
        var shown = await AnalyzeChangeAsync(64, default, showFilteredOut: true, before, after, ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /cipher"], RoutesOf(plain));
        Assert.Equal(RoutesOf(plain), RoutesOf(shown));
        Assert.Null(plain.Impacts.Single().FilteredOutRoutes);
        var filtered = Assert.Single(shown.Impacts.Single().FilteredOutRoutes!);
        Assert.Equal("GET /count", filtered.Route.ToString());
        Assert.True(filtered.Needs.Has(Methodologies.Get<ParameterNarrowing>())); // CountQuery can't be the CipherQuery walked
    }

    [Fact]
    public async Task TypeExtendingAFrameworkType_KeepsItsRegistrationsStartup_TheFrameworkCallsItThroughItsOwn()
    {
        const string before = """
            using Microsoft.Extensions.DependencyInjection;
            namespace Core;
            public interface IItems { void Run(); }
            public class Items : System.Collections.ObjectModel.Collection<int>, IItems
            {
                public void Run() { }
                protected override void InsertItem(int index, int item) { }
            }
            public static class CoreServices { public static void AddCore(this IServiceCollection services) => services.AddScoped<IItems, Items>(); }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("int item) { }", "int item) => Run();"), Host[0], Host[1],
            ("Api", "Api/C.cs", "using Microsoft.AspNetCore.Mvc; public class ItemsController(Core.IItems items) : ControllerBase { [HttpGet(\"items\")] public void Get() => items.Run(); }"));

        var impact = Assert.Single(report.Impacts);
        Assert.Empty(impact.Routes);
        Assert.Equal(["Startup.ConfigureServices"], impact.EntryPoints.Select(e => e.Entry));
    }

    /// <summary>Without the scan, nothing creates the scene: #7927's unnamed <c>OrganizationConnection&lt;T&gt;</c> reached every repository through <c>ITableObject</c>.</summary>
    [Theory]
    [InlineData("typeof(IScene)", new[] { "POST /seed" })]
    [InlineData("typeof(object)", new string[0])]
    public async Task TypeFoundByScanningForAnInterfaceToCall_ReachesWhatCallsTheInterface_NotTheScanningStartup(string scanned, string[] routes)
    {
        var before = """
            namespace Core;
            public interface IScene { void Run(); }
            public class Scene : IScene { public int A { get; set; } public void Run() { } }
            public static class Scenes { public static bool IsScene(System.Type type) => type.IsAssignableTo(SCANNED); }
            """.Replace("SCANNED", scanned);

        var report = await AnalyzeChangeAsync(before, before.Replace("public int A { get; set; }", "public int A { get; set; } = 1;"),
            ("Api", "Api/Startup.cs", "public class Startup { public void ConfigureServices() => Core.Scenes.IsScene(typeof(int)); }"),
            ("Api", "Api/C.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class SeedController(System.Collections.Generic.IEnumerable<Core.IScene> scenes) : ControllerBase
                {
                    [HttpPost("seed")] public void Seed() { foreach (var scene in scenes) scene.Run(); }
                    [HttpGet("other")] public void Other() { }
                }
                """));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(routes, RoutesOf(report));
        Assert.Empty(impact.EntryPoints);
        Assert.Empty(impact.Untraced);
    }

    [Fact]
    public async Task DeadCode_IsIgnoredWithEveryMemberThoughTheNoteCutsThemAtFive()
    {
        const string before = """
            namespace Core;
            public class C
            {
                void Changed() { }
                public void A() => Changed(); public void B() => Changed(); public void D() => Changed(); public void E() => Changed();
                public void F() => Changed(); public void G() => Changed(); public void H() => Changed();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("void Changed() { }", "void Changed() { _ = 1; }"));

        var impact = Assert.Single(report.Impacts);
        Assert.Empty(impact.Untraced);
        var dead = Assert.Single(impact.Ignored);
        Assert.Equal(["C.A", "C.B", "C.D", "C.E", "C.F", "C.G", "C.H"], dead.Members);
        Assert.Equal("nothing calls it: C.A, C.B, C.D, C.E, C.F and 2 more", impact.Note);
    }

    [Fact]
    public async Task WalkCutOffAtTheMaximumDepth_SaysSo()
    {
        const string before = "namespace Core; public class C { public void Changed() { } void A() => Changed(); public void B() => A(); }";

        var report = await AnalyzeChangeAsync(1, before, before.Replace("void Changed() { }", "void Changed() { _ = 1; }"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("cut off at the maximum depth", Assert.Single(impact.Untraced).Reason);
        Assert.Equal("cut off at the maximum depth", impact.Note);
    }

    const string ModelsController = """
        using Core;
        using Microsoft.AspNetCore.Mvc;
        namespace Api;
        public class ItemsController(ItemService service) : ControllerBase
        {
            [HttpPost("items")] public void Create(ItemRequest request) { }
            [HttpGet("items")] public ItemResponse List() => new();
            [HttpDelete("items")] public void Delete() => service.Delete();
            [HttpPut("other")] public void Other() { }
        }
        """;

    [Fact]
    public async Task Constructor_ReachesWhateverUsesTheObject()
    {
        const string before = """
            namespace Core;
            public class ItemService { public ItemService() { } public void Delete() { } }
            public class ItemRequest { } public class ItemResponse { }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public ItemService() { }", "public ItemService() { _ = 1; }"), ("Api", "Api/C.cs", ModelsController));

        Assert.Equal(["DELETE /items"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    /// <summary>Dapper's <c>InstallationRepository</c> declares only constructors: it's used wherever DI hands it out (#7898, #9142).</summary>
    [Fact]
    public async Task Constructor_OfATypeWithNoMembersOfItsOwn_ReachesWhereItComesFrom()
    {
        const string before = """
            using Microsoft.Extensions.DependencyInjection;
            namespace Core;
            public class Item { } public class Other { }
            public interface IRepository<T> { void Create(T item); }
            public class Repository<T> : IRepository<T> { public virtual void Create(T item) { } }
            public interface IItemRepository : IRepository<Item> { }
            public interface IOtherRepository : IRepository<Other> { }
            public class ItemRepository : Repository<Item>, IItemRepository { public ItemRepository(string connection) { } }
            public static class CoreServices { public static void AddCore(this IServiceCollection services) => services.AddScoped<IItemRepository, ItemRepository>(); }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("ItemRepository(string connection) { }", "ItemRepository(string connection) { _ = connection.Length; }"), Host[0], Host[1],
            ("Api", "Api/C.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class ItemsController(Core.IItemRepository items, Core.IOtherRepository others) : ControllerBase
                {
                    [HttpPost("items")] public void Create() => items.Create(new Core.Item());
                    [HttpPost("others")] public void CreateOther() => others.Create(new Core.Other());
                }
                """));

        Assert.Equal(["POST /items"], RoutesOf(report));
        Assert.Empty(Assert.Single(report.Impacts).Untraced);
    }

    [Fact]
    public async Task ExceptionNothingThrows_IsDeadCode()
    {
        const string before = "namespace Core; public class GoneException : System.Exception { public GoneException() : base(\"gone\") { } }";

        var report = await AnalyzeChangeAsync(before, before.Replace("\"gone\"", "\"gone!\""));

        var impact = Assert.Single(report.Impacts);
        Assert.Empty(impact.Untraced);
        Assert.Equal(["nothing names its type, and reflection has nothing to find it by"], impact.Ignored.Select(f => f.Reason)); // only new makes one
    }

    /// <summary>BenchmarkDotNet finds MicroBenchmarks' classes in <c>typeof(Program).Assembly</c>: no code names them (#8328, #9168).</summary>
    [Theory]
    [InlineData("typeof(Core.Benchmarks).Assembly", new[] { "Program.Main" })]
    [InlineData("typeof(Program).Assembly", new string[0])]
    public async Task TypeOnlyReflectionFinds_ComesFromCodeThatScansItsAssembly(string scanned, string[] entries)
    {
        const string before = """
            namespace Core;
            public class ConfigAttribute : System.Attribute { }
            [Config] public class Benchmarks { public int Size { get; set; } }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("{ get; set; }", "{ get; set; } = 1;"),
            ("Bench", "Bench/Program.cs", $"public static class Program {{ public static void Main() => Run({scanned}); static void Run(System.Reflection.Assembly assembly) {{ }} }}"));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(entries, impact.EntryPoints.Select(e => e.Entry));
        Assert.Equal(entries.Length == 0, impact.Untraced.Count > 0);
    }

    [Theory]
    [InlineData("public void Delete() { }", new string[0])]
    [InlineData("public void Delete() => _ = _clock;", new[] { "DELETE /items" })]
    public async Task ConstructorThatOnlyStoresANewDependency_ReachesNothing_WhatUsesItDoes(string delete, string[] routes)
    {
        const string before = """
            namespace Core;
            public interface IClock { }
            public class ItemService { public ItemService() { } public void Delete() { } }
            public class ItemRequest { } public class ItemResponse { }
            """;
        var after = before.Replace(
            "public ItemService() { } public void Delete() { }",
            "readonly IClock _clock; public ItemService(IClock clock) { this._clock = clock ?? throw new System.ArgumentNullException(nameof(clock)); } " + delete);

        var report = await AnalyzeChangeAsync(before, after, ("Api", "Api/C.cs", ModelsController));

        Assert.Equal(routes, RoutesOf(report));
        Assert.All(report.Impacts.Where(i => i.Change.Display != "ItemService.Delete"), i => Assert.Equal("only stores injected dependencies: DI validation catches a broken registration", i.Note));
    }

    [Theory]
    [InlineData("[System.Text.Json.Serialization.JsonConstructor] public ItemResponse() { }")]
    [InlineData("public ItemResponse() { }")]
    public async Task ParameterlessOrAttributedConstructorAdded_IsNotADependencyChange_ItReachesItsTypesUses(string constructor)
    {
        const string before = """
            namespace Core;
            public class ItemService { public void Delete() { } }
            public class ItemRequest { }
            public class ItemResponse { public int Count { get; } public ItemResponse(int count) { Count = count; } }
            """;
        var controller = ModelsController.Replace("ItemResponse List() => new();", "ItemResponse List() => new(1);");

        var report = await AnalyzeChangeAsync(before, before.Replace("public ItemResponse(int count) { Count = count; }", "public ItemResponse(int count) { Count = count; } " + constructor), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /items"], RoutesOf(report));
    }

    [Theory]
    [InlineData("UsersController(IRestoreCommand command, IRestoreCommand audit)", new string[0])]
    [InlineData("UsersController(RestoreCommand command)", new[] { "GET /organizations/{orgId}/users/{id}", "PATCH /organizations/{orgId}/users/{id}/restore", "PUT /organizations/{orgId}/users/{id}/restore" })]
    public async Task PrimaryConstructorGainingADependency_ReachesNothing_ChangingOnesTypeReachesTheActions(string constructor, string[] routes)
    {
        var report = await AnalyzeAsync(CommandBefore, Controller.Replace("UsersController(IRestoreCommand command)", constructor));

        Assert.Equal(routes, RoutesOf(report));
    }

    [Fact]
    public async Task PropertyNoCodeReads_ReachesTheActionsThatBindOrReturnItsType()
    {
        const string before = """
            namespace Core;
            public class ItemService { public void Delete() { } }
            public class ItemRequest { public string Name { get; set; } = ""; }
            public class ItemResponse { public int Count { get; set; } }
            """;
        var after = before.Replace("public string Name { get; set; } = \"\";", "[System.ComponentModel.DataAnnotations.Required] public string Name { get; set; } = \"\";")
            .Replace("public int Count { get; set; }", "public int Count { get; set; } = 1;");

        var report = await AnalyzeChangeAsync(before, after, ("Api", "Api/C.cs", ModelsController));

        Assert.Equal(["GET /items", "POST /items"], RoutesOf(report));
        Assert.All(report.Impacts, i => Assert.Null(i.Note));
    }

    [Fact]
    public async Task TypeUsage_CountsWhereInstancesComeFrom_NotWhereTheyArePassedAlong()
    {
        const string before = """
            namespace Core;
            public class Item { public string Name { get; set; } = ""; }
            public class ItemService { public Item Make() => new(); public void Save(Item item) { } }
            public class UserManager<T> { }
            public class UserItems { public UserItems(UserManager<Item> manager) { } public void Touch() { } }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController(Core.ItemService service) : ControllerBase
            {
                [HttpPost("items")] public void Create() => service.Make();
                [HttpPut("items")] public void Put() => service.Save(null!);
                [HttpPatch("items")] public void Patch(Core.UserItems items) => items.Touch();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("= \"\";", "= \"new\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["POST /items"], RoutesOf(report));
    }

    [Fact]
    public async Task TypeArgumentOfABase_ReachesTheBaseMembersThatTakeOne_NotEveryUseOfTheDerivedType()
    {
        const string before = """
            namespace Core;
            public class Item { public string Name { get; set; } = ""; }
            public interface IRepository<T> { Task CreateAsync(T item); Task<int> CountAsync(); }
            public interface IItemRepository : IRepository<Item> { }
            public class ItemService(IItemRepository items)
            {
                readonly IItemRepository _items = items;
                public Task Add() => _items.CreateAsync(null!);
                public Task<int> Count() => _items.CountAsync();
            }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController(Core.ItemService service) : ControllerBase
            {
                [HttpPost("items")] public Task Create() => service.Add();
                [HttpGet("items/count")] public Task<int> Count() => service.Count();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("= \"\";", "= \"new\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["POST /items"], RoutesOf(report));
    }

    [Fact]
    public async Task ModelHeldByAPublicProperty_IsAnOrigin_APrivateFieldIsNot()
    {
        const string before = """
            namespace Core;
            public class Item { public string Name { get; set; } = ""; }
            public class Basket { Item? _last; public void Touch() => _ = _last; }
            public class BasketResponse { public Item? Last { get; set; } }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class BasketController(Core.Basket basket) : ControllerBase
            {
                [HttpPost("basket")] public void Touch() => basket.Touch();
                [HttpGet("basket")] public Core.BasketResponse Get() => null!;
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("= \"\";", "= \"new\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /basket"], RoutesOf(report));
    }

    [Fact]
    public async Task ObjectHeldByAStaticField_ComesFromTheField_NotItsHolder()
    {
        const string before = """
            namespace Core;
            public class Requirement { public string Name { get; init; } = ""; public override string ToString() => Name; }
            public static class Operations { public static readonly Requirement Create = new() { Name = "create" }; public static readonly object Delete = new(); }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController : ControllerBase
            {
                [HttpPost("items")] public object Create() => Core.Operations.Create;
                [HttpPut("items")] public object Put() => Core.Operations.Delete;
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("=> Name;", "=> Name + \"!\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["POST /items"], RoutesOf(report));
        Assert.Empty(Assert.Single(report.Impacts).Untraced);
    }

    [Fact]
    public async Task UsingChange_ModifiesTheMembersWhoseNamesNowBindElsewhere()
    {
        const string before = """
            using Core.Legacy;
            namespace Core
            {
                public class Mailer(IFlags flags) { public bool On() => flags.IsEnabled(); public int Count() => 1; }
            }
            namespace Core.Legacy { public interface IFlags { bool IsEnabled(); } }
            namespace Core.Sdk { public interface IFlags { bool IsEnabled(); } }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class MailController(Core.Mailer mailer) : ControllerBase
            {
                [HttpGet("on")] public bool On() => mailer.On();
                [HttpGet("count")] public int Count() => mailer.Count();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("using Core.Legacy;", "using Core.Sdk;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["Mailer", "Mailer.On"], report.Impacts.Select(i => i.Change.Display).Order());
        Assert.Contains("GET /on", RoutesOf(report));
        Assert.Contains("GET /count", RoutesOf(report)); // a parameter whose type now binds elsewhere isn't a dependency-only change
    }

    const string EfStubs = """
        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext { protected virtual void OnModelCreating(ModelBuilder builder) { } }
            public class DbSet<T> where T : class { public T Find() => null!; }
            public class ModelBuilder { public Metadata.Builders.EntityTypeBuilder<T> Entity<T>() where T : class => new(); }
        }
        namespace Microsoft.EntityFrameworkCore.Metadata.Builders
        {
            public class EntityTypeBuilder<T>
            {
                public EntityTypeBuilder<T> HasIndex(System.Func<T, object?> keys) => this;
                public EntityTypeBuilder<T> Property(System.Func<T, object?> property) => this;
                public EntityTypeBuilder<T> HasMaxLength(int length) => this;
            }
        }
        """;

    const string EfContext = """
        using Microsoft.EntityFrameworkCore;
        namespace Core;
        public class Thing { public string Name { get; set; } = ""; }
        public class Item { public Thing? Thing { get; set; } }
        public class Other { }
        public class AppContext : DbContext
        {
            public DbSet<Item> Items { get; set; } = null!;
            public DbSet<Thing> Things { get; set; } = null!;
            public DbSet<Other> Others { get; set; } = null!;
            protected override void OnModelCreating(ModelBuilder builder)
            {
                var things = builder.Entity<Thing>();
                things.Property(t => t.Name);
            }
        }
        """;

    const string EfRoutes = """
        using Microsoft.AspNetCore.Mvc;
        public class EfController(Core.AppContext context) : ControllerBase
        {
            [HttpGet("items")] public object? Items() => context.Items.Find().Thing;
            [HttpGet("things")] public object Things() => context.Things;
            [HttpGet("others")] public object Others() => context.Others;
        }
        """;

    [Theory]
    [InlineData("things.HasIndex(t => t.Name);", new string[0], "changes only EF indexes, entities that are gone, or properties only one side has")]
    [InlineData("things.Property(t => t.Name).HasMaxLength(10);", new[] { "GET /items", "GET /things" }, null)]
    [InlineData("builder.ToString();", new string[0], "nothing calls it")] // the whole model: the context's own uses
    public async Task EfModelChange_ReachesTheQueriesOfTheEntitiesItMaps(string statement, string[] routes, string? note)
    {
        var report = await AnalyzeChangeAsync(EfContext, EfContext.Replace("things.Property(t => t.Name);", $"things.Property(t => t.Name);\n{statement}"),
            ("Core", "Core/Ef.cs", EfStubs), ("Api", "Api/EfController.cs", EfRoutes));

        Assert.Equal(routes, RoutesOf(report));
        Assert.Equal(note, Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task AnEntitysNewProperty_ReachesWhatQueriesItsSet_NotEveryUseOfTheContext()
    {
        var report = await AnalyzeChangeAsync(EfContext, EfContext.Replace("public class Other { }", "public class Other { public string? IpAddress { get; set; } }"),
            ("Core", "Core/Ef.cs", EfStubs),
            ("Api", "Api/EfController.cs", EfRoutes),
            ("Api", "Api/Ping.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class Pinger { readonly Core.AppContext _context; public Pinger(Core.AppContext context) { _context = context; System.Console.WriteLine(); } public void Ping() { } }
                public class PingController(Pinger pinger) : ControllerBase { [HttpGet("ping")] public void Ping() => pinger.Ping(); }
                """));

        Assert.Equal(["GET /others"], RoutesOf(report));
    }

    [Fact]
    public async Task EfMappingOfANewProperty_OnlyMattersToTheCodeThatUsesIt()
    {
        var after = EfContext
            .Replace("public class Thing { ", "public class Thing { public int Rank { get; set; } public int Score => Rank; ")
            .Replace("things.Property(t => t.Name);", "things.Property(t => t.Name);\nthings.Property(t => t.Rank).HasMaxLength(4);");

        var report = await AnalyzeChangeAsync(EfContext, after, ("Core", "Core/Ef.cs", EfStubs), ("Api", "Api/EfController.cs", EfRoutes));

        var mapping = report.Impacts.Single(i => i.Change.Display == "AppContext.OnModelCreating");
        Assert.Equal("changes only EF indexes, entities that are gone, or properties only one side has", mapping.Note);
        Assert.Empty(mapping.Routes);
    }

    [Fact]
    public async Task RemovedEfModelStatement_ReachesTheQueriesOfTheEntityItMapped()
    {
        var report = await AnalyzeChangeAsync(EfContext, EfContext.Replace("things.Property(t => t.Name);", ""),
            ("Core", "Core/Ef.cs", EfStubs), ("Api", "Api/EfController.cs", EfRoutes));

        Assert.Equal(["GET /items", "GET /things"], RoutesOf(report));
    }

    [Fact]
    public async Task MemberNamedInTheEfModel_ReachesTheQueriesOfItsEntity()
    {
        var report = await AnalyzeChangeAsync(EfContext, EfContext.Replace("string Name", "string? Name").Replace("= \"\"; }", "}"),
            ("Core", "Core/Ef.cs", EfStubs), ("Api", "Api/EfController.cs", EfRoutes));

        Assert.Equal(["GET /items", "GET /things"], RoutesOf(report));
    }

    [Fact]
    public async Task GlobalUsingChange_IsUntraced()
    {
        const string before = "global using System.Text;\nnamespace Core;\npublic class C { }";

        var report = await AnalyzeChangeAsync(before, before.Replace("System.Text", "System.Linq"));

        Assert.Equal("a global using changed: any file in the project can bind differently", Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task FrameworkCalledMember_ReachesWhereverItsTypeIsUsed()
    {
        const string before = """
            namespace Core;
            public class ItemService { public void Delete() { } }
            public class ItemResponse { }
            public class ItemRequest : System.IComparable<ItemRequest> { public int CompareTo(ItemRequest? other) => 0; }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("=> 0;", "=> 1;"), ("Api", "Api/C.cs", ModelsController));

        Assert.Equal(["POST /items"], RoutesOf(report));
    }

    [Fact]
    public async Task TryParseOfAnotherType_IsNoBindingConvention()
    {
        const string before = """
            namespace Core;
            public enum Kind { A }
            public static class KindNames { public static bool TryParse(string name, out Kind kind) { kind = Kind.A; return Helper(); } static bool Helper() => true; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class KindsController : ControllerBase { [HttpGet("kinds/{name}")] public bool Get(string name) => Core.KindNames.TryParse(name, out _); }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("=> true;", "=> false;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /kinds/{name}"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task TypeWithNoKnownOrigin_ComesFromWhereverCodeNamesIt()
    {
        const string before = """
            namespace Core;
            public class Payload { public string Name { get; set; } = ""; }
            public static class Json { public static T Read<T>() => default!; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class PayloadsController : ControllerBase
            {
                [HttpGet("payload")] public object Get() => Core.Json.Read<Core.Payload>();
                [HttpGet("other")] public void Other() { }
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("= \"\";", "= \"none\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /payload"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task StaticConstructor_RunsForTheTypesMembers()
    {
        const string before = """
            namespace Core;
            public static class Versions { static readonly string Value; static Versions() { Value = "1"; } public static string Get() => Value; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class VersionController : ControllerBase { [HttpGet("version")] public string Get() => Core.Versions.Get(); }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("Value = \"1\";", "Value = \"2\";"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /version"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task NonActionHelper_IsCalledByTheActionsThatCallIt_NotTheFramework()
    {
        const string before = "namespace Core; public static class Access { public static void Check() { } }";
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController : ControllerBase
            {
                [HttpGet("items")] public void Get() => Validate();
                [HttpPost("items")] public void Post() { }
                [NonAction] public void Validate() => Core.Access.Check();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("Check() { }", "Check() { _ = 1; }"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /items"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task ControllerType_RunsForEveryActionOnIt()
    {
        var report = await AnalyzeAsync(CommandBefore, Controller.Replace("{\n    [HttpPut", "{\n    public int PageSize { get; set; } = 10;\n    [HttpPut"));

        Assert.Equal(["GET /organizations/{orgId}/users/{id}", "PATCH /organizations/{orgId}/users/{id}/restore", "PUT /organizations/{orgId}/users/{id}/restore"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task AttributeType_ReachesWhatItDecorates_ByItsShortName()
    {
        const string before = """
            namespace Core;
            public class Binder : System.IComparable { public int CompareTo(object? other) => 0; }
            public class ModelBinderAttribute(System.Type binder) : System.Attribute { }
            public sealed class BindItemAttribute() : ModelBinderAttribute(typeof(Binder));
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController : ControllerBase
            {
                [HttpGet("items/{id}")] public void Get([Core.BindItem] string id) { }
                [HttpGet("items")] public void List() { }
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("=> 0;", "=> 1;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /items/{id}"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task TypeDeclaration_ReachesWhatUsesItsMembers()
    {
        const string before = """
            namespace Core;
            public class ItemService { public void Delete() { } }
            public class ItemRequest { } public class ItemResponse { }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public class ItemService", "public sealed class ItemService"), ("Api", "Api/C.cs", ModelsController));

        Assert.Equal(["DELETE /items"], RoutesOf(report));
    }

    [Fact]
    public async Task EntryPoints_AreFrameworkCalledMembers_AndTheWalkGoesOnPastThem()
    {
        const string before = "namespace Core; public class Notifier { public Task NotifyAsync() => Task.CompletedTask; }";
        var report = await AnalyzeChangeAsync(before, before.Replace("=> Task.CompletedTask", "=> Task.Delay(1)"),
            ("Jobs", "Jobs/NightlyJob.cs", """
                namespace Quartz { public interface IJob { Task Execute(); } }
                public class NightlyJob(Core.Notifier notifier) : Quartz.IJob
                {
                    public Task Execute() => RunAsync();
                    Task RunAsync() => notifier.NotifyAsync();
                }
                """),
            ("Jobs", "Jobs/Middleware.cs", """
                namespace Microsoft.AspNetCore.Http { public class HttpContext { } }
                public class AuditMiddleware(Core.Notifier notifier) { public Task InvokeAsync(Microsoft.AspNetCore.Http.HttpContext context) => notifier.NotifyAsync(); }
                """),
            ("Jobs", "Jobs/QueueService.cs", """
                namespace Microsoft.Extensions.Hosting { public interface IHostedService { Task StartAsync(); } }
                public class QueueService(Core.Notifier notifier) : Microsoft.Extensions.Hosting.IHostedService
                {
                    public Task StartAsync() => ProcessMessageAsync();
                    public Task ProcessMessageAsync() => notifier.NotifyAsync(); // public, but the host only calls what it implements
                }
                """),
            ("Jobs", "Jobs/JobsController.cs", """
                // unresolved MVC types: matched by name
                public class JobsController(NightlyJob job) { [HttpPost("jobs/nightly")] public Task Run() => job.Execute(); }
                """));

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(["POST /jobs/nightly"], RoutesOf(report));
        Assert.Equal(
            ["AuditMiddleware.InvokeAsync [middleware]", "NightlyJob.Execute [Quartz job]", "QueueService.StartAsync [hosted service]"],
            impact.EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]").Order());
        Assert.Null(impact.Note);
    }

    /// <summary>
    /// The startup reaches the change through the job (found first, one step shorter) and on its own, through the warmer:
    /// only an entry every path reaches through another entry is that entry. (#8232: a hosted service's callers hid
    /// Identity's startup.)
    /// </summary>
    [Fact]
    public async Task AnEntryPoint_AlsoReachedOnItsOwn_IsReportedThoughAShorterPathPassesAnother()
    {
        const string before = "namespace Core; public class Notifier { public Task NotifyAsync() => Task.CompletedTask; }";
        var report = await AnalyzeChangeAsync(before, before.Replace("=> Task.CompletedTask", "=> Task.Delay(1)"),
            ("Jobs", "Jobs/Startup.cs", """
                namespace Quartz { public interface IJob { Task Execute(); } }
                public class NightlyJob(Core.Notifier notifier) : Quartz.IJob { public Task Execute() => notifier.NotifyAsync(); }
                public class Warmer(Core.Notifier notifier) { public Task Warm() => Prime(); Task Prime() => notifier.NotifyAsync(); }
                public class Startup(NightlyJob job, Warmer warmer)
                {
                    public async Task ConfigureServices() { await job.Execute(); await warmer.Warm(); }
                }
                """));

        Assert.Equal(
            ["NightlyJob.Execute [Quartz job]", "Startup.ConfigureServices [startup]"],
            Assert.Single(report.Impacts).EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]").Order());
    }

    /// <summary>The user's decision (2026-12-10, #8873): the action's response doesn't depend on the job's code.</summary>
    [Fact]
    public async Task AJob_DoesntReachTheActionThatOnlyQueuesIt()
    {
        const string before = """
            namespace Quartz { public interface IJobExecutionContext { } public interface IJob { Task Execute(IJobExecutionContext context); } }
            namespace Core
            {
                public class Scheduler { public Task ScheduleAsync() => Task.CompletedTask; }
                public abstract class BaseJob : Quartz.IJob
                {
                    public async Task Execute(Quartz.IJobExecutionContext context) => await ExecuteJobAsync(context);
                    protected abstract Task ExecuteJobAsync(Quartz.IJobExecutionContext context);
                }
                public class JobsHostedService { public virtual Task TriggerJobNowAsync<T>() where T : class, Quartz.IJob => Task.CompletedTask; }
            }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("ScheduleAsync() => Task.CompletedTask", "ScheduleAsync() => Task.Delay(1)"),
            ("Billing", "Billing/MigrationJob.cs", """
                public class MigrationJob(Core.Scheduler scheduler) : Core.BaseJob
                {
                    protected override Task ExecuteJobAsync(Quartz.IJobExecutionContext context) => scheduler.ScheduleAsync();
                }
                """),
            ("Billing", "Billing/JobsController.cs", """
                using Microsoft.AspNetCore.Mvc;
                [Route("jobs")]
                public class JobsController(Core.JobsHostedService jobs) : ControllerBase
                {
                    [HttpPost("run/{jobName}")]
                    public async Task<string> RunJobAsync(string jobName)
                    {
                        if (jobName == nameof(MigrationJob)) await jobs.TriggerJobNowAsync<MigrationJob>();
                        return jobName;
                    }
                }
                """));

        var impact = Assert.Single(report.Impacts, i => i.Change.Display == "Scheduler.ScheduleAsync");
        Assert.Equal(["MigrationJob.ExecuteJobAsync [Quartz job]"], impact.EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]"));
        Assert.Empty(impact.Routes);
    }

    /// <summary>Analyzes <paramref name="changes"/> in a repository whose database project holds <paramref name="scripts"/>.</summary>
    static async Task<ImpactReport> AnalyzeSqlAsync((string Name, string Script)[] scripts, FileChange[] changes, params (string Project, string Path, string Source)[] sources)
    {
        var repo = Directory.CreateTempSubdirectory("trace-route-sql-");
        try
        {
            Directory.CreateDirectory(Path.Combine(repo.FullName, "Sql/dbo"));
            File.WriteAllText(Path.Combine(repo.FullName, "Sql/Sql.sqlproj"), "<Project />");
            foreach (var (name, script) in scripts)
            {
                File.WriteAllText(Path.Combine(repo.FullName, $"Sql/dbo/{name}.sql"), script);
            }
            var solution = TestSolution.Create([.. sources, ("Api", "Api/Mvc.cs", TestSolution.MvcStubs)]);
            var analyzer = new ImpactAnalyzer(solution, solution, repo.FullName, _ => false, maxDepth: 64);
            return await analyzer.AnalyzeAsync(changes, TextWriter.Null, TestContext.Current.CancellationToken);
        }
        finally
        {
            repo.Delete(recursive: true);
        }
    }

    static FileChange SqlChange(string path, string? before, string after) => new(before is null ? null : path, path, before, after);

    [Fact]
    public async Task SqlChange_ReachesTheCodeThatNamesItOrWhatUsesIt()
    {
        const string table = "CREATE TABLE [dbo].[Item] ([Id] INT NOT NULL)";

        var report = await AnalyzeSqlAsync(
            [("Item_Read", "CREATE PROCEDURE [dbo].[Item_Read] AS SELECT * FROM [dbo].[Item]")],
            [
                SqlChange("Sql/dbo/Tables/Item.sql", table, table.Replace("INT", "BIGINT")),
                SqlChange("util/Migrator/DbScripts/2026-12-09_00_FixItems.sql", null, "UPDATE [dbo].[Item] SET [Id] = 1"),
                SqlChange("util/Migrator/DbScripts/2026-12-09_01_Item.sql", null, $"IF 1 = 0 {table.Replace("CREATE", "ALTER")}"),
                SqlChange("util/Migrator/DbScripts/2026-12-09_02_ItemIndex.sql", null, "IF 1 = 0 BEGIN CREATE NONCLUSTERED INDEX [IX_Item] ON [dbo].[Item] ([Id]) END"),
                new FileChange("Sql/dbo/Stored Procedures/Item_Old.sql", null, "CREATE PROCEDURE [dbo].[Item_Old] AS SELECT 1", null),
                SqlChange("util/Migrator/DbScripts/2026-12-09_03_DropOld.sql", null, "IF OBJECT_ID('[dbo].[Item_Old]') IS NOT NULL BEGIN DROP PROCEDURE [dbo].[Item_Old] END"),
                SqlChange("util/Migrator/DbScripts/2026-12-09_04_DropDelete.sql", null, "DROP PROCEDURE IF EXISTS [dbo].[Item_Delete]"),
            ],
            ("Core", "Core/ItemRepository.cs", """
                namespace Core;
                public class ItemRepository
                {
                    const string Schema = "dbo";
                    public Task ReadAsync() => Run($"[{Schema}].[Item_Read]");
                    public Task DeleteAsync() => Run("[dbo].[Item_Delete]");
                    public Task FailAsync() => Run("Item not found");
                    static Task Run(string procedure) => Task.CompletedTask;
                }
                """),
            ("Api", "Api/ItemsController.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class ItemsController(Core.ItemRepository items) : ControllerBase
                {
                    [HttpGet("items")] public Task Get() => items.ReadAsync();
                    [HttpDelete("items")] public Task Delete() => items.DeleteAsync();
                    [HttpPut("items")] public Task Put() => items.FailAsync();
                }
                """));

        Assert.Equal(["DELETE /items", "GET /items"], RoutesOf(report));
        Assert.Equal(
            [
                "2026-12-09_00_FixItems.sql: SQL that defines no procedure, function, view, table or type",
                "2026-12-09_01_Item.sql: mirrors a changed database-project script",
                "2026-12-09_02_ItemIndex.sql: mirrors a changed database-project script",
                "2026-12-09_03_DropOld.sql: mirrors a changed database-project script",
                "2026-12-09_04_DropDelete.sql: ",
                "Item_Old.sql: no C# names it or anything that uses it",
                "Item.sql: ",
            ],
            report.Impacts.Select(i => $"{i.Change.Display}: {i.Note}").Order());
    }

    [Fact]
    public async Task AnAddedIndex_ReachesNothing()
    {
        const string table = "CREATE TABLE [dbo].[Item] ([Id] INT NOT NULL)\nGO\n";

        var report = await AnalyzeSqlAsync(
            [("Item_Read", "CREATE PROCEDURE [dbo].[Item_Read] AS SELECT * FROM [dbo].[Item]")],
            [SqlChange("Sql/dbo/Tables/Item.sql", table, table + "CREATE NONCLUSTERED INDEX [IX_Item_Id] ON [dbo].[Item] ([Id])\nGO\n")],
            ("Core", "Core/ItemRepository.cs", """
                namespace Core;
                public class ItemRepository { public Task ReadAsync() => Task.FromResult("[dbo].[Item_Read]"); }
                """),
            ("Api", "Api/ItemsController.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class ItemsController(Core.ItemRepository items) : ControllerBase { [HttpGet("items")] public Task Get() => items.ReadAsync(); }
                """));

        Assert.Empty(RoutesOf(report));
        Assert.Equal("only adds or removes non-unique indexes, which change how fast queries run, not what they return", Assert.Single(report.Impacts).Note);
    }

    [Theory]
    [InlineData("public string Note { get; set; }", true)]
    [InlineData("", false)]
    public async Task AddedColumn_ReachesReadersOnlyWhenUntouchedCodeHasAPropertyOfItsName(string property, bool reached)
    {
        const string table = "CREATE TABLE [dbo].[Item] (\n    [Id] INT NOT NULL\n)";

        var report = await AnalyzeSqlAsync(
            [("Item_Read", "CREATE PROCEDURE [dbo].[Item_Read] AS SELECT * FROM [dbo].[Item]")],
            [SqlChange("Sql/dbo/Tables/Item.sql", table, table.Replace("NULL\n", "NULL,\n    [Note] NVARCHAR (MAX) NULL\n"))],
            ("Core", "Core/ItemRepository.cs", $$"""
                namespace Core;
                public class Item { {{property}} }
                public class ItemRepository
                {
                    public Task ReadAsync() => Run("[dbo].[Item_Read]");
                    static Task Run(string procedure) => Task.CompletedTask;
                }
                """),
            ("Api", "Api/ItemsController.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class ItemsController(Core.ItemRepository items) : ControllerBase
                {
                    [HttpGet("items")] public Task Get() => items.ReadAsync();
                }
                """));

        Assert.Equal(reached ? ["GET /items"] : [], RoutesOf(report));
    }

    /// <summary>
    /// An implicit conversion runs where a value converts, which never names the operator: a return, an argument to a
    /// method declared elsewhere, a generic result (#7375, #8908: "no callers", so the change widened).
    /// </summary>
    [Theory]
    [InlineData("new() { Amount = amount }", "new() { Amount = decimal.Round(amount, 2) }", new[] { "GET /price", "POST /cart" })]
    [InlineData("new() { Value = value }", "new() { Value = value! }", new[] { "GET /count" })]
    public async Task ImplicitConversion_IsCalledWhereAValueConverts(string from, string to, string[] routes)
    {
        const string before = """
            namespace Core;
            public class Money
            {
                public decimal Amount { get; init; }
                public static implicit operator Money(decimal amount) => new() { Amount = amount };
            }
            public class Result<T>
            {
                public T? Value { get; init; }
                public static implicit operator Result<T>(T value) => new() { Value = value };
            }
            public static class Prices { public static Money Of(int cents) => cents / 100m; }
            public class Cart { public void Add(Money price) { } }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace(from, to), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class C : ControllerBase
            {
                [HttpGet("price")] public Money Price() => Prices.Of(5);
                [HttpPost("cart")] public void Add(Cart cart) => cart.Add(3m);
                [HttpGet("count")] public Result<int> Count() => 3;
                [HttpGet("total")] public decimal Total() => 1m;
            }
            """));

        Assert.Equal(routes, RoutesOf(report));
    }

    /// <summary>
    /// A <c>{Table}</c> template in an abstract generic repository names only its subclasses' tables: a table whose
    /// repository doesn't derive from it (#8427's <c>TwoFactorRememberToken</c>) isn't reached through every repository.
    /// </summary>
    [Theory]
    [InlineData("Item", new[] { "POST /items" })]
    [InlineData("Token", new[] { "POST /tokens" })]
    public async Task TableTemplate_OnlyReachesTheRepositoriesOfThatTable(string table, string[] routes)
    {
        var procedure = $"CREATE PROCEDURE [dbo].[{table}_Create] AS INSERT INTO [dbo].[{table}] VALUES (1)";

        var report = await AnalyzeSqlAsync(
            [],
            [SqlChange($"Sql/dbo/{table}_Create.sql", procedure, procedure.Replace("1", "2"))],
            ("Core", "Core/Repositories.cs", """
                namespace Core;
                public class Item { } public class Thing { } public class Token { }
                public abstract class Repository<T, TId>
                {
                    protected string Table => typeof(T).Name;
                    public Task CreateAsync(T item) => Run($"[dbo].[{Table}_Create]");
                    protected static Task Run(string procedure) => Task.CompletedTask;
                }
                public class ItemRepository : Repository<Item, Guid> { }
                public class ThingRepository : Repository<Thing, Guid> { }
                public class TokenRepository { public Task CreateAsync(Token token) => Task.FromResult("[dbo].[Token_Create]"); }
                """),
            ("Api", "Api/Controllers.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class ItemsController(Core.ItemRepository items, Core.ThingRepository things, Core.TokenRepository tokens) : ControllerBase
                {
                    [HttpPost("items")] public Task Create() => items.CreateAsync(new());
                    [HttpPost("things")] public Task CreateThing() => things.CreateAsync(new());
                    [HttpPost("tokens")] public Task CreateToken() => tokens.CreateAsync(new());
                }
                """));

        Assert.Equal(routes, RoutesOf(report));
    }

    [Fact]
    public async Task CallOnAnInterface_OnlyReachesTypesInTheSolutionThatImplementIt()
    {
        const string before = """
            namespace Core;
            public class Cache : System.IDisposable { public void Dispose() { } }
            public interface IMailClient : System.IDisposable { }
            public class MailClient : IMailClient { public void Dispose() { } }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class DisposeController(Core.IMailClient mail, System.IDisposable any) : ControllerBase
            {
                [HttpPost("mail")] public void Mail() => mail.Dispose();
                [HttpPost("any")] public void Any() => any.Dispose();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public class Cache : System.IDisposable { public void Dispose() { } }",
            "public class Cache : System.IDisposable { public void Dispose() { _ = 1; } }"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["POST /any"], RoutesOf(report));
    }

    [Fact]
    public async Task OverrideOfABaseThatImplementsAnInterface_IsReachedThroughTheInterface()
    {
        const string before = """
            namespace Core;
            public interface IProvider { int Get(); }
            public class BaseProvider : IProvider { public virtual int Get() => 0; }
            public class Custom : BaseProvider { public override int Get() => Helper(); int Helper() => 1; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ProviderController(Core.IProvider provider) : ControllerBase
            {
                [HttpGet("provider")] public int Get() => provider.Get();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("int Helper() => 1;", "int Helper() => 2;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /provider"], RoutesOf(report));
    }

    [Fact]
    public async Task HandlerNothingNames_RunsWhereverItsFrameworkBasesTypeArgumentIsUsed()
    {
        const string before = """
            namespace Core;
            public class ItemRequirement { }
            public class ItemHandler : System.Collections.Generic.IComparer<ItemRequirement>
            {
                public int Compare(ItemRequirement? x, ItemRequirement? y) => Helper();
                int Helper() => 0;
            }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController : ControllerBase
            {
                [HttpGet("items")] public object Get() => new Core.ItemRequirement();
                [HttpPut("items")] public void Put() { }
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("int Helper() => 0;", "int Helper() => 1;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /items"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task HandlerSomeCodeMentions_StillRunsWhereItsFrameworkBasesTypeArgumentIsUsed()
    {
        const string before = """
            namespace Core;
            public class ItemRequirement { }
            public class ItemHandler : System.Collections.Generic.IComparer<ItemRequirement>
            {
                public int Compare(ItemRequirement? x, ItemRequirement? y) => Helper();
                int Helper() => 0;
            }
            public static class Diagnostics { public static string Describe(ItemHandler handler) => ""; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ItemsController : ControllerBase { [HttpGet("items")] public object Get() => new Core.ItemRequirement(); }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("int Helper() => 0;", "int Helper() => 1;"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /items"], RoutesOf(report));
    }

    [Fact]
    public async Task AddedInterface_OnlyReachesCallsThroughIt_NotEveryUseOfTheType()
    {
        const string before = """
            namespace Core;
            public interface IAudit { void Audit(); string Name { get; } }
            public class Policy { public void Enforce() { } public void Audit() { } public string Name => ""; }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class PolicyController(Core.Policy policy, Core.IAudit audit) : ControllerBase
            {
                [HttpPost("enforce")] public void Enforce() => policy.Enforce();
                [HttpPost("audit")] public void Audit() => audit.Audit();
                [HttpGet("audit")] public string Name() => audit.Name;
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("public class Policy {", "public class Policy : IAudit {"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /audit", "POST /audit"], RoutesOf(report));
        Assert.Null(Assert.Single(report.Impacts).Note);
    }

    [Fact]
    public async Task CallOnThis_OnlyReachesCallsOnObjectsThatCanBeTheOverridesType()
    {
        const string before = """
            namespace Core;
            public abstract class Tokenable { public bool Valid => TokenIsValid(); protected abstract bool TokenIsValid(); }
            public class InviteToken : Tokenable { protected override bool TokenIsValid() => true; }
            public class EmailToken : Tokenable { protected override bool TokenIsValid() => true; }
            public sealed class SealedToken : Tokenable { protected override bool TokenIsValid() => true; }
            public interface IExpiring { }
            """;
        var after = before.Replace("public class EmailToken : Tokenable { protected override bool TokenIsValid() => true; }",
            "public class EmailToken : Tokenable { protected override bool TokenIsValid() => false; }");

        var report = await AnalyzeChangeAsync(before, after, ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class TokensController : ControllerBase
            {
                [HttpGet("invite")] public bool Invite(InviteToken token) => token.Valid;
                [HttpGet("sealed")] public bool Sealed(SealedToken token) => token.Valid;
                [HttpGet("email")] public bool Email(EmailToken token) => token.Valid;
                [HttpGet("any")] public bool Any(Tokenable token) => token?.Valid ?? false;
                [HttpGet("expiring")] public bool Expiring(IExpiring token) => ((Tokenable)token).Valid;
            }
            """));

        Assert.Equal(["GET /any", "GET /email", "GET /expiring"], RoutesOf(report));
    }

    /// <summary>
    /// #9022: a token's changed constructor reaches its members without a known type; through <c>Valid</c>, read on
    /// <c>this</c> by the serializer in <c>ToToken</c>, only the factory of that token protects it, not every token's.
    /// </summary>
    [Fact]
    public async Task ChangedTokenConstructor_ReachesOnlyItsOwnFactory_ThroughThisCallsInItsBases()
    {
        const string before = """
            namespace Core;
            public abstract class Tokenable { public string ToToken() => System.Text.Json.JsonSerializer.Serialize(this); }
            public abstract class ExpiringTokenable : Tokenable { public bool Valid => TokenIsValid(); protected abstract bool TokenIsValid(); }
            public class InviteToken : ExpiringTokenable { protected override bool TokenIsValid() => true; }
            public class EmailToken : ExpiringTokenable
            {
                public EmailToken() { Email = "a"; }
                public string Email { get; set; }
                protected override bool TokenIsValid() => Email != "";
            }
            public class Factory<T> where T : Tokenable { public string Protect(T data) => data.ToToken(); }
            public static class Checks { public static bool Usable(ExpiringTokenable token) => token.Valid; } // code reads Valid too
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("Email = \"a\";", "Email = \"b\".Trim();"), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class TokensController : ControllerBase
            {
                [HttpGet("invite")] public string Invite(Factory<InviteToken> factory) => factory.Protect(new InviteToken());
                [HttpGet("email")] public string Email(Factory<EmailToken> factory) => factory.Protect(new EmailToken());
            }
            """));

        Assert.Equal(["GET /email"], RoutesOf(report));
    }

    const string Services = """
        using Microsoft.Extensions.DependencyInjection;
        namespace Core;
        public interface IFooCommand { void Run(); }
        public class FooCommand : IFooCommand, System.IDisposable { public void Run() { } public void Dispose() { } }
        public interface IBarCommand { void Run(); }
        public class BarCommand : IBarCommand { public void Run() { } }
        public class NameComparer : System.Collections.Generic.IComparer<string> { public int Compare(string? x, string? y) => 0; }
        public static class CoreServices
        {
            public static void AddCore(this IServiceCollection services)
            {
                services.AddScoped<IFooCommand, FooCommand>();
            }
        }
        """;

    /// <summary>Startup registers the services; one action calls each command, one neither.</summary>
    static readonly (string, string, string)[] Host =
    [
        ("Core", "Core/Di.cs", """
            namespace Microsoft.Extensions.DependencyInjection;
            public interface IServiceCollection { }
            public static class ServiceCollectionExtensions
            {
                public static IServiceCollection AddScoped<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
                public static IServiceCollection AddScoped<TService>(this IServiceCollection services, System.Func<System.IServiceProvider, TService> factory) => services;
                public static IServiceCollection TryAddScoped<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
                public static IServiceCollection AddSingleton<TService, TImplementation>(this IServiceCollection services) where TImplementation : TService => services;
                public static IServiceCollection AddTransient(this IServiceCollection services, System.Type service, System.Type implementation) => services;
                public static IServiceCollection AddTransient<TService>(this IServiceCollection services) => services;
                public static void TryAddEnumerable(this IServiceCollection services, System.Collections.Generic.IEnumerable<ServiceDescriptor> descriptors) { }
            }
            public class ServiceDescriptor { public static ServiceDescriptor Scoped<TService, TImplementation>() where TImplementation : TService => new(); }
            """),
        ("Api", "Api/Startup.cs", "using Core; using Microsoft.Extensions.DependencyInjection; public class Startup { public void ConfigureServices(IServiceCollection services) => services.AddCore(); }"),
        ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class CommandsController(IFooCommand foo, IBarCommand bar) : ControllerBase
            {
                [HttpGet("foo")] public void Foo() => foo.Run();
                [HttpGet("bar")] public void Bar() => bar.Run();
                [HttpGet("other")] public void Other() { }
            }
            """),
    ];

    static string Reached(ImpactReport report) =>
        string.Join(", ", report.Impacts.Where(i => i.Change.Display == "CoreServices.AddCore")
            .SelectMany(i => i.Routes.Select(r => r.Route.ToString()).Distinct().Order().Concat(i.EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]")).Append(i.Note ?? "")))
            .TrimEnd(',', ' ');

    [Fact]
    public async Task ChangedRegistrations_ReachWhatCallsTheirServices_NotTheStartupThatRunsThem()
    {
        var after = Services.Replace(
            "services.AddScoped<IFooCommand, FooCommand>();",
            "services.AddScoped<IFooCommand>(_ => new FooCommand());\n        services.TryAddScoped<IBarCommand, BarCommand>();");

        var report = await AnalyzeChangeAsync(Services, after, Host);
        var withoutTheSeed = await AnalyzeChangeAsync(64, Rules.Of([Methodologies.Get<ServiceRegistrationSeed>()]), Services, after, Host);

        Assert.Equal("GET /bar, GET /foo", Reached(report));
        Assert.All(report.Impacts.SelectMany(i => i.Routes), r => Assert.True(r.Needs.Has(Methodologies.Get<ServiceRegistrationSeed>())));
        Assert.Equal("Startup.ConfigureServices [startup]", Reached(withoutTheSeed)); // the next seed walks the method itself
    }

    [Theory]
    [InlineData("services.AddSingleton<System.Collections.Generic.IComparer<string>, NameComparer>();")] // the framework resolves it
    [InlineData("System.Console.WriteLine();")] // no registration
    [InlineData("services.AddCore();")] // a helper that calls itself
    public async Task OtherStatementsInRegistrationCode_StillReachTheHostsStartup(string statement)
    {
        var after = Services.Replace("services.AddScoped<IFooCommand, FooCommand>();", $"services.AddScoped<IFooCommand, FooCommand>(); {statement}");

        var report = await AnalyzeChangeAsync(Services, after, Host);

        Assert.Equal("Startup.ConfigureServices [startup]", Reached(report));
    }

    /// <summary>#7534 renamed a helper and #7676 removed one: the call, the helper and its registrations all changed.</summary>
    [Fact]
    public async Task ARenamedRegistrationHelper_ReachesWhatCallsItsServices()
    {
        string WithHelper(string name) => Services.Replace(
            "services.AddScoped<IFooCommand, FooCommand>();\n    }",
            $"services.AddScoped<IFooCommand, FooCommand>();\n        services.{name}();\n    }}\n    static void {name}(this IServiceCollection services)\n    {{\n        services.TryAddScoped<IBarCommand, BarCommand>();\n    }}");

        var report = await AnalyzeChangeAsync(WithHelper("AddBar"), WithHelper("AddBarQueries"), Host);

        Assert.Equal(
            ["CoreServices.AddBar: GET /bar", "CoreServices.AddBarQueries: GET /bar", "CoreServices.AddCore: GET /bar"],
            report.Impacts.Select(i => $"{i.Change.Display}: {string.Join(", ", i.Routes.Select(r => r.Route.ToString()).Concat(i.EntryPoints.Select(e => e.Entry)))}").Order());
    }

    /// <summary>#8812 added a call to another project's registrations-only helper to five hosts' startup (the helper rule of 2026-12-14).</summary>
    [Fact]
    public async Task CallToAnotherProjectsRegistrationHelper_ReachesWhatCallsItsServices()
    {
        const string path = "Api/Startup.cs";
        const string before = "using Core; using Microsoft.Extensions.DependencyInjection; public class Startup { public void ConfigureServices(IServiceCollection services) { } }";
        var after = before.Replace("services) { }", "services) { services.AddCore(); }");
        var baseSolution = TestSolution.Create([("Core", "Core/Services.cs", Services), Host[0], Host[2], ("Api", path, before), ("Core", "Core/Mvc.cs", TestSolution.MvcStubs)]);
        var analyzer = new ImpactAnalyzer(baseSolution, SolutionLoader.Apply(baseSolution, TestSolution.Root, [new FileVersion(path, after)]), TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync([new(path, path, before, after)], TextWriter.Null, TestContext.Current.CancellationToken);

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(["GET /foo"], impact.Routes.Select(r => r.Route.ToString()).Distinct());
        Assert.Empty(impact.EntryPoints);
    }

    [Fact]
    public async Task RemovedRegistration_OfAServiceThatIsGone_IsIgnored()
    {
        var before = Services.Replace("services.AddScoped<IFooCommand, FooCommand>();", "services.AddScoped<IFooCommand, FooCommand>(); services.AddTransient(typeof(IGone), typeof(Gone));")
            + "public interface IGone { void Run(); } public class Gone : IGone { public void Run() { } }";

        var report = await AnalyzeChangeAsync(before, Services, Host);

        Assert.Equal("only removes registrations of services that are gone", Reached(report));
    }

    /// <summary>The user's decision (2026-12-11): no endpoint runs a Quartz job, so neither its registration nor its code selects tests.</summary>
    [Theory]
    [InlineData("services.AddTransient<NightlyJob>();", "only registers Quartz jobs or removes services that are gone: no endpoint runs a job")]
    [InlineData("services.AddTransient<NightlyJob>(); services.TryAddScoped<IBarCommand, BarCommand>();", "GET /bar, NightlyJob.Execute [Quartz job]")] // the job calls the service
    public async Task QuartzJobRegistrations_ReachNothing(string added, string reached)
    {
        var after = Services.Replace("services.AddScoped<IFooCommand, FooCommand>();", $"services.AddScoped<IFooCommand, FooCommand>(); {added}");

        var report = await AnalyzeWithQuartzAsync(Services + Job, after + Job);

        Assert.Equal(reached, Reached(report));
    }

    /// <summary>Quartz resolves the job through its registration, so without the rule it reached the startup that registers it.</summary>
    [Fact]
    public async Task ChangedQuartzJobType_DoesntReachTheStartupThatRegistersIt()
    {
        var before = Services.Replace("services.AddScoped<IFooCommand, FooCommand>();", "services.AddScoped<IFooCommand, FooCommand>(); services.AddTransient<NightlyJob>();") + Job;
        var after = before.Replace("public void Execute()", "public int Retries { get; set; } public void Execute()"); // reflection reads it: its caller is the job type

        var report = await AnalyzeWithQuartzAsync(before, after);
        var withoutTheNarrowing = await AnalyzeWithQuartzAsync(before, after, Rules.Of([Methodologies.Get<QuartzJobNarrowing>()]));

        static IEnumerable<string> Entries(ImpactReport report) => Assert.Single(report.Impacts).EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]").Distinct().Order();
        Assert.Empty(report.Impacts.SelectMany(i => i.Routes));
        Assert.Empty(Entries(report));
        Assert.Equal(["a Quartz job: no endpoint runs it: NightlyJob"], report.Impacts.SelectMany(i => i.Ignored).Select(f => f.ToString()));
        Assert.Empty(report.Impacts.SelectMany(i => i.Untraced));
        Assert.Equal(["Startup.ConfigureServices [startup]"], Entries(withoutTheNarrowing));
    }

    const string Job = "\npublic class NightlyJob(IBarCommand bar) : Quartz.IJob { public void Execute() => bar.Run(); }";

    /// <summary>Quartz's <c>IJob</c> comes from a package, as on the server, so the framework resolves the job.</summary>
    static readonly Lazy<MetadataReference> Quartz = new(() => Package("Quartz", "namespace Quartz; public interface IJob { void Execute(); }"));

    static MetadataReference Package(string name, string source)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], TestSolution.FrameworkReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(compilation.Emit(image).Success);
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    static Task<ImpactReport> AnalyzeWithQuartzAsync(string before, string after, Rules without = default) => AnalyzeWithPackageAsync(Quartz.Value, before, after, without);

    static async Task<ImpactReport> AnalyzeWithPackageAsync(MetadataReference package, string before, string after, Rules without = default)
    {
        const string path = "Core/Changed.cs";
        var solution = TestSolution.Create([("Core", path, before), .. Host, ("Core", "Core/Mvc.cs", TestSolution.MvcStubs)]);
        solution = solution.ProjectIds.Aggregate(solution, (s, id) => s.AddMetadataReference(id, package));
        var analyzer = new ImpactAnalyzer(solution, SolutionLoader.Apply(solution, TestSolution.Root, [new FileVersion(path, after)]), TestSolution.Root, _ => false, 64, without);
        return await analyzer.AnalyzeAsync([new(path, path, before, after)], TextWriter.Null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TypeCreatedOnlyByItsRegistration_ReachesWhatCallsTheService()
    {
        var report = await AnalyzeChangeAsync(Services, Services.Replace("public void Dispose() { }", "public void Dispose() => Run();"), Host);

        var impact = Assert.Single(report.Impacts);
        Assert.Equal("FooCommand.Dispose", impact.Change.Display);
        Assert.Equal(["GET /foo"], impact.Routes.Select(r => r.Route.ToString()));
        Assert.Empty(impact.EntryPoints);
    }

    /// <summary>
    /// #8328's request model is a type argument of a registered validator (and an <c>IValidatableObject</c>, a framework
    /// type); #7881's tokenable's constants are read in its token factory's registration lambda.
    /// </summary>
    [Theory]
    [InlineData("public int Compare(string? x, string? y) => 0;", "public int Compare(string? x, string? y) => 1;", "POST /protect, POST /validate")]
    [InlineData("public static string Purpose => \"a\";", "public static string Purpose => \"b\";", "POST /protect")]
    public async Task TypeArgumentsOfARegisteredService_AndItsFactorysCode_ReachWhatCallsTheService(string member, string changed, string routes)
    {
        const string before = """
            using Microsoft.Extensions.DependencyInjection;
            namespace Core;
            public class Request : System.Collections.Generic.IComparer<string> { public int Compare(string? x, string? y) => 0; }
            public interface IValidator<T> { bool Validate(T item); }
            public class RequestValidator : IValidator<Request> { public bool Validate(Request item) => true; }
            public interface IProtector<T> { string Protect(T item); }
            public class Protector<T>(string purpose) : IProtector<T> { public string Protect(T item) => purpose; }
            public static class Tokens { public static string Purpose => "a"; }
            public static class CoreServices
            {
                public static void AddCore(this IServiceCollection services)
                {
                    services.AddScoped<IValidator<Request>, RequestValidator>();
                    services.AddScoped<IProtector<Request>>(_ => new Protector<Request>(Tokens.Purpose));
                }
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace(member, changed), Host[0], Host[1], ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class RequestsController(IValidator<Request> validator, IProtector<Request> protector) : ControllerBase
            {
                [HttpPost("validate")] public bool Validate() => validator.Validate(null!);
                [HttpPost("protect")] public string Protect() => protector.Protect(null!);
                [HttpGet("other")] public void Other() { }
            }
            """));

        Assert.Equal(routes, string.Join(", ", RoutesOf(report)));
        Assert.Empty(report.Impacts.SelectMany(i => i.EntryPoints));
    }

    /// <summary>
    /// #8802: a registered <c>AuthorizationHandler&lt;TRequirement&gt;</c> runs where its requirement is used, not on all
    /// of Api. A change to its registration stays host-wide (#7389, #8472: `LABELLING.md`'s rule for a service the
    /// framework resolves), unless it only removes a handler that's gone.
    /// </summary>
    [Theory]
    [InlineData("=> Task.CompletedTask;\n}", "=> Task.Delay(1);\n}", "TaskHandler.HandleRequirementAsync", false)]
    [InlineData("services.AddScoped<IAuthorizationHandler, TaskHandler>();", "services.TryAddEnumerable([ServiceDescriptor.Scoped<IAuthorizationHandler, TaskHandler>()]);", "CoreServices.AddCore", true)]
    [InlineData(" services.TryAddEnumerable([ServiceDescriptor.Scoped<IAuthorizationHandler, GoneHandler>()]); }\n}\npublic class GoneHandler : TaskHandler { protected override Task HandleRequirementAsync(object context, TaskRequirement requirement) => Task.Delay(2); }", " }\n}", "GoneHandler.HandleRequirementAsync", false)] // a removed handler, not its registration's removal, reaches the requirement
    public async Task RegisteredAuthorizationHandler_ReachesWhereItsRequirementIsUsed(string change, string changed, string member, bool hostWide)
    {
        var authorization = CSharpCompilation.Create("Microsoft.AspNetCore.Authorization", [CSharpSyntaxTree.ParseText("""
            using System.Threading.Tasks;
            namespace Microsoft.AspNetCore.Authorization;
            public interface IAuthorizationRequirement { }
            public interface IAuthorizationHandler { Task HandleAsync(object context); }
            public abstract class AuthorizationHandler<TRequirement> : IAuthorizationHandler where TRequirement : IAuthorizationRequirement
            {
                public virtual Task HandleAsync(object context) => Task.CompletedTask;
                protected abstract Task HandleRequirementAsync(object context, TRequirement requirement);
            }
            public interface IAuthorizationService { Task<bool> AuthorizeAsync(object user, IAuthorizationRequirement requirement); }
            """, cancellationToken: TestContext.Current.CancellationToken)], TestSolution.FrameworkReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(authorization.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        const string path = "Core/Changed.cs";
        const string before = """
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Authorization;
            using Microsoft.Extensions.DependencyInjection;
            namespace Core;
            public class TaskRequirement : IAuthorizationRequirement { }
            public static class TaskOperations { public static readonly TaskRequirement Create = new(); }
            public class TaskHandler : AuthorizationHandler<TaskRequirement>
            {
                protected override Task HandleRequirementAsync(object context, TaskRequirement requirement) => Task.CompletedTask;
            }
            public class CreateTaskCommand(IAuthorizationService auth) { public Task Run() => auth.AuthorizeAsync(null!, TaskOperations.Create); }
            public static class CoreServices
            {
                public static void AddCore(this IServiceCollection services) { services.AddScoped<IAuthorizationHandler, TaskHandler>(); services.TryAddEnumerable([ServiceDescriptor.Scoped<IAuthorizationHandler, GoneHandler>()]); }
            }
            public class GoneHandler : TaskHandler { protected override Task HandleRequirementAsync(object context, TaskRequirement requirement) => Task.Delay(2); }
            """;
        var after = before.Replace(change, changed);
        var solution = TestSolution.Create(("Core", path, before), Host[0], Host[1], ("Core", "Core/Mvc.cs", TestSolution.MvcStubs), ("Api", "Api/C.cs", """
            using Core;
            using Microsoft.AspNetCore.Mvc;
            public class TasksController(CreateTaskCommand command) : ControllerBase
            {
                [HttpPost("tasks")] public System.Threading.Tasks.Task Create() => command.Run();
                [HttpGet("other")] public void Other() { }
            }
            """));
        solution = solution.ProjectIds.Aggregate(solution, (s, id) => s.AddMetadataReference(id, MetadataReference.CreateFromImage(image.ToArray())));
        var analyzer = new ImpactAnalyzer(solution, SolutionLoader.Apply(solution, TestSolution.Root, [new FileVersion(path, after)]), TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync([new(path, path, before, after)], TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.Contains(member, report.Impacts.Select(i => i.Change.Display));
        Assert.Equal(hostWide ? [] : ["POST /tasks"], RoutesOf(report));
        Assert.Equal(hostWide ? ["Startup.ConfigureServices"] : [], report.Impacts.SelectMany(i => i.EntryPoints).Select(e => e.Entry.ToString()).Distinct());
    }

    /// <summary>#8972, #8204, #7874: a Swagger filter changes the document each host serves, not every request to it.</summary>
    [Fact]
    public async Task CodeInAddSwaggerGensConfiguration_ReachesEachHostsSwaggerDocument_NotItsStartup()
    {
        var swashbuckle = CSharpCompilation.Create("Swashbuckle.AspNetCore.SwaggerGen", [CSharpSyntaxTree.ParseText("""
            namespace Swashbuckle.AspNetCore.SwaggerGen;
            public interface IServices { }
            public interface IApp { }
            public interface ISchemaFilter { void Apply(object schema); }
            public class SwaggerGenOptions { public void SchemaFilter<T>() where T : ISchemaFilter { } }
            public class SwaggerOptions { public string RouteTemplate { get; set; } = ""; }
            public static class SwaggerExtensions
            {
                public static void AddSwaggerGen(this IServices services, System.Action<SwaggerGenOptions> setup) { }
                public static void UseSwagger(this IApp app, System.Action<SwaggerOptions>? setup = null) { }
            }
            """, cancellationToken: TestContext.Current.CancellationToken)], TestSolution.FrameworkReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(swashbuckle.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        const string path = "Core/Changed.cs";
        const string before = """
            using Swashbuckle.AspNetCore.SwaggerGen;
            namespace Core;
            public class EnumFilter : ISchemaFilter { public void Apply(object schema) { } }
            public static class SwaggerSetup { public static void InitializeFilters(this SwaggerGenOptions config) => config.SchemaFilter<EnumFilter>(); }
            """;
        var after = before.Replace("public void Apply(object schema) { }", "public void Apply(object schema) { System.Console.WriteLine(schema); }");
        var solution = TestSolution.Create(("Core", path, before), ("Core", "Core/Mvc.cs", TestSolution.MvcStubs),
            ("Api", "Api/Startup.cs", """
                using Core;
                using Swashbuckle.AspNetCore.SwaggerGen;
                public static class ApiSwagger { public static void AddApiSwagger(this IServices services) => services.AddSwaggerGen(config => config.InitializeFilters()); }
                public class Startup
                {
                    public void ConfigureServices(IServices services) => services.AddApiSwagger();
                    public void Configure(IApp app) => app.UseSwagger(config => { config.RouteTemplate = "specs/{documentName}/swagger.json"; });
                }
                """),
            ("Identity", "Identity/Startup.cs", """
                using Core;
                using Swashbuckle.AspNetCore.SwaggerGen;
                public class Startup
                {
                    public void ConfigureServices(IServices services) => services.AddSwaggerGen(config => { config.InitializeFilters(); });
                    public void Configure(IApp app) => app.UseSwagger();
                }
                """));
        solution = solution.ProjectIds.Aggregate(solution, (s, id) => s.AddMetadataReference(id, MetadataReference.CreateFromImage(image.ToArray())));
        var analyzer = new ImpactAnalyzer(solution, SolutionLoader.Apply(solution, TestSolution.Root, [new FileVersion(path, after)]), TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync([new(path, path, before, after)], TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.Empty(RoutesOf(report));
        Assert.Equal(
            ["GET /specs/{documentName}/swagger.json [Swagger document, Api]", "GET /swagger/{documentName}/swagger.json [Swagger document, Identity]"],
            report.Impacts.SelectMany(i => i.EntryPoints).Select(e => $"{e.Entry} [{e.Kind}, {e.Host}]").Distinct().Order());
    }

    /// <summary>PAM's endpoints: a handler lambda is its route, after its groups' prefixes, in the host that maps them.</summary>
    /// <summary>#9025: a line added above a lambda moves it, but doesn't change the member it's in.</summary>
    [Fact]
    public async Task UsingAddedAboveALambda_ChangesNothing()
    {
        const string before = """
            namespace Core;
            public static class Factories { public static System.Func<int, int> Make() => x => x + 1; }
            """;
        var report = await AnalyzeChangeAsync(before, "using Unused = System.Text;\n" + before, ("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public class MakeController : ControllerBase { [HttpGet("make")] public int Get() => Core.Factories.Make()(1); }
            """));

        Assert.Empty(RoutesOf(report));
    }

    /// <summary>#8806: each handler lambda of a mapper is its own walk node, though every lambda displays alike.</summary>
    [Fact]
    public async Task MinimalApiHandlerLambdas_ThroughHandlersOfOneClass_AreEachTheirRoute()
    {
        const string before = """
            namespace Core;
            public static class Rules { public static int Count() => 1; }
            public class Handler { public int A() => Rules.Count(); public int B() => Rules.Count(); public int C() => 0; }
            public interface IEndpointRouteBuilder { void MapGet(string template, System.Delegate handler); }
            public static class Endpoints
            {
                public static void Map(this IEndpointRouteBuilder app)
                {
                    app.MapGet("/a", (Handler h) => h.A());
                    app.MapGet("/b", (Handler h) => h.B());
                    app.MapGet("/c", (Handler h) => h.C());
                }
            }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("Count() => 1;", "Count() => 2;"),
            ("Api", "Api/Startup.cs", "using Core; public class Startup { public void Configure(IEndpointRouteBuilder app) => app.Map(); }"));

        Assert.Equal(["GET /a", "GET /b"], RoutesOf(report));
    }

    [Fact]
    public async Task MinimalApiHandlerLambda_IsItsRoute_WithTheGroupPrefixes_InTheMappingHost()
    {
        const string before = """
            namespace Core;
            public static class Rules { public static int Count() => 1; }
            public interface IEndpointRouteBuilder { RouteGroupBuilder MapGroup(string prefix); }
            public interface RouteGroupBuilder : IEndpointRouteBuilder { void MapGet(string template, System.Delegate handler); void MapPost(string template, System.Delegate handler); }
            public static class Defaults { public static RouteGroupBuilder WithDefaults(this RouteGroupBuilder group) => group; }
            public static class RuleEndpoints
            {
                public static void MapRules(this RouteGroupBuilder group)
                {
                    group.MapGet("{id:guid}", (System.Guid id) => Rules.Count());
                    group.MapPost("", () => 0);
                }
            }
            public static class PamEndpoints
            {
                public static void MapPam(this IEndpointRouteBuilder endpoints)
                {
                    endpoints.MapGroup("/organizations/{orgId:guid}/rules").WithDefaults().MapRules();
                    var admin = endpoints.MapGroup("/admin");
                    admin.MapGroup("rules").MapRules();
                }
            }
            """;
        const string startup = "using Core; public class Startup { public void Configure(IEndpointRouteBuilder app) => app.MapPam(); }";
        var report = await AnalyzeChangeAsync(before, before.Replace("Count() => 1;", "Count() => 2;"), ("Api", "Api/Startup.cs", startup));

        Assert.Equal(
            ["GET /admin/rules/{id:guid} [Api]", "GET /organizations/{orgId:guid}/rules/{id:guid} [Api]"],
            report.Impacts.SelectMany(i => i.Routes).Select(r => $"{r.Route} [{r.Route.Host}]").Distinct().Order());
        Assert.Equal(["RuleEndpoints.MapRules [minimal API]"], report.Impacts.SelectMany(i => i.EntryPoints).Select(e => $"{e.Entry} [{e.Kind}]"));

        // #8118: code a mapper runs while mapping (a group's filters) applies to every route it maps, here all four, though
        // only one group calls WithDefaults: which group a call configures isn't followed.
        var defaults = await AnalyzeChangeAsync(before, before.Replace("WithDefaults(this RouteGroupBuilder group) => group;", "WithDefaults(this RouteGroupBuilder group) { return group; }"),
            ("Api", "Api/Startup.cs", startup));

        Assert.Equal(
            ["GET /admin/rules/{id:guid}", "GET /organizations/{orgId:guid}/rules/{id:guid}", "POST /admin/rules", "POST /organizations/{orgId:guid}/rules"],
            RoutesOf(defaults));
    }

    /// <summary>#9087: a mapper that only builds a group and returns it maps nothing itself; its callers map their routes on that group.</summary>
    [Fact]
    public async Task GroupFactoryChange_SelectsTheRoutesItsCallersMapOnTheGroup()
    {
        const string before = """
            namespace Core;
            public interface IEndpointRouteBuilder { RouteGroupBuilder MapGroup(string prefix); }
            public interface RouteGroupBuilder : IEndpointRouteBuilder { void MapGet(string template, System.Delegate handler); void WithTags(string tag); }
            public static class ScopedGroup
            {
                public static RouteGroupBuilder MapScopedGroup(this IEndpointRouteBuilder endpoints) { var group = endpoints.MapGroup(""); group.WithTags("a"); return group; }
            }
            public static class AEndpoints
            {
                public static RouteGroupBuilder MapA(this IEndpointRouteBuilder endpoints) { var group = endpoints.MapScopedGroup(); group.MapGet("a", () => 1); return group; }
            }
            public static class BEndpoints
            {
                public static RouteGroupBuilder MapB(this IEndpointRouteBuilder endpoints) { var group = endpoints.MapGroup("b"); group.MapGet("", () => 2); return group; }
            }
            """;
        var report = await AnalyzeChangeAsync(before, before.Replace("WithTags(\"a\")", "WithTags(\"b\")"),
            ("Api", "Api/Startup.cs", "using Core; public class Startup { public void Configure(IEndpointRouteBuilder app) { app.MapGroup(\"/x\").MapA(); app.MapB(); } }"));

        Assert.Equal(["GET /x/a"], RoutesOf(report));
    }

    /// <summary>PAM's library also maps its endpoints for the offline OpenAPI generator: that's no host when an executable maps them.</summary>
    [Fact]
    public async Task MinimalApiRoute_MappedInALibraryAndInAnExecutable_IsTheExecutables()
    {
        const string path = "Core/Changed.cs";
        const string before = """
            namespace Core;
            public interface IEndpointRouteBuilder { void MapGet(string template, System.Delegate handler); }
            public static class Endpoints
            {
                public static int Count() => 1;
                public static void MapPam(this IEndpointRouteBuilder endpoints) => endpoints.MapGet("/rules", () => Count());
                static void AddDataSource(System.Action<IEndpointRouteBuilder> map) { }
                public static void AddOpenApi() => AddDataSource(endpoints => endpoints.MapPam());
            }
            """;
        var solution = TestSolution.Create(("Core", path, before), ("Core", "Core/Mvc.cs", TestSolution.MvcStubs), ("Api", "Api/Program.cs", """
            using Core;
            public static class Program
            {
                static void UseEndpoints(System.Action<IEndpointRouteBuilder> map) { }
                public static void Main() { Endpoints.AddOpenApi(); UseEndpoints(endpoints => endpoints.MapPam()); }
            }
            """));
        var api = solution.Projects.Single(p => p.Name == "Api");
        solution = solution.WithProjectCompilationOptions(api.Id, api.CompilationOptions!.WithOutputKind(OutputKind.ConsoleApplication));
        var analyzer = new ImpactAnalyzer(solution, SolutionLoader.Apply(solution, TestSolution.Root, [new FileVersion(path, before.Replace("=> 1;", "=> 2;"))]), TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync([new(path, path, before, before.Replace("=> 1;", "=> 2;"))], TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.Equal(["GET /rules [Api]"], report.Impacts.SelectMany(i => i.Routes).Select(r => $"{r.Route} [{r.Route.Host}]").Distinct());
    }

    [Fact]
    public async Task GroupMapper_IsTheMinimalApiEntry_NotTheStartupThatCallsIt()
    {
        const string before = "namespace Core; public static class Defaults { public static T WithDefaults<T>(this T group) => group; }";
        var report = await AnalyzeChangeAsync(before, before.Replace("=> group;", "{ return group; }"), ("Api", "Api/Endpoints.cs", """
            using Core;
            public interface IEndpointRouteBuilder { IEndpointRouteBuilder MapGroup(string prefix); }
            public static class PamEndpoints { public static void MapPam(IEndpointRouteBuilder app) => app.MapGroup("/pam").WithDefaults(); }
            public class Startup { public void Configure(IEndpointRouteBuilder app) => PamEndpoints.MapPam(app); }
            """));

        Assert.Equal(["PamEndpoints.MapPam [minimal API]"], Assert.Single(report.Impacts).EntryPoints.Select(e => $"{e.Entry} [{e.Kind}]"));
    }

    [Fact]
    public async Task FileThatIsntCode_ReachesTheExecutablesOfItsProject_ATemplateTheCodeThatNamesIt()
    {
        var solution = TestSolution.Create(
            ("Core", "Core/Mail.cs", """
                namespace Core;
                public static class Mail
                {
                    public static string Welcome() => Read("Auth.WelcomeView");
                    public static string Confirmed() => Read("Confirmed");
                    public static string Lost() => Read("not Gone yet");
                    static string Read(string name) => name;
                }
                """),
            ("Api", "Api/Program.cs", "public static class Program { public static void Main() { } }"),
            ("Api", "Api/C.cs", """
                using Microsoft.AspNetCore.Mvc;
                public class MailController : ControllerBase
                {
                    [HttpPost("welcome")] public string Send() => Core.Mail.Welcome();
                    [HttpPost("confirmed")] public string Confirm() => Core.Mail.Confirmed();
                    [HttpPost("lost")] public string Lose() => Core.Mail.Lost();
                }
                """),
            ("Api", "Api/Mvc.cs", TestSolution.MvcStubs),
            ("Tool", "Tool/Tool.cs", "class Tool { }"));
        var api = solution.Projects.Single(p => p.Name == "Api");
        solution = solution.WithProjectCompilationOptions(api.Id, api.CompilationOptions!.WithOutputKind(OutputKind.ConsoleApplication));
        var analyzer = new ImpactAnalyzer(solution, solution, TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync(
            [.. new[] { "Core/Core.csproj", "Api/appsettings.json", "Tool/data.json", "Core/Templates/Auth/WelcomeView.html.hbs", "Core/Templates/Confirmed.text.hbs", "Core/Templates/Gone.html.hbs", "Directory.Build.props", "util/Directory.Build.props" }
                .Select(path => new FileChange(path, path, null, null))],
            TextWriter.Null,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "Confirmed.text.hbs: POST /confirmed", // a whole string names it
                "Core.csproj: Program.Main",
                "Directory.Build.props: Program.Main", // every project under its folder
                "Directory.Build.props: not C# or SQL, and in no project",
                "Gone.html.hbs: no code names the mail template",
                "WelcomeView.html.hbs: POST /welcome",
                "appsettings.json: Program.Main",
                "data.json: no executable includes its project",
            ],
            report.Impacts.Select(i => $"{i.Change.Display}: {string.Join(", ", [.. i.Routes.Select(r => r.Route.ToString()), .. i.EntryPoints.Select(e => e.Entry)])}{i.Note}")
                .Order(StringComparer.Ordinal));
    }

    const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><Nullable>enable</Nullable></PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Azure.Storage.Blobs" Version="12.1.0" />
          </ItemGroup>
        </Project>
        """;

    const string Props = """
        <Project>
          <PropertyGroup>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <Version>1.0.0</Version>
          </PropertyGroup>
        </Project>
        """;

    const string Lock = """{ "version": 1, "dependencies": { "net10.0": { "Azure.Core": { "type": "Transitive", "resolved": "1.40.0" }, "Core": { "type": "Project" } } } }""";

    /// <summary>
    /// Rules of 2026-12-11: a project file that only adds or removes references, or a lock file that only adds or removes
    /// packages, reaches nothing (#7853, #7976, #8969: half of every suite before); a lock file whose package resolves to
    /// another version reaches its own executable, and a library's reaches nothing. Neither reaches anything when it only
    /// changes which warnings fail the build (#7868), and a <c>Directory.Build.props</c> is the project file of every
    /// project under its folder.
    /// </summary>
    [Theory]
    [InlineData("Core/Core.csproj", Project, "<ItemGroup>", "<ItemGroup>\n    <ProjectReference Include=\"..\\Data\\Data.csproj\" />\n    <!-- data access -->", "only adds or removes references: the code that uses them is traced")]
    [InlineData("Core/Core.csproj", Project, "Version=\"12.1.0\"", "Version=\"12.2.0\"", "Program.Main")]
    [InlineData("Core/Core.csproj", Project, "<Nullable>enable</Nullable>", "<Nullable>disable</Nullable>", "Program.Main")]
    [InlineData("Core/Core.csproj", Project, "<Nullable>enable</Nullable>", "<Nullable>enable</Nullable><NoWarn>CS1591</NoWarn>", "only changes which warnings fail the build or how packages are restored")]
    [InlineData("Directory.Build.props", Props, "</TreatWarningsAsErrors>", "</TreatWarningsAsErrors>\n    <!-- BWA0001 -->\n    <WarningsNotAsErrors>$(WarningsNotAsErrors);BWA0001</WarningsNotAsErrors>", "only changes which warnings fail the build or how packages are restored")]
    [InlineData("Directory.Build.props", Props, "1.0.0", "1.1.0", "Program.Main")]
    [InlineData("Api/packages.lock.json", Lock, "\"Core\":", "\"Azure.Identity\": { \"type\": \"Transitive\", \"resolved\": \"1.2.0\" }, \"Core\":", "only adds or removes packages: the code that uses them is traced")]
    [InlineData("Api/packages.lock.json", Lock, "1.40.0", "1.41.0", "Program.Main")]
    [InlineData("Core/packages.lock.json", Lock, "1.40.0", "1.41.0", "a library's lock file: each executable's own lock file lists the versions it runs")]
    public async Task ProjectOrLockFileChange_ReachesItsExecutables_UnlessItOnlyAddsOrRemovesReferences(string path, string before, string change, string changed, string reached)
    {
        var solution = TestSolution.Create(
            ("Core", "Core/Core.cs", "namespace Core; public static class C { }"),
            ("Api", "Api/Program.cs", "public static class Program { public static void Main() { } }"));
        var api = solution.Projects.Single(p => p.Name == "Api");
        solution = solution.WithProjectCompilationOptions(api.Id, api.CompilationOptions!.WithOutputKind(OutputKind.ConsoleApplication));
        var analyzer = new ImpactAnalyzer(solution, solution, TestSolution.Root, _ => false, maxDepth: 64);
        Assert.Contains(change, before);

        var report = await analyzer.AnalyzeAsync([new FileChange(path, path, before, before.Replace(change, changed))], TextWriter.Null, TestContext.Current.CancellationToken);

        var impact = Assert.Single(report.Impacts);
        Assert.Equal(reached, impact.EntryPoints.Count > 0 ? string.Join(", ", impact.EntryPoints.Select(e => e.Entry)) : impact.Ignored.Single().Reason);
    }

    [Fact]
    public async Task MemberOnlyAViewNames_ReachesTheExecutablesThatRenderTheView()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Admin/Views/Home"));
            File.WriteAllText(Path.Combine(root, "Admin/Views/Home/Index.cshtml"), "<p>@Core.Format.Money(1m)</p> @if (Core.Flags.NewLook == \"\") { } <a asp-action=\"Details\">more</a>");
            const string path = "Core/Format.cs";
            const string before = """
                namespace Core;
                public static class Format { public static string Money(decimal amount) => amount.ToString(); }
                public static class Flags { public const string NewLook = "new-look"; }
                """;
            var after = before.Replace("amount.ToString()", "amount.ToString(\"C\")").Replace("\"new-look\"", "\"new-look-2\"");
            // A view linking to an action doesn't run it: the request does, so the action is its route, not the host.
            const string controllerPath = "Admin/HomeController.cs";
            const string controller = "using Microsoft.AspNetCore.Mvc; public class HomeController : ControllerBase { [HttpGet(\"details\")] public int Details() => 1; }";
            var solution = TestSolution.CreateAt(root, ("Core", path, before), ("Admin", "Admin/Program.cs", "public static class Program { public static void Main() { } }"),
                ("Admin", controllerPath, controller));
            var admin = solution.Projects.Single(p => p.Name == "Admin");
            solution = solution.WithProjectCompilationOptions(admin.Id, admin.CompilationOptions!.WithOutputKind(OutputKind.ConsoleApplication));
            var changedController = controller.Replace("=> 1;", "=> 2;");
            var analyzer = new ImpactAnalyzer(solution, SolutionLoader.Apply(solution, root, [new FileVersion(path, after), new FileVersion(controllerPath, changedController)]),
                root, _ => false, maxDepth: 64);

            var report = await analyzer.AnalyzeAsync([new(path, path, before, after), new(controllerPath, controllerPath, controller, changedController)], TextWriter.Null,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                ["Flags.NewLook: Program.Main [startup, Admin]", "Format.Money: Program.Main [startup, Admin]", "HomeController.Details: GET /details"],
                report.Impacts.Select(i => $"{i.Change.Display}: {string.Join(", ", [.. i.Routes.Select(r => r.Route.ToString()), .. i.EntryPoints.Select(e => $"{e.Entry} [{e.Kind}, {e.Host}]")])}{i.Note}")
                    .Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnloadedMigrationDesignerOrSnapshot_IsIgnored_OtherUnloadedFilesAreNot()
    {
        const string designer = "// <auto-generated />\nusing Microsoft.EntityFrameworkCore.Migrations;\nnamespace Db; partial class AddColumn { void BuildTargetModel() { } }";
        const string snapshot = "// <auto-generated />\nusing Microsoft.EntityFrameworkCore.Infrastructure;\nnamespace Db; partial class ContextModelSnapshot : ModelSnapshot { void BuildModel() { } }";
        var solution = TestSolution.Create(("Api", "Api/Mvc.cs", TestSolution.MvcStubs));
        var analyzer = new ImpactAnalyzer(solution, solution, TestSolution.Root, _ => false, maxDepth: 64);

        var report = await analyzer.AnalyzeAsync(
            [
                new("Db/Migrations/AddColumn.Designer.cs", "Db/Migrations/AddColumn.Designer.cs", designer, designer.Replace("{ }", "{ _ = 1; }")),
                new("Db/Migrations/ContextModelSnapshot.cs", "Db/Migrations/ContextModelSnapshot.cs", snapshot, snapshot.Replace("{ }", "{ _ = 1; }")),
                new("Tools/Gen.cs", "Tools/Gen.cs", "class Gen { void Run() { } }", "class Gen { void Run() { _ = 1; } }"),
            ],
            TextWriter.Null,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            ["AddColumn.BuildTargetModel: ignored EF migration", "ContextModelSnapshot.BuildModel: ignored EF migration", "Gen.Run: untraced not traced: the file isn't in the loaded solution"],
            report.Impacts.Select(i => $"{i.Change.Display}: {(i.Ignored.Count > 0 ? "ignored" : "untraced")} {i.Note}").Order());
    }

    [Fact]
    public async Task FeatureFlagKey_ReachesWhatListsEveryFlag_BesidesTheCodeThatChecksIt()
    {
        const string before = """
            namespace Bitwarden.Server.Sdk.Features
            {
                public interface IFeatureService { System.Collections.Generic.Dictionary<string, object> GetAll(); bool IsEnabled(string key); }
                public class FlagKeyCollectionAttribute : System.Attribute { }
            }
            namespace Core
            {
                [Bitwarden.Server.Sdk.Features.FlagKeyCollection] public static class FeatureFlagKeys { public const string Old = "old"; public const string Other = "other"; }
                public static class Limits { public const int Max = 1; }
            }
            """;
        const string controller = """
            using Bitwarden.Server.Sdk.Features;
            using Microsoft.AspNetCore.Mvc;
            public class ConfigController(IFeatureService features) : ControllerBase
            {
                [HttpGet("config")] public object Get() => features.GetAll();
                [HttpGet("old")] public bool Old() => features.IsEnabled(Core.FeatureFlagKeys.Old);
                [HttpGet("max")] public int Max() => Core.Limits.Max;
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("\"old\"", "\"pm-1-old\"").Replace("Max = 1", "Max = 2"), ("Api", "Api/C.cs", controller));

        Assert.Equal(["GET /config", "GET /old"], report.Impacts.Single(i => i.Change.Display == "FeatureFlagKeys.Old").Routes.Select(r => r.Route.ToString()).Order());
        Assert.Equal(["GET /max"], report.Impacts.Single(i => i.Change.Display == "Limits.Max").Routes.Select(r => r.Route.ToString()));
    }

    [Fact]
    public async Task AConstant_ReachesCodeListingItsTypesFieldsByReflection_NotOtherTypeofs()
    {
        const string before = """
            using System.Linq;
            using System.Reflection;
            namespace Core;
            public static class FeatureFlagKeys
            {
                public const string Old = "old";
                public static string[] GetAllKeys() =>
                    typeof(FeatureFlagKeys).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetRawConstantValue()!).ToArray();
            }
            public static class Limits
            {
                public const int Max = 1;
                public static string Name() => typeof(Limits).Name;
            }
            """;
        const string controller = """
            using Microsoft.AspNetCore.Mvc;
            public class ConfigController : ControllerBase
            {
                [HttpGet("config")] public string[] Get() => Core.FeatureFlagKeys.GetAllKeys();
                [HttpGet("limits")] public string Limits() => Core.Limits.Name();
            }
            """;

        var report = await AnalyzeChangeAsync(before, before.Replace("""public const string Old = "old";""", """public const string Old = "old"; public const string New = "new";""").Replace("Max = 1", "Max = 2"),
            ("Api", "Api/C.cs", controller));

        var added = report.Impacts.Single(i => i.Change.Display == "FeatureFlagKeys.New");
        Assert.Equal(["GET /config"], added.Routes.Select(r => r.Route.ToString()));
        Assert.Contains(Methodologies.Get<ReflectedFieldsStep>(), added.Routes.Single().Needs.Each);
        Assert.Empty(report.Impacts.Single(i => i.Change.Display == "Limits.Max").Routes);
    }
}
