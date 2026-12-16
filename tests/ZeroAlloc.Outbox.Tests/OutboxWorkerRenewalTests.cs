using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ZeroAlloc.Outbox.Tests;

/// <summary>
/// How many lease renewals a batch makes. Each renewal is one UPDATE against a real store, so the
/// count is the number of extra statements per message.
/// </summary>
public sealed class OutboxWorkerRenewalTests
{
    private const string TypeName = "MyApp.Ping";

    [Fact]
    public async Task QuickBatch_RenewsNothing()
    {
        var store = new CountingStore(20);
        var worker = CreateWorker(store, leaseDuration: TimeSpan.FromMinutes(5), _ => { });

        await worker.ProcessBatchAsync(CancellationToken.None);

        store.Renewals.Should().Be(0, "the claim's own lease covers a message dispatched within moments of it");
        store.Marks.Should().Be(20);
    }

    [Fact]
    public async Task BatchThatOutlastsAQuarterOfTheLease_RenewsFromThenOn()
    {
        var store = new CountingStore(4);
        var clock = new ManualClock();
        var dispatched = 0;

        // A 1 minute lease is renewed from 15 s after the claim. The first message takes 20 s,
        // on a clock the test moves, so no real time passes and the outcome cannot depend on it.
        var worker = CreateWorker(store, leaseDuration: TimeSpan.FromMinutes(1), _ =>
        {
            if (dispatched++ == 0)
                clock.Advance(TimeSpan.FromSeconds(20));
        }, clock);

        await worker.ProcessBatchAsync(CancellationToken.None);

        store.RenewalsBeforeDispatch.Should().Equal(false, true, true, true).And.HaveCount(4);
        store.Marks.Should().Be(4);
    }

    [Fact]
    public async Task LostLease_IsStillDetectedOnceTheClaimIsOldEnoughToRenew()
    {
        var store = new CountingStore(3) { RenewResult = false };
        var clock = new ManualClock();
        var dispatched = 0;
        var worker = CreateWorker(store, leaseDuration: TimeSpan.FromMinutes(1), _ =>
        {
            dispatched++;
            if (dispatched == 1)
                clock.Advance(TimeSpan.FromSeconds(20));
        }, clock);

        await worker.ProcessBatchAsync(CancellationToken.None);

        dispatched.Should().Be(1, "the second and third message are skipped when their lease cannot be renewed");
        store.Marks.Should().Be(1);
    }

    private static OutboxWorkerService CreateWorker(
        CountingStore store, TimeSpan leaseDuration, Action<int> onDispatch, TimeProvider? clock = null)
    {
        store.OnDispatch = onDispatch;
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxTypeDispatcher>(new RecordingDispatcher(store));
        var provider = services.BuildServiceProvider();
        var worker = new OutboxWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OutboxOptions { HostId = "renewal-test", BatchSize = 64, LeaseDuration = leaseDuration }),
            NullLogger<OutboxWorkerService>.Instance);
        if (clock is not null)
            worker.Clock = clock;
        return worker;
    }

    /// <summary>A clock that stands still until the test advances it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class RecordingDispatcher(CountingStore store) : IOutboxTypeDispatcher
    {
        public string TypeName => OutboxWorkerRenewalTests.TypeName;

        public ValueTask DispatchAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            store.Dispatches++;
            store.OnDispatch(store.Dispatches);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingStore : IOutboxStore
    {
        private readonly List<OutboxEntry> _batch = [];

        public CountingStore(int count)
        {
            for (var i = 0; i < count; i++)
            {
                _batch.Add(new OutboxEntry
                {
                    Id = OutboxMessageId.New(),
                    TypeName = OutboxWorkerRenewalTests.TypeName,
                    RawPayload = [1],
                    RetryCount = 0,
                    CreatedAt = DateTimeOffset.UnixEpoch,
                });
            }
        }

        public Action<int> OnDispatch { get; set; } = _ => { };

        public bool RenewResult { get; set; } = true;

        public int Renewals { get; private set; }

        public int Marks { get; private set; }

        public int Dispatches { get; set; }

        /// <summary>For each message in order: whether a renewal came before its dispatch.</summary>
        public List<bool> RenewalsBeforeDispatch { get; } = [];

        private bool _renewedSinceLastDispatch;

        public ValueTask EnqueueAsync(
            string typeName, ReadOnlyMemory<byte> payload, DbTransaction? transaction, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingAsync(int batchSize, OutboxLease lease, CancellationToken ct)
            => new(_batch);

        public ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
        {
            Renewals++;
            _renewedSinceLastDispatch = true;
            return new(RenewResult);
        }

        public ValueTask<int> ReleaseLeasesAsync(IReadOnlyList<OutboxMessageId> ids, OutboxLease lease, CancellationToken ct)
            => new(0);

        public ValueTask<bool> MarkSucceededAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
        {
            Marks++;
            RenewalsBeforeDispatch.Add(_renewedSinceLastDispatch);
            _renewedSinceLastDispatch = false;
            return new(true);
        }

        public ValueTask<bool> MarkFailedAsync(
            OutboxMessageId id, int retryCount, DateTimeOffset nextRetryAt, OutboxLease lease, CancellationToken ct)
            => new(true);

        public ValueTask<bool> DeadLetterAsync(OutboxMessageId id, string error, OutboxLease lease, CancellationToken ct)
            => new(true);
    }
}
