namespace TraceRoute.Tracing;

/// <summary>A set of methodologies (see <see cref="TraceMethodology.Index"/>): the ones a route's paths need or use.</summary>
public readonly record struct Rules(ulong Bits)
{
    public static Rules All => new(ulong.MaxValue);

    public static Rules Of(IEnumerable<TraceMethodology> methodologies) => new(methodologies.Aggregate(0UL, (bits, m) => bits | Bit(m)));

    public Rules With(TraceMethodology methodology) => new(Bits | Bit(methodology));

    public Rules And(Rules other) => new(Bits & other.Bits);

    public Rules Or(Rules other) => new(Bits | other.Bits);

    public bool Has(TraceMethodology methodology) => (Bits & Bit(methodology)) != 0;

    public IEnumerable<TraceMethodology> Each => Methodologies.All.Where(Has);

    public override string ToString() => string.Join(", ", Each);

    static ulong Bit(TraceMethodology methodology) => 1UL << methodology.Index;
}
