using System.Text.Json;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;
using TraceRoute.Output;
using TraceRoute.Tracing;

namespace TraceRoute.Tests;

public class JsonReportTests
{
    static MemberChange Change(string display) => new(ChangeKind.Modified, display, null, null);

    static RouteHit Hit(string verb, string template, string action, string[]? needs = null, string[]? uses = null) =>
        new(new Route(verb, template, "Api"), action, [], Of(needs ?? []), Of(uses ?? needs ?? []));

    static Rules Of(string[] ids) => Rules.Of(ids.Select(id => Methodologies.Find(id)!));

    static Impact Traced(string display, string file, RouteHit[] routes, EntryHit[]? entries = null, Finding[]? untraced = null, Finding[]? ignored = null) =>
        new(Change(display), file, routes, entries ?? [], untraced ?? [], ignored ?? []);

    static JsonElement Write(ImpactReport report, params Remark[] untraced)
    {
        var output = new StringWriter();
        JsonReport.Write(report, untraced, [new Remark("documentation", "README.md")], output);
        return JsonDocument.Parse(output.ToString()).RootElement;
    }

    [Fact]
    public void Endpoints_GroupEveryActionAndChangeBehindTheRoute_NeedingWhatEveryPathNeeds()
    {
        var report = new ImpactReport(
            [
                Traced("Command.Run", "Core/Command.cs", [Hit("PUT", "/items/{id}", "ItemsController.Put", ["Call", "Serializer"]), Hit("POST", "/items", "ItemsController.Post", ["Call"])]),
                Traced("Command.Check", "Core/Command.cs", [Hit("PUT", "/items/{id}", "ItemsController.Put", ["Call"], ["Call", "Dispatch"]), Hit("PUT", "/items/{id}", "LegacyController.Put", ["Call"])]),
            ],
            0);

        var json = Write(report);

        Assert.Equal(
            """[{"host":"Api","verb":"POST","template":"/items","actions":["ItemsController.Post"],"changes":["Command.Run"],"needs":["Call"],"uses":["Call"]},"""
            + """{"host":"Api","verb":"PUT","template":"/items/{id}","actions":["ItemsController.Put","LegacyController.Put"],"changes":["Command.Check","Command.Run"],"""
            + """ "needs":["Call"],"uses":["Serializer","Dispatch","Call"]}]""".TrimStart(),
            JsonSerializer.Serialize(json.GetProperty("endpoints")));
        Assert.Equal(0, json.GetProperty("untraced").GetArrayLength());
    }

    [Fact]
    public void DeletedEndpoints_AreMarked_SoTheirTestsArentRun()
    {
        var report = new ImpactReport([Traced("ItemsController.Old", "Api/ItemsController.cs", [Hit("GET", "/old", "ItemsController.Old"), Hit("GET", "/items", "ItemsController.Get")])], 0)
        {
            Deleted = new HashSet<Route> { new("GET", "/old", "Api") },
        };

        var endpoints = Write(report).GetProperty("endpoints").EnumerateArray().ToList();

        Assert.Equal(["/items: False", "/old: True"], endpoints.Select(e => $"{e.GetProperty("template")}: {e.TryGetProperty("deleted", out var deleted) && deleted.GetBoolean()}"));
    }

    [Fact]
    public void FilteredOut_ListsWhatOnlyNarrowedStepsReach_ByTheNarrowingThatRemovedThem_AndOnlyWhenAsked()
    {
        var impact = Traced("Query.Run", "Core/Query.cs", [Hit("GET", "/cipher", "QueriesController.Cipher", ["Call"])]) with
        {
            FilteredOutRoutes =
            [
                Hit("GET", "/count", "QueriesController.Count", ["Call", "ParameterNarrowing"]),
                Hit("GET", "/cipher", "QueriesController.Cipher", ["Call", "ReceiverNarrowing"]), // another start reaches it: not filtered out
            ],
            FilteredOutEntryPoints = [],
        };

        var json = Write(new ImpactReport([impact], 0));

        Assert.Equal(
            """{"endpoints":[{"host":"Api","verb":"GET","template":"/count","actions":["QueriesController.Count"],"changes":["Query.Run"],"""
            + """ "needs":["Call","ParameterNarrowing"],"uses":["Call","ParameterNarrowing"],"filteredOutBy":["ParameterNarrowing"]}],"entryPoints":[]}""".Replace(" \"", "\""),
            JsonSerializer.Serialize(json.GetProperty("filteredOut")));
        Assert.False(json.GetProperty("endpoints")[0].TryGetProperty("filteredOutBy", out _));
        Assert.False(Write(new ImpactReport([impact with { FilteredOutRoutes = null, FilteredOutEntryPoints = null }], 0)).TryGetProperty("filteredOut", out _));
    }

    [Fact]
    public void StartupIsHostWide_OtherEntryPointsAreListedApart()
    {
        var report = new ImpactReport(
            [
                Traced("Registrations.Add", "Core/Registrations.cs", [], [new EntryHit("Startup.ConfigureServices", "startup", "Admin", [])]),
                Traced("Notifier.Notify", "Core/Notifier.cs", [], [new EntryHit("NightlyJob.Execute", "Quartz job", "Jobs", [])]),
            ],
            0);

        var json = Write(report);

        Assert.Equal(
            """[{"host":"Admin","kind":"startup","name":"Startup.ConfigureServices","changes":["Registrations.Add"],"needs":[],"uses":[]}]""",
            JsonSerializer.Serialize(json.GetProperty("hosts")));
        Assert.Equal(
            """[{"host":"Jobs","kind":"Quartz job","name":"NightlyJob.Execute","changes":["Notifier.Notify"],"needs":[],"uses":[]}]""",
            JsonSerializer.Serialize(json.GetProperty("entryPoints")));
    }

    [Fact]
    public void UntracedAndIgnored_ListEveryFindingOnce()
    {
        var report = new ImpactReport(
            [
                Traced("Command..ctor", "Core/Command.cs", [], untraced: [new("no callers in code", [])]),
                Traced("Command..ctor", "Core/Command.cs", [], untraced: [new("no callers in code", [])]), // an overload
                Traced("Command.Run", "Core/Command.cs", [Hit("PUT", "/items/{id}", "ItemsController.Put")],
                    untraced: [new("named in a Razor view", ["Home.Index", "Worker.Loop"]), new("cut off at the maximum depth", [])],
                    ignored: [new("nothing calls it", ["Command.Unused"])]),
            ],
            0);

        var json = Write(report, new Remark("not C# or SQL", "src/Sql/dbo/Item_Update.sql"), new Remark("project failed to load: AppHost.csproj"));

        Assert.Equal(
            """[{"reason":"project failed to load: AppHost.csproj"},"""
            + """{"reason":"no callers in code","file":"Core/Command.cs","member":"Command..ctor"},"""
            + """{"reason":"cut off at the maximum depth","file":"Core/Command.cs","member":"Command.Run"},"""
            + """{"reason":"named in a Razor view","file":"Core/Command.cs","member":"Command.Run","stopsAt":["Home.Index","Worker.Loop"]},"""
            + """{"reason":"not C# or SQL","file":"src/Sql/dbo/Item_Update.sql"}]""",
            JsonSerializer.Serialize(json.GetProperty("untraced")));
        Assert.Equal(
            """[{"reason":"nothing calls it","file":"Core/Command.cs","member":"Command.Run","stopsAt":["Command.Unused"]},"""
            + """{"reason":"documentation","file":"README.md"}]""",
            JsonSerializer.Serialize(json.GetProperty("ignored")));
    }

    [Fact]
    public void NothingChanged_IsAnEmptyResultWithItsVersion()
    {
        var json = Write(new ImpactReport([], 0));

        Assert.Equal(
            """{"version":1,"endpoints":[],"hosts":[],"entryPoints":[],"untraced":[],"ignored":[{"reason":"documentation","file":"README.md"}]}""",
            JsonSerializer.Serialize(json));
    }
}
