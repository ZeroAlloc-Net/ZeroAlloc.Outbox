using ZeroAlloc.Outbox.InMemory;
using ZeroAlloc.TestHelpers;

namespace ZeroAlloc.Outbox.Tests;

/// <summary>
/// What a claim on <see cref="InMemoryOutboxStore"/> allocates. Every call completes
/// synchronously on the test thread, so <see cref="AllocationGate"/> sees all of it.
/// </summary>
/// <remarks>Not run in parallel, for the reason <see cref="OutboxWorkerAllocationTests"/> gives.</remarks>
[Collection(nameof(InMemoryOutboxStoreAllocationTests))]
[CollectionDefinition(nameof(InMemoryOutboxStoreAllocationTests), DisableParallelization = true)]
public sealed class InMemoryOutboxStoreAllocationTests
{
    private static readonly byte[] s_payload = [1];
    private static readonly OutboxLease s_lease = new("alloc-test", TimeSpan.FromMinutes(1));

    [OptimizedBuildFact]
    public async Task IdleClaim_Over_A_Long_History_Allocates_Nothing()
    {
        using var store = new InMemoryOutboxStore();
        const int finished = 500;
        for (var i = 0; i < finished; i++)
            await store.EnqueueAsync("T", s_payload, null, default);

        // Everything enqueued so far succeeds, and a last message waits for a retry an hour away,
        // so a claim has history to skip and one entry to look at and leave.
        var claimed = await store.ClaimPendingAsync(finished, s_lease, default);
        foreach (var entry in claimed)
            (await store.MarkSucceededAsync(entry.Id, s_lease, default)).Should().BeTrue();
        await store.EnqueueAsync("T", s_payload, null, default);
        var waiting = (await store.ClaimPendingAsync(1, s_lease, default)).Single();
        await store.MarkFailedAsync(waiting.Id, 1, DateTimeOffset.UtcNow.AddHours(1), s_lease, default);

        var bytes = AllocationGate.MeasureBytesPerCall(100, () =>
        {
            var claim = store.ClaimPendingAsync(64, s_lease, CancellationToken.None);
            if (!claim.IsCompletedSuccessfully || claim.Result.Count != 0)
                throw new InvalidOperationException("Nothing is due, so the claim completes empty.");
        });

        bytes.Should().Be(0, "an idle poll walks the pending entries only and returns the shared empty list");
    }

    [Fact]
    public async Task Cancelling_Between_Publication_And_Indexing_Leaves_Nothing_In_The_Pending_Index()
    {
        using var store = new InMemoryOutboxStore();
        Task? cancel = null;
        var lockIsFree = false;

        // The hook runs after the entry is visible to the dashboard and before it is indexed, the
        // window in which an operator can cancel it. A cancel takes the entry lock, so it is ordered
        // after the indexing exactly when the enqueue holds that lock here. Another thread checks
        // that, as the lock is re-entrant, and no outcome depends on when the cancel gets to run.
        await store.EnqueueAsync("T", s_payload, null, default, entry =>
        {
            var probe = new Thread(() =>
            {
                lockIsFree = Monitor.TryEnter(entry);
                if (lockIsFree)
                    Monitor.Exit(entry);
            });
            probe.Start();
            probe.Join();
            cancel = Task.Run(() => store.CancelAsync(entry.Id, default).AsTask());
        });
        await cancel!;

        lockIsFree.Should().BeFalse("a cancel must wait until the entry is indexed");
        store.AllEntries().Should().BeEmpty();
        store.PendingCount.Should().Be(0, "a cancelled message must not stay in the pending index");
    }

    [Fact]
    public async Task Requeued_Message_Is_Claimable_Again_And_A_Cancelled_One_Is_Not()
    {
        using var store = new InMemoryOutboxStore();
        await store.EnqueueAsync("T", s_payload, null, default);
        await store.EnqueueAsync("T", s_payload, null, default);
        var both = await store.ClaimPendingAsync(10, s_lease, default);
        var dead = both[0].Id;
        var cancelled = both[1].Id;
        await store.DeadLetterAsync(dead, "boom", s_lease, default);
        await store.ReleaseLeasesAsync([cancelled], s_lease, default);

        (await store.ClaimPendingAsync(10, s_lease, default)).Select(e => e.Id).Should().Equal(cancelled);
        await store.ReleaseLeasesAsync([cancelled], s_lease, default);

        await store.RequeueAsync(dead, default);
        await store.CancelAsync(cancelled, default);

        (await store.ClaimPendingAsync(10, s_lease, default)).Select(e => e.Id).Should().Equal(dead);
    }
}
