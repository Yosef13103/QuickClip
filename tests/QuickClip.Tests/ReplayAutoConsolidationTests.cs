using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class ReplayAutoConsolidationTests(WaveBContinuityFixture fixture) : IClassFixture<WaveBContinuityFixture>
{
    private static int _runId;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rapid_saves_publish_one_verified_union_and_Undo_restores_originals(bool defer)
    {
        var run = await NewRunAsync(defer ? ReplayOverlapMode.CombineAfterRecording : ReplayOverlapMode.ExtendPrevious);
        var a = run.Save(0, 2);
        var b = run.Save(1, 3);
        var c = run.Save(2, 4);
        var draft = new ClipEditDraft(0, 1, 0.5, false, [], null);
        var playback = SharedReplayManifest.Read(a.Media.Path).OpenMpvEdl(a.Media.Path, run.Settings);
        using var originalLease = playback.Sources;
        IDisposable? priorLease = null;
        var results = new List<string>();
        var releases = new List<Task>();
        int flushes = 0;
        run.Queue.ReleaseViewersAsync = async (clips, token) =>
        {
            if (flushes++ == 0)
            {
                Assert.Contains(a.Media, clips);
                await run.Index.SaveEditDraftAsync(a.Media.Path, a.Media.Stamp, null, draft, token);
                releases.Add(ReleaseAsync(originalLease));
            }
            else
            {
                Assert.Contains(clips, clip => clip.Path == Assert.Single(results));
                releases.Add(ReleaseAsync(priorLease!));
            }
            return true;
        };
        run.Queue.Combined += path =>
        {
            results.Add(path);
            if (!defer && results.Count == 1)
                priorLease = SharedReplayManifest.Read(path).OpenMpvEdl(path, run.Settings).Sources;
        };
        try
        {
            run.Send(a);
            run.Send(b);
            run.Send(c);
            if (defer)
            {
                await run.Queue.WhenIdle();
                Assert.Equal(3, (await run.Index.ReadGalleryAsync(null, null)).Count);
                Assert.Empty(results);
                run.Queue.End(run.Session);
            }
            await run.Queue.WhenIdle();
            await Task.WhenAll(releases);
            Assert.Equal(defer ? 1 : 2, results.Count);
            Assert.Equal(results.Count, flushes);
            var union = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
            Assert.Equal(results[^1], union.Path);
            Assert.Equal(3.96, union.Duration);
            var packed = SharedReplayManifest.Read(union.Path).ResolveSources(union.Path, run.Settings).Single();
            await fixture.AssertPackedContinuityAsync(packed.Path, run.PackUninterrupted());

            var originalRows = await run.Index.ReadReplayRowsAsync([a.Media.Path, b.Media.Path, c.Media.Path], default);
            var reopened = new LibraryIndex(run.Database);
            Assert.Equal(union.Details.IndexId, Assert.Single(await reopened.ReadGalleryAsync(null, null)).Details.IndexId);
            Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
            Assert.Equal(originalRows.Values.Select(row => row.Details.IndexId).Order(),
                (await reopened.ReadGalleryAsync(null, null)).Select(row => row.Details.IndexId).Order());
            Assert.Equal(draft.Serialize(), (await reopened.ReadEditDraftAsync(a.Media.Path, a.Media.Stamp))?.Payload);
            foreach (var original in new[] { a, b, c }) original.Media.Verify();
        }
        finally { priorLease?.Dispose(); }

        static async Task ReleaseAsync(IDisposable lease)
        {
            await Task.Delay(100);
            lease.Dispose();
        }
    }

    [Theory]
    [InlineData("viewer refused")]
    [InlineData("viewer retained lease")]
    [InlineData("external move")]
    [InlineData("external delete")]
    [InlineData("missing proof")]
    [InlineData("low disk")]
    [InlineData("internal delete")]
    [InlineData("save cancelled")]
    [InlineData("different epoch")]
    [InlineData("different session")]
    [InlineData("restart")]
    public async Task Unsafe_previous_clip_leaves_new_save_independent(string scenario)
    {
        bool diskChecked = false;
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious, scenario == "low disk" ?
            (_, _) =>
            {
                diskChecked = true;
                throw new IOException("Synthetic insufficient disk space.");
            } : null);
        var a = run.Save(0, 2);
        run.Send(a);
        await run.Queue.WhenIdle();
        using var lease = scenario == "viewer retained lease"
            ? SharedReplayManifest.Read(a.Media.Path).OpenMpvEdl(a.Media.Path, run.Settings).Sources : null;
        using var cancellation = new CancellationTokenSource();
        run.Queue.ReleaseViewersAsync = (_, _) =>
        {
            if (scenario == "save cancelled") cancellation.Cancel();
            return Task.FromResult(scenario != "viewer refused");
        };
        string? moved = null;
        if (scenario == "external move")
        {
            moved = a.Media.Path + ".moved";
            File.Move(a.Media.Path, moved);
        }
        if (scenario == "external delete") File.Delete(a.Media.Path);
        if (scenario == "missing proof")
            File.Delete(SharedReplayStore.ProofPath(a.Manifest.VerifiedPaths(run.Settings.ClipsFolder).Single()));
        if (scenario == "internal delete")
            run.Queue.Invalidate([a.Media.Path]); // File still exists, just as it can after Undo.
        var next = run.Save(1, 3, scenario == "different epoch" ? 18 : 17,
            scenario == "different session" ? Guid.NewGuid() : null);
        var queue = scenario == "restart" ? run.NewQueue() : run.Queue;
        queue.Saved(next with { Cancellation = cancellation.Token }, queue.Version);
        await queue.WhenIdle();
        var rows = await run.Index.ReadGalleryAsync(null, null);
        Assert.Contains(rows, row => row.Path == next.Media.Path);
        Assert.DoesNotContain(rows, row => SharedReplayManifest.IsCombinedPath(row.Path));
        Assert.False(SharedReplayManifest.Read(next.Media.Path).IsCombined);
        if (scenario == "low disk") Assert.True(diskChecked);
        if (moved != null)
        {
            Assert.False(File.Exists(a.Media.Path));
            Assert.True(File.Exists(moved));
        }
        else if (scenario == "external delete") Assert.False(File.Exists(a.Media.Path));
        else a.Media.Verify();
    }

    [Fact]
    public async Task Delete_during_viewer_flush_fences_publication_even_when_the_file_is_restored()
    {
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious);
        var a = run.Save(0, 2);
        var b = run.Save(1, 3);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueAfterDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Queue.ReleaseViewersAsync = async (_, token) =>
        {
            asked.SetResult();
            await continueAfterDelete.Task.WaitAsync(token);
            return true;
        };
        run.Send(a);
        run.Send(b);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        run.Queue.Invalidate([a.Media.Path]);
        continueAfterDelete.SetResult();
        await run.Queue.WhenIdle();
        Assert.Equal(2, (await run.Index.ReadGalleryAsync(null, null)).Count);
        a.Media.Verify();
        b.Media.Verify();
    }

    [Fact]
    public async Task Extending_a_combined_clip_with_its_own_draft_keeps_both_visible()
    {
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious);
        run.Send(run.Save(0, 2));
        run.Send(run.Save(1, 3));
        await run.Queue.WhenIdle();
        var prior = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
        Assert.True(SharedReplayManifest.IsCombinedPath(prior.Path));
        var source = MediaSource.Capture(prior.Path);
        var draft = new ClipEditDraft(0, 1, 0.5, false, [], null);
        await run.Index.SaveEditDraftAsync(source.Path, source.Stamp, null, draft);
        var next = run.Save(2, 4);
        run.Send(next);
        await run.Queue.WhenIdle();
        Assert.Equal(new[] { prior.Path, next.Media.Path }.Order(),
            (await run.Index.ReadGalleryAsync(null, null)).Select(row => row.Path).Order());
        Assert.Equal(draft.Serialize(), (await run.Index.ReadEditDraftAsync(source.Path, source.Stamp))?.Payload);
    }

    private async Task<Run> NewRunAsync(ReplayOverlapMode mode, Action<string, long>? checkFreeSpace = null)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, $"r{Interlocked.Increment(ref _runId)}")).FullName;
        var master = Path.Combine(root, "master.mp4");
        await fixture.WriteWindowAsync(master, WaveBContinuityFixture.Union, aac: true);
        return new(root, master, mode, checkFreeSpace);
    }

    private sealed class Run
    {
        private readonly SharedReplayStore _store;
        private readonly ReplayOverlapService _service;
        private readonly string _master;
        private readonly object _gate = new();
        internal Guid Session { get; } = Guid.NewGuid();
        internal string Database { get; }
        internal LibraryIndex Index { get; }
        internal AppSettings Settings { get; }
        internal ReplayAutoConsolidation Queue { get; }

        internal Run(string root, string master, ReplayOverlapMode mode, Action<string, long>? checkFreeSpace)
        {
            _master = master;
            string clips = Directory.CreateDirectory(Path.Combine(root, "Clips")).FullName;
            Settings = new() { ClipsFolder = clips, EnableLibraryIndex = true, OverlapMode = mode };
            Database = Path.Combine(root, "index.sqlite3");
            Index = new(Database);
            var catalog = new ReplaySegmentCatalog(Path.Combine(root, "sources.sqlite3"));
            _store = new(clips, catalog);
            _service = new(Index, catalog, checkFreeSpace);
            Queue = NewQueue();
        }

        internal ReplayAutoConsolidation NewQueue() => new(() => _service, () => Settings);
        internal void Send(ReplayAutoConsolidation.Save save) => Queue.Saved(save, Queue.Version);

        internal string PackUninterrupted()
        {
            string snapshot = Path.Combine(Path.GetDirectoryName(_master)!, "uninterrupted.mkv");
            string reference = Path.ChangeExtension(snapshot, ".mp4");
            ReplayOverlapMediaTests.Snapshot(_master, snapshot, 0, 3_960_000);
            ReplayOverlapService.VerifyOrPack([snapshot], [SharedReplayStore.ProofPath(snapshot)],
                17, 0, 3_960_000, reference, default);
            return reference;
        }

        internal ReplayAutoConsolidation.Save Save(int first, int last, long epoch = 17, Guid? alternateSession = null)
        {
            var session = alternateSession ?? Session;
            long start = first * 1_000_000L, end = Math.Min(last * 1_000_000L, 3_960_000);
            var saved = _store.Save(session, epoch, start, end, Path.Combine(Settings.ClipsFolder, "Fixture"),
                $"Save {first}", DateTimeOffset.UnixEpoch.AddSeconds(first), "Fixture", (path, range) =>
                {
                    var span = ReplayOverlapMediaTests.Snapshot(_master, path, range.FirstUs, range.LastUs, epoch);
                    return new(path, "Fixture", session, 2, null, TimeSpan.Zero, ReplayMarkers.Time(span.First),
                        ReplayMarkers.Time(span.Last), epoch, epoch, null, []) { VideoOutput = new(96, 64, 25) };
                }, () => true, _gate);
            var details = new ClipDetails(saved.Manifest.CapturedAt, "Fixture") { RecordingSessionId = session };
            return new(MediaSource.Capture(saved.Path), saved.Manifest, details,
                Settings.OverlapMode, Settings.MaximumCombinedReplaySeconds, Settings.ClipsFolder);
        }
    }
}
