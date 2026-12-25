using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ZeroAlloc.Collections;

namespace ZeroAlloc.Outbox.InMemory;

/// <summary>
/// Thread-safe in-memory <see cref="IOutboxStore"/> for use in tests and examples.
/// Not suitable for long-running production processes — throughput buckets accumulate
/// indefinitely and there is no persistence across process restarts.
/// </summary>
/// <remarks>
/// Implements <see cref="IDisposable"/>: call <see cref="Dispose"/> when the store is no
/// longer needed so the pooled backing arrays are returned to <see cref="System.Buffers.ArrayPool{T}"/>.
/// The DI container disposes singleton registrations automatically on host shutdown.
/// </remarks>
public sealed class InMemoryOutboxStore : IOutboxStore, IOutboxDashboardStore, IDisposable
{
    private readonly ConcurrentHeapSpanDictionary<OutboxMessageId, InMemoryOutboxEntry> _entries = new();
    private readonly ConcurrentHeapSpanDictionary<DateTimeOffset, ThroughputAccumulator> _throughput = new();

    // Serializes claimers against each other, so two of them never pick the same entry. The
    // per-entry lock still guards each entry's fields against the Mark* and dashboard methods.
    private readonly Lock _claimGate = new();

    // The entries still pending, so a claim looks at those and not at the Succeeded and DeadLetter
    // history the dashboard keeps. An entry joins on enqueue and requeue and leaves when it
    // succeeds, is dead-lettered or is cancelled, always under its own lock. This lock is a leaf:
    // nothing else is taken while it is held, so an entry lock may be held when it is taken.
    // A claim copies the set to _candidates under it, then checks each entry under its own lock,
    // so an entry that moved in between is skipped there.
    private readonly Lock _pendingGate = new();
    private readonly HashSet<InMemoryOutboxEntry> _pending = [];
    private readonly List<InMemoryOutboxEntry> _candidates = [];

    public ValueTask EnqueueAsync(
        string typeName,
        ReadOnlyMemory<byte> payload,
        DbTransaction? transaction,
        CancellationToken ct)
        => EnqueueAsync(typeName, payload, transaction, ct, afterPublish: null);

    /// <summary>The entries in the pending index; a test reads it to see that a cancelled one left.</summary>
    internal int PendingCount
    {
        get
        {
            lock (_pendingGate)
                return _pending.Count;
        }
    }

    /// <param name="afterPublish">Test seam: called once the entry is published, still under its lock.</param>
    internal ValueTask EnqueueAsync(
        string typeName,
        ReadOnlyMemory<byte> payload,
        DbTransaction? transaction,
        CancellationToken ct,
        Action<InMemoryOutboxEntry>? afterPublish)
    {
        var entry = new InMemoryOutboxEntry
        {
            Id = OutboxMessageId.New(),
            TypeName = typeName,
            Payload = payload.ToArray(),
            RetryCount = 0,
            Status = InMemoryEntryStatus.Pending,
            NextRetryAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        // Published and indexed under the entry's lock. A cancel that finds the entry in between
        // waits for the lock, so it sees the index entry and removes it. Without the lock it could
        // remove the entry from the dictionary first, and the index would then keep a cancelled one.
        lock (entry)
        {
            _entries[entry.Id] = entry;
            afterPublish?.Invoke(entry);
            AddPending(entry);
        }

        return ValueTask.CompletedTask;
    }

    private void AddPending(InMemoryOutboxEntry entry)
    {
        lock (_pendingGate)
            _pending.Add(entry);
    }

    private void RemovePending(InMemoryOutboxEntry entry)
    {
        lock (_pendingGate)
            _pending.Remove(entry);
    }

    public ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingAsync(int batchSize, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        var now = DateTimeOffset.UtcNow;
        var until = now + lease.Duration;

        lock (_claimGate)
        {
            // The claim gate guards _candidates, which is emptied again before it is released.
            lock (_pendingGate)
            {
                foreach (var e in _pending)
                    _candidates.Add(e);
            }

            try
            {
                return ValueTask.FromResult(ClaimDue(batchSize, lease, now, until));
            }
            finally
            {
                _candidates.Clear();
            }
        }
    }

    private IReadOnlyList<OutboxEntry> ClaimDue(int batchSize, OutboxLease lease, DateTimeOffset now, DateTimeOffset until)
    {
        // An idle poll, the common case, builds nothing.
        var due = 0;
        for (var i = 0; i < _candidates.Count; i++)
        {
            var e = _candidates[i];
            lock (e)
            {
                if (IsClaimable(e, now))
                    _candidates[due++] = e;
            }
        }

        if (due == 0)
            return Array.Empty<OutboxEntry>();

        _candidates.RemoveRange(due, _candidates.Count - due);
        _candidates.Sort(static (a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

        var results = new List<OutboxEntry>();
        foreach (ref readonly var e in CollectionsMarshal.AsSpan(_candidates))
        {
            if (results.Count >= batchSize) break;
            lock (e)
            {
                // A Mark* or a cancel may have run since the scan; claim only what is still claimable.
                if (!IsClaimable(e, now) || !IsLive(e)) continue;
                e.LockedBy = lease.HostId;
                e.LockedUntil = until;
                results.Add(new OutboxEntry
                {
                    Id = e.Id,
                    TypeName = e.TypeName,
                    RawPayload = e.Payload,
                    RetryCount = e.RetryCount,
                    CreatedAt = e.CreatedAt,
                });
            }
        }

        return results;
    }

    public ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);

        if (!_entries.TryGetValue(id, out var entry))
            return ValueTask.FromResult(false);

        var now = DateTimeOffset.UtcNow;
        lock (entry)
        {
            if (!IsLive(entry)
                || entry.Status != InMemoryEntryStatus.Pending
                || !string.Equals(entry.LockedBy, lease.HostId, StringComparison.Ordinal)
                || entry.LockedUntil is not { } lockedUntil
                || lockedUntil < now)
            {
                return ValueTask.FromResult(false);
            }

            entry.LockedUntil = now + lease.Duration;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<int> ReleaseLeasesAsync(IReadOnlyList<OutboxMessageId> ids, OutboxLease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ThrowIfNoHost(lease);

        var released = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            if (!_entries.TryGetValue(ids[i], out var entry)) continue;
            lock (entry)
            {
                if (IsMarkable(entry, lease))
                {
                    ReleaseLease(entry);
                    released++;
                }
            }
        }

        return ValueTask.FromResult(released);
    }

    // Due, and either never leased or its lease has run out.
    private static bool IsClaimable(InMemoryOutboxEntry e, DateTimeOffset now) =>
        e.Status == InMemoryEntryStatus.Pending
        && e.NextRetryAt <= now
        && (e.LockedUntil is null || e.LockedUntil < now);

    // Whether the entry is still in the store. A cancel removes the entry under its lock, but an
    // operation looks the entry up before it takes that lock, so it can end up holding an entry
    // that was cancelled in between. Checked under the entry lock, this is authoritative: every
    // operation that finds the entry removed treats it as gone, as if its lookup had missed.
    // Callers hold the entry lock.
    private bool IsLive(InMemoryOutboxEntry e) =>
        _entries.TryGetValue(e.Id, out var current) && ReferenceEquals(current, e);

    // Mark* move a message only while it is pending and this host holds its lease, checked and
    // written under the entry lock. Pending, stored with RetryCount 0 or more, is exactly the set
    // of OutboxMessageFsm states from which Dispatch, Fail and Exhaust are legal, so the condition
    // is the state machine. The lease expiry is deliberately not checked: a host whose lease ran
    // out but was not taken over by another host may still record its outcome.
    private bool IsMarkable(InMemoryOutboxEntry e, OutboxLease lease) =>
        IsLive(e)
        && e.Status == InMemoryEntryStatus.Pending
        && string.Equals(e.LockedBy, lease.HostId, StringComparison.Ordinal);

    // A default OutboxLease carries no host, and a null, empty or blank LockedBy would read as
    // unleased, and a blank one identifies no host.
    private static void ThrowIfNoHost(OutboxLease lease)
    {
        if (string.IsNullOrWhiteSpace(lease.HostId))
            throw new ArgumentException("The lease has no HostId.", nameof(lease));
    }

    public ValueTask<bool> MarkSucceededAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);
        if (!_entries.TryGetValue(id, out var entry))
            return ValueTask.FromResult(false);

        lock (entry)
        {
            if (!IsMarkable(entry, lease))
                return ValueTask.FromResult(false);
            entry.Status = InMemoryEntryStatus.Succeeded;
            entry.ProcessedAt = DateTimeOffset.UtcNow;
            ReleaseLease(entry);
            RemovePending(entry);
        }

        BumpThroughput(isDispatched: true);
        return ValueTask.FromResult(true);
    }

    public ValueTask<bool> MarkFailedAsync(
        OutboxMessageId id, int retryCount, DateTimeOffset nextRetryAt, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);
        if (!_entries.TryGetValue(id, out var entry))
            return ValueTask.FromResult(false);

        lock (entry)
        {
            if (!IsMarkable(entry, lease))
                return ValueTask.FromResult(false);
            entry.RetryCount = retryCount;
            entry.NextRetryAt = nextRetryAt;
            ReleaseLease(entry);
        }

        BumpThroughput(isDispatched: false);
        return ValueTask.FromResult(true);
    }

    public ValueTask<bool> DeadLetterAsync(OutboxMessageId id, string error, OutboxLease lease, CancellationToken ct)
    {
        ThrowIfNoHost(lease);
        if (!_entries.TryGetValue(id, out var entry))
            return ValueTask.FromResult(false);

        lock (entry)
        {
            if (!IsMarkable(entry, lease))
                return ValueTask.FromResult(false);
            entry.Status = InMemoryEntryStatus.DeadLetter;
            entry.DeadLetterError = error;
            ReleaseLease(entry);
            RemovePending(entry);
        }

        BumpThroughput(isDispatched: false);
        return ValueTask.FromResult(true);
    }

    /// <summary>Exposes all entries for test assertions.</summary>
    public IReadOnlyList<InMemoryOutboxEntry> AllEntries() =>
        _entries.Select(kv => kv.Value).ToList();

    public ValueTask<OutboxSnapshot> GetSnapshotAsync(int dispatchedLimit, CancellationToken ct)
    {
        var pending = new List<OutboxMessageView>();
        var retry = new List<OutboxMessageView>();
        var dead = new List<OutboxMessageView>();
        var dispatched = new List<OutboxMessageView>();

        foreach (var kv in _entries)
        {
            var e = kv.Value;
            var view = ToView(e);
            switch (e.Status)
            {
                case InMemoryEntryStatus.Pending when e.RetryCount == 0:
                    pending.Add(view);
                    break;
                case InMemoryEntryStatus.Pending:
                    retry.Add(view);
                    break;
                case InMemoryEntryStatus.DeadLetter:
                    dead.Add(view);
                    break;
                case InMemoryEntryStatus.Succeeded:
                    dispatched.Add(view);
                    break;
            }
        }

        var trimmedDispatched = dispatched
            .OrderByDescending(v => v.DispatchedAt ?? v.CreatedAt)
            .Take(dispatchedLimit)
            .ToList();

        return ValueTask.FromResult(new OutboxSnapshot(pending, retry, dead, trimmedDispatched));
    }

#pragma warning disable CS1998 // async method lacks 'await' — intentional for IAsyncEnumerable iterator
    public async IAsyncEnumerable<ThroughputPoint> GetThroughputAsync(
        TimeSpan window,
        [EnumeratorCancellation] CancellationToken ct)
#pragma warning restore CS1998
    {
        var cutoff = DateTimeOffset.UtcNow - window;
        var ordered = _throughput.ToArray();
        Array.Sort(ordered, static (a, b) => a.Key.CompareTo(b.Key));
        foreach (var kv in ordered)
        {
            if (kv.Key < cutoff) continue;
            ct.ThrowIfCancellationRequested();
            yield return new ThroughputPoint(kv.Key, kv.Value.Dispatched, kv.Value.Failed);
        }
    }

    public ValueTask RequeueAsync(OutboxMessageId id, CancellationToken ct)
    {
        if (!_entries.TryGetValue(id, out var entry))
            throw new InvalidOperationException($"Message {id} not found.");
        lock (entry)
        {
            if (!IsLive(entry))
                throw new InvalidOperationException($"Message {id} not found.");
            var fsm = new OutboxMessageFsm(ToState(entry.Status, entry.RetryCount));
            if (!fsm.TryFire(OutboxMessageTrigger.Requeue))
                throw new InvalidOperationException(
                    $"Message {id} cannot be requeued in state {fsm.Current}.");
            entry.Status = InMemoryEntryStatus.Pending;
            entry.RetryCount = 0;
            entry.NextRetryAt = DateTimeOffset.UtcNow;
            entry.DeadLetterError = null;
            AddPending(entry);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask CancelAsync(OutboxMessageId id, CancellationToken ct)
    {
        if (!_entries.TryGetValue(id, out var entry))
            throw new InvalidOperationException($"Message {id} not found.");
        lock (entry)
        {
            if (!IsLive(entry))
                throw new InvalidOperationException($"Message {id} not found.");
            var fsm = new OutboxMessageFsm(ToState(entry.Status, entry.RetryCount));
            if (!fsm.TryFire(OutboxMessageTrigger.Cancel))
                throw new InvalidOperationException(
                    $"Message {id} cannot be cancelled in state {fsm.Current}.");
            _entries.TryRemove(id, out _);
            RemovePending(entry);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ForceDispatchAsync(OutboxMessageId id, CancellationToken ct)
    {
        if (!_entries.TryGetValue(id, out var entry))
            throw new InvalidOperationException($"Message {id} not found.");
        lock (entry)
        {
            if (!IsLive(entry))
                throw new InvalidOperationException($"Message {id} not found.");
            if (entry.Status != InMemoryEntryStatus.Pending)
                throw new InvalidOperationException($"Message {id} is not pending (status: {entry.Status}).");
            entry.NextRetryAt = DateTimeOffset.UtcNow;
        }
        return ValueTask.CompletedTask;
    }

    // Callers hold the entry lock.
    private static void ReleaseLease(InMemoryOutboxEntry entry)
    {
        entry.LockedBy = null;
        entry.LockedUntil = null;
    }

    private static OutboxMessageState ToState(InMemoryEntryStatus status, int retryCount) => status switch
    {
        InMemoryEntryStatus.Succeeded => OutboxMessageState.Dispatched,
        InMemoryEntryStatus.DeadLetter => OutboxMessageState.DeadLetter,
        _ => retryCount == 0 ? OutboxMessageState.Pending : OutboxMessageState.Retry,
    };

    private void BumpThroughput(bool isDispatched)
    {
        var bucket = TruncateToMinute(DateTimeOffset.UtcNow);
        var acc = _throughput.GetOrAdd(bucket, _ => new ThroughputAccumulator());
        if (isDispatched)
            Interlocked.Increment(ref acc.Dispatched);
        else
            Interlocked.Increment(ref acc.Failed);
    }

    private static DateTimeOffset TruncateToMinute(DateTimeOffset dto) =>
        new(dto.Year, dto.Month, dto.Day, dto.Hour, dto.Minute, 0, dto.Offset);

    private static OutboxMessageView ToView(InMemoryOutboxEntry e)
    {
        InMemoryEntryStatus status;
        int retryCount;
        DateTimeOffset nextRetryAt;
        DateTimeOffset? processedAt;
        string? deadLetterError;
        byte[] payload;
        lock (e)
        {
            status = e.Status;
            retryCount = e.RetryCount;
            nextRetryAt = e.NextRetryAt;
            processedAt = e.ProcessedAt;
            deadLetterError = e.DeadLetterError;
            payload = e.Payload;
        }
        return new OutboxMessageView
        {
            Id = e.Id,
            TypeName = e.TypeName,
            CreatedAt = e.CreatedAt,
            RetryCount = retryCount,
            NextRetryAt = nextRetryAt,
            PayloadPreview = DecodePreview(payload),
            DispatchedAt = status == InMemoryEntryStatus.Succeeded ? processedAt : null,
            DeadLetterError = status == InMemoryEntryStatus.DeadLetter ? deadLetterError : null,
        };
    }

    private static string DecodePreview(byte[] payload) =>
        Encoding.UTF8.GetString(payload, 0, Math.Min(payload.Length, 200));

    /// <summary>
    /// Returns the pooled backing arrays of both dictionaries to
    /// <see cref="System.Buffers.ArrayPool{T}"/>.
    /// </summary>
    public void Dispose()
    {
        _entries.Dispose();
        _throughput.Dispose();
    }

    public enum InMemoryEntryStatus { Pending, Succeeded, DeadLetter }

    public sealed class InMemoryOutboxEntry
    {
        public OutboxMessageId Id { get; init; }
        public required string TypeName { get; init; }
        public required byte[] Payload { get; set; }
        public int RetryCount { get; set; }
        public InMemoryEntryStatus Status { get; set; }
        public DateTimeOffset NextRetryAt { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? ProcessedAt { get; set; }
        public string? DeadLetterError { get; set; }

        /// <summary>The host currently holding the claim on this entry, or null if unleased.</summary>
        public string? LockedBy { get; set; }

        /// <summary>When the current claim expires, or null if unleased.</summary>
        public DateTimeOffset? LockedUntil { get; set; }
    }

    private sealed class ThroughputAccumulator
    {
        public int Dispatched;
        public int Failed;
    }
}
