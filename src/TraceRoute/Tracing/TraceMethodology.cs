namespace TraceRoute.Tracing;

/// <summary>
/// One methodology of a trace: a rule the tracer follows from a change to where it starts (<see cref="SeedMethodology"/>),
/// from a member to its callers (<see cref="StepMethodology"/>, <see cref="SiteMethodology"/>), or that narrows a step
/// (<see cref="NarrowingMethodology"/>). Each says what must run before it; the orchestrators run them in that order,
/// time them, and tag what they find with them, so each route knows which methodologies found it (see <see cref="Rules"/>).
/// </summary>
public abstract class TraceMethodology
{
    static readonly string[] Suffixes = ["Seed", "Step", "Site"];

    /// <summary>Its name in the JSON's <c>needs</c>/<c>uses</c> and in <c>--without</c>: the class name without its kind.</summary>
    public virtual string Id => GetType().Name is var name && Suffixes.FirstOrDefault(name.EndsWith) is { } suffix ? name[..^suffix.Length] : GetType().Name;

    public abstract string Description { get; }

    /// <summary>
    /// The methodologies of its kind whose results it reads, so they run before it. Precedence (which seed or site
    /// decides first) is the order <see cref="Methodologies"/> lists them in, not a dependency.
    /// </summary>
    public virtual IReadOnlyCollection<Type> Dependencies => [];

    /// <summary>Its place in <see cref="Methodologies.All"/>, which is also its bit in <see cref="Rules"/>.</summary>
    public int Index { get; internal set; }

    public override string ToString() => Id;
}

/// <summary>Something a methodology found, linked back to it.</summary>
public abstract record TraceResult(TraceMethodology FoundBy);
