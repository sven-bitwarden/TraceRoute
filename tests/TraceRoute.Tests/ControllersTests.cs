using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tests;

public class ControllersTests
{
    static async Task<IReadOnlyList<string>> RoutesAsync(string controllers, string type, string method)
    {
        var solution = TestSolution.Create(("Api", "Api/C.cs", controllers), ("Api", "Api/Mvc.cs", TestSolution.MvcStubs));
        var compilation = (await solution.Projects.Single().GetCompilationAsync(TestContext.Current.CancellationToken))!;
        var controller = compilation.GetTypeByMetadataName(type)!;
        var action = Symbols.SelfAndBases(controller).SelectMany(t => t.GetMembers(method)).OfType<IMethodSymbol>().Single();

        Assert.True(Controllers.IsAction(action));
        return [.. Controllers.RoutesFor(controller, action, "Api").Select(r => r.ToString()).Order()];
    }

    [Fact]
    public async Task All_ListsEveryConcreteControllersRoutes_InheritedActionsUnderEachSubclass()
    {
        var solution = TestSolution.Create(
            ("Api", "Api/C.cs", """
                using Microsoft.AspNetCore.Mvc;
                public abstract class ItemsController : ControllerBase { [HttpGet("{id}")] public void Get() { } }
                [Route("ciphers")] public class CiphersController : ItemsController { [HttpPost("")] public void Post() { } public static void Helper() { } }
                [Route("sends")] public class SendsController : ItemsController { }
                """),
            ("Api", "Api/Mvc.cs", TestSolution.MvcStubs),
            ("Admin", "Admin/C.cs", "using Microsoft.AspNetCore.Mvc; public class HomeController : ControllerBase { public void Index() { } }"));

        var routes = await Controllers.AllAsync(solution, null, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["ANY /Home/Index  [Admin]", "POST /ciphers  [Api]", "GET /ciphers/{id}  [Api]", "GET /sends/{id}  [Api]"],
            routes.Select(r => $"{r}  [{r.Host}]"));
    }

    [Fact]
    public async Task Tokens_AreExpanded_AndAsyncSuffixDropped() =>
        Assert.Equal(
            ["POST /api/Widgets/Create"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                [Route("api/[controller]")]
                public class WidgetsController : ControllerBase { [HttpPost("[action]")] public void CreateAsync() { } }
                """, "WidgetsController", "CreateAsync"));

    [Fact]
    public async Task AbsoluteActionTemplate_IgnoresControllerTemplate() =>
        Assert.Equal(
            ["GET /health"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                [Route("api/widgets")]
                public class WidgetsController : ControllerBase { [HttpGet("~/health")] public void Health() { } }
                """, "WidgetsController", "Health"));

    [Fact]
    public async Task RouteAttributeWithBareVerb_CombinesThem() =>
        Assert.Equal(
            ["PUT /widgets/{id}"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                [Route("widgets")]
                public class WidgetsController : ControllerBase { [HttpPut, Route("{id}")] public void Put() { } }
                """, "WidgetsController", "Put"));

    [Fact]
    public async Task InheritedControllerRoute_IsUsed() =>
        Assert.Equal(
            ["GET /admin/Users/List"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                [Route("admin/[controller]")]
                public abstract class AdminController : ControllerBase { }
                public class UsersController : AdminController { [HttpGet("[action]")] public void List() { } }
                """, "UsersController", "List"));

    [Fact]
    public async Task NoAttributes_FallsBackToConventionalRouting() =>
        Assert.Equal(
            ["ANY /Home/Index"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                public class HomeController : ControllerBase { public void Index() { } }
                """, "HomeController", "Index"));

    [Fact]
    public async Task BareVerbsWithoutAnyTemplate_UseConventionalRouting() =>
        Assert.Equal(
            ["GET /Providers/Edit", "POST /Providers/Edit"],
            await RoutesAsync("""
                using Microsoft.AspNetCore.Mvc;
                public class ProvidersController : ControllerBase { [HttpGet, HttpPost] public void EditAsync() { } }
                """, "ProvidersController", "EditAsync"));

    [Fact]
    public async Task ActionsOn_AController_AreItsOwn_ItsSubclasses_AndThoseItInheritsFromTheSolution()
    {
        // MVC from a compiled assembly, as in a real solution: ControllerBase's public methods aren't actions.
        var mvc = CSharpCompilation.Create("Mvc", [CSharpSyntaxTree.ParseText(TestSolution.MvcStubs.Replace("public abstract class ControllerBase { }", "public abstract class ControllerBase { public void Dispose() { } }"), cancellationToken: TestContext.Current.CancellationToken)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(mvc.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        var solution = TestSolution.Create(("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public abstract class ItemsBase : ControllerBase { [HttpGet] public void Get() { } }
            public class ItemsController : ItemsBase { [HttpPost] public void Post() { } }
            public class MoreItemsController : ItemsController { [HttpPut] public void Put() { } }
            public class OtherController : ItemsBase { [HttpPatch] public void Patch() { } }
            """));
        var project = solution.Projects.Single();
        solution = solution.AddMetadataReference(project.Id, MetadataReference.CreateFromImage(image.ToArray()));
        var compilation = (await solution.GetProject(project.Id)!.GetCompilationAsync(TestContext.Current.CancellationToken))!;

        var actions = await Controllers.ActionsOnAsync(compilation.GetTypeByMetadataName("ItemsController")!, solution, TestContext.Current.CancellationToken);

        Assert.Equal(["Get", "Post", "Put"], actions.Select(a => a.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NonAction_IsNotAnAction_NorAnOverrideOfOne()
    {
        var solution = TestSolution.Create(("Api", "Api/C.cs", """
            using Microsoft.AspNetCore.Mvc;
            public abstract class Controller : ControllerBase { [NonAction] public virtual void OnActionExecuting(object context) { } }
            public class HomeController : Controller
            {
                [NonAction] public void Helper() { }
                public override void OnActionExecuting(object context) { }
            }
            """), ("Api", "Api/Mvc.cs", TestSolution.MvcStubs));
        var compilation = (await solution.Projects.Single().GetCompilationAsync(TestContext.Current.CancellationToken))!;
        var home = compilation.GetTypeByMetadataName("HomeController")!;

        Assert.False(Controllers.IsAction(home.GetMembers("Helper").Single()));
        Assert.False(Controllers.IsAction(home.GetMembers("OnActionExecuting").Single()));
    }
}
