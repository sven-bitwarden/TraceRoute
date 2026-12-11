using System.Diagnostics;

namespace TraceRoute;

public sealed class Git(string workingDirectory)
{
    public string Directory => workingDirectory;

    public string Run(params string[] args) =>
        Execute(args, out var output, out var error)
            ? output
            : throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error.Trim()}");

    public string? TryRun(params string[] args) => Execute(args, out var output, out _) ? output : null;

    /// <summary>The text of the files at a commit, read in one <c>git cat-file --batch</c>.</summary>
    public Dictionary<string, string> ReadFiles(string commit, IReadOnlyCollection<string> paths)
    {
        var info = new ProcessStartInfo("git", ["cat-file", "--batch"])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        var writer = Task.Run(() =>
        {
            foreach (var path in paths) process.StandardInput.Write($"{commit}:{path}\n");
            process.StandardInput.Close();
        });
        var output = process.StandardOutput.BaseStream;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var header = ReadLine(output).Split(' '); // "<sha> blob <size>", or "<name> missing"
            if (header is not [_, "blob", var size]) continue;
            var bytes = new byte[int.Parse(size)];
            output.ReadExactly(bytes);
            output.ReadByte(); // the newline after the content
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            files[path] = text.StartsWith('\uFEFF') ? text[1..] : text; // as a StreamReader (git show) reads it
        }
        writer.Wait();
        process.WaitForExit();
        return files;

        static string ReadLine(Stream stream)
        {
            var line = new List<byte>();
            for (var b = stream.ReadByte(); b is not ('\n' or -1); b = stream.ReadByte()) line.Add((byte)b);
            return System.Text.Encoding.UTF8.GetString([.. line]);
        }
    }

    bool Execute(string[] args, out string output, out string error)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync();
        output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        error = stderr.Result;
        return process.ExitCode == 0;
    }
}
