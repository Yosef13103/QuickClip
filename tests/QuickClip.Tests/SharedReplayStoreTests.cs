using QuickClip.Recording;
using QuickClip.Media;

namespace QuickClip.Tests;

public sealed class SharedReplayStoreTests
{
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
                DateTimeOffset.UtcNow, "Game", Write, () => true);
            var second = store.Save(session, 1, 20_000_000, 50_000_000, game, "second",
                DateTimeOffset.UtcNow, "Game", Write, () => true);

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

    [Fact]
    public void Unauthorized_or_wrong_epoch_segments_never_publish_a_clip()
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
                () => false));
            Assert.Equal(0, called);
            Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));

            Assert.Throws<InvalidDataException>(() => store.Save(session, 1, 0, 10_000_000,
                game, "wrong epoch", DateTimeOffset.UtcNow, "Game",
                (path, interval) =>
                {
                    File.WriteAllText(path, "fake MKV");
                    return Receipt(path, session, interval.FirstUs, interval.LastUs) with
                    { FirstSourceId = 2, LastSourceId = 2 };
                }, () => true));
            Assert.Empty(Directory.GetFiles(root, "*.qclip", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void New_session_clip_shortens_to_first_available_keyframe_without_inventing_black_frames()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-short-start-").FullName;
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
                }, () => true);
            Assert.Equal(500_000, clip.Manifest.FirstUs);
            Assert.Equal(3_000_000, clip.Manifest.LastUs);
            Assert.Equal(2.5, clip.Manifest.Duration);
            Assert.Equal(requestedCapture.AddMilliseconds(500), clip.Manifest.CapturedAt);
            Assert.Single(clip.Manifest.Slices);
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
                        }, () => true);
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
    public void Explicit_cleanup_only_recycles_verified_old_unreferenced_sources_and_respects_active_readers()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-reclaim-").FullName;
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
                }, () => true);

            var future = DateTimeOffset.UtcNow.AddDays(2);
            Assert.Empty(store.InspectReclaimable(future)); // Active manifest owns its MKV
            File.Move(clip.Path, clip.Path + ".deleted");
            var orphan = Assert.Single(store.InspectReclaimable(future));
            Assert.StartsWith("source-", Path.GetFileName(orphan.Path));
            Assert.Throws<InvalidOperationException>(() =>
                store.ReclaimUnreferenced([orphan], false, _ => true, future));

            int calls = 0;
            using (MediaOwnership.Current.TryAcquire([MediaSource.Capture(orphan.Path)], []))
            {
                var blocked = store.ReclaimUnreferenced([orphan], true,
                    _ => { calls++; return true; }, future);
                Assert.Equal(0, blocked.Files);
                Assert.Equal(0, calls);
            }
            // A restored clip reference always wins over the cleanup preview.
            File.Move(clip.Path + ".deleted", clip.Path);
            Assert.Equal(0, store.ReclaimUnreferenced([orphan], true,
                _ => { calls++; return true; }, future).Files);
            Assert.Equal(0, calls);

            File.Move(clip.Path, clip.Path + ".deleted");
            var recycled = store.ReclaimUnreferenced([orphan], true, path =>
            {
                calls++;
                File.Move(path, path + ".recycled");
                return true;
            }, future);
            Assert.Equal(1, recycled.Files);
            Assert.Equal(orphan.Bytes, recycled.Bytes);
            Assert.Equal(1, calls);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ReplaySaveReceipt Receipt(string path, Guid session, long first, long last) =>
        new(path, "Game", session, (int)((last - first) / 1_000_000),
            TimeSpan.FromTicks((last - first) * 10),
            TimeSpan.FromTicks((last - first) * 10),
            TimeSpan.FromTicks(first * 10), TimeSpan.FromTicks(last * 10),
            1, 1, DateTimeOffset.UtcNow, [])
        { VideoOutput = new ReplayVideoOutput(1920, 1080, 60) };
}
