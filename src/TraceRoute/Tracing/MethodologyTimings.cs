using System.Diagnostics;

namespace TraceRoute.Tracing;

/// <summary>
/// How long each methodology ran, how often, and what it found (or for a narrowing, removed), over a whole trace. Runs overlap (the walk searches
/// concurrently, and methodologies share caches), so a time is what was spent inside it, not what it added.
/// </summary>
public sealed class MethodologyTimings
{
    readonly long[] _ticks = new long[Methodologies.All.Count];
    readonly int[] _runs = new int[Methodologies.All.Count];
    readonly int[] _found = new int[Methodologies.All.Count];

    public async Task<T> TimeAsync<T>(TraceMethodology methodology, Func<Task<T>> run, Func<T, int>? found = null)
    {
        var start = Stopwatch.GetTimestamp();
        var result = await run();
        Record(methodology, start, found?.Invoke(result) ?? 0);
        return result;
    }

    /// <param name="run">Returns what it found or removed.</param>
    public void Time(TraceMethodology methodology, Func<int> run)
    {
        var start = Stopwatch.GetTimestamp();
        var count = run();
        Record(methodology, start, count);
    }

    void Record(TraceMethodology methodology, long start, int found)
    {
        Interlocked.Add(ref _ticks[methodology.Index], Stopwatch.GetElapsedTime(start).Ticks);
        Interlocked.Increment(ref _runs[methodology.Index]);
        Interlocked.Add(ref _found[methodology.Index], found);
    }

    /// <summary>One line per methodology that ran, the slowest first.</summary>
    public IEnumerable<string> Summary() =>
        Methodologies.All.Where(m => _runs[m.Index] > 0)
            .OrderByDescending(m => _ticks[m.Index])
            .Select(m => $"{m.Id,-24} {TimeSpan.FromTicks(_ticks[m.Index]).TotalMilliseconds,9:F0} ms {_runs[m.Index],8} runs {_found[m.Index],8} {(m is NarrowingMethodology ? "removed" : "found")}");
}
