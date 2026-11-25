using System.Diagnostics.CodeAnalysis;

namespace QuickClip.Media;

/// <summary>
/// Probe results for project media, reused while a file is unchanged. Each path keeps only its newest revision
/// (size and last write time): re-saving a clip replaces its entry instead of leaving the old result behind for the
/// life of the process. Beyond <see cref="Capacity"/> distinct paths the least recently used entry is dropped; a miss
/// only costs another ffprobe.
/// </summary>
internal sealed class MediaProbeCache
{
    // Far above any single montage; it bounds paths visited across many projects in one long session.
    internal const int DefaultCapacity = 256;

    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _order = new();
    private readonly object _lock = new();

    internal MediaProbeCache(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
    }

    internal int Capacity { get; }

    internal int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    internal bool TryGet(string path, long length, long lastWriteTicks, [MaybeNullWhen(false)] out MediaInfo info)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var node) && node.Value.Length == length && node.Value.LastWriteTicks == lastWriteTicks)
            {
                _order.Remove(node);
                _order.AddFirst(node);
                info = node.Value.Info;
                return true;
            }
        }
        info = null;
        return false;
    }

    internal void Set(string path, long length, long lastWriteTicks, MediaInfo info)
    {
        lock (_lock)
        {
            if (_entries.Remove(path, out var previous)) _order.Remove(previous);
            _entries[path] = _order.AddFirst(new Entry(path, length, lastWriteTicks, info));
            while (_entries.Count > Capacity && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _entries.Remove(oldest.Value.Path);
            }
        }
    }

    private sealed record Entry(string Path, long Length, long LastWriteTicks, MediaInfo Info);
}
