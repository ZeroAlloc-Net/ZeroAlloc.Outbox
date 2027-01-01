using System.Data.Async;
using System.Data.Async.Adapters;
using System.Data.Common;
using System.Runtime.InteropServices;

namespace ZeroAlloc.Outbox.Orm;

/// <summary>
/// <see cref="IOutboxStore"/> backed by ZeroAlloc.ORM. Raw SQL with
/// compile-time parameter binding, no change tracker, and nothing that reflects
/// at runtime.
/// </summary>
/// <remarks>
/// <para>
/// Writes the same <c>OutboxMessages</c> table as the EF Core adapter, with the
/// same status values, so the two can be swapped without a data migration.
/// </para>
/// <para>
/// State transitions follow <see cref="OutboxMessageFsm"/>, the same machine the
/// EF Core adapter uses. Each mark is one conditional <c>UPDATE</c> guarded by
/// the row still being pending, which is exactly the set of states from which
/// Dispatch, Fail and Exhaust are legal, and by the row still being leased by
/// the marking host. So the database, not a separate read, decides the
/// transition: only the current lease holder can move the row, so of two
/// concurrent marks from different hosts exactly one wins, and a terminal state
/// is never overwritten. The lease expiry is not checked, so a host whose lease
/// expired without being taken over can still record its outcome.
/// </para>
/// <para>
/// This implements <see cref="IOutboxStore"/> and <see cref="IOutboxRequeue"/>, the one operator
/// action that needs no dashboard: moving a dead-lettered message back to pending. The rest of the
/// dashboard's <c>IOutboxDashboardStore</c> is a distinctly larger surface — aggregate
/// views, projections, the other operator actions — and is deliberately left out rather
/// than stubbed, so a dashboard pointed at this store fails at registration
/// instead of silently reporting nothing.
/// </para>
/// </remarks>
public sealed class OrmOutboxStore : IOutboxStore, IOutboxRequeue
{
    private readonly IAsyncDbConnection _connection;
    private readonly IOutboxStatements _repo;

    /// <summary>
    /// What an enqueue that enlisted in a caller's transaction keeps for the next one. A unit of
    /// work usually enqueues several messages in one transaction, so the second reuses the ORM
    /// wrapper of the transaction and the repository over a foreign connection instead of building
    /// them again. It holds one of two things, so the store grows by a single reference. After a
    /// first enqueue it holds the bare <see cref="DbTransaction"/>, or the foreign connection of an
    /// enqueue on a pre-wrapped transaction, which costs nothing: one
    /// enqueue per transaction is the common workflow and must not pay for an entry it never
    /// reuses. After a second enqueue on the same transaction it holds an immutable
    /// <see cref="Enlistment"/>, swapped as a whole, so a call that races another sees one
    /// consistent entry. A race on the hint at worst caches early or late, and the identity checks
    /// keep every hit correct.
    /// </summary>
    private object? _enlistment;

    /// <summary>
    /// Creates a store over the application's connection.
    /// </summary>
    /// <param name="connection">The connection the outbox table lives on.</param>
    public OrmOutboxStore(IAsyncDbConnection connection)
        : this(connection, OutboxOrmDialect.Sqlite)
    {
    }

    /// <summary>
    /// Creates a store over the application's connection, for a specific
    /// database.
    /// </summary>
    /// <param name="connection">The connection the outbox table lives on.</param>
    /// <param name="dialect">
    /// Selects the batch-claim spelling. Only the batch claim differs; every
    /// other statement is plain ANSI.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dialect"/> is not a defined <see cref="OutboxOrmDialect"/> value.</exception>
    public OrmOutboxStore(IAsyncDbConnection connection, OutboxOrmDialect dialect)
        : this(connection, dialect, OrmOutboxOptions.DefaultTableName)
    {
    }

    /// <summary>
    /// Creates a store over the application's connection, for a specific database and outbox
    /// table.
    /// </summary>
    /// <param name="connection">The connection the outbox table lives on.</param>
    /// <param name="dialect">
    /// Selects the batch-claim spelling. Only the batch claim differs; every
    /// other statement is plain ANSI.
    /// </param>
    /// <param name="tableName">
    /// The outbox table, used verbatim in every statement, so quote it yourself where the
    /// database needs it. It is trusted configuration, never user input.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dialect"/> is not a defined <see cref="OutboxOrmDialect"/> value.</exception>
    public OrmOutboxStore(IAsyncDbConnection connection, OutboxOrmDialect dialect, string tableName)
        : this(connection, dialect, tableName, quoteColumns: false)
    {
    }

    /// <summary>
    /// Creates a store over the application's connection, for a specific database and outbox
    /// table, optionally quoting every column name.
    /// </summary>
    /// <param name="connection">The connection the outbox table lives on.</param>
    /// <param name="dialect">
    /// Selects the batch-claim spelling. Only the batch claim differs; every
    /// other statement is plain ANSI.
    /// </param>
    /// <param name="tableName">
    /// The outbox table, used verbatim in every statement, so quote it yourself where the
    /// database needs it. It is trusted configuration, never user input.
    /// </param>
    /// <param name="quoteColumns">
    /// Quotes every column name in the dialect's style, <c>"Id"</c> on PostgreSQL and SQLite and
    /// <c>[Id]</c> on SQL Server. Set it for a table whose columns were created quoted and mixed
    /// case, such as the one EF Core's PostgreSQL provider creates.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dialect"/> is not a defined <see cref="OutboxOrmDialect"/> value.</exception>
    public OrmOutboxStore(
        IAsyncDbConnection connection, OutboxOrmDialect dialect, string tableName, bool quoteColumns)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        _connection = connection;
        _repo = OutboxStatements.Create(dialect, connection, tableName, quoteColumns);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A non-null <paramref name="transaction"/> enlists the insert in it, through
    /// <see cref="EnqueueInTransactionAsync"/>. ORM callers already hold an
    /// <see cref="IAsyncDbTransaction"/> and should call that method directly.
    /// </remarks>
    public async ValueTask EnqueueAsync(
        string typeName,
        ReadOnlyMemory<byte> payload,
        DbTransaction? transaction,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(typeName);

        if (transaction is null)
        {
            var now = DateTimeOffset.UtcNow;
            await _repo.InsertAsync(
                OutboxMessageId.New().Value, typeName, AsArray(payload),
                (int)OrmOutboxMessageStatus.Pending, now, now, ct).ConfigureAwait(false);
            return;
        }

        var callerConnection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The supplied DbTransaction has no connection, which means it has already been "
                + "committed or rolled back. Enqueue inside an open transaction, or pass null to "
                + "write immediately.");

        // Wrap the caller's ADO.NET pair in the ORM's adapter so the insert takes one path. When
        // the transaction is on the connection this store already wraps, that wrapper is reused.
        var asyncTransaction = WrapTransaction(transaction, callerConnection);
        await EnqueueInTransactionAsync(typeName, payload, asyncTransaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists a serialized message payload inside a transaction the caller owns, so the row
    /// commits or rolls back together with the caller's other writes.
    /// </summary>
    /// <param name="typeName">The message type name the dispatcher routes on.</param>
    /// <param name="payload">The serialized message.</param>
    /// <param name="transaction">
    /// An open transaction, as returned by <see cref="IAsyncDbConnection.BeginTransactionAsync"/>.
    /// The insert runs on its <see cref="IAsyncDbTransaction.Connection"/>, not on the
    /// connection this store was created with.
    /// </param>
    /// <param name="ct">A token to cancel the operation.</param>
    /// <remarks>
    /// Works with any <see cref="IAsyncDbConnection"/>, not only one made by
    /// <c>AsAsync()</c>, so a caller never has to unwrap the ORM's transaction to a
    /// <see cref="DbTransaction"/>. To write immediately instead, call
    /// <see cref="EnqueueAsync"/> with a null transaction.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="typeName"/> or <paramref name="transaction"/> is null.
    /// </exception>
    public async ValueTask EnqueueInTransactionAsync(
        string typeName,
        ReadOnlyMemory<byte> payload,
        IAsyncDbTransaction transaction,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(transaction);

        var now = DateTimeOffset.UtcNow;

        // A transaction belongs to the connection that began it, and ADO.NET
        // rejects a command whose connection and transaction disagree. So the
        // insert runs on the caller's connection rather than the injected one:
        // enlisting means joining their unit of work, not borrowing their
        // transaction object. This is what makes the enqueue commit or roll back
        // together with whatever else the caller is writing. A transaction on this store's own
        // connection, the usual case, reuses the store's repository.
        var repo = ReferenceEquals(transaction.Connection, _connection)
            ? _repo
            : RepositoryOn(transaction.Connection);

        await repo.InsertInTransactionAsync(
            OutboxMessageId.New().Value, typeName, AsArray(payload),
            (int)OrmOutboxMessageStatus.Pending, now, now, transaction, ct)
            .ConfigureAwait(false);
    }

    private AdapterDbTransaction WrapTransaction(DbTransaction transaction, DbConnection callerConnection)
    {
        var last = Volatile.Read(ref _enlistment);
        if (last is Enlistment kept
            && ReferenceEquals(kept.Transaction, transaction)
            && ReferenceEquals(kept.Connection, callerConnection))
        {
            return kept.Wrapper!;
        }

        var asyncConnection = _connection is AdapterDbConnection own
            && ReferenceEquals((DbConnection)own, callerConnection)
                ? own
                : (AdapterDbConnection)callerConnection.AsAsync();
        var wrapper = new AdapterDbTransaction(transaction, asyncConnection);

        // The second enqueue in a row on one transaction is the first sign it is a unit of work
        // with more to come; the first only leaves the transaction as a hint.
        Volatile.Write(
            ref _enlistment,
            ReferenceEquals(last, transaction)
                ? new Enlistment(transaction, callerConnection, wrapper, null, null)
                : transaction);
        return wrapper;
    }

    private IOutboxStatements RepositoryOn(IAsyncDbConnection connection)
    {
        var last = Volatile.Read(ref _enlistment);
        if (last is Enlistment { ForeignRepository: not null } kept && ReferenceEquals(kept.ForeignConnection, connection))
            return kept.ForeignRepository;

        var repository = _repo.OnConnection(connection);

        // A connection seen twice in a row, or beside an entry that exists, keeps its repository;
        // a first sight leaves the connection as a hint, unless the slot already holds the hint of
        // the transaction this call is enlisting.
        if (last is Enlistment entry)
            Volatile.Write(ref _enlistment, entry with { ForeignConnection = connection, ForeignRepository = repository });
        else if (ReferenceEquals(last, connection))
            Volatile.Write(ref _enlistment, new Enlistment(null, null, null, connection, repository));
        else if (last is null or IAsyncDbConnection)
            Volatile.Write(ref _enlistment, connection);
        return repository;
    }

    private sealed record Enlistment(
        DbTransaction? Transaction,
        DbConnection? Connection,
        AdapterDbTransaction? Wrapper,
        IAsyncDbConnection? ForeignConnection,
        IOutboxStatements? ForeignRepository);

    // EnqueueDeferredAsync is deliberately not overridden. The EF Core adapter
    // overrides it to stage the row in the change tracker so the caller's own
    // SaveChanges commits it; there is no equivalent ambient unit of work here,
    // and inventing one would mean holding writes in memory with no defined
    // flush point. The interface's default sends it to EnqueueAsync with no
    // transaction, which writes immediately -- a documented fallback the
    // contract explicitly supports. Callers wanting transactional enqueue call
    // EnqueueInTransactionAsync, or pass their DbTransaction to EnqueueAsync, and
    // own the flush point themselves.

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingAsync(
        int batchSize, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        var now = DateTimeOffset.UtcNow;
        var rows = await _repo.ClaimPendingAsync(
            (int)OrmOutboxMessageStatus.Pending, now, now + lease.Duration, lease.HostId, batchSize, ct)
            .ConfigureAwait(false);

        // An idle poll is the common case, and the empty array is shared.
        if (rows.Count == 0)
            return Array.Empty<OutboxEntry>();

        // One array, filled in place: neither RETURNING nor OUTPUT promises an order, so it is
        // sorted oldest-first here.
        var result = new OutboxEntry[rows.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var row = rows[i];
            result[i] = new OutboxEntry
            {
                Id = new OutboxMessageId(row.Id),
                TypeName = row.TypeName,
                RawPayload = row.Payload,
                RetryCount = row.RetryCount,
                CreatedAt = row.CreatedAt,
            };
        }

        if (result.Length > 1)
            Array.Sort(result, static (a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        var now = DateTimeOffset.UtcNow;
        var changed = await _repo.RenewLeaseAsync(
            id.Value, lease.HostId, (int)OrmOutboxMessageStatus.Pending, now, now + lease.Duration, ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One conditional statement per id. ZeroAlloc.ORM binds a collection parameter only as
    /// BulkInsert rows and cannot expand it into an <c>IN (…)</c> list, and the list is at most
    /// one batch, released once on shutdown.
    /// </remarks>
    public async ValueTask<int> ReleaseLeasesAsync(
        IReadOnlyList<OutboxMessageId> ids, OutboxLease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ThrowIfNoHost(lease);

        var released = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            released += await _repo.ReleaseLeaseAsync(
                ids[i].Value, lease.HostId, (int)OrmOutboxMessageStatus.Pending, ct)
                .ConfigureAwait(false);
        }

        return released;
    }

    /// <inheritdoc />
    public async ValueTask<bool> MarkSucceededAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        var changed = await _repo.MarkProcessedAsync(
            id.Value, (int)OrmOutboxMessageStatus.Succeeded, DateTimeOffset.UtcNow,
            (int)OrmOutboxMessageStatus.Pending, lease.HostId, ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async ValueTask<bool> MarkFailedAsync(
        OutboxMessageId id, int retryCount, DateTimeOffset nextRetryAt, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        // Stays Pending: the status column records dispatch outcome, and a
        // message awaiting another attempt is still pending. Retry versus
        // first-attempt is carried by RetryCount. The retry time is stored in UTC like every
        // other timestamp: SQLite compares these as text, so a mixed offset would sort wrongly,
        // and a PostgreSQL timestamptz parameter rejects a non-zero offset.
        var changed = await _repo.MarkForRetryAsync(
            id.Value, retryCount, nextRetryAt.ToUniversalTime(), (int)OrmOutboxMessageStatus.Pending,
            lease.HostId, ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeadLetterAsync(
        OutboxMessageId id, string error, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        var changed = await _repo.DeadLetterAsync(
            id.Value, (int)OrmOutboxMessageStatus.DeadLetter, error, DateTimeOffset.UtcNow,
            (int)OrmOutboxMessageStatus.Pending, lease.HostId, ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One conditional <c>UPDATE</c> guarded by the row being dead-lettered, so the database decides
    /// and a message that is pending, leased or dispatched is never touched. The state in the
    /// exception is read only after a miss.
    /// </remarks>
    public async ValueTask RequeueAsync(OutboxMessageId id, CancellationToken ct)
    {
        var changed = await _repo.RequeueAsync(
            id.Value, (int)OrmOutboxMessageStatus.Pending, DateTimeOffset.UtcNow,
            (int)OrmOutboxMessageStatus.DeadLetter, ct)
            .ConfigureAwait(false);
        if (changed == 1) return;

        var row = await _repo.ReadStateAsync(id.Value, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Message {id} not found.");
        var state = (OrmOutboxMessageStatus)row.Status switch
        {
            OrmOutboxMessageStatus.Succeeded => OutboxMessageState.Dispatched,
            OrmOutboxMessageStatus.DeadLetter => OutboxMessageState.DeadLetter,
            _ => row.RetryCount == 0 ? OutboxMessageState.Pending : OutboxMessageState.Retry,
        };
        throw new InvalidOperationException($"Message {id} cannot be requeued in state {state}.");
    }

    /// <summary>
    /// The payload as the array the ORM binds. A serializer typically returns exactly one whole
    /// array, which is bound as it is; only a slice of a larger buffer is copied.
    /// </summary>
    /// <remarks>
    /// The array is only read, while the insert runs, so binding the caller's own array is safe.
    /// </remarks>
    private static byte[] AsArray(ReadOnlyMemory<byte> payload)
        => MemoryMarshal.TryGetArray(payload, out var segment)
            && segment.Offset == 0
            && segment.Array is { } array
            && segment.Count == array.Length
                ? array
                : payload.ToArray();

    // A default OutboxLease carries no host, and a null, empty or blank LockedBy would read as
    // unleased, and a blank one identifies no host.
    private static void ThrowIfNoHost(OutboxLease lease)
    {
        if (string.IsNullOrWhiteSpace(lease.HostId))
            throw new ArgumentException("The lease has no HostId.", nameof(lease));
    }
}
