using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Weir.Tests.Infrastructure;

/// <summary>One measurement: its value and tags (null-valued tags are left out).</summary>
public sealed record Measurement(double Value, IReadOnlyDictionary<string, string> Tags)
{
    public string? Tag(string name) => Tags.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Records one instrument's measurements from one app. Other apps in the same process (tests run in parallel) create
/// their own meters with the same name; only meters made by this app's <see cref="IMeterFactory"/> are listened to.
/// </summary>
public sealed class MetricRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<Measurement> _measurements = new();

    public MetricRecorder(IServiceProvider services, string meterName, string instrumentName)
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
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => Add(value, tags));
        _listener.SetMeasurementEventCallback<double>((_, value, tags, _) => Add(value, tags));
        _listener.Start();
    }

    public IReadOnlyList<Measurement> Measurements => [.. _measurements];

    /// <summary>The sum of all measurements, for counters of whole numbers.</summary>
    public long Total => (long)Measurements.Sum(m => m.Value);

    public void Dispose() => _listener.Dispose();

    private void Add(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, tagValue) in tags)
        {
            if (tagValue is not null)
            {
                copy[key] = Convert.ToString(tagValue, System.Globalization.CultureInfo.InvariantCulture)!;
            }
        }

        _measurements.Enqueue(new Measurement(value, copy));
    }
}
