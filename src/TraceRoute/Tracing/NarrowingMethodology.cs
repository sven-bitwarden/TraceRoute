using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>
/// Narrows the walk: decides which nodes a step from a member to one of its callers leads to, so a call that can't
/// run the walked object doesn't count. Narrowings run on each step in the order <see cref="Methodologies"/> lists them; one can
/// <see cref="StepCandidate.Settle"/> a step for the ones after it. Two optional hooks: preparing what a node's steps
/// need (<see cref="PrepareAsync"/>), and filtering a node's steps together (<see cref="FilterAsync"/>).
/// </summary>
public abstract class NarrowingMethodology : TraceMethodology
{
    public virtual Task PrepareAsync(PreparedNode node, CallerGraph graph, CancellationToken ct) => Task.CompletedTask;

    public virtual bool ShouldRun(StepCandidate step) => false;

    public virtual void Run(StepCandidate step)
    {
    }

    /// <summary>All the steps from <paramref name="from"/>, after each was narrowed.</summary>
    public virtual Task<List<(WalkNode Node, TraceMethodology FoundBy)>> FilterAsync(WalkNode from, List<(WalkNode Node, TraceMethodology FoundBy)> steps, CallerGraph graph, CancellationToken ct) =>
        Task.FromResult(steps);
}
