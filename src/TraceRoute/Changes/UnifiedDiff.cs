using System.Text.RegularExpressions;

namespace TraceRoute.Changes;

public sealed record FilePatch(string? OldPath, string? NewPath, string? OldBlob, string? NewBlob, IReadOnlyList<Hunk> Hunks)
{
    public string Path => NewPath ?? OldPath!;
}

public sealed record Hunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<HunkLine> Lines);

/// <param name="Kind">' ' for context, '-' for removed, '+' for added.</param>
public readonly record struct HunkLine(char Kind, string Text);

/// <summary>Parses git-style (and plain <c>diff -u</c>) unified diffs and replays them against file text.</summary>
public static partial class UnifiedDiff
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();

    [GeneratedRegex(@"^index ([0-9a-f]+)\.\.([0-9a-f]+)")]
    private static partial Regex IndexLine();

    public static IReadOnlyList<FilePatch> Parse(string text)
    {
        var lines = text.Split('\n');
        var patches = new List<FilePatch>();
        PatchBuilder? current = null;

        void StartFile()
        {
            if (current?.Build() is { } patch)
            {
                patches.Add(patch);
            }
            current = new PatchBuilder();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                StartFile();
                current!.GitHeader = line["diff --git ".Length..];
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal) && i + 1 < lines.Length && lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
            {
                if (current is null || current.Hunks.Count > 0)
                {
                    StartFile();
                }
                current!.OldPath = ParsePath(line[4..]);
                current.NewPath = ParsePath(lines[++i].TrimEnd('\r')[4..]);
                current.HasFileHeaders = true;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (HunkHeader().Match(line) is { Success: true } header)
            {
                current.Hunks.Add(ReadHunk(header, lines, ref i));
            }
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
            {
                current.RenameFrom = line["rename from ".Length..];
            }
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                current.RenameTo = line["rename to ".Length..];
            }
            else if (line.StartsWith("new file mode", StringComparison.Ordinal))
            {
                current.IsNew = true;
            }
            else if (line.StartsWith("deleted file mode", StringComparison.Ordinal))
            {
                current.IsDeleted = true;
            }
            else if (IndexLine().Match(line) is { Success: true } index)
            {
                current.OldBlob = Blob(index.Groups[1].Value);
                current.NewBlob = Blob(index.Groups[2].Value);
            }
        }

        StartFile();
        return patches;
    }

    /// <summary>
    /// Replays <paramref name="patch"/> over <paramref name="source"/>: forward turns the old side into the new
    /// side, reverse turns the new side into the old. Returns null when the source doesn't match the patch.
    /// </summary>
    public static string? Apply(string source, FilePatch patch, bool reverse = false)
    {
        var (lines, trailingNewline) = SplitLines(source);
        var (consumed, produced) = reverse ? ('+', '-') : ('-', '+');
        var result = new List<string>();
        var cursor = 0;

        foreach (var hunk in patch.Hunks)
        {
            var (start, count) = reverse ? (hunk.NewStart, hunk.NewCount) : (hunk.OldStart, hunk.OldCount);
            var hunkStart = count == 0 ? start : start - 1; // an empty side means "insert after line <start>"
            if (hunkStart < cursor || hunkStart > lines.Count)
            {
                return null;
            }
            result.AddRange(lines.GetRange(cursor, hunkStart - cursor));
            cursor = hunkStart;

            foreach (var line in hunk.Lines)
            {
                if (line.Kind == produced)
                {
                    result.Add(line.Text);
                    continue;
                }
                if (cursor >= lines.Count || lines[cursor].TrimEnd('\r') != line.Text.TrimEnd('\r'))
                {
                    return null;
                }
                if (line.Kind != consumed)
                {
                    result.Add(lines[cursor]);
                }
                cursor++;
            }
        }

        result.AddRange(lines.GetRange(cursor, lines.Count - cursor));
        var text = string.Join('\n', result);
        return result.Count > 0 && (trailingNewline || lines.Count == 0) ? text + '\n' : text;
    }

    static Hunk ReadHunk(Match header, string[] lines, ref int i)
    {
        int Group(int n, int fallback) => header.Groups[n].Success ? int.Parse(header.Groups[n].Value) : fallback;
        var (oldStart, oldCount, newStart, newCount) = (Group(1, 0), Group(2, 1), Group(3, 0), Group(4, 1));

        var body = new List<HunkLine>();
        var (oldSeen, newSeen) = (0, 0);
        while ((oldSeen < oldCount || newSeen < newCount) && i + 1 < lines.Length)
        {
            var raw = lines[++i];
            if (raw.StartsWith('\\'))
            {
                continue; // "\ No newline at end of file"
            }

            // Some tools strip the single space from empty context lines.
            var kind = raw.Length == 0 ? ' ' : raw[0];
            var content = raw.Length == 0 ? "" : raw[1..];
            switch (kind)
            {
                case ' ': oldSeen++; newSeen++; break;
                case '-': oldSeen++; break;
                case '+': newSeen++; break;
                default: i--; return new Hunk(oldStart, oldCount, newStart, newCount, body); // truncated hunk
            }
            body.Add(new HunkLine(kind, content));
        }

        if (i + 1 < lines.Length && lines[i + 1].StartsWith('\\'))
        {
            i++;
        }
        return new Hunk(oldStart, oldCount, newStart, newCount, body);
    }

    static (List<string> Lines, bool TrailingNewline) SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return ([], false);
        }
        var lines = text.Split('\n').ToList();
        var trailingNewline = lines[^1].Length == 0;
        if (trailingNewline)
        {
            lines.RemoveAt(lines.Count - 1);
        }
        return (lines, trailingNewline);
    }

    static string? ParsePath(string raw)
    {
        var path = raw.Split('\t')[0].Trim().Trim('"');
        if (path == "/dev/null")
        {
            return null;
        }
        return path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
    }

    static string? Blob(string sha) => sha.All(c => c == '0') ? null : sha;

    sealed class PatchBuilder
    {
        public string? GitHeader, OldPath, NewPath, OldBlob, NewBlob, RenameFrom, RenameTo;
        public bool HasFileHeaders, IsNew, IsDeleted;
        public List<Hunk> Hunks { get; } = [];

        public FilePatch? Build()
        {
            if (!HasFileHeaders)
            {
                // Header-only entries (renames, mode changes, binaries): "a/<path> b/<path>".
                var samePath = GitHeader is { } h && h.Length > 4 ? ParsePath(h[..((h.Length - 1) / 2)]) : null;
                OldPath = IsNew ? null : RenameFrom ?? samePath;
                NewPath = IsDeleted ? null : RenameTo ?? samePath;
            }
            return OldPath is null && NewPath is null ? null : new FilePatch(OldPath, NewPath, OldBlob, NewBlob, Hunks);
        }
    }
}
