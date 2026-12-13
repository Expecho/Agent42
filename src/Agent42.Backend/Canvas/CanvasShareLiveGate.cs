using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The live share stream's timings and caps; the defaults are the <see cref="CanvasLimits"/> values, a test passes smaller ones
/// (register an instance before <c>AddCanvasService</c>, which only fills it in when absent).
/// </summary>
public sealed record CanvasShareLiveSettings(
    TimeSpan KeepAlive,
    TimeSpan Recheck,
    TimeSpan ResolveCache,
    TimeSpan MaxAge,
    TimeSpan WriteTimeout,
    int PerToken = CanvasLimits.MaxShareLiveStreamsPerToken,
    int Total = CanvasLimits.MaxShareLiveStreamsTotal)
{
    public CanvasShareLiveSettings()
        : this(
            TimeSpan.FromSeconds(15),
            TimeSpan.FromSeconds(CanvasLimits.ShareLiveRecheckSeconds),
            TimeSpan.FromSeconds(CanvasLimits.ShareLiveResolveCacheSeconds),
            TimeSpan.FromSeconds(CanvasLimits.ShareLiveMaxAgeSeconds),
            TimeSpan.FromSeconds(CanvasLimits.ShareLiveWriteTimeoutSeconds))
    {
    }
}

/// <summary>
/// In-process count of the open public live streams, per share token and overall (CLAUDE.md rule 12: single replica, so a process
/// counter is the whole truth). Callers key it only by a token that RESOLVED, so a guesser cannot grow the dictionary; a key that
/// reaches zero is dropped. Also owns the <c>canvas.share.live.connections</c> gauge.
/// </summary>
public sealed class CanvasShareLiveGate(CanvasShareLiveSettings settings)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _perToken = new(StringComparer.Ordinal);
    private int _total;

    /// <summary>Streams open right now, across tokens.</summary>
    public int Total
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    /// <summary>A lease on one stream slot for <paramref name="tokenHash"/>, or null when the token or the process is at its cap. Dispose to release.</summary>
    public IDisposable? TryEnter(string tokenHash)
    {
        lock (_gate)
        {
            var open = _perToken.GetValueOrDefault(tokenHash);
            if (open >= settings.PerToken || _total >= settings.Total)
            {
                return null;
            }

            _perToken[tokenHash] = open + 1;
            _total++;
        }

        CanvasMetrics.ShareLiveChanged(1);
        return new Lease(this, tokenHash);
    }

    private void Release(string tokenHash)
    {
        lock (_gate)
        {
            var left = _perToken.GetValueOrDefault(tokenHash) - 1;
            if (left <= 0)
            {
                _perToken.Remove(tokenHash);
            }
            else
            {
                _perToken[tokenHash] = left;
            }

            _total--;
        }

        CanvasMetrics.ShareLiveChanged(-1);
    }

    private sealed class Lease(CanvasShareLiveGate owner, string tokenHash) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(tokenHash);
            }
        }
    }
}
