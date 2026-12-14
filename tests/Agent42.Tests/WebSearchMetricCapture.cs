using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// Records web-search measurements raised inside this capture's own async flow only. The instruments are static and many test
/// classes emit on them in parallel, so counting by instrument name alone would be flaky: an AsyncLocal token marks the flow.
/// </summary>
internal sealed class WebSearchMetricCapture : IDisposable
{
    private static readonly AsyncLocal<object?> Current = new();

    private readonly object _token = new();
    private readonly MeterListener _listener = new();
    private readonly List<Measurement> _measurements = [];

    public sealed record Measurement(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);

    // Must run before any await so the token flows into the test's continuations.
    public WebSearchMetricCapture()
    {
        Current.Value = _token;

        // MeterListener.Start() only sees instruments that already exist.
        RuntimeHelpers.RunClassConstructor(typeof(WebSearchMetrics).TypeHandle);

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name.StartsWith("websearch.", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i.Name, v, t));
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i.Name, v, t));
        _listener.Start();
    }

    public IReadOnlyList<Measurement> All
    {
        get
        {
            lock (_measurements)
            {
                return [.. _measurements];
            }
        }
    }

    public IReadOnlyList<Measurement> Named(string name) => [.. All.Where(m => m.Name == name)];

    public double Sum(string name) => Named(name).Sum(m => m.Value);

    public void Dispose() => _listener.Dispose();

    private void Record(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (!ReferenceEquals(Current.Value, _token))
        {
            return;
        }

        var map = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value;
        }

        lock (_measurements)
        {
            _measurements.Add(new Measurement(name, value, map));
        }
    }
}
