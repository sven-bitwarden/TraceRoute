using TraceRoute.Endpoints;
using TraceRoute.Tracing;

namespace TraceRoute.Analysis;

/// <param name="Action">"Controller.Action".</param>
/// <param name="Chain">Display names from the action down to the changed member.</param>
/// <param name="Needs">The rules every path to it takes (see <see cref="Hit.Needs"/>).</param>
/// <param name="Uses">The rules any path to it takes.</param>
public sealed record RouteHit(Route Route, string Action, IReadOnlyList<string> Chain, Rules Needs = default, Rules Uses = default);

/// <param name="Entry">"Class.Member" of the entry point.</param>
/// <param name="Kind">What sort of entry point it is, e.g. "Quartz job" (see <see cref="EntryPoint.Kind"/>).</param>
/// <param name="Host">The project that declares the entry point.</param>
/// <param name="Chain">Display names from the entry point down to the changed member.</param>
/// <param name="Needs">The rules every path to it takes (see <see cref="Hit.Needs"/>).</param>
/// <param name="Uses">The rules any path to it takes.</param>
public sealed record EntryHit(string Entry, string Kind, string Host, IReadOnlyList<string> Chain, Rules Needs = default, Rules Uses = default);

/// <param name="Reason">Why the trace ends here, e.g. "nothing calls it" or "named in a Razor view".</param>
/// <param name="Members">Where it ends, by display name; empty when it's the changed member itself.</param>
public sealed record Finding(string Reason, IReadOnlyList<string> Members)
{
    /// <summary>One line; more than five members are cut, the record keeps them all.</summary>
    public override string ToString() => Members.Count switch
    {
        0 => Reason,
        <= 5 => $"{Reason}: {string.Join(", ", Members)}",
        _ => $"{Reason}: {string.Join(", ", Members.Take(5))} and {Members.Count - 5} more",
    };
}

/// <param name="File">The repo-relative path of the changed file.</param>
/// <param name="Routes">Empty when the change couldn't be traced to any route.</param>
/// <param name="EntryPoints">Entry points other than controller actions that reach the change.</param>
/// <param name="Untraced">Where the trace ran out without knowing what reaches the change: gaps a test selection must widen for.</param>
/// <param name="Ignored">Where it ran out because the code can't run in production (dead code, migrations).</param>
/// <param name="FilteredOutRoutes">
/// With <c>--show-filtered-out</c>: routes only steps a narrowing filtered out reach, their <see cref="RouteHit.Needs"/>
/// and <see cref="RouteHit.Uses"/> including those narrowings; null without it.
/// </param>
/// <param name="FilteredOutEntryPoints">Likewise for entry points.</param>
public sealed record Impact(
    MemberChange Change,
    string File,
    IReadOnlyList<RouteHit> Routes,
    IReadOnlyList<EntryHit> EntryPoints,
    IReadOnlyList<Finding> Untraced,
    IReadOnlyList<Finding> Ignored,
    IReadOnlyList<RouteHit>? FilteredOutRoutes = null,
    IReadOnlyList<EntryHit>? FilteredOutEntryPoints = null)
{
    /// <summary>Why the walk found less than it might have, in one line; null when every path ended at a route or entry point.</summary>
    public string? Note => Untraced.Concat(Ignored).Select(f => f.ToString()).ToList() is { Count: > 0 } notes ? string.Join("; ", notes) : null;

    /// <summary>Whether the change reaches any route or entry point.</summary>
    public bool Reached => Routes.Count > 0 || EntryPoints.Count > 0;

    public static Impact NotTraced(MemberChange change, string file, string reason) => new(change, file, [], [], [new(reason, [])], []);

    public static Impact IgnoredBecause(MemberChange change, string file, string reason) => new(change, file, [], [], [], [new(reason, [])]);
}

/// <param name="OutOfScope">Changed members in files that <see cref="ImpactAnalyzer"/> was told to skip (test projects and Aspire app hosts, by default).</param>
public sealed record ImpactReport(IReadOnlyList<Impact> Impacts, int OutOfScope)
{
    /// <summary>Reached routes the change deletes: reported, but a test of one has nothing left to call.</summary>
    public IReadOnlySet<Route> Deleted { get; init; } = new HashSet<Route>();

    /// <summary>Every route hit with its change, grouped by route and ordered by host, template, verb.</summary>
    public IEnumerable<IGrouping<Route, (MemberChange Change, RouteHit Hit)>> ByRoute() => Impacts
        .SelectMany(impact => impact.Routes.Select(hit => (impact.Change, Hit: hit)))
        .GroupBy(x => x.Hit.Route)
        .OrderBy(g => g.Key.Host, StringComparer.Ordinal)
        .ThenBy(g => g.Key.Template, StringComparer.Ordinal)
        .ThenBy(g => g.Key.Verb, StringComparer.Ordinal);

    /// <summary>Every entry-point hit with its change, grouped by entry point and ordered by host, kind, name.</summary>
    public IEnumerable<IGrouping<(string Entry, string Kind, string Host), (MemberChange Change, EntryHit Hit)>> ByEntry() => Impacts
        .SelectMany(impact => impact.EntryPoints.Select(hit => (impact.Change, Hit: hit)))
        .GroupBy(x => (x.Hit.Entry, x.Hit.Kind, x.Hit.Host))
        .OrderBy(g => g.Key.Host, StringComparer.Ordinal)
        .ThenBy(g => g.Key.Kind, StringComparer.Ordinal)
        .ThenBy(g => g.Key.Entry, StringComparer.Ordinal);
}
