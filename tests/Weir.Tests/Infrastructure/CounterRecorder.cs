using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// Sums one counter's measurements from one app. Other apps in the same process (tests run in parallel) create their
/// own meters with the same name; only meters made by this app's <see cref="IMeterFactory"/> are listened to.
/// </summary>
public sealed class CounterRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _total;

    public CounterRecorder(IServiceProvider services, string meterName, string instrumentName)
    {
        var factory = services.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meterName
                && instrument.Name == instrumentName
                && ReferenceEquals(instrument.Meter.Scope, factory))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
        _listener.Start();
    }

    public long Total => Interlocked.Read(ref _total);

    public void Dispose() => _listener.Dispose();
}
