namespace SoftwareFactory.Core;

/// <summary>One project's in-scope tasks. Path reservations outlive the developer slot,
/// through verification, QA, review, retries and integration.</summary>
internal sealed class ProjectTaskPipeline(int capacity, SemaphoreSlim stateGate) : IDisposable
{
    private readonly SemaphoreSlim _developers = new(capacity, capacity);
    private readonly SemaphoreSlim _qa = new(1, 1);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Slot> TakeDeveloperAsync(CancellationToken ct) => TakeAsync(_developers, ct);
    public Task<Slot> TakeQaAsync(CancellationToken ct) => TakeAsync(_qa, ct);

    private static async Task<Slot> TakeAsync(SemaphoreSlim semaphore, CancellationToken ct)
    {
        await semaphore.WaitAsync(ct);
        return new Slot(semaphore);
    }

    // Can be returned at handoff or automatically on any failure path.
    internal sealed class Slot(SemaphoreSlim semaphore) : IDisposable
    {
        private bool _returned;
        public void Dispose()
        {
            if (_returned) return;
            _returned = true;
            semaphore.Release();
        }
    }

    // Called under stateGate after the ReadyToTest phase has been persisted.
    public void OnReadyToTest()
    {
        _ready.TrySetResult();
        _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task RunAsync(FactoryPlan plan, Func<WorkItem, bool> inScope,
        Func<WorkItem, IReadOnlySet<string>, Task> execute, CancellationToken ct)
    {
        var items = plan.Tasks.Where(inScope).ToList();
        var byId = plan.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var active = new Dictionary<WorkItem, Task>();
        WorkItem? exclusive = null;
        try
        {
            while (true)
            {
                List<WorkItem> start = [];
                Task ready;
                await stateGate.WaitAsync(ct);
                try
                {
                    foreach (var (item, worker) in active.Where(pair => pair.Value.IsCompleted).ToArray())
                    {
                        await worker; // Already completed. Propagate cancellation or unexpected failures.
                        active.Remove(item);
                        _reserved.Remove(item.Id);
                        if (exclusive == item) exclusive = null;
                    }

                    ready = _ready.Task;
                    var candidates = items.Where(t => t.Status == WorkStatus.Pending && !_reserved.Contains(t.Id)
                        && t.DependsOn.All(id => !_reserved.Contains(id) && byId[id].Status == WorkStatus.Done)).ToList();
                    // A previously blocked task gets first chance to negotiate scope without competing claims.
                    var stalled = candidates.FirstOrDefault(t => t.FailureKind is FailureKind.DeveloperBlocked or FailureKind.ScopeBlocked);
                    if (stalled is not null && active.Count == 0)
                    {
                        exclusive = stalled;
                        start.Add(stalled);
                    }
                    else if (exclusive is null && stalled is null)
                    {
                        // Allow two downstream candidates (testing and review) in addition to
                        // the developer pool. Keep --parallel 1 strictly sequential.
                        var downstream = active.Keys.Count(t => t.Execution.Phase is not null);
                        var bound = capacity + (capacity == 1 ? 0 : Math.Min(2, downstream));
                        foreach (var item in candidates)
                        {
                            if (active.Count + start.Count >= bound) break;
                            if (!active.Keys.Concat(start).Any(other => PlanValidator.Conflicts(item, other)))
                                start.Add(item);
                        }
                    }
                    foreach (var item in start) _reserved.Add(item.Id);
                }
                finally { stateGate.Release(); }

                foreach (var item in start) active.Add(item, execute(item, _reserved));
                if (active.Count == 0) break; // No more ready work. Failed dependencies stay pending.
                await Task.WhenAny(active.Values.Append(ready));
            }
        }
        finally
        {
            // Never dispose the run journal or release the project lock while a sibling is still working.
            await Task.WhenAll(active.Values);
        }
    }

    public void Dispose()
    {
        _developers.Dispose();
        _qa.Dispose();
    }
}
