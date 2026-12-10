using System.Diagnostics;

namespace TraceRoute;

public sealed class Git(string workingDirectory)
{
    public string Run(params string[] args) =>
        Execute(args, out var output, out var error)
            ? output
            : throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error.Trim()}");

    public string? TryRun(params string[] args) => Execute(args, out var output, out _) ? output : null;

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
