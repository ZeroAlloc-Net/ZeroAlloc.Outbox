using System.Data.Common;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ZeroAlloc.TestHelpers;

namespace ZeroAlloc.Outbox.Tests;

/// <summary>
/// What one worker batch allocates. The store and dispatcher complete synchronously, so the whole
/// batch runs on the test thread and <see cref="AllocationGate"/>, which counts the calling
/// thread's allocations, sees all of it.
/// </summary>
/// <remarks>
/// Not run in parallel: another test's ActivityListener or MeterListener on "ZeroAlloc.Outbox"
/// would make the worker allocate activities and measurements on this thread.
/// </remarks>
[Collection(nameof(OutboxWorkerAllocationTests))]
[CollectionDefinition(nameof(OutboxWorkerAllocationTests), DisableParallelization = true)]
public sealed class OutboxWorkerAllocationTests
{
    private const string TypeName = "MyApp.Ping";
    private const int Iterations = 10;

    [Fact]
    public void IdlePoll_ResolvesNoDispatcher()
    {
        var resolutions = 0;
        var store = new SyncStore(0);
        using var provider = BuildProvider(store, services =>
            services.AddTransient<IOutboxTypeDispatcher>(_ =>
            {
                resolutions++;
                return new NoOpDispatcher();
            }));
        var worker = CreateWorker(provider);

        for (var i = 0; i < 5; i++)
            RunBatch(worker);

        resolutions.Should().Be(0, "an idle poll has nothing to dispatch");
    }

    [OptimizedBuildFact]
    public void IdlePoll_AllocatesOnlyItsScope()
    {
        var store = new SyncStore(0);
        using var provider = BuildProvider(store, services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher()));
        var worker = CreateWorker(provider);

        // 128 B is the poll's DI scope, which the store's resolution needs; nothing else is
        // allocated until something is claimed.
        AllocationGate.AssertBudget(128, Iterations, () => RunBatch(worker), "idle poll");
    }

    [OptimizedBuildFact]
    public void DispatchLoop_AllocatesNothingPerMessage()
    {
        using var oneProvider = BuildProvider(new SyncStore(1), services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher()));
        using var manyProvider = BuildProvider(new SyncStore(33), services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher()));
        var one = CreateWorker(oneProvider);
        var many = CreateWorker(manyProvider);

        var oneBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(one));
        var manyBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(many));

        (manyBytes - oneBytes).Should().Be(0,
            "with no dashboard publisher, recording a dispatch outcome allocates nothing per message");
    }

    [OptimizedBuildFact]
    public void DispatchLoop_WithPendingStore_PerMessageAllocation()
    {
        var oneStore = new SyncStore(1, pending: true);
        var manyStore = new SyncStore(33, pending: true);
        using var oneProvider = BuildProvider(oneStore, services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher(pending: true)));
        using var manyProvider = BuildProvider(manyStore, services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher(pending: true)));
        var one = CreateWorker(oneProvider);
        var many = CreateWorker(manyProvider);

        var oneBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(one));
        var manyBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(many));

        // 32 more messages. Each message awaits a renew, a dispatch and a mark, none of which has
        // completed when it is awaited, so this is the cost of the worker's own async state: the
        // state-machine boxes of ProcessEntryAsync and RecordOutcomeAsync.
        (manyBytes - oneBytes).Should().Be(32 * ExpectedBytesPerPendingMessage);
    }

    /// <summary>What one message costs the worker when its store and dispatcher suspend on every await.</summary>
    private const int ExpectedBytesPerPendingMessage = 736;

    private static ServiceProvider BuildProvider(IOutboxStore store, Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(store);
        configure(services);
        return services.BuildServiceProvider();
    }

    private static OutboxWorkerService CreateWorker(IServiceProvider provider) => new(
        provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new OutboxOptions { HostId = "alloc-test", BatchSize = 64 }),
        NullLogger<OutboxWorkerService>.Instance);

    private static void RunBatch(OutboxWorkerService worker)
    {
        // Checked without an assertion library, which would allocate inside the measurement.
        var task = worker.ProcessBatchAsync(CancellationToken.None);
        if (!task.IsCompletedSuccessfully)
            throw new InvalidOperationException("Every call in the batch should complete synchronously.");
    }

    private sealed class NoOpDispatcher(bool pending = false) : IOutboxTypeDispatcher
    {
        private readonly InlineSource<bool> _source = new();

        public string TypeName => OutboxWorkerAllocationTests.TypeName;

        public ValueTask DispatchAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
            => pending ? new ValueTask(_source.Start(true), _source.Version) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// A value task source that is pending when awaited and completes inside the await's
    /// registration, on the calling thread. The awaiting method really suspends, so its state
    /// machine is boxed, yet everything stays on the measured thread. One source serves one
    /// outstanding operation at a time, which is all the worker does.
    /// </summary>
    private sealed class InlineSource<T> : IValueTaskSource<T>, IValueTaskSource
    {
        private T _result = default!;
        private bool _completed;

        public short Version => 0;

        public InlineSource<T> Start(T result)
        {
            _result = result;
            _completed = false;
            return this;
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _completed ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

        public void OnCompleted(
            Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _completed = true;
            continuation(state);
        }

        T IValueTaskSource<T>.GetResult(short token) => _result;

        void IValueTaskSource.GetResult(short token)
        {
        }
    }

    /// <summary>Hands out the same claimed batch on every poll, and every call succeeds synchronously.</summary>
    private sealed class SyncStore : IOutboxStore
    {
        private readonly IReadOnlyList<OutboxEntry> _batch;
        private readonly bool _pending;
        private readonly InlineSource<bool> _bool = new();

        public SyncStore(int count, bool pending = false)
        {
            _pending = pending;
            var batch = new List<OutboxEntry>(count);
            for (var i = 0; i < count; i++)
            {
                batch.Add(new OutboxEntry
                {
                    Id = OutboxMessageId.New(),
                    TypeName = OutboxWorkerAllocationTests.TypeName,
                    RawPayload = [1],
                    RetryCount = 0,
                    CreatedAt = DateTimeOffset.UnixEpoch,
                });
            }

            _batch = batch.AsReadOnly();
        }

        public ValueTask EnqueueAsync(
            string typeName, ReadOnlyMemory<byte> payload, DbTransaction? transaction, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingAsync(int batchSize, OutboxLease lease, CancellationToken ct)
            => new(_batch);

        public ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct) => Bool();

        public ValueTask<int> ReleaseLeasesAsync(IReadOnlyList<OutboxMessageId> ids, OutboxLease lease, CancellationToken ct)
            => new(0);

        public ValueTask<bool> MarkSucceededAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct) => Bool();

        public ValueTask<bool> MarkFailedAsync(
            OutboxMessageId id, int retryCount, DateTimeOffset nextRetryAt, OutboxLease lease, CancellationToken ct)
            => Bool();

        public ValueTask<bool> DeadLetterAsync(OutboxMessageId id, string error, OutboxLease lease, CancellationToken ct)
            => Bool();

        private ValueTask<bool> Bool()
            => _pending ? new ValueTask<bool>(_bool.Start(true), _bool.Version) : new ValueTask<bool>(true);
    }
}
