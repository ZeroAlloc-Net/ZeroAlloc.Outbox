using System.Data.Common;
using ZeroAlloc.TestHelpers;

namespace ZeroAlloc.Outbox.Tests;

/// <summary>
/// The writer the generator emits, apart from its store and serializer. Both are fakes that
/// allocate nothing, so what is measured is the forwarder itself.
/// </summary>
/// <remarks>Not run in parallel, for the reason <see cref="OutboxWorkerAllocationTests"/> gives.</remarks>
[Collection(nameof(WriterAllocationTests))]
[CollectionDefinition(nameof(WriterAllocationTests), DisableParallelization = true)]
public sealed class WriterAllocationTests
{
    [OptimizedBuildFact]
    public void Generated_Writer_Forwards_Without_Allocating()
    {
        IOutboxWriter<StructEnqueueMessage> writer =
            new StructEnqueueMessageOutboxWriter(new CountingStore(), new FixedSerializer());
        var message = new StructEnqueueMessage(42, 1234567890L, true);

        var bytes = AllocationGate.MeasureBytesPerCall(100, () =>
        {
            var write = writer.WriteAsync(message, transaction: null, CancellationToken.None);
            if (!write.IsCompletedSuccessfully)
                throw new InvalidOperationException("The fake store completes synchronously.");
        });

        bytes.Should().Be(0, "the writer hands the message to the serializer and the payload to the store");
    }

    private sealed class FixedSerializer : IOutboxSerializer
    {
        private static readonly byte[] s_payload = new byte[32];

        public ReadOnlyMemory<byte> Serialize<T>(T value) => s_payload;

        public T Deserialize<T>(ReadOnlyMemory<byte> data) => throw new NotSupportedException();
    }

    private sealed class CountingStore : IOutboxStore
    {
        public int Enqueued;

        public ValueTask EnqueueAsync(
            string typeName, ReadOnlyMemory<byte> payload, DbTransaction? transaction, CancellationToken ct)
        {
            Enqueued++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingAsync(int batchSize, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<bool> RenewLeaseAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<int> ReleaseLeasesAsync(IReadOnlyList<OutboxMessageId> ids, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<bool> MarkSucceededAsync(OutboxMessageId id, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<bool> MarkFailedAsync(
            OutboxMessageId id, int retryCount, DateTimeOffset nextRetryAt, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<bool> DeadLetterAsync(OutboxMessageId id, string error, OutboxLease lease, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
