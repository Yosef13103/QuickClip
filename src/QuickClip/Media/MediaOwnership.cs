using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Recording;

namespace QuickClip.Media;

internal sealed record MediaSource(string Path, FileStamp Stamp)
{
    internal static MediaSource Capture(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (ClipLibrary.IsMomentsPath(path))
            throw new ExportException("Choose media outside the Moments archive.");
        if (LibraryFiles.InspectPath(path, directory: false) != ClipAvailability.Available)
            throw new ExportException("The source is unavailable or linked through a reparse point.");
        using var handle = LibraryFiles.OpenMedia(path);
        return new(path, LibraryFiles.ReadStamp(handle));
    }

    internal void Verify()
    {
        using var handle = OpenVerified();
    }

    internal static IDisposable HoldVerifiedReads(IEnumerable<MediaSource> sources, CancellationToken ct = default)
    {
        var reads = new VerifiedReads();
        try
        {
            foreach (var source in sources.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                reads.Handles.Add(source.OpenVerified());
            }
            return reads;
        }
        catch
        {
            reads.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Retain verified file handles while native playback uses identity-stable volume paths
    /// obtained from those same handles, not mutable mapped drive letters.
    /// </summary>
    internal static (string[] Paths, IDisposable Reads) HoldVerifiedPaths(
        IReadOnlyList<MediaSource> sources, CancellationToken ct = default)
    {
        var reads = new VerifiedReads();
        var result = new string[sources.Count];
        var filePaths = new Dictionary<MediaSource, string>();
        try
        {
            for (int i = 0; i < sources.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var source = sources[i];
                if (filePaths.TryGetValue(source, out var previous))
                {
                    result[i] = previous;
                    continue;
                }

                var handle = source.OpenVerified();
                reads.Handles.Add(handle);
                string stable = LibraryFiles.StablePath(handle);
                if (!stable.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                    throw new ExportException("Shared replay playback requires a stable local volume.");

                // OpenVerified retains FILE_SHARE_READ without delete-sharing. This pins
                // the file and, on Windows, prevents moving its ancestor directories.
                // Avoid extra directory handles: playback must not block Gallery writes.
                filePaths.Add(source, stable);
                result[i] = stable;
            }
            return (result, reads);
        }
        catch
        {
            reads.Dispose();
            throw;
        }
    }

    private sealed class VerifiedReads : IDisposable
    {
        internal List<Microsoft.Win32.SafeHandles.SafeFileHandle> Handles { get; } = [];

        public void Dispose()
        {
            foreach (var handle in Handles) handle.Dispose();
            Handles.Clear();
        }
    }

    internal Microsoft.Win32.SafeHandles.SafeFileHandle OpenVerified()
    {
        if (ClipLibrary.IsMomentsPath(Path) || LibraryFiles.InspectPath(Path, directory: false) != ClipAvailability.Available)
            throw new ExportException("The source is unavailable or linked through a reparse point.");
        var handle = LibraryFiles.OpenMedia(Path);
        try
        {
            if (LibraryFiles.ReadStamp(handle) == Stamp) return handle;
            throw new ExportException("A source file changed. Select the current file and try again.");
        }
        catch { handle.Dispose(); throw; }
    }
}

/// <summary>Shared reads and exclusive mutations, reserved before a job enters the queue.</summary>
internal sealed class MediaOwnership
{
    internal static MediaOwnership Current { get; } = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _playbackReaders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _writers = new(StringComparer.OrdinalIgnoreCase);

    internal IDisposable? TryAcquire(IEnumerable<MediaSource> sources, IEnumerable<string> destinations)
    {
        string[] writePaths = destinations.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var inputs = sources.ToArray();
        var writes = writePaths.SelectMany(DestinationKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] reads = inputs.SelectMany(Keys).Except(writes, StringComparer.OrdinalIgnoreCase).ToArray();
        return TryReserve(reads, writes);
    }

    // Prevent new readers while publishing a catalog visibility change. This
    // reservation grants no filesystem mutation or deletion access.
    internal IDisposable? TryReserveVisibility(IEnumerable<MediaSource> clips, IEnumerable<Guid>? replayIds = null) =>
        TryReserve([], clips.SelectMany(Keys).Concat((replayIds ?? []).Select(ReplayKey))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), requirePlaybackIdle: true);

    // The existing deletion path reserves a mutation before telling viewers
    // to release. Keep these playback readers distinct from queued job reads.
    internal IDisposable? TryAcquirePlayback(MediaSource clip, Guid replayId)
    {
        // A Project copy has another path and file ID, but the same replay ID.
        string[] keys = Keys(clip).Append(ReplayKey(replayId)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        lock (_gate)
        {
            if (keys.Any(_writers.Contains)) return null;
            foreach (string key in keys) _playbackReaders[key] = _playbackReaders.GetValueOrDefault(key) + 1;
        }
        return new Release(() =>
        {
            lock (_gate)
                foreach (string key in keys)
                    if (--_playbackReaders[key] == 0) _playbackReaders.Remove(key);
        });
    }

    private static string ReplayKey(Guid id) => $"replay:{id:N}";

    private IDisposable? TryReserve(string[] reads, string[] writes, bool requirePlaybackIdle = false)
    {
        lock (_gate)
        {
            if (reads.Any(_writers.Contains) || writes.Any(key => _writers.Contains(key) || _readers.ContainsKey(key) ||
                requirePlaybackIdle && _playbackReaders.ContainsKey(key)))
                return null;
            foreach (string key in reads) _readers[key] = _readers.GetValueOrDefault(key) + 1;
            foreach (string key in writes) _writers.Add(key);
        }
        return new Release(() =>
        {
            lock (_gate)
            {
                foreach (string key in reads)
                    if (--_readers[key] == 0) _readers.Remove(key);
                foreach (string key in writes) _writers.Remove(key);
            }
        });
    }

    internal IDisposable? TryMutate(string path) => TryAcquire([], [path]);

    private static IEnumerable<string> DestinationKeys(string path)
    {
        SharedReplaySourceProtection.RequireMutable(path);
        yield return path;
        if (File.Exists(path) && MediaSource.Capture(path).Stamp.Identity is { } id)
            yield return id;
    }

    private static IEnumerable<string> Keys(MediaSource source)
    {
        yield return source.Path;
        if (source.Stamp.Identity is { } id) yield return id;
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
