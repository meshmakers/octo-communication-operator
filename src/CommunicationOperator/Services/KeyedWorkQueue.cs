namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
/// In-process work queue with strict order per key, bounded parallelism across keys and a priority lane
/// (AB#10423).
///
/// <para>
/// The .NET SignalR client runs the hub handlers of one connection one after the other. A handler
/// that awaited a whole helm install (~45 s for a Mesh Adapter) therefore held back every later
/// message of the connection — a burst of adapter deploys kept a new tenant's
/// <c>DeploymentSiteDeployed</c> waiting for minutes. Hub handlers now hand slow work to this queue
/// and return at once.
/// </para>
///
/// <para>
/// Rules:
/// <list type="bullet">
///   <item>Items with the same key run strictly one after the other, in the order they were enqueued
///   (for workloads the key is the helm release: two helm operations never run on one release at once).</item>
///   <item>Items with different keys run in parallel, at most <see cref="MaxConcurrency"/> at a time.</item>
///   <item>A key with a priority item waiting is started before every key without one. With
///   <see cref="MaxConcurrency"/> &gt; 1 one slot is kept for priority keys, so a burst of normal items can
///   never occupy every slot - a priority item starts as soon as it is its key's turn.</item>
///   <item>Within a lane, keys start in the order their waiting item arrived. A failing item is logged and
///   never stops the queue.</item>
/// </list>
/// </para>
/// </summary>
public sealed class KeyedWorkQueue : IDisposable
{
    private sealed record WorkItem(string Description, Func<Task> Work, bool Priority);

    private readonly ILogger _logger;
    private readonly string _name;
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<WorkItem>> _pendingByKey = new();

    // Keys waiting for a slot. A key may sit in both lanes after a promotion; a stale entry (key running
    // or without pending items) is skipped when it comes up.
    private readonly Queue<string> _readyPriority = new();
    private readonly Queue<string> _readyNormal = new();
    private readonly HashSet<string> _runningKeys = new();
    private int _runningNormal;
    private int _outstanding;
    private TaskCompletionSource _idle = NewCompletedIdle();
    private bool _disposed;

    /// <param name="logger">Logger for queue and failure lines.</param>
    /// <param name="name">Name of the queue in log lines, e.g. "workload".</param>
    /// <param name="maxConcurrency">Keys that may run at the same time; values below 1 count as 1.</param>
    public KeyedWorkQueue(ILogger logger, string name, int maxConcurrency)
    {
        _logger = logger;
        _name = name;
        MaxConcurrency = Math.Max(1, maxConcurrency);
    }

    /// <summary>Keys that may run at the same time.</summary>
    public int MaxConcurrency { get; }

    /// <summary>Slots normal (non-priority) keys may use: one slot less than <see cref="MaxConcurrency"/> when it is above 1.</summary>
    public int MaxNormalConcurrency => MaxConcurrency > 1 ? MaxConcurrency - 1 : 1;

    /// <summary>Items enqueued and not yet finished (running included).</summary>
    public int Outstanding
    {
        get
        {
            lock (_gate)
            {
                return _outstanding;
            }
        }
    }

    private static TaskCompletionSource NewCompletedIdle()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    /// <summary>
    /// Enqueues <paramref name="work"/> behind every earlier item of <paramref name="key"/> and returns at once.
    /// Returns <c>false</c> (and drops the item) after <see cref="Dispose"/>.
    /// </summary>
    public bool Enqueue(string key, string description, Func<Task> work, bool priority = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(work);

        int ahead;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (!_pendingByKey.TryGetValue(key, out var pending))
            {
                pending = new Queue<WorkItem>();
                _pendingByKey[key] = pending;
            }

            var wasWaiting = pending.Count > 0;
            var wasPriority = wasWaiting && pending.Any(i => i.Priority);
            pending.Enqueue(new WorkItem(description, work, priority));
            if (_outstanding == 0)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            ahead = _outstanding;
            _outstanding++;

            if (!_runningKeys.Contains(key))
            {
                if (!wasWaiting)
                {
                    (priority ? _readyPriority : _readyNormal).Enqueue(key);
                }
                else if (priority && !wasPriority)
                {
                    // Promotion: the key's waiting items now include a priority one.
                    _readyPriority.Enqueue(key);
                }
            }

            PumpLocked();
        }

        if (ahead >= MaxConcurrency)
        {
            _logger.LogInformation(
                "Queued {Description} in the {Queue} queue{Priority}: {Ahead} item(s) ahead, {MaxConcurrency} run at a time",
                description, _name, priority ? " (priority)" : string.Empty, ahead, MaxConcurrency);
        }

        return true;
    }

    /// <summary>Completes when the queue has no item left (queued or running). For tests and shutdown.</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return _idle.Task;
        }
    }

    private bool IsStartable(string key) =>
        !_runningKeys.Contains(key) && _pendingByKey.TryGetValue(key, out var pending) && pending.Count > 0;

    private void PumpLocked()
    {
        while (_runningKeys.Count < MaxConcurrency)
        {
            string? key = null;
            var isPriority = false;
            while (_readyPriority.Count > 0)
            {
                var candidate = _readyPriority.Dequeue();
                if (IsStartable(candidate))
                {
                    key = candidate;
                    isPriority = true;
                    break;
                }
            }

            if (key == null)
            {
                if (_runningNormal >= MaxNormalConcurrency)
                {
                    return;
                }

                while (_readyNormal.Count > 0)
                {
                    var candidate = _readyNormal.Dequeue();
                    if (IsStartable(candidate))
                    {
                        key = candidate;
                        break;
                    }
                }
            }

            if (key == null)
            {
                return;
            }

            var item = _pendingByKey[key].Dequeue();
            _runningKeys.Add(key);
            if (!isPriority)
            {
                _runningNormal++;
            }

            _ = Task.Run(() => RunAsync(key, item, isPriority));
        }
    }

    private async Task RunAsync(string key, WorkItem item, bool startedAsPriority)
    {
        try
        {
            await item.Work();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Description} failed in the {Queue} queue", item.Description, _name);
        }
        finally
        {
            lock (_gate)
            {
                _runningKeys.Remove(key);
                if (!startedAsPriority)
                {
                    _runningNormal--;
                }

                _outstanding--;
                if (_pendingByKey.TryGetValue(key, out var pending))
                {
                    if (pending.Count > 0)
                    {
                        (pending.Any(i => i.Priority) ? _readyPriority : _readyNormal).Enqueue(key);
                    }
                    else
                    {
                        _pendingByKey.Remove(key);
                    }
                }

                if (!_disposed)
                {
                    PumpLocked();
                }

                if (_outstanding == 0)
                {
                    _idle.TrySetResult();
                }
            }
        }
    }

    /// <summary>Drops every queued item that has not started; running items finish on their own.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var dropped = 0;
            foreach (var pending in _pendingByKey.Values)
            {
                dropped += pending.Count;
                pending.Clear();
            }

            _readyPriority.Clear();
            _readyNormal.Clear();
            _outstanding -= dropped;
            if (_outstanding == 0)
            {
                _idle.TrySetResult();
            }
        }
    }
}
