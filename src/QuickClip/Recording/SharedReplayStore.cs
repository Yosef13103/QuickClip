using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>
/// On-demand shared source pool. Save Clip persists only gaps not already
/// covered by immutable MKV sources, then publishes a tiny logical clip.
/// Recording remains RAM-based between Save Clip requests; this is not a crash
/// journal or an always-on disk writer.
/// </summary>
internal sealed class SharedReplayStore
{
    internal delegate ReplaySaveReceipt WriteRange(string stagingPath,
        SharedTimelinePlanner.Range interval);

    internal sealed record StartupBoundary(Guid Session, long Epoch, long FirstUs);

    internal sealed record Result(string Path, SharedReplayManifest Manifest,
        long NewBytes, int NewSources)
    {
        internal StartupBoundary? ProvenStartup { get; init; }
    }

    private readonly string _root;
    private readonly ReplaySegmentCatalog _catalog;
    // Serializes all stores sharing this app's source pool (including explicit
    // reclaim operations), not just one Save() invocation's short-lived object.
    private static readonly object PoolGate = new();

    internal SharedReplayStore(string clipsRoot, ReplaySegmentCatalog catalog)
    {
        if (!Path.IsPathFullyQualified(clipsRoot)) throw new ArgumentException("Use an absolute clips root.");
        _root = Path.GetFullPath(clipsRoot);
        _catalog = catalog;
    }

    internal Result Save(Guid session, long epoch, long fromUs, long toUs,
        string directory, string stem, DateTimeOffset capturedAt, string game,
        WriteRange write, Func<bool> stillAuthorized, object authorizationGate, CancellationToken token = default,
        StartupBoundary? startup = null)
    {
        // Lock order: pool ownership before recorder ownership. Callers must
        // enter Save without the recorder gate and keep authorization checks read-only.
        if (Monitor.IsEntered(authorizationGate))
            throw new InvalidOperationException("Enter shared replay saving without the recording gate.");
        if (session == Guid.Empty || epoch <= 0 || fromUs < 0 || toUs <= fromUs ||
            toUs - fromUs > 3_600_000_000L)
            throw new ArgumentException("Invalid shared replay session or interval.");
        directory = Path.GetFullPath(directory);
        if (!LibraryFiles.Within(directory, _root) ||
            LibraryFiles.Within(directory, SharedReplayManifest.Pool(_root)) ||
            ClipLibrary.IsMomentsPath(directory))
            throw new InvalidDataException("Shared replay must publish inside the selected clips root.");
        lock (PoolGate)
        {
            token.ThrowIfCancellationRequested();
            if (!stillAuthorized()) throw new IOException("Recording source is no longer authorized.");
            long initiallyRequestedFromUs = fromUs;
            if (fromUs == 0 && startup is { FirstUs: > 0 } &&
                startup.Session == session && startup.Epoch == epoch)
                fromUs = startup.FirstUs;
            bool appliedStartupBoundary = fromUs != initiallyRequestedFromUs;
            var available = EligibleSources(session, fromUs, toUs, epoch);
            // Existing physical MKVs from older standalone saves are excluded;
            // only this app-owned pool is eligible for reference sharing.
            var plan = SharedTimelinePlanner.Build(fromUs, toUs, available, epoch);
            long writtenBytes = 0;
            int sourcesAdded = 0;
            long? provenStartUs = null;
            foreach (var missing in plan.Missing)
            {
                token.ThrowIfCancellationRequested();
                if (!stillAuthorized()) throw new IOException("Recording source changed before publishing.");
                string pool = Path.Combine(SharedReplayManifest.Pool(_root), session.ToString("N"));
                Directory.CreateDirectory(pool);
                string staged = ClipNaming.ReserveStagingPath(pool, ".mkv");
                try
                {
                    ReplaySaveReceipt written = write(staged, missing);
                    if (written.SessionId != session ||
                        written.FirstSourceId != epoch || written.LastSourceId != epoch ||
                        written.VideoOutput is not { Width: > 0, Height: > 0 } ||
                        // At startup, there may genuinely be no keyframe before
                        // the requested lookback. Permit a shorter first clip
                        // only when NOTHING earlier was reused; never mask an
                        // internal gap by shifting its start.
                        (written.FirstFrameTime.Ticks / 10 > missing.FirstUs &&
                            (appliedStartupBoundary || missing.FirstUs != fromUs || plan.Reused.Count != 0)) ||
                        written.LastFrameTime.Ticks / 10 < missing.FirstUs ||
                        written.LastFrameTime.Ticks / 10 < missing.LastUs - 250_000)
                        throw new InvalidDataException("The MKV source did not cover the authorized missing interval.");
                    token.ThrowIfCancellationRequested();
                    if (!stillAuthorized()) throw new IOException("Recording source changed during the source write.");
                    long bytes = new FileInfo(staged).Length;
                    if (bytes <= 0) throw new InvalidDataException("A source writer produced empty media.");
                    string final = Path.Combine(pool, "source-" + Guid.NewGuid().ToString("N") + ".mkv");
                    File.Move(staged, final);
                    _catalog.Register(written with { Path = final });
                    if (missing.FirstUs == 0 && written.ShortenedAtSessionStart &&
                        written.FirstFrameTime.Ticks / 10 > 0)
                        provenStartUs = written.FirstFrameTime.Ticks / 10;
                    writtenBytes += bytes;
                    sourcesAdded++;
                }
                finally { if (File.Exists(staged)) File.Delete(staged); }
            }

            token.ThrowIfCancellationRequested();
            if (!stillAuthorized()) throw new IOException("Recording source changed before the clip could be published.");
            available = EligibleSources(session, fromUs, toUs, epoch);
            // If the recorder has only just started, its oldest retained IDR may
            // be newer than the user's requested lookback. Shorten explicitly
            // to actual source availability rather than inventing black frames.
            // Only native proof from the exact saved snapshot can carry this
            // adjustment forward. A later retained keyframe is not proof.
            if (!appliedStartupBoundary && plan.Reused.Count == 0 && sourcesAdded == 1 && available.Length > 0)
            {
                long earliest = available.Where(s => s.FirstSourceId == epoch)
                    .Select(s => s.FirstUs).DefaultIfEmpty(fromUs).Min();
                if (earliest > fromUs && earliest < toUs) fromUs = earliest;
            }
            var finalPlan = SharedTimelinePlanner.Build(fromUs, toUs, available, epoch);
            var parts = SharedTimelinePlanner.Stitch(finalPlan, available, epoch);
            // Create a durable referential selection before user-visible
            // publication; an interrupted save can leave orphaned source data,
            // but cannot publish a manifest referring to missing footage.
            _catalog.CreateSelection(session, parts);
            // If a new recording's first retained IDR postdates the
            // requested start, the visible clip genuinely begins later.
            // Keep its captured-at clock aligned with the first actual frame.
            var firstCapturedAt = capturedAt.AddTicks(checked(
                (fromUs - initiallyRequestedFromUs) * 10));
            var manifest = SharedReplayManifest.FromSources(_root, session, epoch,
                firstCapturedAt, game, parts, available);
            var published = manifest.Publish(directory, stem, staged =>
            {
                // The catalog and durable staging write are already complete.
                // Retain pool ownership and serialize the final rename with revocation.
                lock (authorizationGate)
                {
                    bool authorized = stillAuthorized();
                    token.ThrowIfCancellationRequested();
                    if (!authorized)
                        throw new IOException("Recording source changed before the clip could be published.");
                    return ClipNaming.Publish(staged, directory, stem, SharedReplayManifest.Extension);
                }
            });
            return new(published, manifest, writtenBytes, sourcesAdded)
            {
                ProvenStartup = provenStartUs == fromUs ? new(session, epoch, fromUs) : null,
            };
        }
    }

    private ReplaySegmentCatalog.Source[] EligibleSources(
        Guid session, long fromUs, long toUs, long epoch)
    {
        string pool = SharedReplayManifest.Pool(_root);
        return _catalog.Candidates(session, fromUs, toUs, epoch)
            .Where(source => LibraryFiles.Within(source.Media.Path, pool))
            .ToArray();
    }

    internal sealed record ReclaimCandidate(string Path, FileStamp Stamp, long Bytes);
    internal sealed record ReclaimResult(int Files, long Bytes);

    /// <summary>
    /// Preview only. Requires a verified catalog record, correctly named
    /// app-owned file, no live manifest reference and a 24-hour Undo grace.
    /// Returns no candidates while a recorder is actively capturing.
    /// </summary>
    internal ReclaimCandidate[] InspectReclaimable(DateTimeOffset now)
    {
        lock (PoolGate)
        {
            if (Recorder.Instance.IsRunning) return [];
            var refs = LiveReferences(); // any bad manifest/source aborts cleanup
            string pool = SharedReplayManifest.Pool(_root);
            var results = new List<ReclaimCandidate>();
            foreach (var source in _catalog.VerifiedAll())
            {
                string path = source.Media.Path;
                if (!LibraryFiles.Within(path, pool) || refs.ContainsKey(path))
                    continue;
                string? directory = Path.GetDirectoryName(path);
                if (!string.Equals(directory,
                    Path.Combine(pool, source.Session.ToString("N")),
                    StringComparison.OrdinalIgnoreCase))
                    continue;
                string stem = Path.GetFileNameWithoutExtension(path);
                if (!stem.StartsWith("source-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(stem[7..], "N", out _) ||
                    Path.GetExtension(path) != ".mkv")
                    continue;
                if (source.Media.Stamp.Modified <= 0 ||
                    now - new DateTimeOffset(new DateTime(source.Media.Stamp.Modified, DateTimeKind.Utc))
                        < TimeSpan.FromDays(1))
                    continue;
                results.Add(new(path, source.Media.Stamp, source.Media.Stamp.Bytes));
            }
            return results.ToArray();
        }
    }

    /// <summary>
    /// Explicitly confirmed storage cleanup only. Freshly rechecks every
    /// manifest, file identity and MediaJob ownership before recycling MKVs.
    /// Undo of a previously recycled logical clip may require restoring its
    /// separately recycled source; the UI must warn users before confirmation.
    /// Never silently hard-delete shared source media.
    /// </summary>
    internal ReclaimResult ReclaimUnreferenced(
        IReadOnlyList<ReclaimCandidate> proposed, bool explicitlyConfirmed,
        Func<string, bool> recycle, DateTimeOffset now)
    {
        if (!explicitlyConfirmed) throw new InvalidOperationException("Explicit storage cleanup confirmation required.");
        lock (PoolGate)
        {
            if (Recorder.Instance.IsRunning) return new(0, 0);
            var current = InspectReclaimable(now)
                .ToDictionary(c => c.Path, StringComparer.OrdinalIgnoreCase);
            int removed = 0;
            long bytes = 0;
            foreach (var entry in proposed)
            {
                if (!current.TryGetValue(entry.Path, out var fresh) ||
                    fresh.Stamp != entry.Stamp || fresh.Bytes != entry.Bytes)
                    continue;
                using var exclusive = MediaOwnership.Current.TryMutate(entry.Path);
                if (exclusive == null) continue;
                var source = MediaSource.Capture(entry.Path);
                if (source.Stamp != fresh.Stamp) continue;
                if (!recycle(entry.Path)) continue;
                removed++;
                bytes += entry.Bytes;
            }
            return new(removed, bytes);
        }
    }

    /// <summary>
    /// Reference counts from live manifest files. Sources are never deleted
    /// implicitly: Recycle Bin Undo, exported projects and offline library
    /// roots can still need them. A separate verified cleanup can act on this
    /// inventory once all consumers and undo windows are accounted for.
    /// </summary>
    internal IReadOnlyDictionary<string, int> LiveReferences()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_root)) return counts;
        foreach (string path in Directory.EnumerateFiles(_root, "*.qclip",
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                         AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (LibraryFiles.Within(path, SharedReplayManifest.Pool(_root))) continue;
            var manifest = SharedReplayManifest.Read(path); // fail closed on corrupt metadata
            foreach (var source in manifest.VerifiedPaths(_root).Distinct(StringComparer.OrdinalIgnoreCase))
                counts[source] = counts.GetValueOrDefault(source) + 1;
        }
        return counts;
    }
}
