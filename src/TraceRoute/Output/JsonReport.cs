using System.Text.Json;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;
using TraceRoute.Tracing;

namespace TraceRoute.Output;

/// <summary>
/// An entry in <c>untraced</c> (something the tool couldn't account for, so a caller selecting tests should widen its
/// selection) or <c>ignored</c> (where a trace ended in code that can't run in production).
/// </summary>
/// <param name="Reason">Why, e.g. "not C# or SQL", "project failed to load: ...", "nothing calls it".</param>
/// <param name="File">The repo-relative changed file, when there is one.</param>
/// <param name="Member">The changed member ("Class.Member"), when there is one.</param>
/// <param name="StopsAt">The members where the trace ran out, when it isn't the changed member itself: all of them.</param>
public sealed record Remark(string Reason, string? File = null, string? Member = null, IReadOnlyList<string>? StopsAt = null);

/// <summary>
/// The machine-readable result, the contract for CI. Sections:
/// <list type="bullet">
/// <item><c>endpoints</c>: routes that can reach a change, with the actions and changed members behind them, and the
/// methodologies (see <see cref="TraceMethodology"/>) every path to it needs and any path uses: what found it.
/// <c>deleted: true</c> marks one the change deletes: there's nothing left to test.</item>
/// <item><c>hosts</c>: entry points that affect every request to their host (startup), so the host's whole suite applies.</item>
/// <item><c>entryPoints</c>: other entry points that reach a change (jobs, hubs, IdentityServer, minimal-API mappers).</item>
/// <item><c>untraced</c>: changes the tool couldn't follow to an end. Non-empty means the selection is incomplete.</item>
/// <item><c>ignored</c>: where traces ended in code that can't run in production (dead code, EF migrations), with why.
/// Not gaps; listed so a reviewer can check the call.</item>
/// <item><c>filteredOut</c>, only with <c>--show-filtered-out</c>: endpoints and entry points that only steps a narrowing
/// removed reach, each with the narrowings that removed them (<c>filteredOutBy</c>: those every path passes, else those
/// any path passes). Not part of the selection: it shows what each narrowing takes away.</item>
/// </list>
/// </summary>
public static class JsonReport
{
    const int Version = 1;

    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="untraced">Gaps found outside the analysis: skipped files, unreadable files, load failures.</param>
    /// <param name="ignored">Changes outside the analysis that can't affect an endpoint, such as documentation.</param>
    /// <param name="sdk">With <c>--sdk</c>: the SDK exports calling the endpoints, under <c>sdk</c> (see <see cref="SdkOutput"/>).</param>
    public static void Write(ImpactReport report, IEnumerable<Remark> untraced, IEnumerable<Remark> ignored, TextWriter output, Sdk.SdkReport? sdk = null)
    {
        var endpoints = report.ByRoute()
            .Select(g => new Endpoint(g.Key.Host, g.Key.Verb, g.Key.Template, Sorted(g.Select(x => x.Hit.Action)), Sorted(g.Select(x => x.Change.Display)),
                Needs(g.Select(x => x.Hit.Needs)), Uses(g.Select(x => x.Hit.Uses)), Deleted: report.Deleted.Contains(g.Key) ? true : null))
            .ToList();

        var entries = report.ByEntry()
            .Select(g => new Entry(g.Key.Host, g.Key.Kind, g.Key.Entry, Sorted(g.Select(x => x.Change.Display)),
                Needs(g.Select(x => x.Hit.Needs)), Uses(g.Select(x => x.Hit.Uses))))
            .ToList();

        FilteredOut? filteredOut = null;
        if (report.Impacts.Any(i => i.FilteredOutRoutes is not null))
        {
            var reached = endpoints.Select(e => (e.Host, e.Verb, e.Template)).ToHashSet();
            var reachedEntries = entries.Select(e => (e.Host, e.Kind, e.Name)).ToHashSet();
            filteredOut = new FilteredOut(
                [.. report.Impacts.SelectMany(i => (i.FilteredOutRoutes ?? []).Select(hit => (i.Change, Hit: hit)))
                    .GroupBy(x => x.Hit.Route)
                    .Where(g => !reached.Contains((g.Key.Host, g.Key.Verb, g.Key.Template)))
                    .OrderBy(g => g.Key.Host, StringComparer.Ordinal).ThenBy(g => g.Key.Template, StringComparer.Ordinal).ThenBy(g => g.Key.Verb, StringComparer.Ordinal)
                    .Select(g => new Endpoint(g.Key.Host, g.Key.Verb, g.Key.Template, Sorted(g.Select(x => x.Hit.Action)), Sorted(g.Select(x => x.Change.Display)),
                        Needs(g.Select(x => x.Hit.Needs)), Uses(g.Select(x => x.Hit.Uses)), FilteredOutBy(g.Select(x => (x.Hit.Needs, x.Hit.Uses)))))],
                [.. report.Impacts.SelectMany(i => (i.FilteredOutEntryPoints ?? []).Select(hit => (i.Change, Hit: hit)))
                    .GroupBy(x => (x.Hit.Host, x.Hit.Kind, x.Hit.Entry))
                    .Where(g => !reachedEntries.Contains(g.Key))
                    .OrderBy(g => g.Key.Host, StringComparer.Ordinal).ThenBy(g => g.Key.Kind, StringComparer.Ordinal).ThenBy(g => g.Key.Entry, StringComparer.Ordinal)
                    .Select(g => new Entry(g.Key.Host, g.Key.Kind, g.Key.Entry, Sorted(g.Select(x => x.Change.Display)),
                        Needs(g.Select(x => x.Hit.Needs)), Uses(g.Select(x => x.Hit.Uses)), FilteredOutBy(g.Select(x => (x.Hit.Needs, x.Hit.Uses)))))]);
        }

        output.WriteLine(JsonSerializer.Serialize(
            new Result(
                Version,
                endpoints,
                [.. entries.Where(e => e.Kind == EntryPoint.Startup)],
                [.. entries.Where(e => e.Kind != EntryPoint.Startup)],
                DedupedAndSorted(untraced.Concat(report.Impacts.SelectMany(i => Remarks(i, i.Untraced)))),
                DedupedAndSorted(ignored.Concat(report.Impacts.SelectMany(i => Remarks(i, i.Ignored)))),
                sdk is null ? null : SdkOutput.Json(sdk),
                filteredOut),
            Options));
    }

    static IEnumerable<Remark> Remarks(Impact impact, IReadOnlyList<Finding> findings) =>
        findings.Select(f => new Remark(f.Reason, impact.File, impact.Change.Display, f.Members.Count > 0 ? f.Members : null));

    static List<Remark> DedupedAndSorted(IEnumerable<Remark> items) =>
    [
        .. items.DistinctBy(u => (u.Reason, u.File, u.Member, string.Join('\n', u.StopsAt ?? [])))
            .OrderBy(u => u.File, StringComparer.Ordinal)
            .ThenBy(u => u.Member, StringComparer.Ordinal)
            .ThenBy(u => u.Reason, StringComparer.Ordinal),
    ];

    static List<string> Sorted(IEnumerable<string> items) => [.. items.Distinct().Order(StringComparer.Ordinal)];

    /// <summary>What every hit needs: a rule one change's path doesn't take isn't needed for the route.</summary>
    internal static List<string> Needs(IEnumerable<Rules> hits) => [.. hits.Aggregate(Rules.All, (all, hit) => all.And(hit)).Each.Select(r => r.ToString())];

    internal static List<string> Uses(IEnumerable<Rules> hits) => [.. hits.Aggregate(default(Rules), (any, hit) => any.Or(hit)).Each.Select(r => r.ToString())];

    /// <summary>The narrowings every hit's paths pass, or when no one is common to all, those any path passes.</summary>
    static List<string> FilteredOutBy(IEnumerable<(Rules Needs, Rules Uses)> hits)
    {
        var all = hits.ToList();
        var narrowings = Rules.Of(Methodologies.Narrowings);
        var needed = all.Aggregate(Rules.All, (rules, hit) => rules.And(hit.Needs)).And(narrowings);
        return [.. (needed.Bits != 0 ? needed : all.Aggregate(default(Rules), (rules, hit) => rules.Or(hit.Uses)).And(narrowings)).Each.Select(r => r.ToString())];
    }

    sealed record Result(
        int Version, List<Endpoint> Endpoints, List<Entry> Hosts, List<Entry> EntryPoints, List<Remark> Untraced, List<Remark> Ignored, object? Sdk, FilteredOut? FilteredOut);

    sealed record FilteredOut(List<Endpoint> Endpoints, List<Entry> EntryPoints);

    /// <param name="Deleted">True when the change deletes the endpoint: reported, but its tests have nothing left to call.</param>
    sealed record Endpoint(
        string Host, string Verb, string Template, List<string> Actions, List<string> Changes, List<string> Needs, List<string> Uses, List<string>? FilteredOutBy = null, bool? Deleted = null);

    sealed record Entry(string Host, string Kind, string Name, List<string> Changes, List<string> Needs, List<string> Uses, List<string>? FilteredOutBy = null);
}
