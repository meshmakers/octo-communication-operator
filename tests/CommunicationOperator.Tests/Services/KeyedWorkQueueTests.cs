using Meshmakers.Octo.Communication.Operator.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
/// AB#10423: the workload queue behind the operator hub handlers - strict order per key (helm release), bounded
/// parallelism across keys, a priority lane with a reserved slot, failures isolated.
/// </summary>
public class KeyedWorkQueueTests
{
    private static KeyedWorkQueue NewQueue(int maxConcurrency) =>
        new(NullLogger.Instance, "test", maxConcurrency);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        await Assert.That(condition()).IsTrue();
    }

    [Test]
    public async Task SameKey_RunsStrictlyInOrder_NeverTwoAtOnce()
    {
        using var queue = NewQueue(4);
        var order = new List<int>();
        var running = 0;
        var maxRunning = 0;
        for (var i = 0; i < 10; i++)
        {
            var n = i;
            queue.Enqueue("release-a", $"item {n}", async () =>
            {
                var now = Interlocked.Increment(ref running);
                lock (order)
                {
                    maxRunning = Math.Max(maxRunning, now);
                    order.Add(n);
                }

                await Task.Delay(5);
                Interlocked.Decrement(ref running);
            });
        }

        await queue.WhenIdleAsync();

        await Assert.That(string.Join(",", order)).IsEqualTo(string.Join(",", Enumerable.Range(0, 10)));
        await Assert.That(maxRunning).IsEqualTo(1);
    }

    [Test]
    public async Task DifferentKeys_RunInParallel_UpToTheNormalLimit()
    {
        // 4 slots, one kept for priority: at most 3 normal keys at once.
        using var queue = NewQueue(4);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var maxRunning = 0;
        for (var i = 0; i < 8; i++)
        {
            queue.Enqueue($"release-{i}", $"item {i}", async () =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, now);
                await gate.Task;
                Interlocked.Decrement(ref running);
            });
        }

        await WaitUntilAsync(() => Volatile.Read(ref running) == 3);
        await Task.Delay(50);
        await Assert.That(Volatile.Read(ref running)).IsEqualTo(3);

        gate.SetResult();
        await queue.WhenIdleAsync();
        await Assert.That(maxRunning).IsEqualTo(3);
    }

    [Test]
    public async Task PriorityItem_StartsAtOnce_WhileNormalItemsFillTheQueue()
    {
        // The AB#10423 shape: a burst of long helm upgrades, then the first adapter of a new tenant.
        using var queue = NewQueue(4);
        var burstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i < 25; i++)
        {
            queue.Enqueue($"burst-{i}", $"upgrade {i}", () => burstGate.Task);
        }

        var priorityStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue("new-tenant-adapter", "install", () =>
        {
            priorityStarted.TrySetResult();
            return Task.CompletedTask;
        }, priority: true);

        await priorityStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(queue.Outstanding).IsGreaterThanOrEqualTo(25);

        burstGate.SetResult();
        await queue.WhenIdleAsync();
    }

    [Test]
    public async Task PriorityItem_WaitsForTheEarlierItemOfItsOwnKey()
    {
        using var queue = NewQueue(4);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        queue.Enqueue("release-a", "first", async () =>
        {
            await firstGate.Task;
            lock (order)
            {
                order.Add("first");
            }
        });
        queue.Enqueue("release-a", "second (priority)", () =>
        {
            lock (order)
            {
                order.Add("second");
            }

            return Task.CompletedTask;
        }, priority: true);

        await Task.Delay(50);
        await Assert.That(order).IsEmpty();

        firstGate.SetResult();
        await queue.WhenIdleAsync();
        await Assert.That(string.Join(",", order)).IsEqualTo("first,second");
    }

    [Test]
    public async Task FailingItem_IsIsolated_LaterItemsStillRun()
    {
        using var queue = NewQueue(1);
        var ran = false;
        queue.Enqueue("release-a", "boom", () => throw new InvalidOperationException("helm failed"));
        queue.Enqueue("release-a", "next", () =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        await queue.WhenIdleAsync();
        await Assert.That(ran).IsTrue();
    }

    [Test]
    public async Task SingleSlot_RunsEverythingOneAfterTheOther()
    {
        using var queue = NewQueue(1);
        var running = 0;
        var maxRunning = 0;
        for (var i = 0; i < 6; i++)
        {
            queue.Enqueue($"release-{i}", $"item {i}", async () =>
            {
                InterlockedMax(ref maxRunning, Interlocked.Increment(ref running));
                await Task.Delay(5);
                Interlocked.Decrement(ref running);
            }, priority: i % 2 == 0);
        }

        await queue.WhenIdleAsync();
        await Assert.That(maxRunning).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_DropsQueuedItems_AndRefusesNewOnes()
    {
        var queue = NewQueue(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterRan = false;
        queue.Enqueue("release-a", "running", () => gate.Task);
        queue.Enqueue("release-b", "queued", () =>
        {
            laterRan = true;
            return Task.CompletedTask;
        });

        queue.Dispose();
        gate.SetResult();
        await queue.WhenIdleAsync();

        await Assert.That(laterRan).IsFalse();
        await Assert.That(queue.Enqueue("release-c", "after dispose", () => Task.CompletedTask)).IsFalse();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
