namespace ZeroAlloc.Outbox;

/// <summary>
/// Implemented by a decorator of an <see cref="IOutboxTypeDispatcher"/>, such as the telemetry one,
/// so the worker can tell which dispatcher sits underneath. Without it two registrations wrapped in
/// the same decorator look alike, whatever they wrap.
/// </summary>
internal interface IDecoratedOutboxTypeDispatcher
{
    /// <summary>The dispatcher this decorator forwards to.</summary>
    IOutboxTypeDispatcher Inner { get; }
}
