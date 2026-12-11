using TraceRoute.Analysis;
using TraceRoute.Tracing;

namespace TraceRoute.Output;

/// <summary>
/// Routed changes grouped by route, then controller action, then the changed member; then other entry points; then
/// changes that reach neither:
/// <code>
/// PUT /organizations/{orgId}/users/{id}/restore  [Api]
///   OrganizationUsersController.RestoreAsync
///     --> RestoreOrganizationUserCommand.RestoreUserAsync
///
/// Other entry points
///   EmergencyAccessNotificationJob.ExecuteJobAsync  [Quartz job, Api]
///     --> EmergencyAccessService.SendNotificationsAsync
///
/// Unknown
///   SomeService.UnusedAsync
/// </code>
/// With <c>verbose</c>, changed members show their kind and call chain, Unknown lines say why, and a "Dead ends"
/// section lists routed changes whose walk also ran into callers that nothing calls.
/// </summary>
public static class Report
{
    /// <summary>With <c>-v</c>, the rules every path to the route takes, and those only some take.</summary>
    static void WriteRules(IEnumerable<(Rules Needs, Rules Uses)> hits, TextWriter output, bool verbose, string indent)
    {
        if (!verbose)
        {
            return;
        }
        var all = hits.ToList();
        var needs = all.Aggregate(Rules.All, (rules, hit) => rules.And(hit.Needs));
        var some = new Rules(all.Aggregate(default(Rules), (rules, hit) => rules.Or(hit.Uses)).Bits & ~needs.Bits);
        output.WriteLine($"{indent}rules: {(needs.Bits == 0 ? "-" : needs)}{(some.Bits == 0 ? "" : $"; on some paths: {some}")}");
    }

    public static void Write(ImpactReport report, TextWriter output, bool verbose)
    {
        if (report.Impacts.Count == 0)
        {
            output.WriteLine("No changed C# or SQL to trace.");
            return;
        }

        foreach (var route in report.ByRoute())
        {
            output.WriteLine($"{route.Key.Verb} {route.Key.Template}  [{route.Key.Host}]{(report.Deleted.Contains(route.Key) ? "  (deleted: nothing to test)" : "")}");
            WriteRules(route.Select(x => (x.Hit.Needs, x.Hit.Uses)), output, verbose, indent: "  ");
            foreach (var action in route.GroupBy(x => x.Hit.Action).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                output.WriteLine($"  {action.Key}");
                WriteChanges(action.Select(x => (x.Change, x.Hit.Chain)), output, verbose);
            }
            output.WriteLine();
        }

        var byEntry = report.ByEntry().ToList();
        if (byEntry.Count > 0)
        {
            output.WriteLine("Other entry points");
            foreach (var entry in byEntry)
            {
                output.WriteLine($"  {entry.Key.Entry}  [{entry.Key.Kind}, {entry.Key.Host}]");
                WriteRules(entry.Select(x => (x.Hit.Needs, x.Hit.Uses)), output, verbose, indent: "    ");
                WriteChanges(entry.Select(x => (x.Change, x.Hit.Chain)), output, verbose, indent: "  ");
            }
            output.WriteLine();
        }

        var unknown = report.Impacts
            .Where(impact => !impact.Reached)
            .Select(impact => verbose && impact.Note is { } note ? $"{Label(impact.Change, verbose)}  ({note})" : Label(impact.Change, verbose))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (unknown.Count > 0)
        {
            output.WriteLine("Unknown");
            foreach (var member in unknown)
            {
                output.WriteLine($"  {member}");
            }
        }

        var deadEnds = report.Impacts
            .Where(impact => impact.Reached && impact.Note is not null)
            .Select(impact => $"{Label(impact.Change, verbose)}  ({impact.Note})")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (verbose && deadEnds.Count > 0)
        {
            output.WriteLine(unknown.Count > 0 ? "\nDead ends" : "Dead ends");
            foreach (var member in deadEnds)
            {
                output.WriteLine($"  {member}");
            }
        }
    }

    static void WriteChanges(IEnumerable<(MemberChange Change, IReadOnlyList<string> Chain)> changes, TextWriter output, bool verbose, string indent = "")
    {
        foreach (var (change, chain) in changes.DistinctBy(x => Label(x.Change, verbose)).OrderBy(x => Label(x.Change, verbose), StringComparer.Ordinal))
        {
            output.WriteLine($"{indent}    --> {Label(change, verbose)}");
            if (verbose)
            {
                output.WriteLine($"{indent}          via {string.Join(" -> ", chain)}");
            }
        }
    }

    static string Label(MemberChange change, bool verbose) =>
        verbose ? $"{change.Display} ({change.Kind.ToString().ToLowerInvariant()})" : change.Display;
}
