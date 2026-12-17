using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>An <see cref="IOfficeActivity"/> that records what a producer reported, or throws, to prove a producer never lets it into a run.</summary>
public sealed class RecordingOffice : IOfficeActivity
{
    private readonly Lock _gate = new();
    private readonly List<(string UserId, OfficeSignal Signal)> _reports = [];

    public bool Throw { get; init; }

    public IReadOnlyList<(string UserId, OfficeSignal Signal)> Reports
    {
        get
        {
            lock (_gate)
            {
                return [.. _reports];
            }
        }
    }

    public IReadOnlyList<OfficeSignal> Signals => [.. Reports.Select(r => r.Signal)];

    public void Report(string userId, OfficeSignal signal)
    {
        lock (_gate)
        {
            _reports.Add((userId, signal));
        }

        if (Throw)
        {
            throw new InvalidOperationException("The office is broken.");
        }
    }
}
