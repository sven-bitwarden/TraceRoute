using TraceRoute.Sdk;
using TraceRoute.Tracing.Narrowings;
using TraceRoute.Tracing.Seeds;
using TraceRoute.Tracing.Sites;
using TraceRoute.Tracing.Steps;
using RustSeeds = TraceRoute.Sdk.Seeds;
using RustSteps = TraceRoute.Sdk.Steps;

namespace TraceRoute.Tracing;

/// <summary>
/// Every methodology, in the order its kind runs them. For seeds and sites the order is precedence: the first that
/// decides a change or a site wins. Narrowings run on each step in this order. Steps run in tiers, each after the
/// steps whose results it reads (<see cref="TraceMethodology.Dependencies"/>). Adding one is a class and a line here.
/// A dependency must be of the same kind, and there may be no cycles; both are checked at start.
/// </summary>
public static class Methodologies
{
    static readonly Dictionary<Type, TraceMethodology> ByType;
    static readonly Dictionary<TraceMethodology, IReadOnlyList<TraceMethodology>> Closures;

    static Methodologies()
    {
        Seeds = Ordered<SeedMethodology>(
        [
            // A changed C# member: the most specific reading of the change first, the member itself last.
            new ObsoleteSeed(),
            new ConstructorDependenciesSeed(),
            new EfConfigurationSeed(),
            new ServiceRegistrationSeed(),
            new ControllerDeclarationSeed(),
            new AttributeDeclarationSeed(),
            new AddedInterfaceSeed(),
            new TypeDeclarationSeed(),
            new ChangedMemberSeed(),
            // A changed file that isn't C#.
            new SqlSeed(),
            new MailTemplateSeed(),
            new ProjectReferencesSeed(),
            new ProjectFileSeed(),
        ]);
        var steps = Ordered<StepMethodology>(
        [
            new CallSitesStep(), new AttributeStep(), new ControllerStep(), new FrameworkArgumentStep(), new SerializerStep(), new ConstructorStep(),
            new StaticConstructorStep(), new FrameworkIlStep(), new FrameworkCallbackStep(), new ReflectionStep(), new MentionsStep(), new ScanningStep(), new RazorViewStep(), new FlagKeyStep(), new ReflectedFieldsStep(),
            new MinimalApiMapperStep(), new AutoMapperStep(),
        ]);
        Sites = Ordered<SiteMethodology>(
        [
            // Where a type's name means something else than the code around it.
            new RegistrationSite(),
            new AuthorizationHandlerSite(),
            new SwaggerGenSite(),
            new MinimalApiSite(),
            new SubtypeSite(),
            new AttributeArgumentSite(),
            new ModelHolderSite(),
            new EfModelSite(),
            // Otherwise it's the code around it.
            new OriginSite(),
            new AnyMentionSite(),
            new DispatchSite(),
            new CallSite(),
        ]);
        Narrowings = Ordered<NarrowingMethodology>(
        [
            new ClosedWorldNarrowing(), new ThisNarrowing(), new TypeParameterNarrowing(), new ReceiverNarrowing(), new ParameterNarrowing(), new QuartzJobNarrowing(),
        ]);
        // The SDK's (sdk-internal's Rust): seeds by precedence, as above; steps all run, each on its own.
        RustSeeds = Ordered<RustSeedMethodology>(
        [
            // A changed Rust item.
            new RustSeeds.MacroCallSeed(),
            new RustSeeds.ChangedItemSeed(),
            new RustSeeds.DropImplSeed(),
            new RustSeeds.DynTraitImplSeed(),
            // A changed file: a Rust file's imports, or a file that isn't Rust.
            new RustSeeds.ImportsSeed(),
            new RustSeeds.CargoSeed(),
            new RustSeeds.ToolchainSeed(),
            new RustSeeds.BindingPackagingSeed(),
            new RustSeeds.UniffiConfigSeed(),
        ]);
        RustSteps = Ordered<RustStepMethodology>(
        [
            new RustSteps.ReferenceStep(), new RustSteps.ImplHeaderStep(), new RustSteps.ContainerStep(), new RustSteps.TraitDispatchStep(), new RustSteps.SelfTypeStep(), new RustSteps.BlanketAdapterStep(),
        ]);
        All = [.. Seeds, .. steps, .. Sites, .. Narrowings, .. RustSeeds, .. RustSteps];
        if (All.Count > 64)
        {
            throw new InvalidOperationException("Rules holds 64 methodologies at most.");
        }
        ByType = All.ToDictionary(m => m.GetType());
        for (var i = 0; i < All.Count; i++)
        {
            All[i].Index = i;
        }
        Closures = All.ToDictionary(m => m, m => (IReadOnlyList<TraceMethodology>)[.. Closure(m).Distinct()]);

        // Steps run in tiers: each after every tier it depends on, alongside the others of its tier.
        var tier = new Dictionary<TraceMethodology, int>();
        foreach (var step in steps)
        {
            tier[step] = step.Dependencies.Select(d => tier[ByType[d]] + 1).DefaultIfEmpty(0).Max();
        }
        StepTiers = [.. steps.GroupBy(s => tier[s]).OrderBy(g => g.Key).Select(g => (IReadOnlyList<StepMethodology>)[.. g])];
    }

    public static IReadOnlyList<TraceMethodology> All { get; }

    public static IReadOnlyList<SeedMethodology> Seeds { get; }

    public static IReadOnlyList<IReadOnlyList<StepMethodology>> StepTiers { get; }

    public static IReadOnlyList<SiteMethodology> Sites { get; }

    public static IReadOnlyList<NarrowingMethodology> Narrowings { get; }
    public static IReadOnlyList<RustSeedMethodology> RustSeeds { get; }
    public static IReadOnlyList<RustStepMethodology> RustSteps { get; }

    public static TraceMethodology Of(Type type) => ByType[type];

    public static T Get<T>() where T : TraceMethodology => (T)ByType[typeof(T)];

    public static TraceMethodology? Find(string id) => All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>What runs before <paramref name="methodology"/> because it depends on it, directly or not.</summary>
    public static IReadOnlyList<TraceMethodology> Before(TraceMethodology methodology) => Closures[methodology];

    static IEnumerable<TraceMethodology> Closure(TraceMethodology methodology) =>
        methodology.Dependencies.Select(Of).SelectMany(d => Closure(d).Prepend(d));

    /// <summary>In the order given, except that each comes after what it depends on.</summary>
    static List<T> Ordered<T>(IReadOnlyList<T> methodologies) where T : TraceMethodology
    {
        var ordered = new List<T>();
        var visiting = new HashSet<T>();
        foreach (var methodology in methodologies)
        {
            Visit(methodology);
        }
        return ordered;

        void Visit(T methodology)
        {
            if (ordered.Contains(methodology))
            {
                return;
            }
            if (!visiting.Add(methodology))
            {
                throw new InvalidOperationException($"{methodology.Id} depends on itself.");
            }
            foreach (var dependency in methodology.Dependencies)
            {
                Visit(methodologies.FirstOrDefault(m => m.GetType() == dependency)
                    ?? throw new InvalidOperationException($"{methodology.Id} depends on {dependency.Name}, which isn't a {typeof(T).Name}."));
            }
            ordered.Add(methodology);
        }
    }
}
