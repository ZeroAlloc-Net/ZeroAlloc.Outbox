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

    [Fact]
    public void Batch_BuildsOnlyTheDispatchersOfTheTypesItCarries()
    {
        var built = new Dictionary<string, int>(StringComparer.Ordinal);
        using var provider = BuildProvider(new SyncStore(3), services =>
        {
            // Registered the way the generator does it: once plain and once keyed by type name.
            foreach (var name in new[] { TypeName, "MyApp.Other", "MyApp.Another" })
            {
                services.AddTransient<IOutboxTypeDispatcher>(_ => Build(name));
                services.AddKeyedTransient<IOutboxTypeDispatcher>(name, (_, _) => Build(name));
            }

            IOutboxTypeDispatcher Build(string name)
            {
                built[name] = built.GetValueOrDefault(name) + 1;
                return new NamedDispatcher(name, () => { });
            }
        });
        var worker = CreateWorker(provider);

        RunBatch(worker);
        var afterFirst = new Dictionary<string, int>(built, StringComparer.Ordinal);
        RunBatch(worker);
        RunBatch(worker);

        // The first batch builds every dispatcher once to learn which ones the container can build by key.
        afterFirst["MyApp.Other"].Should().BeGreaterThan(0);
        built["MyApp.Other"].Should().Be(afterFirst["MyApp.Other"], "no later batch carries that type");
        built["MyApp.Another"].Should().Be(afterFirst["MyApp.Another"]);
        built[TypeName].Should().Be(afterFirst[TypeName] + 2, "each later batch builds the one dispatcher it needs");
    }

    [Fact]
    public void Batch_UsesTheDispatcherTheApplicationReplacedAGeneratedOneWith()
    {
        var generated = 0;
        var replacement = 0;
        using var provider = BuildProvider(new SyncStore(1), services =>
        {
            services.AddTransient<IOutboxTypeDispatcher>(_ => new NamedDispatcher(TypeName, () => generated++));
            services.AddKeyedTransient<IOutboxTypeDispatcher>(
                TypeName, (_, _) => new NamedDispatcher(TypeName, () => generated++));

            // Registered later, so it wins the plain sequence; the keyed registration knows nothing of it.
            services.AddTransient<IOutboxTypeDispatcher>(_ => new ReplacementDispatcher(() => replacement++));
        });
        var worker = CreateWorker(provider);

        RunBatch(worker);
        RunBatch(worker);

        replacement.Should().Be(2);
        generated.Should().Be(0);
    }

    [Fact]
    public void Batch_UsesTheReplacementWhenTheGeneratedDispatcherCannotBeBuilt()
    {
        // The application removed the generated plain registration and put its own in place. The keyed
        // one is still there and needs a service the application has no use for, a serializer say.
        var replacement = 0;
        using var provider = BuildProvider(new SyncStore(1), services =>
        {
            services.AddKeyedTransient<IOutboxTypeDispatcher>(
                TypeName, (_, _) => throw new InvalidOperationException("No service for type 'IOutboxSerializer'."));
            services.AddTransient<IOutboxTypeDispatcher>(_ => new ReplacementDispatcher(() => replacement++));
        });
        var worker = CreateWorker(provider);

        RunBatch(worker);
        RunBatch(worker);

        replacement.Should().Be(2);
    }

    [Fact]
    public void Batch_UsesTheReplacementWhenADecoratorGivesBothRegistrationsOneRuntimeType()
    {
        // WithTelemetry wraps every registration, plain and keyed, in one decorator type, so the
        // runtime type of the keyed candidate and of the sequence winner is the same either way.
        var generated = 0;
        var replacement = 0;
        using var provider = BuildProvider(new SyncStore(1), services =>
        {
            services.AddTransient<IOutboxTypeDispatcher>(
                _ => new DecoratingDispatcher(new NamedDispatcher(TypeName, () => generated++)));
            services.AddKeyedTransient<IOutboxTypeDispatcher>(
                TypeName, (_, _) => new DecoratingDispatcher(new NamedDispatcher(TypeName, () => generated++)));
            services.AddTransient<IOutboxTypeDispatcher>(
                _ => new DecoratingDispatcher(new ReplacementDispatcher(() => replacement++)));
        });
        var worker = CreateWorker(provider);

        RunBatch(worker);
        RunBatch(worker);
        RunBatch(worker);

        replacement.Should().Be(3, "every batch uses the application's replacement");
        generated.Should().Be(0);
    }

    [Fact]
    public void Batch_StillBuildsByKeyWhenADecoratorWrapsTheSameDispatcherInBothRegistrations()
    {
        var built = 0;
        using var provider = BuildProvider(new SyncStore(1), services =>
        {
            services.AddTransient<IOutboxTypeDispatcher>(_ => Build());
            services.AddKeyedTransient<IOutboxTypeDispatcher>(TypeName, (_, _) => Build());
            services.AddTransient<IOutboxTypeDispatcher>(_ => new DecoratingDispatcher(new NamedDispatcher("MyApp.Other", () => { })));
            services.AddKeyedTransient<IOutboxTypeDispatcher>(
                "MyApp.Other", (_, _) => new DecoratingDispatcher(new NamedDispatcher("MyApp.Other", () => { })));

            IOutboxTypeDispatcher Build()
            {
                built++;
                return new DecoratingDispatcher(new NamedDispatcher(TypeName, () => { }));
            }
        });
        var worker = CreateWorker(provider);

        RunBatch(worker);
        var afterFirst = built;
        RunBatch(worker);
        RunBatch(worker);

        built.Should().Be(afterFirst + 2, "each later batch builds only the one dispatcher it needs");
    }

    [OptimizedBuildFact]
    public void PollOf50_AllocatesOnlyItsScopeItsDispatcherAndItsProgress()
    {
        // The registration the generator emits: the dispatcher transient, plain and keyed by type name.
        using var provider = BuildProvider(new SyncStore(50), services =>
        {
            services.AddTransient<IOutboxTypeDispatcher>(_ => new NamedDispatcher(TypeName, static () => { }));
            services.AddKeyedTransient<IOutboxTypeDispatcher>(
                TypeName, static (_, _) => new NamedDispatcher(TypeName, static () => { }));
        });
        var worker = CreateWorker(provider);
        RunBatch(worker); // the first batch builds every dispatcher once, to learn which are keyed

        var bytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(worker));

        // 128 B for the poll's scope, 32 B for the dispatcher the batch carries, and 32 B for the
        // batch's progress cursor. Nothing is allocated per entry, and the figure does not grow
        // with the number of registered types. It was 216 B while every batch resolved the whole
        // sequence into an array. docs/performance.md quotes this figure.
        bytes.Should().Be(192);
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
    public void DispatchLoop_WithPendingStore_AllocatesNothingPerMessage()
        => AssertPendingStoreAllocatesNothingPerMessage(renews: false);

    [OptimizedBuildFact]
    public void DispatchLoop_WithPendingStoreAndRenewals_AllocatesNothingPerMessage()
        => AssertPendingStoreAllocatesNothingPerMessage(renews: true);

    private static void AssertPendingStoreAllocatesNothingPerMessage(bool renews)
    {
        var oneStore = new SyncStore(1, pending: true);
        var manyStore = new SyncStore(33, pending: true);
        using var oneProvider = BuildProvider(oneStore, services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher(pending: true)));
        using var manyProvider = BuildProvider(manyStore, services =>
            services.AddSingleton<IOutboxTypeDispatcher>(new NoOpDispatcher(pending: true)));
        var one = CreateWorker(oneProvider);
        var many = CreateWorker(manyProvider);
        if (renews)
        {
            // By this clock the claim is older than a quarter of its lease at every message.
            one.Clock = new LeapingClock();
            many.Clock = new LeapingClock();
        }

        RunBatch(many);
        manyStore.Renewals.Should().Be(renews ? 33 : 0);

        var oneBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(one));
        var manyBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(many));

        // 32 more messages. Each awaits a dispatch and a mark that have not completed when awaited,
        // and a renewal before them once the claim is old enough. The pooled state machines of ProcessEntryAsync and RecordOutcomeAsync are reused,
        // so a message costs nothing (736 B per message before they were pooled).
        (manyBytes - oneBytes).Should().Be(0);
    }

    [OptimizedBuildFact]
    public void DispatchLoop_ResolvesOnlyTheTypesInTheBatch()
    {
        // The three types are the generator's own output, registered the way a consumer does.
        var typeName = new StructEnqueueMessageOutboxTypeDispatcher(new DefaultSerializer(), new NoOpMessageDispatcher())
            .TypeName;
        using var oneProvider = BuildGeneratedProvider(new SyncStore(5, typeName: typeName),
            builder => builder.AddStructEnqueueMessageOutbox());
        using var threeProvider = BuildGeneratedProvider(new SyncStore(5, typeName: typeName),
            builder => builder.AddStructEnqueueMessageOutbox().AddClassEnqueueMessageOutbox()
                .AddMemoryPackStructMessageOutbox());
        var one = CreateWorker(oneProvider);
        var three = CreateWorker(threeProvider);

        var oneBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(one));
        var threeBytes = AllocationGate.MeasureBytesPerCall(Iterations, () => RunBatch(three));

        // Registering two more message types costs a batch that does not carry them nothing.
        (threeBytes - oneBytes).Should().Be(0);
    }

    private static ServiceProvider BuildGeneratedProvider(IOutboxStore store, Action<IOutboxBuilder> register)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(store);
        services.AddSingleton<IOutboxSerializer>(new DefaultSerializer());
        services.AddSingleton<IOutboxDispatcher<StructEnqueueMessage>>(new NoOpMessageDispatcher());
        services.AddSingleton<IOutboxDispatcher<ClassEnqueueMessage>>(new NoOpMessageDispatcher());
        services.AddSingleton<IOutboxDispatcher<MemoryPackStructMessage>>(new NoOpMessageDispatcher());
        register(services.AddOutbox());
        return services.BuildServiceProvider();
    }

    /// <summary>Hands out default values: the dispatch under test does not read the message.</summary>
    private sealed class DefaultSerializer : IOutboxSerializer
    {
        public ReadOnlyMemory<byte> Serialize<T>(T value) => ReadOnlyMemory<byte>.Empty;

        public T Deserialize<T>(ReadOnlyMemory<byte> data) => default!;
    }

    private sealed class NoOpMessageDispatcher
        : IOutboxDispatcher<StructEnqueueMessage>, IOutboxDispatcher<ClassEnqueueMessage>,
            IOutboxDispatcher<MemoryPackStructMessage>
    {
        public ValueTask DispatchAsync(StructEnqueueMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DispatchAsync(ClassEnqueueMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DispatchAsync(MemoryPackStructMessage message, CancellationToken ct) => ValueTask.CompletedTask;
    }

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

    /// <summary>A clock on which an hour passes between any two readings.</summary>
    private sealed class LeapingClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks += TimeSpan.TicksPerHour;
    }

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

    private sealed class NamedDispatcher(string typeName, Action onDispatch) : IOutboxTypeDispatcher
    {
        public string TypeName => typeName;

        public ValueTask DispatchAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            onDispatch();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Stands in for a decorator such as the telemetry one: one runtime type over any inner dispatcher.</summary>
    private sealed class DecoratingDispatcher(IOutboxTypeDispatcher inner)
        : IOutboxTypeDispatcher, IDecoratedOutboxTypeDispatcher
    {
        public IOutboxTypeDispatcher Inner => inner;

        public string TypeName => inner.TypeName;

        public ValueTask DispatchAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
            => inner.DispatchAsync(payload, ct);
    }

    private sealed class ReplacementDispatcher(Action onDispatch) : IOutboxTypeDispatcher
    {
        public string TypeName => OutboxWorkerAllocationTests.TypeName;

        public ValueTask DispatchAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            onDispatch();
            return ValueTask.CompletedTask;
        }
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

        public SyncStore(int count, bool pending = false, string typeName = OutboxWorkerAllocationTests.TypeName)
        {
            _pending = pending;
            var batch = new List<OutboxEntry>(count);
            for (var i = 0; i < count; i++)
            {
                batch.Add(new OutboxEntry
                {
                    Id = OutboxMessageId.New(),
                    TypeName = typeName,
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

        public int Renewals { get; private set; }

        public ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
        {
            Renewals++;
            return Bool();
        }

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
