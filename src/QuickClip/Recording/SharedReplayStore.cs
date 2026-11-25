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
    private readonly Action<string, string> _moveSource;
    // Serializes all stores sharing this app's source pool, not just one
    // Save() invocation's short-lived object.
    private static readonly object PoolGate = new();

    internal SharedReplayStore(string clipsRoot, ReplaySegmentCatalog catalog,
        Action<string, string>? moveSource = null)
    {
        if (!Path.IsPathFullyQualified(clipsRoot)) throw new ArgumentException("Use an absolute clips root.");
        _root = Path.GetFullPath(clipsRoot);
        _catalog = catalog;
        _moveSource = moveSource ?? File.Move;
    }

    internal static string ProofPath(string media) => media + ".proof";

    internal string PublishSnapshot(ReplaySaveReceipt snapshot, string directory, string stem,
        Func<bool> stillAuthorized, object authorizationGate, CancellationToken token)
    {
        string mediaPath = snapshot.Path;
        string? movedProof = null;
        bool published = false;
        // Only a lost authorization or cancellation may discard the snapshot.
        // Any other failure leaves an independently authorized save intact.
        bool authorizationLost = false;
        bool MayPublish()
        {
            bool authorized = stillAuthorized();
            if (!authorized || token.IsCancellationRequested) authorizationLost = true;
            token.ThrowIfCancellationRequested();
            return authorized;
        }

        // Reclamation shares this lock. Keep the snapshot owned until either
        // its manifest or the standalone file has been published.
        lock (PoolGate)
        {
            try
            {
                if (!MayPublish()) throw new IOException("The recording source changed before the replay could be saved.");
                try
                {
                    string pool = Path.Combine(SharedReplayManifest.Pool(_root), snapshot.SessionId.ToString("N"));
                    if (!LibraryFiles.Within(directory, _root) || ClipLibrary.IsSourcePoolPath(directory) ||
                        ClipLibrary.IsMomentsPath(directory))
                        throw new InvalidDataException("Shared replay must publish inside the selected clips root.");
                    MediaProcessing.RequireSafeDirectory(directory);
                    MediaProcessing.RequireSafeDirectory(pool);
                    var stagedMedia = MediaSource.Capture(mediaPath);
                    var stagedProof = MediaSource.Capture(ProofPath(mediaPath));
                    if (stagedMedia.Stamp.Identity == null || stagedProof.Stamp is not { Identity: not null, Bytes: > 40 and <= 64_001_000 })
                        throw new InvalidDataException("Replay packet proof is unavailable.");
                    Directory.CreateDirectory(pool);
                    string final = Path.Combine(pool, $"source-{Guid.NewGuid():N}.mkv");
                    lock (authorizationGate)
                    {
                        if (!MayPublish()) throw new IOException("The recording source changed before the replay could be saved.");
                        _moveSource(mediaPath, final);
                        mediaPath = final;
                        if (!MayPublish()) throw new IOException("The recording source changed before the replay could be saved.");
                    }
                    File.Move(stagedProof.Path, ProofPath(final));
                    movedProof = ProofPath(final);
                    var proof = MediaSource.Capture(movedProof);
                    if (proof.Stamp != stagedProof.Stamp || MediaSource.Capture(final).Stamp != stagedMedia.Stamp)
                        throw new InvalidDataException("Replay snapshot identity changed during publication.");
                    var source = _catalog.Register(snapshot with { Path = final }, proof, stagedMedia.Stamp)
                        ?? throw new InvalidDataException("Replay snapshot could not be indexed.");
                    long lastFrameUs = Math.Min(source.LastUs, snapshot.LastFrameTime.Ticks / 10);
                    var parts = new[] { new ReplaySegmentCatalog.Part(source.Id, source.FirstUs, lastFrameUs) };
                    var manifest = SharedReplayManifest.FromSources(_root, snapshot.SessionId, snapshot.FirstSourceId,
                        snapshot.CapturedAt ?? throw new InvalidDataException("Replay capture time is unavailable."),
                        snapshot.Game, parts, [source]);
                    _catalog.CreateSelection(manifest.Session, parts, manifest.Id);
                    string path = manifest.Publish(directory, stem, staged =>
                        ClipNaming.Publish(staged, directory, stem, SharedReplayManifest.Extension, MayPublish, authorizationGate));
                    published = true;
                    return path;
                }
                catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is Microsoft.Data.Sqlite.SqliteException or
                    InvalidDataException or ArgumentException or ExportException or System.Text.Json.JsonException)
                {
                    if (!MayPublish()) throw new IOException("The recording source changed before the replay could be saved.", ex);
                    Log.Essential(DiagnosticCategory.Library, "Replay manifest unavailable; publishing standalone MKV", ex);
                }

                return ClipNaming.Publish(mediaPath, directory, stem, ".mkv", MayPublish, authorizationGate);
            }
            finally
            {
                // After the rename the pooled MKV is the only copy of the replay.
                // Without lost authorization keep it (and its registered proof)
                // rather than deleting footage because publication failed.
                if (!published && authorizationLost)
                {
                    if (mediaPath != snapshot.Path) DeleteStage(mediaPath);
                    if (movedProof != null) DeleteStage(movedProof);
                }
                DeleteStage(ProofPath(snapshot.Path));
            }
        }

        static void DeleteStage(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex)) { }
        }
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
        MediaProcessing.RequireSafeDirectory(directory);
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
                MediaProcessing.RequireSafeDirectory(pool);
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
                    long bytes = new FileInfo(staged).Length;
                    if (bytes <= 0) throw new InvalidDataException("A source writer produced empty media.");
                    MediaSource? stagedProof = null;
                    FileStamp? stagedMedia = null;
                    if (File.Exists(ProofPath(staged)))
                    {
                        try
                        {
                            stagedProof = MediaSource.Capture(ProofPath(staged));
                            stagedMedia = MediaSource.Capture(staged).Stamp;
                        }
                        catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { }
                    }
                    string final = Path.Combine(pool, "source-" + Guid.NewGuid().ToString("N") + ".mkv");
                    lock (authorizationGate)
                    {
                        RequireAuthorization();
                        _moveSource(staged, final);
                        // Cancellation, native capture loss and evidence expiry can
                        // occur during the rename. Leave that file pinned and out
                        // of the catalog if the save has lost authorization.
                        RequireAuthorization();
                    }
                    MediaSource? proof = null;
                    try
                    {
                        if (stagedProof != null && stagedMedia != null)
                        {
                            stagedProof.Verify();
                            File.Move(ProofPath(staged), ProofPath(final));
                            var publishedProof = MediaSource.Capture(ProofPath(final));
                            if (publishedProof.Stamp == stagedProof.Stamp) proof = publishedProof;
                        }
                    }
                    catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException)
                    {
                        // Proof is optional. The independent save still owns its media.
                    }
                    // A sidecar that was moved but not accepted is never read;
                    // remove only the sidecar and keep the media.
                    if (proof == null)
                        try { File.Delete(ProofPath(final)); }
                        catch (Exception ex) when (LibraryFiles.IsAccessError(ex)) { }
                    _catalog.Register(written with { Path = final }, proof, stagedMedia);
                    if (missing.FirstUs == 0 && written.ShortenedAtSessionStart &&
                        written.FirstFrameTime.Ticks / 10 > 0)
                        provenStartUs = written.FirstFrameTime.Ticks / 10;
                    writtenBytes += bytes;
                    sourcesAdded++;
                }
                finally
                {
                    if (File.Exists(staged)) File.Delete(staged);
                    try { File.Delete(ProofPath(staged)); }
                    catch (Exception ex) when (LibraryFiles.IsAccessError(ex)) { }
                }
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
            // If a new recording's first retained IDR postdates the
            // requested start, the visible clip genuinely begins later.
            // Keep its captured-at clock aligned with the first actual frame.
            var firstCapturedAt = capturedAt.AddTicks(checked(
                (fromUs - initiallyRequestedFromUs) * 10));
            var manifest = SharedReplayManifest.FromSources(_root, session, epoch,
                firstCapturedAt, game, parts, available);
            _catalog.CreateSelection(session, parts, manifest.Id);
            // Catalog and durable staging write are complete. Serialize each
            // final rename attempt with recorder revocation.
            var published = manifest.Publish(directory, stem, staged =>
                ClipNaming.Publish(staged, directory, stem, SharedReplayManifest.Extension, () =>
                {
                    RequireAuthorization();
                    return true;
                }, authorizationGate));
            return new(published, manifest, writtenBytes, sourcesAdded)
            {
                ProvenStartup = provenStartUs == fromUs ? new(session, epoch, fromUs) : null,
            };
        }

        void RequireAuthorization()
        {
            bool authorized = stillAuthorized();
            token.ThrowIfCancellationRequested();
            if (!authorized) throw new IOException("The recording source changed before the replay could be saved.");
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
    /// Pooled source reclamation is unavailable while independent .qclip copies
    /// can reference the source pool without being registered in this catalog.
    /// A root-local scan cannot prove that a source is unreferenced globally.
    /// </summary>
    internal ReclaimCandidate[] InspectReclaimable(DateTimeOffset now) => [];

    /// <summary>
    /// Fail closed even for confirmed or stale callers. No supplied recycle
    /// callback may be invoked until complete external reference ownership
    /// and Undo/reader safety are implemented and independently validated.
    /// </summary>
    internal ReclaimResult ReclaimUnreferenced(
        IReadOnlyList<ReclaimCandidate> proposed, bool explicitlyConfirmed,
        Func<string, bool> recycle, DateTimeOffset now)
    {
        if (!explicitlyConfirmed)
            throw new InvalidOperationException("Explicit storage cleanup confirmation required.");
        return new(0, 0);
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
