namespace TraceRoute.Analysis;

/// <summary>
/// The methodology behind a step of a trace. Each route and entry point records the rules its paths took (see
/// <see cref="Rules"/>), so a benchmark can tell which rule found it, or made a trace too wide. The narrowings never
/// appear on a path (they remove callers); <c>--without</c> switches any rule off to measure it.
/// </summary>
public enum Rule
{
    // Steps from a member to its callers (CallerGraph).
    /// <summary>Called by name, on its own type or a subtype.</summary>
    Call,
    /// <summary>Called through an interface or base type it implements or overrides, including a virtual call on <c>this</c>.</summary>
    Dispatch,
    /// <summary>A type's instances come from there: <c>new</c>, a <c>typeof</c>, a generic argument.</summary>
    Origin,
    /// <summary>A type nothing creates by a rule we know, reached wherever code names it.</summary>
    AnyMention,
    /// <summary>A constructor runs for every use of its object: the type's members.</summary>
    Constructor,
    /// <summary>A static constructor runs before any member of its type.</summary>
    StaticConstructor,
    /// <summary>A member the framework calls (an override or implementation of a framework member) runs wherever the type is used.</summary>
    FrameworkCallback,
    /// <summary>A property or field no code uses is read by reflection wherever its type is used.</summary>
    Reflection,
    /// <summary>A public property is read where its type is serialized.</summary>
    Serializer,
    /// <summary>An attribute runs for what it decorates.</summary>
    Attribute,
    /// <summary>MVC creates a controller for each of its actions.</summary>
    Controller,
    /// <summary>A scanned type with a framework generic base runs for the base's type argument (an authorization handler for its requirement).</summary>
    FrameworkArgument,
    /// <summary>A type found by scanning runs where it's scanned for, or as the interface it's found as.</summary>
    Scanning,
    /// <summary>A DI registration, or a type only it creates, reaches what calls the registered service.</summary>
    Registration,
    /// <summary>A type named in a base list reaches the derived type, or the base's members that take it.</summary>
    Subtype,
    /// <summary>A model holding the type as a property: what binds or serializes the holder.</summary>
    ModelHolder,
    /// <summary>An EF model configuration statement reaches the queries of the entities it maps.</summary>
    EfModel,
    /// <summary>A member only a Razor view names runs wherever the view's executables render views.</summary>
    RazorView,

    // Where a change starts, when it isn't the changed member itself (ImpactAnalyzer).
    /// <summary>A SQL object reaches the C# that names it.</summary>
    Sql,
    /// <summary>A file that isn't code reaches every executable that includes its project.</summary>
    ProjectFile,
    /// <summary>A mail template reaches the code that names it.</summary>
    MailTemplate,
    /// <summary>A type that adds interfaces reaches what calls them.</summary>
    AddedInterface,
    /// <summary>A type's declaration (base list, attributes) reaches what uses its members.</summary>
    TypeDeclaration,

    // Narrowings: they remove callers, so they're measured by switching them off.
    /// <summary>A call on <c>this</c> keeps the type the walk runs as.</summary>
    ThisNarrowing,
    /// <summary>Only calls on a receiver that can be the walked type count.</summary>
    ReceiverNarrowing,
    /// <summary>"Can be" knows every subtype of a type declared in the solution.</summary>
    ClosedWorld,
    /// <summary>A call on a generic class's own type parameter continues for the walked type only.</summary>
    TypeParameterNarrowing,
    /// <summary>A call on a parameter only reaches callers that can pass the walked type.</summary>
    ParameterNarrowing,
}

/// <summary>A set of <see cref="Rule"/>s.</summary>
public readonly record struct Rules(ulong Bits)
{
    public static Rules All => new(ulong.MaxValue);

    public static Rules Of(IEnumerable<Rule> rules) => new(rules.Aggregate(0UL, (bits, rule) => bits | Bit(rule)));

    public Rules With(Rule rule) => new(Bits | Bit(rule));

    public Rules And(Rules other) => new(Bits & other.Bits);

    public Rules Or(Rules other) => new(Bits | other.Bits);

    public bool Has(Rule rule) => (Bits & Bit(rule)) != 0;

    public IEnumerable<Rule> Each => Enum.GetValues<Rule>().Where(Has);

    public override string ToString() => string.Join(", ", Each);

    static ulong Bit(Rule rule) => 1UL << (int)rule;
}
