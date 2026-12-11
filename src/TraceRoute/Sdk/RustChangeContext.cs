namespace TraceRoute.Sdk;

/// <summary>
/// One SDK change to trace: a changed Rust item (<see cref="Item"/>), or a whole file: a Rust file's imports, a
/// manifest, the toolchain.
/// </summary>
public sealed record RustChangeContext(string Path, RustWorkspace Workspace)
{
    /// <summary>The file's text at the base and the head, empty when it doesn't exist there.</summary>
    public string Old { get; init; } = "";
    public string New { get; init; } = "";

    /// <summary>For a Rust file: its items at the base, and its head version (null when deleted).</summary>
    public IReadOnlyList<RustItem> OldItems { get; init; } = [];
    public RustFile? Head { get; init; }

    /// <summary>The file in the base commit's index, null when it's new.</summary>
    public RustFile? Base => Workspace.Files.GetValueOrDefault(Path);

    /// <summary>For a changed item: the change.</summary>
    public RustChange? Item { get; init; }
}
