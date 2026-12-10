using System.Diagnostics;

namespace TraceRoute.Sdk;

/// <summary>
/// Gets rust-analyzer's SCIP index of a commit, cached by commit under <c>$TRACE_ROUTE_CACHE</c> (default
/// <c>~/.cache/trace-route</c>). A miss exports the commit to a scratch folder and indexes it with every feature on;
/// build scripts and proc macros compile into one shared target folder, so only the first index pays for them.
/// </summary>
public static class SdkIndexer
{
    public static string Cache => Environment.GetEnvironmentVariable("TRACE_ROUTE_CACHE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "trace-route");

    public static async Task<string> IndexAsync(string repoRoot, string commit, TextWriter log, CancellationToken cancel)
    {
        var index = Path.Combine(Cache, "scip", $"{commit}.scip");
        if (File.Exists(index)) return index;
        Directory.CreateDirectory(Path.GetDirectoryName(index)!);

        var source = Path.Combine(Cache, "src", commit);
        if (Directory.Exists(source)) Directory.Delete(source, true);
        Directory.CreateDirectory(source);
        var clock = Stopwatch.StartNew();
        log.WriteLine($"Indexing {commit[..10]} with rust-analyzer (once per commit)...");
        try
        {
            await RunAsync("/bin/sh", ["-c", "git -C \"$0\" archive --format=tar \"$1\" | tar -x -C \"$2\"", repoRoot, commit, source], null, cancel);
            var config = Path.Combine(Cache, "rust-analyzer.json");
            await File.WriteAllTextAsync(config, """{ "cargo": { "features": "all" } }""", cancel);
            await RunAsync(RustAnalyzer(), ["scip", source, "--output", index + ".partial", "--config-path", config], Path.Combine(Cache, "target"), cancel);
            File.Move(index + ".partial", index, true);
            log.WriteLine($"  indexed in {clock.Elapsed.TotalSeconds:0} s");
            return index;
        }
        finally
        {
            Directory.Delete(source, true);
        }
    }

    /// <summary><c>$RUST_ANALYZER</c>, else the stable toolchain's (the rustup proxy would ask for the repo's pinned toolchain's component).</summary>
    static string RustAnalyzer()
    {
        if (Environment.GetEnvironmentVariable("RUST_ANALYZER") is { Length: > 0 } configured) return configured;
        try
        {
            using var rustup = Process.Start(new ProcessStartInfo("rustup", ["which", "--toolchain", "stable", "rust-analyzer"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var path = rustup.StandardOutput.ReadToEnd().Trim();
            rustup.WaitForExit();
            if (rustup.ExitCode == 0 && File.Exists(path)) return path;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // no rustup: rust-analyzer from PATH
        }
        return "rust-analyzer";
    }

    static async Task RunAsync(string program, string[] args, string? targetDir, CancellationToken cancel)
    {
        var info = new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (targetDir is not null) info.Environment["CARGO_TARGET_DIR"] = targetDir;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {program}.");
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var error = process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(program)} {args[0]} failed ({process.ExitCode}): {string.Join('\n', (await error).Split('\n').TakeLast(10))}{await output}");
        }
    }
}
