using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ZeroAlloc.Outbox;

/// <summary>
/// Hosted service that polls the outbox store and dispatches pending messages.
/// Creates a DI scope per batch cycle so that scoped services (e.g. EF Core DbContext)
/// are correctly isolated. Dead-letters messages after <see cref="OutboxOptions.MaxAttempts"/> failures.
/// </summary>
/// <remarks>
/// Each cycle claims a batch under one <see cref="OutboxLease"/> built from
/// <see cref="OutboxOptions.HostId"/> and <see cref="OutboxOptions.LeaseDuration"/>, then renews
/// the lease on each message right before handling it. A message whose lease was lost, because
/// it expired and another host may have claimed it, is skipped rather than dispatched. A mark
/// that finds the message claimed or completed by another host is counted on
/// <c>outbox.lease.lost</c> and the batch carries on. Once a dispatch has run, its outcome is
/// recorded even when the host is stopping, under a short budget of its own. When the batch ends
/// early, because the worker is stopping or a store call failed, the worker releases the leases
/// it has not finished, so another host can claim them at once. Only a cancellation of the
/// stopping token stops the worker: a dispatcher that throws
/// <see cref="OperationCanceledException"/> on its own, such as on an HTTP timeout, has failed
/// that dispatch attempt, which is retried or dead-lettered like any other failure.
/// <para>
/// The default pipeline's worker, registered by <c>AddOutbox()</c>, polls the unkeyed
/// <see cref="IOutboxStore"/> with <see cref="IOptions{TOptions}.Value"/>. A named pipeline's
/// worker, registered by <c>AddOutbox(name, configure)</c>, polls the <see cref="IOutboxStore"/>
/// keyed by its name with the options of that name, and tags its telemetry with
/// <c>outbox.pipeline</c>.
/// </para>
/// </remarks>
public sealed class OutboxWorkerService : BackgroundService
{
    private static readonly ActivitySource _activitySource = new("ZeroAlloc.Outbox");
    private static readonly Meter _meter = new("ZeroAlloc.Outbox");
    private static readonly Counter<long> _dispatchAttempts = _meter.CreateCounter<long>("outbox.dispatch_attempts");
    private static readonly Counter<long> _retries = _meter.CreateCounter<long>("outbox.retries");
    private static readonly Counter<long> _deadLetters = _meter.CreateCounter<long>("outbox.dead_letters");
    private static readonly Counter<long> _leaseLost = _meter.CreateCounter<long>("outbox.lease.lost");
    private static readonly Histogram<double> _dispatchDurationMs = _meter.CreateHistogram<double>("outbox.dispatch_duration_ms");

    /// <summary>
    /// Budget for store bookkeeping that runs whether or not the host is stopping: recording the
    /// outcome of a dispatch that ran, and releasing the leases a batch did not finish.
    /// </summary>
    private static readonly TimeSpan s_bookkeepingTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The tag that carries a named pipeline's name on its metrics and activities.</summary>
    internal const string PipelineTag = "outbox.pipeline";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxWorkerService> _logger;

    /// <summary>The named pipeline this worker polls, or null for the default pipeline.</summary>
    private readonly string? _pipeline;

    /// <summary>
    /// Where each type name's dispatcher sits in the resolved <see cref="IOutboxTypeDispatcher"/>
    /// sequence, built by the first batch that claims anything. The container resolves the
    /// sequence in registration order every time, so the map is reused rather than rebuilt per
    /// batch. A lookup checks the dispatcher it lands on, and rebuilds the map when it misses.
    /// </summary>
    private Dictionary<string, int>? _dispatcherIndex;

    /// <summary>
    /// The type names whose dispatcher the container can build on its own, by key. The generator
    /// registers each dispatcher a second time keyed by its type name. The first batch that claims
    /// anything keeps a name here only when that keyed registration builds the same dispatcher the
    /// sequence holds for it, so a dispatcher the application replaced or decorated, or one
    /// registered by hand without a key, is still resolved through the sequence.
    /// </summary>
    private HashSet<string>? _keyedTypeNames;

    /// <summary>
    /// The dispatchers of the batch being processed, by type name, with null for a type that has
    /// none. Filled before the first entry is dispatched and emptied when the batch ends, so no
    /// dispatcher outlives the scope that built it. The worker runs one batch at a time.
    /// </summary>
    private readonly Dictionary<string, IOutboxTypeDispatcher?> _batchDispatchers = new(StringComparer.Ordinal);

    /// <summary>
    /// The budget of the outcome being recorded, reused from one message to the next. The worker
    /// handles one message at a time, so only one budget is ever running.
    /// </summary>
    private CancellationTokenSource? _bookkeeping;

    /// <summary>
    /// The clock the lease-age check reads. A test seam: tests that need a batch to outlast part
    /// of the lease advance it, instead of sleeping.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    public OutboxWorkerService(
        IServiceScopeFactory scopeFactory,
        IOptions<OutboxOptions> options,
        ILogger<OutboxWorkerService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Creates the worker of the named pipeline <paramref name="pipeline"/>.</summary>
    internal OutboxWorkerService(
        IServiceScopeFactory scopeFactory,
        string pipeline,
        OutboxOptions options,
        ILogger<OutboxWorkerService> logger)
    {
        _scopeFactory = scopeFactory;
        _pipeline = pipeline;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Builds every <see cref="IOutboxTypeDispatcher"/> once, then starts the poll loop.
    /// </summary>
    /// <remarks>
    /// A batch that claims anything builds the dispatchers of the types it carries, and one that
    /// cannot be built would fail every such batch forever. Building them all here fails the host
    /// start instead, with the dispatcher's own exception, such as the one for a missing
    /// <see cref="IOutboxSerializer"/>. For the same reason a named pipeline without a store
    /// fails the host start.
    /// </remarks>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            _ = scope.ServiceProvider.GetRequiredService<IEnumerable<IOutboxTypeDispatcher>>();

            if (_pipeline is not null
                && scope.ServiceProvider.GetService<IServiceProviderIsKeyedService>()
                    ?.IsKeyedService(typeof(IOutboxStore), _pipeline) != true)
            {
                throw new InvalidOperationException(
                    $"ZeroAlloc.Outbox: the outbox pipeline '{_pipeline}' has no store. Register one on " +
                    $"the pipeline's builder, for example services.AddOutbox(\"{_pipeline}\", configure)" +
                    ".WithOrm(dialect), or register a keyed IOutboxStore with the pipeline's name as its key.");
            }
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var logScope = _pipeline is null
            ? null
            : _logger.BeginScope(new KeyValuePair<string, object>[] { new("OutboxPipeline", _pipeline) });

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsStopping(ex, stoppingToken))
                {
                    // A cancellation that did not come from the stopping token, such as a timeout
                    // inside the store, is an error in this batch, not a request to stop the host.
                    _logger.LogError(ex, "Unhandled error in outbox worker batch.");
                }

                try
                {
                    await Task.Delay(_options.PollingInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            _bookkeeping?.Dispose();
            _bookkeeping = null;
        }
    }

    /// <summary>
    /// Runs one poll: claims a batch in a new DI scope and dispatches it.
    /// </summary>
    /// <remarks>
    /// The scope is created before the claim because the store may be scoped, as the EF Core
    /// and ORM stores are, and the dispatchers of the batch then share that scope. Nothing else
    /// is resolved until the claim returns something, so an idle poll costs the scope and the
    /// claim and nothing more.
    /// </remarks>
    internal async Task ProcessBatchAsync(CancellationToken ct)
    {
#pragma warning disable MA0004 // ConfigureAwait cannot be applied to 'await using' — scope disposal runs on thread pool
        await using var scope = _scopeFactory.CreateAsyncScope();
#pragma warning restore MA0004
        var services = scope.ServiceProvider;
        var store = _pipeline is null
            ? services.GetRequiredService<IOutboxStore>()
            : services.GetRequiredKeyedService<IOutboxStore>(_pipeline);

        var lease = new OutboxLease(_options.HostId, _options.LeaseDuration);

        // Taken before the claim, so the lease the store grants never ends before this clock says it does.
        var claimStarted = Clock.GetTimestamp();
        var entries = await store.ClaimPendingAsync(_options.BatchSize, lease, ct).ConfigureAwait(false);
        if (entries.Count == 0) return;

        var progress = new BatchProgress(claimStarted);
        try
        {
            // Resolved inside the try: should a dispatcher fail to build, the batch hands its
            // leases back like any other failed batch.
            var publisher = _pipeline is null
                ? services.GetService<IOutboxDashboardEventPublisher>()
                : services.GetKeyedService<IOutboxDashboardEventPublisher>(_pipeline);
            ResolveDispatchers(services, entries);

            while (progress.Next < entries.Count)
            {
                ct.ThrowIfCancellationRequested();
                await ProcessEntryAsync(store, publisher, entries, progress, lease, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Stopping mid-batch, or a store call or building a dispatcher failed. Hand back what
            // this host claimed but did not finish, including an entry whose dispatch was
            // cancelled or never ran, so another host need not wait out the lease. An entry whose dispatch ran is already
            // behind progress.Next and keeps its lease: releasing it would get it dispatched twice.
            await ReleaseUnfinishedAsync(store, entries, progress.Next, lease, ex, ct).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _batchDispatchers.Clear();
        }
    }

    /// <summary>
    /// Resolves, in the batch's scope, the dispatchers of the type names the batch carries, into
    /// <see cref="_batchDispatchers"/>.
    /// </summary>
    /// <remarks>
    /// A type name with a keyed registration costs one dispatcher, however many types are
    /// registered. Any other name is looked up in the whole sequence, which is resolved at most
    /// once per batch. The first batch resolves the whole sequence, to learn which names are keyed.
    /// </remarks>
    private void ResolveDispatchers(IServiceProvider services, IReadOnlyList<OutboxEntry> entries)
    {
        IOutboxTypeDispatcher[]? all = null;
        if (_keyedTypeNames is null)
        {
            all = ResolveAllDispatchers(services);
            _dispatcherIndex ??= BuildDispatcherIndex(all);
            _keyedTypeNames = FindKeyedTypeNames(services, all, _dispatcherIndex);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var typeName = entries[i].TypeName;
            if (_batchDispatchers.ContainsKey(typeName))
                continue;

            IOutboxTypeDispatcher? dispatcher;
            if (all is null && _keyedTypeNames.Contains(typeName))
            {
                dispatcher = services.GetRequiredKeyedService<IOutboxTypeDispatcher>(typeName);
            }
            else
            {
                all ??= ResolveAllDispatchers(services);
                _ = TryGetDispatcher(all, typeName, out dispatcher);
            }

            _batchDispatchers[typeName] = dispatcher;
        }
    }

    private static IOutboxTypeDispatcher[] ResolveAllDispatchers(IServiceProvider services)
    {
        var resolved = services.GetRequiredService<IEnumerable<IOutboxTypeDispatcher>>();

        // The default container resolves a sequence as an array; any other enumerable is copied once.
        return resolved as IOutboxTypeDispatcher[] ?? resolved.ToArray();
    }

    private HashSet<string> FindKeyedTypeNames(
        IServiceProvider services, IOutboxTypeDispatcher[] dispatchers, Dictionary<string, int> index)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (services is not IKeyedServiceProvider keyed)
            return names;

        foreach (var (typeName, position) in index)
        {
            if (TryBuildKeyed(keyed, typeName) is { } candidate
                && UnderlyingType(candidate) == UnderlyingType(dispatchers[position])
                && string.Equals(candidate.TypeName, typeName, StringComparison.Ordinal))
            {
                names.Add(typeName);
            }
        }

        return names;
    }

    /// <summary>
    /// The keyed dispatcher of <paramref name="typeName"/>, or null when there is none or it cannot
    /// be built. An application that replaces a generated dispatcher leaves its keyed registration
    /// behind, and need not register what that one depends on. The sequence has the replacement.
    /// </summary>
    private IOutboxTypeDispatcher? TryBuildKeyed(IKeyedServiceProvider keyed, string typeName)
    {
        try
        {
            return keyed.GetKeyedService(typeof(IOutboxTypeDispatcher), typeName) as IOutboxTypeDispatcher;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "The keyed outbox dispatcher for {TypeName} could not be built; using the one registered without a key.",
                typeName);
            return null;
        }
    }

    /// <summary>
    /// The runtime type of the dispatcher under any decorators that say what they wrap. The keyed
    /// registration stands in for the sequence's winner only when both build the same type, and a
    /// decorator such as the telemetry one gives every registration the same outer type. A decorator
    /// that does not implement <see cref="IDecoratedOutboxTypeDispatcher"/> cannot be seen through,
    /// so a replacement wrapped in one is not told from the generated dispatcher it replaces.
    /// </summary>
    internal static Type UnderlyingType(IOutboxTypeDispatcher dispatcher)
    {
        while (dispatcher is IDecoratedOutboxTypeDispatcher decorated)
            dispatcher = decorated.Inner;
        return dispatcher.GetType();
    }

    /// <summary>
    /// Maps each type name to the position of its dispatcher. When two dispatchers claim one
    /// type name, the last registered wins.
    /// </summary>
    private static Dictionary<string, int> BuildDispatcherIndex(IOutboxTypeDispatcher[] dispatchers)
    {
        var index = new Dictionary<string, int>(dispatchers.Length, StringComparer.Ordinal);
        for (var i = 0; i < dispatchers.Length; i++)
            index[dispatchers[i].TypeName] = i;
        return index;
    }

    /// <summary>
    /// Finds the dispatcher of <paramref name="typeName"/> among this batch's
    /// <paramref name="dispatchers"/>.
    /// </summary>
    /// <remarks>
    /// A miss rebuilds the map from this batch's dispatchers before giving up, so a container
    /// that resolves the sequence in a different order or length is still served correctly. A
    /// genuine miss is a message with no dispatcher, which is dead-lettered, so the rebuild is
    /// off the dispatch path.
    /// </remarks>
    private bool TryGetDispatcher(
        IOutboxTypeDispatcher[] dispatchers, string typeName, [NotNullWhen(true)] out IOutboxTypeDispatcher? dispatcher)
    {
        if (TryFind(_dispatcherIndex!, dispatchers, typeName, out dispatcher))
            return true;

        _dispatcherIndex = BuildDispatcherIndex(dispatchers);
        return TryFind(_dispatcherIndex, dispatchers, typeName, out dispatcher);

        static bool TryFind(
            Dictionary<string, int> index, IOutboxTypeDispatcher[] dispatchers, string typeName,
            [NotNullWhen(true)] out IOutboxTypeDispatcher? dispatcher)
        {
            if (index.TryGetValue(typeName, out var i) && i < dispatchers.Length
                && string.Equals(dispatchers[i].TypeName, typeName, StringComparison.Ordinal))
            {
                dispatcher = dispatchers[i];
                return true;
            }

            dispatcher = null;
            return false;
        }
    }

    /// <summary>
    /// Best-effort release of the leases on <paramref name="entries"/> from index
    /// <paramref name="from"/> on. A failure is logged, not thrown: the leases then simply
    /// expire after <see cref="OutboxOptions.LeaseDuration"/>, and the caller's exception is the
    /// one that surfaces.
    /// </summary>
    private async Task ReleaseUnfinishedAsync(
        IOutboxStore store, IReadOnlyList<OutboxEntry> entries, int from, OutboxLease lease, Exception cause,
        CancellationToken stoppingToken)
    {
        if (from >= entries.Count) return;

        var ids = new OutboxMessageId[entries.Count - from];
        for (var i = from; i < entries.Count; i++)
            ids[i - from] = entries[i].Id;

        var reason = IsStopping(cause, stoppingToken) ? "Stopping mid-batch" : "Batch failed";

        // The stopping token may already be cancelled, so the release gets its own budget.
        using var timeout = new CancellationTokenSource(s_bookkeepingTimeout);
        try
        {
            var released = await store.ReleaseLeasesAsync(ids, lease, timeout.Token).ConfigureAwait(false);
            _logger.LogInformation(
                "{Reason}: released {Released} of {Unfinished} unfinished outbox leases.",
                reason, released, ids.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "{Reason}: could not release {Count} unfinished outbox leases; they expire after {LeaseDuration}.",
                reason, ids.Length, lease.Duration);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    // Pooled: the worker awaits each of these exactly once and nothing else touches them, so the
    // state-machine box is reused rather than allocated per message.
    private async ValueTask ProcessEntryAsync(
        IOutboxStore store,
        IOutboxDashboardEventPublisher? publisher,
        IReadOnlyList<OutboxEntry> entries,
        BatchProgress progress,
        OutboxLease lease,
        CancellationToken ct)
    {
        var entry = entries[progress.Next];
        var tag = MessageTags(entry.TypeName);

        // Renew before acting on the message at all, including dead-lettering it for a
        // missing dispatcher. If the lease expired while earlier entries in the batch were
        // handled, another host may already own this message. While the claim is young the lease
        // still covers the message for most of its duration, so the round trip is skipped.
        if (progress.LeaseNeedsRenewal(lease.Duration, Clock)
            && !await store.RenewLeaseAsync(entry.Id, lease, ct).ConfigureAwait(false))
        {
            progress.Next++;
            _leaseLost.Add(1, MessageTags(entry.TypeName, "renew-failed"));
            _logger.LogWarning(
                "Lease on outbox message {Id} ({TypeName}) was lost before dispatch; skipping it. "
                + "Consider raising OutboxOptions.LeaseDuration.",
                entry.Id, entry.TypeName);
            return;
        }

        if (!_batchDispatchers.TryGetValue(entry.TypeName, out var dispatcher) || dispatcher is null)
        {
            await DeadLetterMissingDispatcherAsync(store, publisher, entry, lease, ct).ConfigureAwait(false);
            progress.Next++;
            return;
        }

        using var activity = _activitySource.StartActivity("outbox.dispatch");
        activity?.SetTag("message.type", entry.TypeName);
        if (_pipeline is not null)
            activity?.SetTag(PipelineTag, _pipeline);
        var startTimestamp = Stopwatch.GetTimestamp();

        try
        {
            Exception? failure = null;
            try
            {
                await dispatcher.DispatchAsync(entry.Payload, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsStopping(ex, ct))
            {
                // Includes a cancellation the dispatcher raised on its own, such as an HttpClient
                // timeout: that is a failed dispatch attempt, retried like any other failure.
                failure = ex;
            }

            // The dispatch ran to an outcome, so the batch is done with this entry: releasing it
            // now would let another host dispatch it again.
            progress.Next++;
            await RecordOutcomeAsync(store, publisher, entry, lease, failure, tag, activity, ct).ConfigureAwait(false);
        }
        finally
        {
            _dispatchDurationMs.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, tag);
        }
    }

    /// <summary>
    /// Records the outcome of a dispatch that ran: marks it succeeded, or hands the failure to
    /// the retry and dead-letter handling.
    /// </summary>
    /// <remarks>
    /// The outcome is recorded even when the host is stopping, so it runs under a budget of its
    /// own rather than the stopping token. Were the mark cancelled, the message would stay
    /// pending and another host would dispatch it again, or a failed attempt would go uncounted.
    /// The dashboard event that follows is published on <paramref name="stoppingToken"/>, not
    /// on that budget.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RecordOutcomeAsync(
        IOutboxStore store,
        IOutboxDashboardEventPublisher? publisher,
        OutboxEntry entry,
        OutboxLease lease,
        Exception? failure,
        TagList tag,
        Activity? activity,
        CancellationToken stoppingToken)
    {
        var bookkeeping = StartBookkeepingBudget();

        if (failure is not null)
        {
            activity?.SetStatus(ActivityStatusCode.Error, failure.Message);
            await HandleDispatchFailureAsync(store, publisher, entry, lease, failure, bookkeeping, stoppingToken)
                .ConfigureAwait(false);
            return;
        }

        var moved = await store.MarkSucceededAsync(entry.Id, lease, bookkeeping).ConfigureAwait(false);

        _dispatchAttempts.Add(1, tag);
        activity?.SetStatus(ActivityStatusCode.Ok);

        if (!moved)
        {
            RecordCompletedElsewhere(entry, "succeeded");
            return;
        }

        if (publisher is not null)
        {
            await SafePublishAsync(
                publisher,
                new MessageDispatchedEvent(entry.Id, DateTimeOffset.UtcNow, entry.RetryCount + 1),
                stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts a fresh <see cref="s_bookkeepingTimeout"/> budget for recording one outcome, and
    /// returns its token.
    /// </summary>
    /// <remarks>
    /// The source is reset and reused for the next message rather than allocated per message.
    /// One that already timed out cannot be reset, so it is replaced.
    /// </remarks>
    private CancellationToken StartBookkeepingBudget()
    {
        if (_bookkeeping is null || !_bookkeeping.TryReset())
        {
            _bookkeeping?.Dispose();
            _bookkeeping = new CancellationTokenSource();
        }

        _bookkeeping.CancelAfter(s_bookkeepingTimeout);
        return _bookkeeping.Token;
    }

    /// <summary>
    /// A mark changed nothing: the message is no longer pending under this host's lease. This
    /// host's lease may have run out mid-dispatch and another host claimed the message, or an
    /// operator cancelled it. That is not a dispatch failure, so it is counted and logged, and
    /// the batch carries on.
    /// </summary>
    private void RecordCompletedElsewhere(OutboxEntry entry, string outcome)
    {
        _leaseLost.Add(1, MessageTags(entry.TypeName, "completed-elsewhere"));
        _logger.LogWarning(
            "Outbox message {Id} ({TypeName}) is no longer pending under this host's lease, so marking it "
            + "{Outcome} changed nothing. Another host claimed it after the lease expired, or it was "
            + "cancelled or completed elsewhere.",
            entry.Id, entry.TypeName, outcome);
    }

    /// <summary>
    /// The tags of a metric about one message: its type, the lease-loss reason when there is one,
    /// and for a named pipeline the pipeline's name.
    /// </summary>
    private TagList MessageTags(string typeName, string? reason = null)
    {
        var tags = new TagList { { "message.type", typeName } };
        if (reason is not null)
            tags.Add("reason", reason);
        if (_pipeline is not null)
            tags.Add(PipelineTag, _pipeline);
        return tags;
    }

    /// <summary>
    /// True only for a cancellation caused by <paramref name="stoppingToken"/>, which means the
    /// host is stopping. Any other exception, including a cancellation raised by a dispatcher or
    /// a store on its own, is an ordinary failure.
    /// </summary>
    private static bool IsStopping(Exception ex, CancellationToken stoppingToken) =>
        ex is OperationCanceledException && stoppingToken.IsCancellationRequested;

    /// <summary>
    /// Publishes a dashboard event. Any failure, including a timeout of the publisher's own, is
    /// logged and the event dropped; only a stop propagates.
    /// </summary>
    /// <remarks>
    /// Always given the stopping token, never the bookkeeping budget: a slow publisher must not
    /// use up a budget meant for the store, and a timeout on that budget would read as a stop.
    /// By the time an event is published the batch cursor is past the entry, so a stop that
    /// propagates from here releases nothing that was dispatched.
    /// </remarks>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SafePublishAsync(
        IOutboxDashboardEventPublisher publisher,
        OutboxDashboardEvent evt,
        CancellationToken stoppingToken)
    {
        try
        {
            await publisher.PublishAsync(evt, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsStopping(ex, stoppingToken))
        {
            // Dashboard publish errors must not break core dispatch.
            _logger.LogWarning(ex, "IOutboxDashboardEventPublisher.PublishAsync threw; event dropped.");
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask DeadLetterMissingDispatcherAsync(
        IOutboxStore store,
        IOutboxDashboardEventPublisher? publisher,
        OutboxEntry entry,
        OutboxLease lease,
        CancellationToken ct)
    {
        var error = $"No dispatcher for type '{entry.TypeName}'.";
        _logger.LogWarning(
            "No dispatcher registered for outbox type '{TypeName}'. Dead-lettering message {Id}.",
            entry.TypeName, entry.Id);
        if (!await store.DeadLetterAsync(entry.Id, error, lease, ct).ConfigureAwait(false))
        {
            RecordCompletedElsewhere(entry, "dead-lettered");
            return;
        }

        _deadLetters.Add(1, MessageTags(entry.TypeName));

        // No dispatch attempt was made; report the stored retry count as total attempts.
        if (publisher is not null)
        {
            await SafePublishAsync(
                publisher,
                new MessageDeadLetteredEvent(entry.Id, error, entry.RetryCount),
                ct).ConfigureAwait(false);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask HandleDispatchFailureAsync(
        IOutboxStore store,
        IOutboxDashboardEventPublisher? publisher,
        OutboxEntry entry,
        OutboxLease lease,
        Exception ex,
        CancellationToken ct,
        CancellationToken stoppingToken)
    {
        int newRetryCount = entry.RetryCount + 1;

        if (newRetryCount >= _options.MaxAttempts)
        {
            _logger.LogError(ex,
                "Message {Id} ({TypeName}) exhausted {MaxAttempts} attempts. Dead-lettering.",
                entry.Id, entry.TypeName, _options.MaxAttempts);
            if (!await store.DeadLetterAsync(entry.Id, ex.Message, lease, ct).ConfigureAwait(false))
            {
                RecordCompletedElsewhere(entry, "dead-lettered");
                return;
            }

            _deadLetters.Add(1, MessageTags(entry.TypeName));

            if (publisher is not null)
            {
                await SafePublishAsync(
                    publisher,
                    new MessageDeadLetteredEvent(entry.Id, ex.Message, newRetryCount),
                    stoppingToken).ConfigureAwait(false);
            }

            return;
        }

        // exponent = newRetryCount - 1 → first retry waits base, second waits 2×base, third waits 4×base
        var delay = TimeSpan.FromMilliseconds(
            _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, newRetryCount - 1));
        var nextRetry = DateTimeOffset.UtcNow.Add(delay);

        _logger.LogWarning(ex,
            "Message {Id} ({TypeName}) failed (attempt {Attempt}/{Max}). Retry at {NextRetry}.",
            entry.Id, entry.TypeName, newRetryCount, _options.MaxAttempts, nextRetry);

        if (!await store.MarkFailedAsync(entry.Id, newRetryCount, nextRetry, lease, ct).ConfigureAwait(false))
        {
            RecordCompletedElsewhere(entry, "failed");
            return;
        }

        _retries.Add(1, MessageTags(entry.TypeName));

        if (publisher is not null)
        {
            await SafePublishAsync(
                publisher,
                new MessageFailedEvent(entry.Id, ex.Message, newRetryCount, nextRetry),
                stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Index of the first entry in the batch this host has not finished with. It moves past an
    /// entry once that entry's dispatch has run, before its outcome is recorded, so a batch that
    /// ends early never releases a message that was already dispatched.
    /// </summary>
    private sealed class BatchProgress(long claimStarted)
    {
        public int Next;

        /// <summary>
        /// True once a quarter of the lease has run since the claim began. Until then the claim's
        /// own lease leaves a dispatch at least three quarters of <see cref="OutboxLease.Duration"/>,
        /// so the renewal that would restore the rest is not worth a statement per message.
        /// </summary>
        public bool LeaseNeedsRenewal(TimeSpan duration, TimeProvider clock)
            => clock.GetElapsedTime(claimStarted) >= duration / RenewAfterFraction;
    }

    /// <summary>The lease is renewed per message once 1/this of its duration has run since the claim.</summary>
    private const int RenewAfterFraction = 4;
}
