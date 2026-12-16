using System.Data.Async;
using System.Data.Async.Adapters;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ZeroAlloc.TestHelpers;

namespace ZeroAlloc.Outbox.Orm.Tests;

/// <summary>
/// What an enqueue allocates. Microsoft.Data.Sqlite completes its async calls synchronously, so
/// each enqueue runs on the test thread and <see cref="AllocationGate"/>, which counts the
/// calling thread's allocations, sees all of it. SQLite copies a bound blob into native memory, not onto the managed heap.
/// </summary>
/// <remarks>
/// Not run in parallel: while other tests keep calling methods for the first time, the runtime
/// holds tiered compilation back, and the gate gives up on reaching steady state.
/// </remarks>
[Collection(nameof(OrmOutboxStoreAllocationTests))]
[CollectionDefinition(nameof(OrmOutboxStoreAllocationTests), DisableParallelization = true)]
public sealed class OrmOutboxStoreAllocationTests
{
    // Large enough that a copy of it dwarfs everything else an insert allocates.
    private static readonly byte[] s_payload = new byte[32 * 1024];

    [Fact]
    public async Task Enqueue_Binds_The_Serialized_Array_Without_Copying_It()
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var store = new OrmOutboxStore(await fx.ConnectAsync());

        var bytes = Measure(() => store.EnqueueAsync("Test.Cmd", s_payload, transaction: null, CancellationToken.None));

        bytes.Should().BeLessThan(s_payload.Length, "the payload array is bound as it is, not copied");
    }

    [Fact]
    public async Task EnqueueInTransaction_Binds_The_Serialized_Array_Without_Copying_It()
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var connection = await fx.ConnectAsync();
        var store = new OrmOutboxStore(connection);
        var tx = await connection.BeginTransactionAsync();
        await using var _ = tx.ConfigureAwait(false);

        var bytes = Measure(() => store.EnqueueInTransactionAsync("Test.Cmd", s_payload, tx, CancellationToken.None));

        bytes.Should().BeLessThan(s_payload.Length, "the payload array is bound as it is, not copied");
    }

    [Fact]
    public async Task Enqueue_With_A_DbTransaction_On_The_Stores_Connection_Binds_Without_Copying()
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var connection = (AdapterDbConnection)await fx.ConnectAsync();
        var store = new OrmOutboxStore(connection);
        var tx = await ((DbConnection)connection).BeginTransactionAsync();
        await using var _ = tx.ConfigureAwait(false);

        var bytes = Measure(() => store.EnqueueAsync("Test.Cmd", s_payload, tx, CancellationToken.None));

        bytes.Should().BeLessThan(s_payload.Length, "the payload array is bound as it is, not copied");
    }

    [Fact]
    public async Task Enqueue_Of_A_Slice_Still_Writes_Exactly_The_Slice()
    {
        // A payload that is part of a larger array cannot be bound as that array: the store
        // must copy exactly the slice.
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var store = new OrmOutboxStore(await fx.ConnectAsync());
        byte[] buffer = [9, 1, 2, 3, 9];

        await store.EnqueueAsync("Test.Cmd", buffer.AsMemory(1, 3), transaction: null, CancellationToken.None);

        var claimed = await store.ClaimPendingAsync(10, new OutboxLease("host", TimeSpan.FromMinutes(1)), CancellationToken.None);
        claimed.Should().ContainSingle().Which.RawPayload.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Serializing_And_Enqueuing_A_Message_Copies_Its_Payload_Once()
    {
        // The whole enqueue a generated writer runs: DispatchingOutboxSerializer over the
        // SerializerDispatcher generated for this assembly, then the store. The serializer writes
        // into a reused writer and copies the bytes once into an exact-size array, which the store
        // binds as it is, so the payload appears on the heap once.
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var store = new OrmOutboxStore(await fx.ConnectAsync());
        var serializer = new DispatchingOutboxSerializer(new SerializerDispatcher());
        var message = new LargeOrmMessage(new string('x', 32 * 1024));
        var payloadLength = serializer.Serialize(message).Length;

        var bytes = Measure(() => store.EnqueueAsync(
            "Test.Large", serializer.Serialize(message), transaction: null, CancellationToken.None));

        bytes.Should().BeLessThan(payloadLength + payloadLength / 2, "the payload is allocated once, not copied again");
    }

    // The store is scoped, so a worker poll and every request scope builds one. A store holds no
    // SQL: the generated repository builds it on its first statement call and the ORM keeps it per
    // table and quote flag. What construction costs is the store and its repository.
    private const long StoreBytes = 80; // the store, 40 bytes, and its repository, 40

    // The measured store must escape. Left unused, the Release JIT can stack-allocate it and the
    // gate reads 40 bytes instead of 80.
    private static OrmOutboxStore? s_sink;

    [Theory]
    [InlineData(OutboxOrmDialect.Sqlite, "OutboxMessages", false)]
    [InlineData(OutboxOrmDialect.Postgres, "\"OutboxMessages\"", true)]
    [InlineData(OutboxOrmDialect.SqlServer, "[Outbox]", true)]
    public async Task Constructing_A_Store_Builds_No_Sql(OutboxOrmDialect dialect, string table, bool quote)
    {
        await using var fx = new SqliteFixture();
        var connection = await fx.ConnectAsync();
        _ = new OrmOutboxStore(connection, dialect, table, quote); // warms the type and the ORM memo path

        var bytes = AllocationGate.MeasureBytesPerCall(
            100, () => s_sink = new OrmOutboxStore(connection, dialect, table, quote));

        bytes.Should().Be(StoreBytes);
    }

    [Fact]
    public async Task Resolving_A_Pipelines_Store_From_A_Scope_Builds_No_Sql()
    {
        await using var fx = new SqliteFixture();
        var services = new ServiceCollection();
        services.AddSingleton(await fx.ConnectAsync());
        services.AddOutbox("p", _ => { }).WithOrm(OutboxOrmDialect.Sqlite, o => o.TableName = "Custom");
        await using var sp = services.BuildServiceProvider();
        var scopes = sp.GetRequiredService<IServiceScopeFactory>();
        using (var warm = scopes.CreateScope())
            _ = warm.ServiceProvider.GetRequiredKeyedService<OrmOutboxStore>("p");

        var withScope = AllocationGate.MeasureBytesPerCall(100, () =>
        {
            using var scope = scopes.CreateScope();
            _ = scope.ServiceProvider.GetRequiredKeyedService<OrmOutboxStore>("p");
        });
        var scopeOnly = AllocationGate.MeasureBytesPerCall(100, () =>
        {
            using var scope = scopes.CreateScope();
        });

        (withScope - scopeOnly).Should().BeLessThan(300, "the store and its repository, with no SQL strings");
    }

    // What it costs to enlist an enqueue in a transaction the caller began. Each figure is the
    // difference to the same insert over the ORM's own transaction, so the SQLite and ORM cost of
    // the insert itself, which an upgrade moves, cancels out.
    [Fact]
    public async Task Enqueue_With_A_DbTransaction_Adds_Nothing_To_The_Insert_On_The_Stores_Connection()
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var connection = (AdapterDbConnection)await fx.ConnectAsync();
        var store = new OrmOutboxStore(connection);
        var dbTransaction = await ((DbConnection)connection).BeginTransactionAsync();
        await using var _ = dbTransaction.ConfigureAwait(false);
        var asyncTransaction = new AdapterDbTransaction(dbTransaction, connection);

        var wrapped = Least(() => MeasureEnqueue(() => store.EnqueueAsync("Test.Cmd", s_small, dbTransaction, default)));
        var direct = Least(() => MeasureEnqueue(() => store.EnqueueInTransactionAsync("Test.Cmd", s_small, asyncTransaction, default)));

        // It was 32 B, the AdapterDbTransaction built for every call.
        (wrapped - direct).Should().Be(0);
    }

    [Fact]
    public async Task Enqueue_On_A_Foreign_Connection_Adds_Nothing_To_The_Insert_On_The_Stores_Connection()
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var own = (AdapterDbConnection)await fx.ConnectAsync();
        var store = new OrmOutboxStore(own);
        var foreignRaw = await fx.OpenRawAsync();
        await using var __ = foreignRaw.ConfigureAwait(false);
        var foreign = (AdapterDbConnection)foreignRaw.AsAsync();

        // The shared-cache database admits one writing transaction at a time, so the store's own
        // is measured and committed before the foreign one begins.
        long onOwn;
        var ownTransaction = await ((IAsyncDbConnection)own).BeginTransactionAsync();
        await using (ownTransaction.ConfigureAwait(false))
        {
            onOwn = Least(() => MeasureEnqueue(() => store.EnqueueInTransactionAsync("Test.Cmd", s_small, ownTransaction, default)));
            await ownTransaction.CommitAsync();
        }

        var dbTransaction = await foreignRaw.BeginTransactionAsync();
        await using var _ = dbTransaction.ConfigureAwait(false);
        var foreignTransaction = new AdapterDbTransaction(dbTransaction, foreign);
        var preWrapped = Least(() => MeasureEnqueue(() => store.EnqueueInTransactionAsync("Test.Cmd", s_small, foreignTransaction, default)));
        var fromDbTransaction = Least(() => MeasureEnqueue(() => store.EnqueueAsync("Test.Cmd", s_small, dbTransaction, default)));

        // It was a repository per call, 40 B, for the foreign connection, and on top of that the
        // adapters built from the DbTransaction, 120 B.
        (preWrapped - onOwn).Should().Be(0, "the repository over a foreign connection is kept");
        (fromDbTransaction - preWrapped).Should().Be(0, "the adapters over a DbTransaction are kept");
    }

    [Fact]
    public async Task One_Enqueue_Per_Transaction_Pays_Only_For_The_Wrapper_It_Always_Paid_For()
    {
        // The common unit of work: a fresh transaction, one enqueue, a commit. Nothing is reused
        // between calls, so the cache must not cost such a call anything on top of the wrapper
        // main always built: its 40 B over the insert on a wrapper built beforehand, which is the
        // 32 B AdapterDbTransaction and 8 B of the async path. Each reading is the least of many
        // fresh transactions, which drops tier-up noise; the insert's own cost cancels out.
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var connection = (AdapterDbConnection)await fx.ConnectAsync();
        var store = new OrmOutboxStore(connection);

        var wrapped = long.MaxValue;
        var direct = long.MaxValue;
        for (var i = 0; i < 300; i++)
        {
            var tx = await ((DbConnection)connection).BeginTransactionAsync();
            await using (tx.ConfigureAwait(false))
            {
                wrapped = Math.Min(wrapped, BytesOf(() => store.EnqueueAsync("Test.Cmd", s_small, tx, default)));
                await tx.CommitAsync();
            }

            var tx2 = await ((DbConnection)connection).BeginTransactionAsync();
            await using (tx2.ConfigureAwait(false))
            {
                var prebuilt = new AdapterDbTransaction(tx2, connection);
                direct = Math.Min(direct, BytesOf(() => store.EnqueueInTransactionAsync("Test.Cmd", s_small, prebuilt, default)));
                await tx2.CommitAsync();
            }
        }

        (wrapped - direct).Should().Be(40, "what origin/main allocated, and no cache entry for a transaction used once");
    }

    private static long BytesOf(Func<ValueTask> enqueue)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(enqueue);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static readonly byte[] s_small = [1, 2, 3];

    private static long MeasureEnqueue(Func<ValueTask> enqueue)
        => AllocationGate.MeasureBytesPerCall(200, () => Run(enqueue));

    // A lease that is over as soon as it is taken, so every claim finds the same rows again.
    private static readonly OutboxLease s_instantLease = new("alloc-test", TimeSpan.Zero);

    [Theory]
    [InlineData(0, 0L)]
    [InlineData(10, 824L)]
    public async Task ClaimPending_Adds_Nothing_To_The_Repository_But_The_Entries(int rows, long expected)
    {
        await using var fx = new SqliteFixture();
        await fx.MigrateAsync();
        var connection = await fx.ConnectAsync();
        var store = new OrmOutboxStore(connection);
        var repo = OutboxStatements.Create(OutboxOrmDialect.Sqlite, connection, OrmOutboxOptions.DefaultTableName, false);
        for (var i = 0; i < rows; i++)
            await store.EnqueueAsync("Test.Cmd", new byte[] { 1, 2, 3 }, transaction: null, CancellationToken.None);

        // The repository's own reading of the rows is the ORM's cost. What the store adds is the
        // entries it hands the worker.
        // Each is measured in three rounds and keeps its least reading: the gate can return a reading
        // that still holds a few bytes of tier-up work from another thread.
        var repoBytes = Least(() => AllocationGate.MeasureBytesPerCall(200, () =>
        {
            var now = DateTimeOffset.UtcNow;
            var claim = repo.ClaimPendingAsync(0, now, now, "alloc-test", 64, CancellationToken.None);
            if (!claim.IsCompletedSuccessfully || claim.Result.Count != rows)
                throw new InvalidOperationException("SQLite should complete the claim synchronously and find every row.");
        }));
        var storeBytes = Least(() => AllocationGate.MeasureBytesPerCall(200, () =>
        {
            var claim = store.ClaimPendingAsync(64, s_instantLease, CancellationToken.None);
            if (!claim.IsCompletedSuccessfully || claim.Result.Count != rows)
                throw new InvalidOperationException("SQLite should complete the claim synchronously and find every row.");
        }));

        // The entries: one array of 10 references, 104 B, plus one 72 B object per row. It was 896 B
        // for 10 rows and 32 B for none while the store built a List and copied into it.
        (storeBytes - repoBytes).Should().Be(expected);
    }

    private static long Least(Func<long> measure) => Math.Min(measure(), Math.Min(measure(), measure()));

    private static long Measure(Func<ValueTask> enqueue) =>
        AllocationGate.MeasureBytesPerCall(10, () => Run(enqueue));

    private static void Run(Func<ValueTask> enqueue)
    {
        var pending = enqueue();
        if (!pending.IsCompletedSuccessfully)
            throw new InvalidOperationException("SQLite should complete the enqueue synchronously.");
    }
}
