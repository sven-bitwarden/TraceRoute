using TraceRoute.Tracing;

namespace TraceRoute.Tests;

public class MethodologiesTests
{
    [Fact]
    public void EveryMethodology_HasAUniqueId_ADescription_AndItsPlaceAsItsIndex()
    {
        Assert.Equal(Methodologies.All.Count, Methodologies.All.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(Methodologies.All, m => Assert.False(string.IsNullOrWhiteSpace(m.Description)));
        Assert.Equal(Enumerable.Range(0, Methodologies.All.Count), Methodologies.All.Select(m => m.Index));
    }

    [Fact]
    public void EachKind_RunsEveryMethodologyAfterWhatItDependsOn()
    {
        foreach (var kind in new List<TraceMethodology>[] { [.. Methodologies.Seeds], [.. Methodologies.Sites], [.. Methodologies.Narrowings], [.. Methodologies.StepTiers.SelectMany(t => t)] })
        {
            Assert.All(kind, m => Assert.All(m.Dependencies, d => Assert.True(kind.IndexOf(Methodologies.Of(d)) < kind.IndexOf(m), $"{m} runs before {d.Name}")));
        }
    }

    [Fact]
    public void StepTiers_PutEachStepInATierAfterEveryStepItDependsOn()
    {
        int TierOf(TraceMethodology step) => Methodologies.StepTiers.Select((tier, i) => (tier, i)).Single(t => t.tier.Contains(step)).i;

        Assert.All(Methodologies.StepTiers.SelectMany(t => t), step => Assert.All(step.Dependencies, d => Assert.True(TierOf(Methodologies.Of(d)) < TierOf(step))));
        Assert.Equal(["CallSites", "Attribute", "Controller"], Methodologies.StepTiers[0].Take(3).Select(s => s.Id));
    }

    [Fact]
    public void Find_TakesAnIdInAnyCase() =>
        Assert.Same(Methodologies.Get<Tracing.Narrowings.ParameterNarrowing>(), Methodologies.Find("parameternarrowing"));
}
