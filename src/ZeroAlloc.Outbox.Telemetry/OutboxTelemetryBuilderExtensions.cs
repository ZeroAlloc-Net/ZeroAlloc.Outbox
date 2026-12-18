using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using ZeroAlloc.Outbox;

namespace ZeroAlloc.Outbox.Telemetry;

/// <summary>
/// Fluent extensions on <see cref="IOutboxBuilder"/> that wire ZeroAlloc.Telemetry
/// instrumentation into every registered <see cref="IOutboxTypeDispatcher"/>.
/// </summary>
public static class OutboxTelemetryBuilderExtensions
{
    /// <summary>
    /// Decorates every registered <see cref="IOutboxTypeDispatcher"/> with a source-generated
    /// OpenTelemetry proxy. Spans, counters, and histograms are emitted on
    /// <see cref="IOutboxTypeDispatcher.DispatchAsync"/>. ActivitySource: "ZeroAlloc.Outbox".
    /// Safe to call multiple times — already-decorated dispatchers are skipped.
    /// </summary>
    public static IOutboxBuilder WithTelemetry(this IOutboxBuilder builder)
    {
        var services = builder.Services;
        // Idempotence sentinel — once we've decorated, don't decorate again.
        if (services.Any(d => d.ServiceType == typeof(OutboxTelemetryMarker))) return builder;
        services.AddSingleton<OutboxTelemetryMarker>();

        for (int i = 0; i < services.Count; i++)
        {
            var d = services[i];
            if (d.ServiceType != typeof(IOutboxTypeDispatcher)) continue;

            var captured = d;

            // The generator also registers each dispatcher keyed by its type name, which the
            // worker uses to build only the dispatchers a batch needs. Decorate that one too, and
            // keep its key, or the worker would run it undecorated and untraced.
            services[i] = captured.IsKeyedService
                ? ServiceDescriptor.DescribeKeyed(
                    typeof(IOutboxTypeDispatcher),
                    captured.ServiceKey,
                    (sp, key) => new InstrumentedOutboxDispatcher(
                        (IOutboxTypeDispatcher)CreateKeyedFromDescriptor(captured, sp, key)),
                    captured.Lifetime)
                : ServiceDescriptor.Describe(
                    typeof(IOutboxTypeDispatcher),
                    sp => new InstrumentedOutboxDispatcher((IOutboxTypeDispatcher)CreateFromDescriptor(captured, sp)),
                    captured.Lifetime);
        }
        return builder;
    }

    private static object CreateFromDescriptor(ServiceDescriptor d, IServiceProvider sp)
    {
        if (d.ImplementationInstance is not null) return d.ImplementationInstance;
        if (d.ImplementationFactory is not null) return d.ImplementationFactory(sp);
        return ActivatorUtilities.CreateInstance(sp, d.ImplementationType!);
    }

    private static object CreateKeyedFromDescriptor(ServiceDescriptor d, IServiceProvider sp, object? key)
    {
        if (d.KeyedImplementationInstance is not null) return d.KeyedImplementationInstance;
        if (d.KeyedImplementationFactory is not null) return d.KeyedImplementationFactory(sp, key);
        return ActivatorUtilities.CreateInstance(sp, d.KeyedImplementationType!);
    }

    /// <summary>Marker singleton used to make <see cref="WithTelemetry"/> idempotent.</summary>
    private sealed class OutboxTelemetryMarker { }
}
