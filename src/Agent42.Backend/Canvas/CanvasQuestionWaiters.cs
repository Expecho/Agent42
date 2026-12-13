using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The in-process side of <c>canvas_get_answer</c> with <c>waitSeconds</c> (ADR 0168). It is only an ACCELERATOR and a counter:
/// <see cref="Register"/> hands a waiter a task that <see cref="Wake"/> completes when the owner answers on THIS replica, and
/// <see cref="TryEnter"/> bounds how many calls may be parked at once (3 per agent key, 10 per user). Nothing here is the truth: the
/// caller re-reads the grain and re-checks access on every wake and on a <see cref="Backstop"/> interval, so an answer written on the
/// OTHER replica of a rollover overlap, a revoked key, a removed widget or a deleted canvas is all seen without any message
/// between replicas. Process-local by design (CLAUDE.md rule 12): a lost wake costs at most one backstop interval.
/// </summary>
public sealed class CanvasQuestionWaiters(
    TimeSpan? backstop = null,
    int perKey = CanvasLimits.MaxQuestionWaitersPerKey,
    int perUser = CanvasLimits.MaxQuestionWaitersPerUser)
{
    private readonly Dictionary<string, List<TaskCompletionSource>> _wakes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byUser = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>How often a parked call re-reads the grain even if nothing woke it.</summary>
    public TimeSpan Backstop { get; } = backstop ?? TimeSpan.FromSeconds(CanvasLimits.QuestionWaitBackstopSeconds);

    /// <summary>Takes one parked-call slot for the key and the user, or null when either is full. Dispose to give it back.</summary>
    public IDisposable? TryEnter(string userId, string keyId)
    {
        lock (_gate)
        {
            if (_byKey.GetValueOrDefault(keyId) >= perKey || _byUser.GetValueOrDefault(userId) >= perUser)
            {
                return null;
            }

            _byKey[keyId] = _byKey.GetValueOrDefault(keyId) + 1;
            _byUser[userId] = _byUser.GetValueOrDefault(userId) + 1;
        }

        return new Slot(this, userId, keyId);
    }

    /// <summary>Parked calls right now (for tests and metrics).</summary>
    public int Parked
    {
        get
        {
            lock (_gate)
            {
                return _byKey.Values.Sum();
            }
        }
    }

    /// <summary>A task that completes at the next <see cref="Wake"/> of this widget. Register BEFORE re-reading the grain, so a wake in between is not lost.</summary>
    public Registration Register(string streamKey, string widgetId)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = WakeKey(streamKey, widgetId);
        lock (_gate)
        {
            if (!_wakes.TryGetValue(key, out var list))
            {
                _wakes[key] = list = [];
            }

            list.Add(tcs);
        }

        return new Registration(this, key, tcs);
    }

    /// <summary>One parked wait. Dispose removes it, so a call that timed out leaves nothing behind.</summary>
    public sealed class Registration(CanvasQuestionWaiters owner, string key, TaskCompletionSource tcs) : IDisposable
    {
        /// <summary>Completes when the widget is woken.</summary>
        public Task Woken => tcs.Task;

        public void Dispose() => owner.Unregister(key, tcs);
    }

    private void Unregister(string key, TaskCompletionSource tcs)
    {
        lock (_gate)
        {
            if (_wakes.TryGetValue(key, out var list) && list.Remove(tcs) && list.Count == 0)
            {
                _wakes.Remove(key);
            }
        }
    }

    /// <summary>The owner answered (or declined) this widget on this replica: wakes every parked call for it.</summary>
    public void Wake(string streamKey, string widgetId)
    {
        List<TaskCompletionSource> woken;
        lock (_gate)
        {
            if (!_wakes.Remove(WakeKey(streamKey, widgetId), out woken!))
            {
                return;
            }
        }

        foreach (var tcs in woken)
        {
            tcs.TrySetResult();
        }
    }

    private static string WakeKey(string streamKey, string widgetId) => streamKey + "\n" + widgetId;

    private void Release(string userId, string keyId)
    {
        lock (_gate)
        {
            Decrement(_byKey, keyId);
            Decrement(_byUser, userId);
        }
    }

    private static void Decrement(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out var n) && n > 1)
        {
            map[key] = n - 1;
        }
        else
        {
            map.Remove(key);
        }
    }

    private sealed class Slot(CanvasQuestionWaiters owner, string userId, string keyId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(userId, keyId);
            }
        }
    }
}
