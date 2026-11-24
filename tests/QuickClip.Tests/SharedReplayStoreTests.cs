using QuickClip.Recording;
using QuickClip.Media;
using QuickClip.Gallery;
using QuickClip.Shell;

namespace QuickClip.Tests;

public sealed class SharedReplayStoreTests
{
    private readonly object _authorizationGate = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Independent_snapshot_refuses_manifest_and_fallback_after_revocation_or_cancellation(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory("qc-independent-revoke-");
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(root.FullName, "Game")).FullName;
            string staged = ClipNaming.ReserveStagingPath(folder, ".mkv");
            File.WriteAllText(staged, "generated media");
            File.WriteAllBytes(SharedReplayStore.ProofPath(staged), new byte[128]);
            bool authorized = true;
            using var cts = new CancellationTokenSource();
            var store = new SharedReplayStore(root.FullName, new(Path.Combine(root.FullName, "index.sqlite3")), (from, to) =>
            {
                File.Move(from, to);
                if (cancel) cts.Cancel();
                else authorized = false;
            });
            void Publish() => store.PublishSnapshot(Receipt(staged, Guid.NewGuid(), 1_000_000, 8_000_000),
                folder, "refused", () => authorized, _authorizationGate, cts.Token);

            if (cancel) Assert.Throws<OperationCanceledException>(Publish);
            else Assert.Throws<IOException>(Publish);
            Assert.Empty(Directory.GetFiles(root.FullName, "*.qclip", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(root.FullName, "*.mkv", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Two_overlapping_hotkey_saves_persist_only_uncovered_new_media()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-store-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "private", "sources.sqlite3"));
            var store = new SharedReplayStore(root, catalog);
            string game = Path.Combine(root, "Game");
            var requested = new List<SharedTimelinePlanner.Range>();
            ReplaySaveReceipt Write(string path, SharedTimelinePlanner.Range interval)
            {
                requested.Add(interval);
                // Synthetic decoder pre-roll: physical B repeats 1 second
                // before the new logical interval; B itself isn't trimmed.
                long start = Math.Max(0, interval.FirstUs - (interval.FirstUs > 0 ? 1_000_000 : 0));
                File.WriteAllText(path, "encoded source " + start + "-" + interval.LastUs);
                return Receipt(path, session, start, interval.LastUs);
            }

            var first = store.Save(session, 1, 0, 30_000_000, game, "first",
                DateTimeOffset.UtcNow, "Game", Write, () => true, _authorizationGate);
            var second = store.Save(session, 1, 20_000_000, 50_000_000, game, "second",
                DateTimeOffset.UtcNow, "Game", Write, () => true, _authorizationGate);

            Assert.Equal(2, requested.Count);
            Assert.Equal(new SharedTimelinePlanner.Range(0, 30_000_000), requested[0]);
            Assert.Equal(new SharedTimelinePlanner.Range(30_000_000, 50_000_000), requested[1]);
            Assert.Equal(1, second.NewSources);
            Assert.Equal(2, second.Manifest.Slices.Length);
            Assert.Equal(30, second.Manifest.Duration);
            Assert.Equal(2, Directory.GetFiles(SharedReplayManifest.Pool(root),
                "*.mkv", SearchOption.AllDirectories).Length);
            var references = store.LiveReferences();
            Assert.Equal(2, references.Count);
            Assert.Equal(new[] { 2, 1 }, references.Values.OrderByDescending(x => x).ToArray());
            Assert.True(File.Exists(first.Path) && File.Exists(second.Path));

            // Deleting the earlier logical clip never deletes its original MKV;
            // the newer manifest still references that footage. Undo can restore.
            string parked = Path.Combine(root, "undo.qclip");
            File.Move(first.Path, parked);
            Assert.Equal(2, store.LiveReferences().Count);
            File.Move(parked, first.Path);
            Assert.Equal(2, store.LiveReferences().Count);

            // Media mutation invalidates references instead of reading stale bytes.
            string reused = second.Manifest.VerifiedPaths(root)[0];
            File.AppendAllText(reused, " tampered");
            Assert.Throws<InvalidDataException>(() => store.LiveReferences());
            Assert.True(File.Exists(second.Path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unauthorized_or_wrong_session_or_epoch_segments_never_publish_a_clip(bool wrongSession)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-reject-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new SharedReplayStore(root,
                new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            string game = Path.Combine(root, "Game");
            int called = 0;
            Assert.Throws<IOException>(() => store.Save(session, 1, 0, 1_000_000,
                game, "refused", DateTimeOffset.UtcNow, "Game",
                (path, interval) => { called++; throw new Exception("writer should not run"); },
                () => false, _authorizationGate));
            Assert.Equal(0, called);
            Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));

            Assert.Throws<InvalidDataException>(() => store.Save(session, 1, 0, 10_000_000,
                game, "wrong identity", DateTimeOffset.UtcNow, "Game",
                (path, interval) =>
                {
                    File.WriteAllText(path, "fake MKV");
                    return Receipt(path, wrongSession ? Guid.NewGuid() : session,
                        100_000, interval.LastUs, wrongSession ? 1 : 2) with
                    { ShortenedAtSessionStart = true };
                }, () => true, _authorizationGate));
            Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Revocation_or_cancellation_during_the_source_rename_keeps_only_a_pinned_orphan(bool cancel)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-revoke-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3"));
            string game = Path.Combine(root, "Game");
            string pool = SharedReplayManifest.Pool(root);
            var gate = new object();
            bool authorized = true;
            using var cts = new CancellationTokenSource();
            var store = new SharedReplayStore(root, catalog, (staged, destination) =>
            {
                Assert.True(Monitor.IsEntered(gate));
                if (cancel) cts.Cancel();
                else authorized = false;
                File.Move(staged, destination);
            });

            void Save() => store.Save(session, 1, 0, 3_000_000, game,
                "revoked", DateTimeOffset.UnixEpoch, "Game", (path, interval) =>
                {
                    File.WriteAllText(path, "immutable encoded source");
                    return Receipt(path, session, interval.FirstUs, interval.LastUs);
                }, () => authorized, gate, cts.Token);
            if (cancel) Assert.Throws<OperationCanceledException>(Save);
            else Assert.Throws<IOException>(Save);
            Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));
            Assert.Equal("immutable encoded source", File.ReadAllText(Assert.Single(
                Directory.GetFiles(pool, "*.mkv", SearchOption.AllDirectories))));
            Assert.Empty(catalog.Candidates(session, 0, 3_000_000, 1));
            Assert.Empty(store.InspectReclaimable(DateTimeOffset.UtcNow.AddDays(1)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(180, 128, false)]
    [InlineData(180, 129, false)]
    [InlineData(300, 129, false)]
    [InlineData(300, 70, true)]
    public void Dense_long_replays_keep_the_manifest_limit_and_request_standalone_before_writing_gaps(
        int seconds, int segments, bool gaps)
    {
        string root = Directory.CreateTempSubdirectory("qc-dense-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3"));
            var store = new SharedReplayStore(root, catalog);
            string pool = Path.Combine(SharedReplayManifest.Pool(root), session.ToString("N"));
            Directory.CreateDirectory(pool);
            string game = Path.Combine(root, "Game");
            long end = seconds * 1_000_000L;
            for (int i = 0; i < segments; ++i)
            {
                long first = i * end / segments;
                long last = (i + 1) * end / segments;
                string path = Path.Combine(pool, $"source-{i}.mkv");
                File.WriteAllText(path, $"synthetic source {i}");
                catalog.Register(Receipt(path, session, first, gaps ? (first + last) / 2 : last));
            }

            SharedReplayStore.Result Save() => store.Save(session, 1, 0, end, game, "dense",
                DateTimeOffset.UnixEpoch, "Game", (_, _) => throw new InvalidOperationException("No gap may be written."),
                () => true, _authorizationGate);
            if (segments == 128 && !gaps)
            {
                var result = Save();
                Assert.Equal(128, SharedReplayManifest.Read(result.Path).Slices.Length);
                Assert.Equal(seconds, result.Manifest.Duration);
                Assert.Equal(0, result.NewSources);
            }
            else
            {
                Assert.Throws<SharedTimelinePlanner.SliceLimitException>(Save);
                Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));
            }
            Assert.Equal(segments, Directory.GetFiles(pool, "*.mkv").Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Publication_rechecks_under_ownership_after_staging_even_when_all_sources_are_reused(
        bool cancel, bool collide)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-commit-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new SharedReplayStore(root,
                new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            string game = Path.Combine(root, "Game");
            var original = store.Save(session, 1, 0, 3_000_000, game, "original",
                DateTimeOffset.UnixEpoch, "Game", (path, interval) =>
                {
                    Assert.False(Monitor.IsEntered(_authorizationGate));
                    File.WriteAllText(path, "immutable encoded source");
                    return Receipt(path, session, interval.FirstUs, interval.LastUs);
                }, () => true, _authorizationGate);

            using var cts = new CancellationTokenSource();
            int publicationAttempts = 0;
            string stem = collide ? "original" : "repeat";
            SharedReplayStore.Result SaveAgain() => store.Save(session, 1, 0, 3_000_000, game,
                stem, DateTimeOffset.UnixEpoch, "Game",
                (_, _) => throw new InvalidOperationException("The existing source covers this save."),
                () =>
                {
                    if (!Directory.EnumerateFiles(game, ".quickclip-tmp-*.qclip").Any()) return true;
                    Assert.True(Monitor.IsEntered(_authorizationGate));
                    if (++publicationAttempts == 1 && collide) return true;
                    if (cancel) cts.Cancel();
                    return cancel;
                }, _authorizationGate, cts.Token);

            if (cancel) Assert.Throws<OperationCanceledException>(() => SaveAgain());
            else Assert.Throws<IOException>(() => SaveAgain());
            Assert.Equal(collide ? 2 : 1, publicationAttempts);
            Assert.Equal(original.Path, Assert.Single(Directory.GetFiles(game, "*.qclip")));
            Assert.Equal("immutable encoded source", File.ReadAllText(Assert.Single(original.Manifest.VerifiedPaths(root))));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void New_session_clip_shortens_to_first_available_keyframe_without_inventing_black_frames()
    {
        string root = Directory.CreateTempSubdirectory("qc-start-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new SharedReplayStore(root,
                new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            var requestedCapture = DateTimeOffset.UtcNow;
            var clip = store.Save(session, 1, 0, 3_000_000,
                Path.Combine(root, "Game"), "short", requestedCapture, "Game",
                (path, missing) =>
                {
                    File.WriteAllText(path, "keyframe only begins at 0.5 seconds");
                    return Receipt(path, session, 500_000, 3_000_000);
                }, () => true, _authorizationGate);
            Assert.Equal(500_000, clip.Manifest.FirstUs);
            Assert.Equal(3_000_000, clip.Manifest.LastUs);
            Assert.Equal(2.5, clip.Manifest.Duration);
            Assert.Equal(requestedCapture.AddMilliseconds(500), clip.Manifest.CapturedAt);
            Assert.Single(clip.Manifest.Slices);
            Assert.Null(clip.ProvenStartup);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(183_333)]
    public void Repeated_zero_origin_saves_keep_proven_start_and_write_only_uncovered_tails(long firstUs)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-warm-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3"));
            var requestedCapture = DateTimeOffset.UnixEpoch;
            var writes = new List<SharedTimelinePlanner.Range>();
            var first = Save(30_000_000, null);
            var startup = Assert.IsType<SharedReplayStore.StartupBoundary>(first.ProvenStartup);
            Assert.Equal(new SharedReplayStore.StartupBoundary(session, 1, firstUs), startup);
            string original = Assert.Single(first.Manifest.VerifiedPaths(root));
            string originalBytes = File.ReadAllText(original);
            var second = Save(40_000_000, startup);
            var third = Save(55_000_000, startup);
            var repeat = Save(55_000_000, startup);
            var afterEviction = Save(60_000_000, startup);

            Assert.Equal(
                [new(0, 30_000_000), new(30_000_000, 40_000_000), new(40_000_000, 55_000_000),
                    new(55_000_000, 60_000_000)],
                writes);
            Assert.Equal([1, 1, 1, 0, 1], new[]
            {
                first.NewSources, second.NewSources, third.NewSources, repeat.NewSources, afterEviction.NewSources,
            });
            Assert.Equal(0, repeat.NewBytes);
            Assert.All(new[] { first, second, third, repeat, afterEviction }, saved =>
            {
                Assert.Equal(firstUs, saved.Manifest.FirstUs);
                Assert.Equal(requestedCapture.AddTicks(firstUs * 10), saved.Manifest.CapturedAt);
                Assert.Equal(original, saved.Manifest.VerifiedPaths(root)[0]);
            });
            Assert.Equal(third.Manifest.VerifiedPaths(root), repeat.Manifest.VerifiedPaths(root));
            Assert.Equal(55_000_000, repeat.Manifest.LastUs);
            Assert.Equal(originalBytes, File.ReadAllText(original));

            SharedReplayStore.Result Save(long toUs, SharedReplayStore.StartupBoundary? boundary) =>
                new SharedReplayStore(root, catalog).Save(session, 1, 0, toUs, Path.Combine(root, "Game"),
                    "warm", requestedCapture, "Game", (path, missing) =>
                    {
                        writes.Add(missing);
                        // The ring can advance after the request is captured.
                        long oldestKeyframe = toUs == 60_000_000 ? 1_000_000 : firstUs;
                        bool startsAtSessionStart = missing.FirstUs == 0 && oldestKeyframe == firstUs;
                        long start = Math.Max(oldestKeyframe, missing.FirstUs - 1_000_000);
                        File.WriteAllText(path, $"encoded source {start}-{missing.LastUs}");
                        return Receipt(path, session, start, missing.LastUs) with
                        { ShortenedAtSessionStart = startsAtSessionStart };
                    }, () => true, _authorizationGate, startup: boundary);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Old_startup_boundary_is_ignored_after_session_or_epoch_change(bool restart)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-identity-").FullName;
        try
        {
            Guid oldSession = Guid.NewGuid();
            Guid session = restart ? Guid.NewGuid() : oldSession;
            long epoch = restart ? 1 : 2;
            var store = new SharedReplayStore(root, new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            var saved = store.Save(session, epoch, 0, 30_000_000, Path.Combine(root, "Game"),
                "new source", DateTimeOffset.UnixEpoch, "Game", (path, missing) =>
                {
                    Assert.Equal(0, missing.FirstUs);
                    File.WriteAllText(path, "encoded source");
                    return Receipt(path, session, 183_333, missing.LastUs, epoch) with
                    { ShortenedAtSessionStart = restart };
                }, () => true, _authorizationGate, startup: new(oldSession, 1, 100_000));
            Assert.Equal(183_333, saved.Manifest.FirstUs);
            if (restart)
                Assert.Equal(new SharedReplayStore.StartupBoundary(session, epoch, 183_333), saved.ProvenStartup);
            else
                Assert.Null(saved.ProvenStartup);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Positive_requests_keep_their_own_bounds_even_with_proven_startup()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-positive-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new SharedReplayStore(root, new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            var requestedCapture = DateTimeOffset.UnixEpoch;
            var startup = new SharedReplayStore.StartupBoundary(session, 1, 100_000);
            SharedReplayStore.Result Save(long fromUs, long toUs) => store.Save(session, 1, fromUs, toUs,
                Path.Combine(root, "Game"), "clip", requestedCapture, "Game",
                (path, missing) =>
                {
                    File.WriteAllText(path, "encoded source");
                    return Receipt(path, session, Math.Max(missing.FirstUs, 100_000), missing.LastUs);
                }, () => true, _authorizationGate, startup: startup);

            Assert.Equal(100_000, Save(0, 30_000_000).Manifest.FirstUs);
            Assert.Throws<InvalidDataException>(() => Save(50_000, 30_000_000));
            var rolling = Save(3_000_000, 63_000_000);
            Assert.Equal(3_000_000, rolling.Manifest.FirstUs);
            Assert.Equal(requestedCapture, rolling.Manifest.CapturedAt);
            Assert.Equal(1, rolling.NewSources);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Proven_startup_cannot_hide_eviction_missing_sources_or_an_internal_gap(int lostPart)
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-gap-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new SharedReplayStore(root, new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            string game = Path.Combine(root, "Game");
            var requestedCapture = DateTimeOffset.UnixEpoch;
            var first = store.Save(session, 1, 0, 30_000_000, game, "first", requestedCapture, "Game",
                (path, missing) =>
                {
                    File.WriteAllText(path, "initial video");
                    return Receipt(path, session, 100_000, missing.LastUs) with
                    { ShortenedAtSessionStart = true };
                }, () => true, _authorizationGate);
            var startup = Assert.IsType<SharedReplayStore.StartupBoundary>(first.ProvenStartup);
            var tail = store.Save(session, 1, 40_000_000, 50_000_000, game, "tail", requestedCapture, "Game",
                (path, missing) =>
                {
                    File.WriteAllText(path, "tail video");
                    return Receipt(path, session, missing.FirstUs, missing.LastUs);
                }, () => true, _authorizationGate);

            // Cases: intact pool with a gap, missing first source, no valid pool sources.
            if (lostPart > 0) File.Delete(Assert.Single(first.Manifest.VerifiedPaths(root)));
            if (lostPart > 1) File.AppendAllText(Assert.Single(tail.Manifest.VerifiedPaths(root)), "tampered");
            Assert.Throws<InvalidDataException>(() => store.Save(session, 1, 0, 50_000_000, game,
                "reject", requestedCapture, "Game", (path, missing) =>
                {
                    Assert.Equal(lostPart == 0 ? 30_000_000 : 100_000, missing.FirstUs);
                    Assert.Equal(lostPart > 1 ? 50_000_000 : 40_000_000, missing.LastUs);
                    File.WriteAllText(path, "only later frames are still in the ring");
                    return Receipt(path, session, 35_000_000, missing.LastUs);
                }, () => true, _authorizationGate, startup: startup));
            Assert.Equal(2, Directory.GetFiles(game, "*.qclip").Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Parallel_hotkeys_across_separate_store_instances_never_duplicate_source_bytes()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-concurrent-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3"));
            var stores = new[] { new SharedReplayStore(root, catalog),
                new SharedReplayStore(root, catalog) };
            int writes = 0;
            var barrier = new ManualResetEventSlim(false);
            Task<SharedReplayStore.Result>[] tasks = Enumerable.Range(0, 2).Select(i =>
                Task.Run(() =>
                {
                    barrier.Wait();
                    return stores[i].Save(session, 1, 0, 3_000_000,
                        Path.Combine(root, "Game"), "concurrent-" + i,
                        DateTimeOffset.UtcNow, "Game", (staged, interval) =>
                        {
                            Interlocked.Increment(ref writes);
                            Thread.Sleep(50);
                            File.WriteAllText(staged, "encoded, shared once");
                            return Receipt(staged, session, interval.FirstUs, interval.LastUs);
                        }, () => true, _authorizationGate);
                })).ToArray();
            barrier.Set();
            var finished = await Task.WhenAll(tasks);
            Assert.Equal(1, writes);
            Assert.Equal(1, finished.Sum(item => item.NewSources));
            Assert.All(finished, item => Assert.Single(item.Manifest.Slices));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "Game"), "*.qclip").Length);
            Assert.Single(Directory.GetFiles(SharedReplayManifest.Pool(root),
                "*.mkv", SearchOption.AllDirectories));
            Assert.Equal(2, Assert.Single(stores[0].LiveReferences()).Value);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task External_manifest_copies_and_undo_keep_shared_sources_pinned_even_after_confirmation()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-retained-").FullName;
        string external = Directory.CreateTempSubdirectory("qc-shared-external-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var store = new SharedReplayStore(root,
                new ReplaySegmentCatalog(Path.Combine(root, "index.sqlite3")));
            var clip = store.Save(session, 1, 0, 3_000_000,
                Path.Combine(root, "Game"), "clip", DateTimeOffset.UtcNow, "Game",
                (path, interval) =>
                {
                    File.WriteAllText(path, "original encoded MKV");
                    return Receipt(path, session, interval.FirstUs, interval.LastUs);
                }, () => true, _authorizationGate);

            string source = Assert.Single(clip.Manifest.VerifiedPaths(root));
            string copied = Path.Combine(external, "copied.qclip");
            File.Copy(clip.Path, copied);
            string recycled = clip.Path + ".deleted";
            var deletion = new ClipDeletion(path =>
            {
                Assert.Equal(clip.Path, path);
                File.Move(path, recycled);
                return true;
            }, (_, _) => new(recycled, recycled + ".note", clip.Path, DateTime.UtcNow),
                (receipt, destination) => File.Move(receipt.DataPath, destination));
            var deleted = await deletion.DeleteAsync([clip.Path, source], _ => true);
            Assert.Equal((1, 1), (deleted.Deleted, deleted.Failed));
            Assert.Equal(source, Assert.Single(SharedReplayManifest.Read(copied)
                .ResolveSources(copied, new AppSettings { ClipsFolder = root })).Path);

            var future = DateTimeOffset.UtcNow.AddDays(2);
            Assert.Empty(store.InspectReclaimable(future));
            var media = MediaSource.Capture(source);
            var proposed = new SharedReplayStore.ReclaimCandidate(source, media.Stamp, media.Stamp.Bytes);
            Assert.Throws<InvalidOperationException>(() =>
                store.ReclaimUnreferenced([proposed], false, _ => true, future));

            int calls = 0;
            using (MediaOwnership.Current.TryAcquire([media], []))
            {
                var held = store.ReclaimUnreferenced([proposed], true,
                    _ => { calls++; return true; }, future);
                Assert.Equal(0, held.Files);
                Assert.Equal(0, held.Bytes);
            }

            Assert.Equal(1, (await deletion.UndoAsync()).Deleted);
            var restored = store.ReclaimUnreferenced([proposed], true,
                _ => { calls++; return true; }, future);
            Assert.Equal(0, restored.Files);
            Assert.Equal(0, restored.Bytes);
            Assert.Equal(0, calls);
            Assert.True(File.Exists(source));
            Assert.Equal(source, Assert.Single(SharedReplayManifest.Read(clip.Path).VerifiedPaths(root)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(external, recursive: true);
        }
    }

    private static ReplaySaveReceipt Receipt(string path, Guid session, long first, long last, long epoch = 1) =>
        new(path, "Game", session, (int)((last - first) / 1_000_000),
            TimeSpan.FromTicks((last - first) * 10),
            TimeSpan.FromTicks((last - first) * 10),
            TimeSpan.FromTicks(first * 10), TimeSpan.FromTicks(last * 10),
            epoch, epoch, DateTimeOffset.UtcNow, [])
        { VideoOutput = new ReplayVideoOutput(1920, 1080, 60) };
}
