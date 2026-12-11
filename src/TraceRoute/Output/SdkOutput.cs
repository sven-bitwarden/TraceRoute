using System.Text.Json;
using TraceRoute.Sdk;

namespace TraceRoute.Output;

/// <summary>
/// The SDK trace's results. JSON sections: <c>exports</c> (binding, name, the changes or routes behind it, and the
/// methodologies every path to it needs and any path uses, as in <see cref="JsonReport"/>),
/// <c>hosts</c> (bindings whose every export is affected), <c>entryPoints</c> (binaries' <c>main</c>s), and
/// <c>untraced</c>/<c>ignored</c> as in <see cref="JsonReport"/>.
/// </summary>
public static class SdkOutput
{
    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static object Json(SdkReport report) => new Result(
        1,
        [.. report.Hits.GroupBy(h => h.Export).OrderBy(g => g.Key.Binding).ThenBy(g => g.Key.Name, StringComparer.Ordinal)
            .Select(g => new ExportJson(g.Key.Binding, g.Key.Name, Sorted(g.Select(h => h.Change)), JsonReport.Needs(g.Select(h => h.Needs)), JsonReport.Uses(g.Select(h => h.Uses))))],
        [.. report.Hosts],
        [.. report.Entries.GroupBy(e => (e.Name, e.Kind)).Select(g => new EntryJson(g.Key.Name, g.Key.Kind, Sorted(g.Select(e => e.Change)), JsonReport.Needs(g.Select(e => e.Needs)), JsonReport.Uses(g.Select(e => e.Uses))))],
        [.. report.Untraced.Distinct()],
        [.. report.Ignored.Distinct()]);

    public static void WriteJson(SdkReport report, TextWriter output) => output.WriteLine(JsonSerializer.Serialize(Json(report), Options));

    public static void WriteText(SdkReport report, TextWriter output, bool verbose)
    {
        foreach (var binding in report.Hosts) output.WriteLine($"*  [{binding}]  every export");
        foreach (var export in report.Hits.GroupBy(h => h.Export).OrderBy(g => g.Key.Binding).ThenBy(g => g.Key.Name, StringComparer.Ordinal))
        {
            output.WriteLine(export.Key);
            foreach (var hit in export.DistinctBy(h => h.Change).OrderBy(h => h.Change, StringComparer.Ordinal))
            {
                output.WriteLine(verbose && hit.Chain.Count > 1 ? $"    --> {hit.Change}  ({string.Join(" <- ", hit.Chain.Reverse())})" : $"    --> {hit.Change}");
            }
        }
        if (report.Entries.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("Other entry points");
            foreach (var entry in report.Entries.DistinctBy(e => (e.Name, e.Change))) output.WriteLine($"  {entry.Name}  [{entry.Kind}]  --> {entry.Change}");
        }
        foreach (var (title, remarks) in new[] { ("Untraced", report.Untraced), ("Ignored", verbose ? report.Ignored : []) })
        {
            if (remarks.Count == 0) continue;
            output.WriteLine();
            output.WriteLine(title);
            foreach (var remark in remarks.Distinct())
            {
                var stops = remark.StopsAt is { Count: > 0 } s ? $" (stops at {string.Join(", ", s.Take(5))}{(s.Count > 5 ? ", ..." : "")})" : "";
                output.WriteLine($"  {remark.Member ?? remark.File}: {remark.Reason}{stops}");
            }
        }
        if (report.Hits.Count == 0 && report.Hosts.Count == 0) output.WriteLine("No export reaches the change.");
    }

    static List<string> Sorted(IEnumerable<string> items) => [.. items.Distinct().Order(StringComparer.Ordinal)];

    sealed record Result(int Version, List<ExportJson> Exports, List<string> Hosts, List<EntryJson> EntryPoints, List<Remark> Untraced, List<Remark> Ignored);

    sealed record ExportJson(string Binding, string Name, List<string> Changes, List<string> Needs, List<string> Uses);

    sealed record EntryJson(string Name, string Kind, List<string> Changes, List<string> Needs, List<string> Uses);
}
