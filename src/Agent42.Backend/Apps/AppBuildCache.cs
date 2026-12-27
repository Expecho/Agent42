namespace Agent42.Backend;

/// <summary>A compiled app: every file of its output, by relative path.</summary>
internal sealed record CompiledApp(IReadOnlyDictionary<string, byte[]> Files)
{
    public long Bytes { get; } = Files.Values.Sum(f => (long)f.Length);
}

/// <summary>
/// Compiled apps in this process's memory, keyed by source hash, oldest use evicted first. In memory on purpose: the
/// disk is shared with every app and shell of the same user (ADR 0182).
/// </summary>
internal sealed class AppBuildCache(long maxBytes)
{
    private readonly LinkedList<(string Key, CompiledApp App)> _entries = new();
    private long _bytes;

    public CompiledApp? Get(string key)
    {
        lock (_entries)
        {
            var node = Find(key);
            if (node is null)
            {
                return null;
            }

            _entries.Remove(node);
            _entries.AddFirst(node);
            return node.Value.App;
        }
    }

    public void Add(string key, CompiledApp app)
    {
        lock (_entries)
        {
            if (app.Bytes > maxBytes || Find(key) is not null)
            {
                return;
            }

            _entries.AddFirst((key, app));
            _bytes += app.Bytes;
            while (_bytes > maxBytes)
            {
                _bytes -= _entries.Last!.Value.App.Bytes;
                _entries.RemoveLast();
            }
        }
    }

    private LinkedListNode<(string Key, CompiledApp App)>? Find(string key)
    {
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            if (node.Value.Key == key)
            {
                return node;
            }
        }

        return null;
    }
}
