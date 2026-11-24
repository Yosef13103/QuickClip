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
            await fixture.AssertPackedContinuityAsync(packed.Path, run.Master, 3_960_000);

            var originalRows = await run.Index.ReadReplayRowsAsync([a.Media.Path, b.Media.Path, c.Media.Path], default);
            var reopened = new LibraryIndex(run.Database);
            Assert.Equal(union.Details.IndexId, Assert.Single(await reopened.ReadGalleryAsync(null, null)).Details.IndexId);
            Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
            if (!defer)
            {
                Assert.Equal(new[] { results[0], c.Media.Path }.Order(),
                    (await reopened.ReadGalleryAsync(null, null)).Select(row => row.Path).Order());
                Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
            }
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
    [InlineData("missing AAC history")]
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
        bool missingHistory = scenario == "missing AAC history";
        var a = missingHistory ? run.Save(1, 3, removeHistory: true) : run.Save(0, 2);
        var source = missingHistory ? MediaSource.Capture(a.Manifest.VerifiedPaths(run.Settings.ClipsFolder).Single()) : null;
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
        var next = missingHistory ? run.Save(2, 4) :
            run.Save(1, 3, scenario == "different epoch" ? 18 : 17,
                scenario == "different session" ? Guid.NewGuid() : null);
        var nextSources = missingHistory ?
            next.Manifest.VerifiedPaths(run.Settings.ClipsFolder).Select(MediaSource.Capture).ToArray() : [];
        var queue = scenario == "restart" ? run.NewQueue() : run.Queue;
        queue.Saved(next with { Cancellation = cancellation.Token }, queue.Version);
        await queue.WhenIdle();
        var rows = await run.Index.ReadGalleryAsync(null, null);
        Assert.Contains(rows, row => row.Path == next.Media.Path);
        Assert.DoesNotContain(rows, row => SharedReplayManifest.IsCombinedPath(row.Path));
        Assert.False(SharedReplayManifest.Read(next.Media.Path).IsCombined);
        if (missingHistory)
        {
            Assert.Contains(rows, row => row.Path == a.Media.Path);
            source!.Verify();
            foreach (var retained in nextSources) retained.Verify();
        }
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
    public async Task Extension_keeps_the_current_union_metadata_and_Undo_restores_its_card()
    {
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious);
        var a = run.Save(0, 2);
        var b = run.Save(1, 3);
        await run.IndexRecordedAsync(a with
        {
            Details = a.Details with { Tags = ["Removed"], Bookmarks = [new(1, "Removed")], IsFavorite = true }
        });
        run.Send(a);
        run.Send(b);
        await run.Queue.WhenIdle();
        var prior = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
        Assert.Equal("Removed", Assert.Single(prior.Details.Tags));
        Assert.Equal("Removed", Assert.Single(prior.Details.Bookmarks).Label);
        Assert.True(prior.Details.IsFavorite);
        var folder = await run.Index.CreateCollectionAsync(new(Guid.NewGuid(), "Edited folder", null, null, null));
        await run.Index.AssignCollectionAsync(Target(prior), folder.Id);
        prior = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
        await run.Index.SaveGalleryDetailsAsync(Target(prior), prior.Details with
        {
            Title = "Edited title", Game = "Edited game", Tags = ["Kept"], Bookmarks = [new(0.5, "Kept")],
            IsFavorite = false
        }, default);
        prior = Assert.Single(await run.Index.ReadGalleryAsync(null, null));

        var c = run.Save(2, 4);
        run.Send(c with { Details = c.Details with { Bookmarks = [new(0.25, "Overlap"), new(1.25, "New coverage")] } });
        await run.Queue.WhenIdle();
        var result = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
        Assert.NotEqual(prior.Path, result.Path);
        CheckMetadata(result);
        Assert.Equal(new[] { (0.5, "Kept"), (3.25, "New coverage") },
            result.Details.Bookmarks.Select(mark => (mark.Seconds, mark.Label)));

        var reopened = new LibraryIndex(run.Database);
        Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
        var restored = Assert.Single(await reopened.ReadGalleryAsync(null, null), row => row.Path == prior.Path);
        CheckMetadata(restored);
        Assert.Equal(prior.Details.IndexId, restored.Details.IndexId);
        Assert.Equal(prior.Details.Bookmarks, restored.Details.Bookmarks);
        Assert.Contains(await reopened.ReadGalleryAsync(null, null), row => row.Path == c.Media.Path);
        Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
        Assert.Equal(new[] { a.Media.Path, b.Media.Path, c.Media.Path }.Order(),
            (await reopened.ReadGalleryAsync(null, null)).Select(row => row.Path).Order());

        static ClipAnnotationTarget Target(LibraryIndex.GalleryRow row) =>
            new(row.Path, row.Stamp, row.Details) { Source = MediaSource.Capture(row.Path).Stamp };

        void CheckMetadata(LibraryIndex.GalleryRow row)
        {
            Assert.Equal(folder.Id, row.Details.Collection?.Id);
            Assert.Equal("Edited title", row.Details.Title);
            Assert.Equal("Edited game", row.Details.Game);
            Assert.Equal("Kept", Assert.Single(row.Details.Tags));
            Assert.False(row.Details.IsFavorite);
        }
    }

    [Fact]
    public async Task Undo_skips_an_unavailable_newer_union_and_keeps_it_eligible_after_recovery()
    {
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious);
        var a = run.Save(0, 2);
        var b = run.Save(1, 3);
        run.Send(a);
        run.Send(b);
        await run.Queue.WhenIdle();
        var older = Assert.Single(await run.Index.ReadGalleryAsync(null, null));
        var session = Guid.NewGuid();
        var c = run.Save(0, 2, alternateSession: session);
        var d = run.Save(1, 3, alternateSession: session);
        run.Send(c);
        run.Send(d);
        await run.Queue.WhenIdle();
        var newer = Assert.Single(await run.Index.ReadGalleryAsync(null, null), row => row.Path != older.Path);

        string moved = c.Media.Path + ".parked";
        File.Move(c.Media.Path, moved);
        var reopened = new LibraryIndex(run.Database);
        Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
        Assert.Equal(new[] { a.Media.Path, b.Media.Path, newer.Path }.Order(),
            (await reopened.ReadGalleryAsync(null, null)).Select(row => row.Path).Order());
        await Assert.ThrowsAsync<LibraryConflictException>(() => reopened.UndoReplayUnionAsync(run.Settings, default));
        Assert.False(File.Exists(c.Media.Path));
        Assert.Equal(c.Media.Stamp, MediaSource.Capture(moved).Stamp);
        File.Move(moved, c.Media.Path);
        Assert.True(await reopened.UndoReplayUnionAsync(run.Settings, default));
        Assert.Equal(new[] { a.Media.Path, b.Media.Path, c.Media.Path, d.Media.Path }.Order(),
            (await reopened.ReadGalleryAsync(null, null)).Select(row => row.Path).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copied_Project_preview_releases_or_leaves_the_new_save_separate(bool release)
    {
        var run = await NewRunAsync(ReplayOverlapMode.ExtendPrevious);
        var first = run.Save(0, 2);
        var next = run.Save(1, 3);
        var project = ProjectLibrary.Create(run.Settings.ClipsFolder, "Copy fixture");
        string copy = Path.Combine(project.Folder, Path.GetFileName(first.Media.Path));
        File.Copy(first.Media.Path, copy);
        copy = Assert.Single(ProjectLibrary.Load(project.Folder).Clips);
        var alias = MediaSource.Capture(copy);
        Assert.NotEqual(first.Media.Stamp.Identity, alias.Stamp.Identity);
        var manifest = SharedReplayManifest.Read(copy);
        using var preview = manifest.OpenMpvEdl(copy, run.Settings).Sources;
        run.Queue.ReleaseViewersAsync = (clips, token) =>
        {
            Assert.True(ReplayOverlapService.IsReplayAlias(alias, clips, token));
            if (release) preview.Dispose();
            return Task.FromResult(true);
        };
        run.Send(first);
        run.Send(next);
        await run.Queue.WhenIdle();
        var rows = await run.Index.ReadGalleryAsync(null, null);
        if (release) Assert.True(SharedReplayManifest.IsCombinedPath(Assert.Single(rows).Path));
        else Assert.Equal(new[] { first.Media.Path, next.Media.Path }.Order(), rows.Select(row => row.Path).Order());
        alias.Verify();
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
        internal string Master { get; }
        private readonly object _gate = new();
        internal Guid Session { get; } = Guid.NewGuid();
        internal string Database { get; }
        internal LibraryIndex Index { get; }
        internal AppSettings Settings { get; }
        internal ReplayAutoConsolidation Queue { get; }

        internal Run(string root, string master, ReplayOverlapMode mode, Action<string, long>? checkFreeSpace)
        {
            Master = master;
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

        internal Task<bool> IndexRecordedAsync(ReplayAutoConsolidation.Save save) =>
            _service.IndexRecordedAsync(save, Settings, default);

        internal ReplayAutoConsolidation.Save Save(int first, int last, long epoch = 17, Guid? alternateSession = null,
            bool removeHistory = false)
        {
            var session = alternateSession ?? Session;
            long start = first * 1_000_000L, end = Math.Min(last * 1_000_000L, 3_960_000);
            var saved = _store.Save(session, epoch, start, end, Path.Combine(Settings.ClipsFolder, "Fixture"),
                $"Save {first}", DateTimeOffset.UnixEpoch.AddSeconds(first), "Fixture", (path, range) =>
                {
                    var span = ReplayOverlapMediaTests.Snapshot(Master, path, range.FirstUs, range.LastUs, epoch);
                    if (removeHistory)
                        ReplayOverlapMediaTests.RemoveHistory(SharedReplayStore.ProofPath(path));
                    return new(path, "Fixture", session, 2, null, TimeSpan.Zero, ReplayMarkers.Time(span.First),
                        ReplayMarkers.Time(span.Last), epoch, epoch, null, []) { VideoOutput = new(96, 64, 25) };
                }, () => true, _gate);
            var details = new ClipDetails(saved.Manifest.CapturedAt, "Fixture") { RecordingSessionId = session };
            return new(MediaSource.Capture(saved.Path), saved.Manifest, details,
                Settings.OverlapMode, Settings.MaximumCombinedReplaySeconds, Settings.ClipsFolder);
        }
    }
}
