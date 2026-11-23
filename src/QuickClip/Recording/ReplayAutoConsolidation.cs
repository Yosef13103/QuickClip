using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>One bounded, process-local queue. The saved clips are already durable when queued.</summary>
internal sealed class ReplayAutoConsolidation(
    Func<ReplayOverlapService> service, Func<AppSettings> settings)
{
    internal static ReplayAutoConsolidation Current { get; } =
        new(() => PersonalLibrary.Current.ReplayOverlaps, () => AppSettings.Current);

    internal sealed record Save(MediaSource Media, SharedReplayManifest Manifest, ClipDetails Details,
        ReplayOverlapMode Mode, int Limit, string Root, CancellationToken Cancellation = default);

    private sealed class Group(Save first, long version)
    {
        internal List<Save> Saves { get; } = [first];
        internal long Version { get; } = version;
        internal ReplayOverlapService.Published? Previous { get; set; }

        internal bool CanAdd(Save next)
        {
            var first = Saves[0];
            long last = Saves.Max(save => save.Manifest.LastUs);
            return Saves.Count < ReplayOverlap.MaxClips && first.Manifest.Epoch == next.Manifest.Epoch &&
                first.Mode == next.Mode && first.Limit == next.Limit &&
                SavedRecordingFolders.Paths.Equals(first.Root, next.Root) &&
                next.Manifest.FirstUs <= last && next.Manifest.LastUs >= Saves.Min(save => save.Manifest.FirstUs) &&
                Math.Max(last, next.Manifest.LastUs) - Math.Min(next.Manifest.FirstUs,
                    Saves.Min(save => save.Manifest.FirstUs)) <= next.Limit * 1_000_000L;
        }

        internal void Verify()
        {
            foreach (var save in Saves) save.Media.Verify();
            Previous?.Media.Verify();
            Previous?.Playback.Verify();
        }
    }

    private sealed record Work(Guid Session, Save? Clip, long Version, bool End);
    private readonly object _queueGate = new();
    private readonly object _publicationGate = new();
    private readonly Queue<Work> _queue = new();
    private readonly Dictionary<string, long> _deleted = new(SavedRecordingFolders.Paths);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _worker;
    private long _version;
    private long _retiredBefore;
    private bool _resetRequested;
    private bool _stopped;
    private Guid _session;
    private Group? _pending;
    private readonly List<Group> _deferred = [];

    internal long Version => Interlocked.Read(ref _version);
    internal Func<IReadOnlyList<MediaSource>, CancellationToken, Task<bool>>? ReleaseViewersAsync { get; set; }
    internal event Action<string>? Combined;

    internal void Saved(Save save, long version) => Enqueue(new(save.Manifest.Session, save, version, false));
    internal void Break(Guid session, long version) => Enqueue(new(session, null, version, false));
    internal void End(Guid session)
    {
        if (session != Guid.Empty) Enqueue(new(session, null, Version, true));
    }

    // Called after delete confirmation, before the shell job or any await.
    // Retire matching candidates even if Undo restores their file identities.
    internal void Invalidate(IReadOnlyList<string> paths)
    {
        if (!paths.Any(SharedReplayManifest.IsManifest)) return;
        lock (_publicationGate)
        {
            long version = Interlocked.Increment(ref _version);
            foreach (string path in paths.Where(SharedReplayManifest.IsManifest)) _deleted[path] = version;
            if (_deleted.Count > 4096) ResetUnderLock();
        }
    }

    internal void Reset()
    {
        lock (_publicationGate) ResetUnderLock();
    }

    private void ResetUnderLock()
    {
        _retiredBefore = Interlocked.Increment(ref _version);
        _deleted.Clear();
    }

    private bool WasInvalidated(long version, IEnumerable<string> paths)
    {
        lock (_publicationGate)
            return version < _retiredBefore ||
                paths.Any(path => _deleted.GetValueOrDefault(path) > version);
    }

    private void Enqueue(Work work)
    {
        lock (_queueGate)
        {
            if (_stopped) return;
            if (_queue.Count >= ReplayOverlap.MaxClips)
            {
                // Fail open to independent saves during an unusually large backlog.
                _queue.Clear();
                _resetRequested = true;
                return;
            }
            _queue.Enqueue(work);
            _worker ??= Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Work work;
            lock (_queueGate)
            {
                if (_resetRequested)
                {
                    Clear();
                    _resetRequested = false;
                }
                if (!_queue.TryDequeue(out work!))
                {
                    _worker = null;
                    return;
                }
            }
            try { await ProcessAsync(work, _shutdown.Token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                Clear();
                if (ex is not OperationCanceledException)
                    Log.Failure(DiagnosticCategory.Library, "Automatic replay combination left clips separate", ex);
            }
        }
    }

    private async Task ProcessAsync(Work work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (work.Clip is not { } next)
        {
            if (_session != work.Session) return;
            if (!work.End)
            {
                _pending = null;
                return;
            }
            RetirePending();
            var groups = _deferred.ToArray();
            Clear();
            foreach (var group in groups)
                await TryCombineAsync(group, token).ConfigureAwait(false);
            return;
        }

        if (_session != work.Session)
        {
            Clear();
            _session = work.Session;
        }
        if (WasInvalidated(work.Version, [next.Media.Path]) || !Eligible(next))
        {
            Clear();
            return;
        }
        if (!await service().IndexRecordedAsync(next, settings(), token).ConfigureAwait(false))
        {
            Clear();
            return;
        }
        if (_pending is { } previous && !WasInvalidated(previous.Version, Paths(previous)))
        {
            try { previous.Verify(); }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException)
            {
                // A moved/deleted file is never found again by identity or repaired here.
                _pending = new(next, work.Version);
                return;
            }
            if (previous.CanAdd(next))
            {
                previous.Saves.Add(next);
                if (next.Mode == ReplayOverlapMode.ExtendPrevious &&
                    !await TryCombineAsync(previous, token).ConfigureAwait(false))
                    _pending = new(next, work.Version);
                return;
            }
            RetirePending();
        }
        _pending = new(next, work.Version);
    }

    private void RetirePending()
    {
        if (_pending is { Saves.Count: > 1 } group &&
            group.Saves[0].Mode == ReplayOverlapMode.CombineAfterRecording &&
            _deferred.Sum(pending => pending.Saves.Count) + group.Saves.Count <= ReplayOverlap.MaxClips)
            _deferred.Add(group);
        _pending = null;
    }

    private async Task<bool> TryCombineAsync(Group group, CancellationToken shutdown)
    {
        var first = group.Saves[0];
        var paths = Paths(group).ToArray();
        if (WasInvalidated(group.Version, paths) || group.Saves.Any(save => !Eligible(save))) return false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            group.Saves.Select(save => save.Cancellation).Append(shutdown).ToArray());
        var token = lifetime.Token;
        try
        {
            group.Verify();
            var replay = service();
            var selection = await replay.ReadRecordedAsync(group.Saves, token).ConfigureAwait(false);
            if (WasInvalidated(group.Version, paths)) return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(SaveDeadline.Duration + TimeSpan.FromSeconds(2));
            var affected = selection.Clips.Select(clip => clip.Media).ToList();
            if (group.Previous is { } previous) affected.Add(previous.Media);
            if (ReleaseViewersAsync is { } release &&
                !await release(affected, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false))
                return false;
            if (WasInvalidated(group.Version, paths)) return false;
            // Draft/metadata autosave may have changed the catalog revision.
            selection = await replay.ReadRecordedAsync(group.Saves, token).ConfigureAwait(false);
            var result = await replay.CombineRecordedAsync(selection, group.Previous, settings(), first.Limit,
                Commit, token).ConfigureAwait(false);
            group.Previous = result;
            try { Combined?.Invoke(result.Media.Path); }
            catch (Exception ex) { Log.Failure(DiagnosticCategory.Library, "Replay combination notification failed", ex); }
            return true;
        }
        catch (OperationCanceledException) when (!shutdown.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Failure(DiagnosticCategory.Library, "Automatic replay combination left clips separate", ex);
            return false;
        }

        void Commit(Action publish)
        {
            lock (_publicationGate)
            {
                token.ThrowIfCancellationRequested();
                if (WasInvalidated(group.Version, paths) || group.Saves.Any(save => !Eligible(save)))
                    throw new LibraryConflictException("The pending replay group was invalidated.");
                publish();
            }
        }
    }

    private static IEnumerable<string> Paths(Group group)
    {
        foreach (var save in group.Saves) yield return save.Media.Path;
        if (group.Previous is { } result) yield return result.Media.Path;
    }

    private bool Eligible(Save save)
    {
        var current = settings();
        return !save.Cancellation.IsCancellationRequested && AppProfile.IsPersonal && current.EnableLibraryIndex &&
            save.Mode != ReplayOverlapMode.Separate && current.OverlapMode == save.Mode &&
            current.MaximumCombinedReplaySeconds == save.Limit &&
            SavedRecordingFolders.Paths.Equals(current.ClipsFolder, save.Root) &&
            SavedRecordingFolders.ContainsMedia(current, save.Media.Path);
    }

    private void Clear()
    {
        _session = Guid.Empty;
        _pending = null;
        _deferred.Clear();
    }

    internal Task WhenIdle()
    {
        lock (_queueGate) return _worker ?? Task.CompletedTask;
    }

    internal async Task FinishAsync(Task priorSave)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await priorSave.WaitAsync(deadline.Token).ConfigureAwait(false);
            lock (_queueGate) _stopped = true;
            await WhenIdle().WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_queueGate)
            {
                _stopped = true;
                _queue.Clear();
            }
            Reset();
            _ = _shutdown.CancelAsync();
        }
    }
}
