using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

[Collection("media")]
public sealed class ReplayOverlapMediaTests(MediaFixture media)
{
    private static readonly string[] HybridRoles = ["QuickClip Full Mix", "Game", "Chat", "Mic"];

    [Fact]
    public async Task Independent_short_saves_keep_their_own_proof_and_can_combine_afterwards()
    {
        string root = Directory.CreateDirectory(media.Out("independent-gallery")).FullName;
        string directory = Directory.CreateDirectory(Path.Combine(root, "Fixture")).FullName;
        var catalog = new ReplaySegmentCatalog(media.Out("independent-sources.sqlite3"));
        var (master, _) = await GenerateAsync("independent-master", audio: true);
        var session = Guid.NewGuid();
        var gate = new object();

        string Save(ReplaySegmentCatalog target, string name, long first, long last, bool proof = true,
            bool writeDetails = true)
        {
            string path = ClipNaming.ReserveStagingPath(directory, ".mkv");
            var span = Snapshot(master, path, first, last);
            var receipt = new ReplaySaveReceipt(path, "Fixture", session, 15, null, TimeSpan.Zero,
                TimeSpan.FromTicks(span.First * 10), TimeSpan.FromTicks(span.Last * 10), 17, 17,
                DateTimeOffset.UnixEpoch.AddTicks(span.First * 10), []) { VideoOutput = new(96, 64, 30) };
            if (!proof) File.Delete(SharedReplayStore.ProofPath(path));
            string published = StandardReplayPublication.Publish(receipt, directory, name, () => true, gate, target);
            if (writeDetails) ClipDetailsStore.Write(published, new(receipt.CapturedAt!.Value, receipt.Game));
            return published;
        }

        string a = Save(catalog, "replay", 1, 4_043_000);
        string b = Save(catalog, "replay", 2_043_000, 6_043_000, writeDetails: false);
        string c = Save(catalog, "replay", 3_043_000, 7_043_000);
        string[] originals = [a, b, c];
        Assert.Equal(3, originals.Distinct().Count());
        Assert.All(originals, path =>
        {
            Assert.EndsWith(".mkv", path);
            Assert.True(File.Exists(SharedReplayStore.ProofPath(path)));
        });
        Assert.False(Directory.Exists(SharedReplayManifest.Pool(root)));
        var occupants = originals.Select(MediaSource.Capture).ToArray();

        string badCatalog = media.Out("independent-unavailable.sqlite3");
        Directory.CreateDirectory(badCatalog);
        string fallback = Save(new(badCatalog), "fallback", 1, 4_043_000);
        string noProof = Save(catalog, "no proof", 1, 4_043_000, proof: false);
        Assert.EndsWith(".mkv", fallback);
        Assert.Equal((await FrameHashesAsync(master))[..122], await FrameHashesAsync(fallback));
        Assert.Equal(await FrameHashesAsync(fallback), await FrameHashesAsync(noProof));
        var fallbackInfo = await MediaInfo.ProbeAsync(fallback);
        Assert.Equal(new[] { "QuickClip Full Mix", "Game", "Chat", "Mic" }, fallbackInfo.Audio.Select(a => a.Title));

        var index = new LibraryIndex(media.Out("independent-library.sqlite3"),
            Path.Combine(AppProfile.LocalDirectory, "clip-details"));
        var settings = new AppSettings { ClipsFolder = root };
        var rootId = await index.RegisterRootAsync(root);
        await index.ReconcileAsync(rootId);
        foreach (var occupant in occupants) index.RecordNewPublication(occupant);
        Assert.Equal(3, (await index.ReadPendingNewAsync(DateTimeOffset.UtcNow)).Length);
        var captured = DateTimeOffset.UnixEpoch.AddSeconds(2);
        ClipDetailsStore.Write(b, new(captured, "Fixture")
        {
            RecordingSessionId = session,
            RecordedDurationSeconds = 4,
            Bookmarks = [new(1, "Fixture marker") { SessionId = session }],
        });
        Assert.True(await index.RepairRecordedCollectionAsync(b));
        var repaired = Assert.Single(await index.ReadGalleryAsync(rootId, b));
        Assert.Equal(captured, repaired.Details.CapturedAt);
        Assert.Equal(session, repaired.Details.RecordingSessionId);
        Assert.Equal(4, repaired.Duration);
        Assert.Equal(1, Assert.Single(repaired.Details.Bookmarks).Seconds);
        var service = new ReplayOverlapService(index, catalog);
        var group = Assert.Single(await service.FindAsync([.. originals, fallback, noProof], default));
        Assert.Equal(originals, group.Clips.Select(clip => clip.Media.Path));
        using (MediaOwnership.Current.TryReserveVisibility([occupants[0]]))
            await Assert.ThrowsAsync<LibraryConflictException>(() => service.CombineAsync(group, settings, 60, default));
        Assert.Equal(3, (await index.ReadPendingNewAsync(DateTimeOffset.UtcNow)).Length);
        var id = await service.CombineAsync(group, settings, 60, default);
        var combined = (await index.ReadGalleryAsync(rootId, null)).Single(row => row.Details.IndexId == id);
        Assert.EndsWith(".mp4", combined.Path);
        Assert.True(combined.IsCombined);
        var combinedPublication = Assert.Single(await index.ReadPendingNewAsync(DateTimeOffset.UtcNow));
        Assert.Equal(MediaSource.Capture(combined.Path).Stamp, combinedPublication.Stamp);
        Assert.Null(combinedPublication.PresentedAt);
        Assert.True(Assert.Single(PersonalLibrary.MaterializeIndexedClips([combined], default, null, null, null)).IsCombined);
        Assert.Equal(DateTimeOffset.UnixEpoch, combined.Details.CapturedAt);
        Assert.Equal(3, Assert.Single(combined.Details.Bookmarks).Seconds);
        await MatchDecodedAsync(master, combined.Path, group.LastUs);
        // A second independent result is newer; targeted Undo must not restore it.
        session = Guid.NewGuid();
        string d = Save(catalog, "other replay", 1, 4_043_000);
        string e = Save(catalog, "other replay", 2_043_000, 6_043_000);
        await index.ReconcileAsync(rootId);
        var otherGroup = Assert.Single(await service.FindAsync([d, e], default));
        var otherId = await service.CombineAsync(otherGroup, settings, 60, default);
        Assert.False(await index.UndoReplayUnionAsync(settings, default, Guid.NewGuid()));
        Assert.True(await index.UndoReplayUnionAsync(settings, default, id));
        var pendingAfterUndo = Assert.Single(await index.ReadPendingNewAsync(DateTimeOffset.UtcNow));
        Assert.NotEqual(combinedPublication.Stamp, pendingAfterUndo.Stamp);
        Assert.DoesNotContain(occupants, source => source.Stamp == pendingAfterUndo.Stamp);
        var remaining = await index.ReadGalleryAsync(rootId, null);
        Assert.Contains(remaining, row => row.Details.IndexId == otherId && row.IsCombined);
        Assert.All(originals, path => Assert.Contains(remaining, row => row.Path == path));
        Assert.False(await index.UndoReplayUnionAsync(settings, default, id));
        Assert.True(await index.UndoReplayUnionAsync(settings, default, otherId));
        await index.ReconcileAsync(rootId);
        var restored = await index.ReadGalleryAsync(rootId, null);
        Assert.Empty(await index.ReadPendingNewAsync(DateTimeOffset.UtcNow));
        Assert.All(originals, path => Assert.Contains(restored, row => row.Path == path));
        Assert.All(restored, row => Assert.False(row.IsCombined));
        File.Delete(SharedReplayStore.ProofPath(b));
        await Assert.ThrowsAsync<LibraryConflictException>(() => service.CombineAsync(group, settings, 60, default));
        foreach (var occupant in occupants) occupant.Verify();
    }

    [Fact]
    public async Task Standard_union_rolls_back_a_failed_registration_and_repeats_after_undo()
    {
        string root = Directory.CreateDirectory(media.Out("standard-rollback-gallery")).FullName;
        string directory = Directory.CreateDirectory(Path.Combine(root, "Fixture")).FullName;
        var catalog = new ReplaySegmentCatalog(media.Out("standard-rollback-sources.sqlite3"));
        var (master, _) = await GenerateAsync("standard-rollback-master", audio: true);
        var session = Guid.NewGuid();
        var gate = new object();
        string Save(string name, long first, long last)
        {
            string path = ClipNaming.ReserveStagingPath(directory, ".mkv");
            var span = Snapshot(master, path, first, last);
            var receipt = new ReplaySaveReceipt(path, "Fixture", session, 15, null, TimeSpan.Zero,
                TimeSpan.FromTicks(span.First * 10), TimeSpan.FromTicks(span.Last * 10), 17, 17,
                DateTimeOffset.UnixEpoch.AddTicks(span.First * 10), []) { VideoOutput = new(96, 64, 30) };
            string published = StandardReplayPublication.Publish(receipt, directory, name, () => true, gate, catalog);
            ClipDetailsStore.Write(published, new(receipt.CapturedAt!.Value, receipt.Game) { RecordingSessionId = session });
            return published;
        }

        string[] originals = [Save("replay", 1, 4_043_000), Save("replay", 2_043_000, 6_043_000), Save("replay", 3_043_000, 7_043_000)];
        var stamps = originals.Select(MediaSource.Capture).ToArray();
        var index = new LibraryIndex(media.Out("standard-rollback-library.sqlite3"),
            Path.Combine(AppProfile.LocalDirectory, "clip-details"));
        var settings = new AppSettings { ClipsFolder = root };
        var rootId = await index.RegisterRootAsync(root);
        await index.ReconcileAsync(rootId);
        var service = new ReplayOverlapService(index, catalog);
        string[] Combined() => Directory.EnumerateFiles(directory, "Combined replay*.mp4").ToArray();

        // A metadata edit after Find changes the catalog revision. The native union is
        // written, registration refuses it, and only that fresh MP4 is rolled back.
        var group = Assert.Single(await service.FindAsync(originals, default));
        var edited = (await index.ReadGalleryAsync(rootId, originals[1])).Single();
        await index.SaveGalleryDetailsAsync(new(edited.Path, edited.Stamp, edited.Details),
            edited.Details with { Tags = ["Edited after find"] }, default);
        var failure = await Assert.ThrowsAsync<LibraryConflictException>(() => service.CombineAsync(group, settings, 60, default));
        Assert.Contains("Nothing changed", failure.Message);
        Assert.Empty(Combined());
        Assert.Equal(3, (await index.ReadGalleryAsync(rootId, null)).Count);
        foreach (var original in stamps) original.Verify();

        // A changed original identity is rejected before any output is written.
        group = Assert.Single(await service.FindAsync(originals, default));
        File.SetLastWriteTimeUtc(originals[2], File.GetLastWriteTimeUtc(originals[2]).AddSeconds(1));
        await Assert.ThrowsAsync<LibraryConflictException>(() => service.CombineAsync(group, settings, 60, default));
        Assert.Empty(Combined());
        File.SetLastWriteTimeUtc(originals[2], new DateTime(stamps[2].Stamp.Modified, DateTimeKind.Utc));
        await index.ReconcileAsync(rootId);

        // Repeated combine after Undo yields a new hidden-on-undo result; originals never change.
        for (int round = 0; round < 2; round++)
        {
            group = Assert.Single(await service.FindAsync(originals, default));
            var id = await service.CombineAsync(group, settings, 60, default);
            var combined = Assert.Single(await index.ReadGalleryAsync(rootId, null));
            Assert.Equal(id, combined.Details.IndexId);
            Assert.Contains("Edited after find", combined.Details.Tags);
            var info = await MediaInfo.ProbeAsync(combined.Path);
            Assert.Equal(new[] { "QuickClip Full Mix", "Game", "Chat", "Mic" }, info.Audio.Select(a => a.Title));
            await MatchDecodedAsync(master, combined.Path, group.LastUs);
            var resultStamp = MediaSource.Capture(combined.Path).Stamp;
            var draft = new ClipEditDraft(1, 3, 2, false, [], null);
            await index.SaveEditDraftAsync(combined.Path, resultStamp, null, draft);
            await Assert.ThrowsAsync<LibraryConflictException>(() => index.UndoReplayUnionAsync(settings, default));
            await index.SaveEditDraftAsync(combined.Path, resultStamp, draft.Serialize(), null);
            Assert.True(await index.UndoReplayUnionAsync(settings, default));
            await index.ReconcileAsync(rootId);
            Assert.Equal(originals.Order(), (await index.ReadGalleryAsync(rootId, null)).Select(row => row.Path).Order());
        }
        Assert.Equal(2, Combined().Length);
        foreach (var original in stamps) original.Verify();
    }

    [Fact]
    public async Task Independent_snapshot_starts_at_the_first_keyframe_in_a_nonaligned_epoch()
    {
        string root = Directory.CreateDirectory(media.Out("independent-epoch")).FullName;
        string directory = Directory.CreateDirectory(Path.Combine(root, "Fixture")).FullName;
        var catalog = new ReplaySegmentCatalog(media.Out("independent-epoch.sqlite3"));
        var (master, _) = await GenerateAsync("independent-epoch-master", audio: true);
        const long switchUs = 2_013_000;
        string staged = ClipNaming.ReserveStagingPath(directory, ".mkv");
        var span = Snapshot(master, staged, switchUs, 5_023_000, switchUs: switchUs);
        Assert.Equal(3_000_000, span.First);
        var receipt = new ReplaySaveReceipt(staged, "Fixture", Guid.NewGuid(), 15, null, TimeSpan.Zero,
            TimeSpan.FromTicks(span.First * 10), TimeSpan.FromTicks(span.Last * 10), 17, 17,
            DateTimeOffset.UnixEpoch.AddTicks(span.First * 10), []) { VideoOutput = new(96, 64, 30) };
        Assert.Throws<IOException>(() =>
            StandardReplayPublication.Publish(receipt, directory, "Revoked", () => false, new object(), catalog));
        Assert.Empty(Directory.EnumerateFiles(directory, "Revoked*"));
        span = Snapshot(master, staged, switchUs, 5_023_000, switchUs: switchUs);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            StandardReplayPublication.Publish(receipt, directory, "Cancelled", () =>
            {
                cancelled.Token.ThrowIfCancellationRequested();
                return true;
            }, new object(), catalog));
        Assert.Empty(Directory.EnumerateFiles(directory, "Cancelled*"));

        span = Snapshot(master, staged, switchUs, 5_023_000, switchUs: switchUs);
        string visible = StandardReplayPublication.Publish(receipt, directory, "After handoff", () => true, new object(), catalog);
        var source = catalog.ReadStandardUnionSources([visible], default)[visible];
        Assert.Equal(17, source.Packets.Source.FirstSourceId);
        Assert.Equal(span.First, source.Packets.Source.FirstUs);
        Assert.Equal(span.Last, source.LastFrameUs);
        Assert.Equal((await FrameHashesAsync(master))[90..151], await FrameHashesAsync(visible));

        // Registration refusal keeps the media but leaves no orphaned proof sidecar.
        Snapshot(master, staged, switchUs, 5_023_000, switchUs: switchUs);
        string unregistered = StandardReplayPublication.Publish(receipt with { VideoOutput = null }, directory,
            "Unregistered", () => true, new object(), catalog);
        Assert.True(File.Exists(unregistered));
        Assert.False(File.Exists(SharedReplayStore.ProofPath(unregistered)));
    }

    [Fact]
    public async Task Gallery_combines_three_clips_with_exact_frames_and_PCM_and_Undo_restores_original_IDs()
    {
        var root = Directory.CreateDirectory(media.Out("union-gallery")).FullName;
        string game = Path.Combine(root, "Fixture");
        string database = media.Out("union-library.sqlite3");
        var catalog = new ReplaySegmentCatalog(media.Out("union-sources.sqlite3"));
        var store = new SharedReplayStore(root, catalog);
        var (master, endUs) = await GenerateAsync("union-master", audio: true);
        var session = Guid.NewGuid();
        var settings = new AppSettings { ClipsFolder = root };
        var gate = new object();
        SharedReplayStore.Result Save(string name, long startUs, long lastUs) => store.Save(session, 17, startUs, lastUs,
            game, name, DateTimeOffset.UnixEpoch.AddTicks(startUs * 10), "Fixture", (path, interval) =>
            {
                var span = Snapshot(master, path, interval.FirstUs, interval.LastUs);
                return new(path, "Fixture", session, 6, null, TimeSpan.Zero, TimeSpan.FromTicks(span.First * 10),
                    TimeSpan.FromTicks(span.Last * 10), 17, 17, null, []) { VideoOutput = new(96, 64, 30) };
            }, () => true, gate);
        var a = Save("first", 0, 4_000_000);
        var b = Save("second", 2_000_000, 6_000_000);
        var c = Save("third", 4_000_000, endUs);
        var contained = Save("contained", 2_000_000, 3_000_000);
        var files = new[] { a.Path, b.Path, c.Path, contained.Path };
        var originals = files.Select(MediaSource.Capture).ToArray();
        var index = new LibraryIndex(database);
        var rootId = await index.RegisterRootAsync(root);
        await index.ReconcileAsync(rootId);
        var originalRows = (await index.ReadGalleryAsync(rootId, null)).ToDictionary(row => row.Path);
        var annotated = originalRows[b.Path];
        await index.SaveGalleryDetailsAsync(new(annotated.Path, annotated.Stamp, annotated.Details),
            annotated.Details with { Bookmarks = [new(1, "Keep me")], IsFavorite = true, Tags = ["Review"] }, default);
        var editDraft = new ClipEditDraft(1, 3, 2, false, [], null);
        await index.SaveEditDraftAsync(b.Path, originals[1].Stamp, null, editDraft);

        var service = new ReplayOverlapService(index, catalog);
        var group = Assert.Single(await service.FindAsync(files, default));
        Assert.Equal(endUs, group.LastUs);
        Assert.Equal(4, group.Clips.Length);
        var playback = SharedReplayManifest.Read(a.Path).OpenMpvEdl(a.Path, settings);
        using (playback.Sources)
            await Assert.ThrowsAsync<LibraryConflictException>(() => service.CombineAsync(group, settings, 600, default));
        var id = await service.CombineAsync(group, settings, 600, default);
        foreach (var file in originals) file.Verify();
        var combined = Assert.Single(await index.ReadGalleryAsync(rootId, null));
        Assert.Equal(id, combined.Details.IndexId);
        Assert.True(combined.Details.IsFavorite);
        Assert.Equal("Review", Assert.Single(combined.Details.Tags));
        Assert.Equal(3, Assert.Single(combined.Details.Bookmarks).Seconds);
        Assert.Equal(endUs / 1_000_000d, combined.Duration!.Value, 6);
        string packed = Assert.Single(SharedReplayManifest.Read(combined.Path).ResolveSources(combined.Path, settings)).Path;
        Assert.EndsWith(".mp4", packed, StringComparison.OrdinalIgnoreCase);
        await MatchDecodedAsync(master, packed, endUs);

        // If the result becomes unavailable outside QuickClip, visibility
        // falls back to the original clips without moving either set of files.
        string parked = packed + ".parked";
        File.Move(packed, parked);
        Assert.Equal(4, (await index.ReadGalleryAsync(rootId, null)).Count);
        File.Move(parked, packed);

        // A fresh reader and reindex retain the same visibility and durable undo.
        index = new LibraryIndex(database);
        await index.ReconcileAsync(rootId);
        Assert.Equal(id, Assert.Single(await index.ReadGalleryAsync(rootId, null)).Details.IndexId);
        var combinedPlayback = SharedReplayManifest.Read(combined.Path).OpenMpvEdl(combined.Path, settings);
        using (combinedPlayback.Sources)
            await Assert.ThrowsAsync<LibraryConflictException>(() => index.UndoReplayUnionAsync(settings, default));
        Assert.Equal(id, Assert.Single(await index.ReadGalleryAsync(rootId, null)).Details.IndexId);
        // An edit draft on the visible result protects it from being hidden by Undo.
        var resultStamp = MediaSource.Capture(combined.Path).Stamp;
        await index.SaveEditDraftAsync(combined.Path, resultStamp, null, editDraft);
        await Assert.ThrowsAsync<LibraryConflictException>(() => index.UndoReplayUnionAsync(settings, default));
        Assert.Equal(id, Assert.Single(await index.ReadGalleryAsync(rootId, null)).Details.IndexId);
        await index.SaveEditDraftAsync(combined.Path, resultStamp, editDraft.Serialize(), null);
        Assert.True(await index.UndoReplayUnionAsync(settings, default));
        await index.ReconcileAsync(rootId);
        var restored = await index.ReadGalleryAsync(rootId, null);
        Assert.Equal(originalRows.Values.Select(row => row.Details.IndexId).Order(),
            restored.Select(row => row.Details.IndexId).Order());
        Assert.Equal(1, Assert.Single(restored.Single(row => row.Path == b.Path).Details.Bookmarks).Seconds);
        Assert.Equal(editDraft.Serialize(), (await index.ReadEditDraftAsync(b.Path, originals[1].Stamp))?.Payload);
        Assert.True(File.Exists(combined.Path) && File.Exists(packed));
        Assert.False(await index.UndoReplayUnionAsync(settings, default));

        // A single physical AAC source still needs its saved decoder history.
        var oneSource = Assert.Single(await service.FindAsync([a.Path, contained.Path], default));
        await service.CombineAsync(oneSource, settings, 600, default);
        var sharedResult = (await index.ReadGalleryAsync(rootId, null))
            .Single(row => SharedReplayManifest.IsCombinedPath(row.Path));
        Assert.EndsWith(".mp4", SharedReplayManifest.Read(sharedResult.Path).VerifiedPaths(root).Single());
        Assert.True(await index.UndoReplayUnionAsync(settings, default));

        // Failure after file publication rolls back the catalog. Reindex must
        // not surface the orphan or link it to any original clip.
        group = Assert.Single(await service.FindAsync(files, default));
        string orphanPath = Path.Combine(game, SharedReplayManifest.CombinedPrefix + Guid.NewGuid().ToString("N") + ".qclip");
        File.Copy(combined.Path, orphanPath);
        await Assert.ThrowsAsync<IOException>(() => index.PublishReplayUnionAsync(group,
            SharedReplayManifest.Read(orphanPath), MediaSource.Capture(orphanPath), MediaSource.Capture(packed),
            default, () => throw new IOException("Simulated exit before SQLite commit.")));
        index = new LibraryIndex(database);
        await index.ReconcileAsync(rootId);
        Assert.Equal(4, (await index.ReadGalleryAsync(rootId, null)).Count);
        Assert.Empty(await index.ReadGalleryAsync(rootId, orphanPath));
        foreach (var file in originals) file.Verify();

        // Missing proof and unregistered lookalikes cannot enter the group.
        string forged = (a.Manifest with { Id = Guid.NewGuid() }).Publish(game, "unregistered");
        string invalid = Path.Combine(game, "invalid.qclip");
        File.WriteAllText(invalid, "{}");
        File.Delete(a.Path);
        await index.ReconcileAsync(rootId);
        Assert.DoesNotContain((await service.FindAsync(files.Append(forged).Append(invalid), default)).SelectMany(g => g.Clips),
            clip => clip.Media.Path == a.Path || clip.Media.Path == forged || clip.Media.Path == invalid);
        File.Delete(SharedReplayStore.ProofPath(a.Manifest.VerifiedPaths(root).Single()));
        Assert.Empty(await service.FindAsync(files, default));
        var next = Save("later separate", 5_000_000, endUs);
        Assert.True(File.Exists(next.Path));
        Assert.False(next.Manifest.IsCombined);
    }

    [Theory]
    [InlineData(48, 1_600_000, 3_200_000, 4_800_000, 6_400_000)]
    [InlineData(48, 3_200_000, 4_800_000, 6_400_000, 8_000_000)]
    [InlineData(30, 1_000_000, 2_000_000, 3_000_000, 4_000_000)]
    [InlineData(30, 2_000_000, 3_000_000, 4_000_000, 5_000_000)]
    [InlineData(31, 1_033_333, 2_066_666, 3_100_000, 4_133_333)]
    public async Task Mid_session_union_matches_uninterrupted_decode(int gop, long start, long secondStart, long firstEnd, long end)
    {
        string name = $"mid-{start}";
        var (master, _) = await GenerateAsync(name, audio: true, gop: gop, stereoNoise: true);
        string[] clips = [media.Out($"{name}-first.mkv"), media.Out($"{name}-second.mkv")];
        Assert.Equal((start, firstEnd), Snapshot(master, clips[0], start, firstEnd));
        Assert.Equal((secondStart, end), Snapshot(master, clips[1], secondStart, end));
        string[] proofs = clips.Select(SharedReplayStore.ProofPath).ToArray();
        var originals = clips.Concat(proofs).Select(MediaSource.Capture).ToArray();
        var originalHashes = originals.Select(original => SHA256.HashData(File.ReadAllBytes(original.Path))).ToArray();
        string output = media.Out($"{name}-union.mp4");
        Assert.Equal(start, ReplayOverlapService.VerifyOrPack(clips, proofs, 17, start, end, output, default));
        await MatchDecodedAsync(master, output, end, start, channels: 2);
        await MatchPacketsAsync(master, output, start, end);

        string switched = media.Out($"{name}-switch.mkv");
        Snapshot(master, switched, secondStart, end, epoch: 18);
        var error = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack([clips[0], switched],
            [proofs[0], SharedReplayStore.ProofPath(switched)], 17, start, end, media.Out("mid-rejected.mp4"), default));
        Assert.Contains("source changed", error.Message);
        for (int i = 0; i < originals.Length; i++)
        {
            originals[i].Verify();
            Assert.Equal(originalHashes[i], SHA256.HashData(await File.ReadAllBytesAsync(originals[i].Path)));
        }
    }

    // Owner case: five warm-up saves from the session start end at successive
    // instants, then a later save overlaps only the last of them. Each save's
    // final AAC frame was still in the encoder, as in a real capture.
    [Theory]
    [InlineData("nested-desktop", new[] { "Desktop" })]
    [InlineData("nested-hybrid", null)]
    public async Task Nested_warmup_saves_and_a_later_overlap_union_with_pending_audio_tails(string name, string[]? roles)
    {
        roles ??= HybridRoles;
        var (master, _) = await GenerateAsync(name, audio: true, roles: roles);
        long[] ends = [1_000_000, 2_000_000, 3_000_000, 4_000_000, 5_600_000];
        var clips = ends.Select((end, i) => media.Out($"{name}-{i}.mkv")).ToList();
        for (int i = 0; i < ends.Length; i++) Snapshot(master, clips[i], 0, ends[i], audioEndUs: ends[i]);
        clips.Add(media.Out($"{name}-late.mkv"));
        Assert.Equal((4_000_000, 8_500_000), Snapshot(master, clips[^1], 4_000_000, 8_500_000, audioEndUs: 8_500_000));
        var proofs = clips.Select(SharedReplayStore.ProofPath).ToArray();
        var originals = clips.Concat(proofs).Select(MediaSource.Capture).ToArray();
        var hashes = originals.Select(original => SHA256.HashData(File.ReadAllBytes(original.Path))).ToArray();

        string output = media.Out($"{name}-union.mp4");
        Assert.Equal(0, ReplayOverlapService.VerifyOrPack([.. clips], proofs, 17, 0, 8_500_000, output, default));
        await MatchDecodedAsync(master, output, 8_500_000, titles: roles, pendingAudio: true);
        await MatchPacketsAsync(master, output, 0, 8_500_000, pendingAudio: true);

        // Disjoint saves still leave a gap; a shortfall of a whole frame is missing audio.
        var gap = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack([clips[0], clips[^1]],
            [proofs[0], proofs[^1]], 17, 0, 8_500_000, media.Out($"{name}-gap.mp4"), default));
        Assert.Contains("missing", gap.Message);
        string shortClip = media.Out($"{name}-short.mkv");
        Snapshot(master, shortClip, 4_000_000, 8_500_000, audioEndUs: 8_500_000 - 21_334);
        var shortfall = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack([.. clips[..^1], shortClip],
            [.. proofs[..^1], SharedReplayStore.ProofPath(shortClip)], 17, 0, 8_500_000, media.Out($"{name}-short.mp4"), default));
        Assert.Contains("does not cover the selected end", shortfall.Message);
        for (int i = 0; i < originals.Length; i++)
        {
            originals[i].Verify();
            Assert.Equal(hashes[i], SHA256.HashData(await File.ReadAllBytesAsync(originals[i].Path)));
        }
    }

    // Owner case: two full-buffer saves about a second apart from one desktop or
    // Discord session, each with a single non-default stem, combine and undo.
    [Theory]
    [InlineData("stagger-desktop", new[] { "Desktop" })]
    [InlineData("stagger-discord", new[] { "Discord" })]
    [InlineData("stagger-hybrid", null)]
    public async Task Staggered_full_buffer_saves_combine_with_single_stem_identity_and_undo(string name, string[]? roles)
    {
        roles ??= HybridRoles;
        string root = Directory.CreateDirectory(media.Out($"{name}-gallery")).FullName;
        string directory = Directory.CreateDirectory(Path.Combine(root, "Fixture")).FullName;
        var catalog = new ReplaySegmentCatalog(media.Out($"{name}-sources.sqlite3"));
        var (master, _) = await GenerateAsync(name, audio: true, roles: roles);
        var session = Guid.NewGuid();
        var gate = new object();
        string Save(long first, long last)
        {
            string path = ClipNaming.ReserveStagingPath(directory, ".mkv");
            var span = Snapshot(master, path, first, last, audioEndUs: last);
            var receipt = new ReplaySaveReceipt(path, "Fixture", session, 15, null, TimeSpan.Zero,
                TimeSpan.FromTicks(span.First * 10), TimeSpan.FromTicks(span.Last * 10), 17, 17,
                DateTimeOffset.UnixEpoch.AddTicks(span.First * 10), []) { VideoOutput = new(96, 64, 30) };
            string published = StandardReplayPublication.Publish(receipt, directory, "replay", () => true, gate, catalog);
            ClipDetailsStore.Write(published, new(receipt.CapturedAt!.Value, receipt.Game) { RecordingSessionId = session });
            return published;
        }

        string[] originals = [Save(1_000_000, 7_000_000), Save(2_000_000, 8_500_000)];
        var stamps = originals.SelectMany(path => new[] { path, SharedReplayStore.ProofPath(path) })
            .Select(MediaSource.Capture).ToArray();
        var index = new LibraryIndex(media.Out($"{name}-library.sqlite3"),
            Path.Combine(AppProfile.LocalDirectory, "clip-details"));
        var settings = new AppSettings { ClipsFolder = root };
        var rootId = await index.RegisterRootAsync(root);
        await index.ReconcileAsync(rootId);
        var service = new ReplayOverlapService(index, catalog);
        for (int round = 0; round < 2; round++)
        {
            var group = Assert.Single(await service.FindAsync(originals, default));
            Assert.Equal((1_000_000, 8_500_000), (group.FirstUs, group.LastUs));
            var id = await service.CombineAsync(group, settings, 60, default);
            var combined = Assert.Single(await index.ReadGalleryAsync(rootId, null));
            Assert.Equal(id, combined.Details.IndexId);
            await MatchDecodedAsync(master, combined.Path, group.LastUs, group.FirstUs, titles: roles, pendingAudio: true);
            Assert.True(await index.UndoReplayUnionAsync(settings, default));
            await index.ReconcileAsync(rootId);
            Assert.Equal(originals.Order(), (await index.ReadGalleryAsync(rootId, null)).Select(row => row.Path).Order());
        }
        foreach (var original in stamps) original.Verify();
    }

    [Fact]
    public async Task Decoder_history_stays_inside_the_active_source_after_a_switch()
    {
        var (master, _) = await GenerateAsync("source-handoff", audio: true);
        var first = media.Out("handoff-first.mkv");
        var next = media.Out("handoff-next.mkv");
        const long switchUs = 2_000_000;
        Snapshot(master, first, switchUs, 4_000_000, switchUs: switchUs);
        Snapshot(master, next, 3_000_000, 5_000_000, switchUs: switchUs);
        var proofs = new[] { first, next }.Select(SharedReplayStore.ProofPath).ToArray();
        var error = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack([first, next], proofs,
            17, switchUs, 5_000_000, media.Out("handoff-rejected.mp4"), default));
        Assert.Contains("lacks decoder history", error.Message);

        var later = media.Out("handoff-later.mkv");
        Snapshot(master, later, 4_000_000, 6_000_000, switchUs: switchUs);
        string output = media.Out("handoff-joined.mp4");
        Assert.Equal(3_000_000, ReplayOverlapService.VerifyOrPack([next, later],
            [proofs[1], SharedReplayStore.ProofPath(later)], 17, 3_000_000, 6_000_000, output, default));
        await MatchDecodedAsync(master, output, 6_000_000, 3_000_000);
    }

    [Theory]
    [InlineData(1_000_000, 1_200_000_000L, true)]
    [InlineData(3_084_750, 3_600_000_000L, false)]
    public async Task Source_packet_budget_rejects_without_truncating(int packetCount, long durationUs, bool overlap)
    {
        var (master, _) = await GenerateAsync("budget-master", audio: false);
        string original = media.Out("budget-original.mkv");
        Snapshot(master, original, 0, 1_000_000);
        string proof = media.Out("budget-oversize.proof");
        // The count is at byte 36 in the fixed 40-byte native proof header.
        // Budget checks must reject the declaration before reading the payload.
        byte[] header = (await File.ReadAllBytesAsync(SharedReplayStore.ProofPath(original)))[..40];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36), packetCount);
        await File.WriteAllBytesAsync(proof, header);
        string destination = media.Out("budget-result.mp4");
        var error = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack(
            overlap ? [original, original] : [original],
            overlap ? [SharedReplayStore.ProofPath(original), proof] : [proof],
            17, 0, durationUs, destination, default));
        Assert.Contains("1,000,000 source packet limit (including overlap)", error.Message);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task Same_epoch_with_incompatible_codec_configuration_is_rejected()
    {
        var (a, endUs) = await GenerateAsync("high-profile", audio: true);
        var (b, _) = await GenerateAsync("baseline-profile", audio: true, "baseline");
        var sources = new[] { media.Out("high-profile.mkv"), media.Out("baseline-profile.mkv") };
        Snapshot(a, sources[0], 0, 4_000_000);
        Snapshot(b, sources[1], 2_000_000, endUs);
        var error = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack(sources,
            sources.Select(SharedReplayStore.ProofPath).ToArray(), 17, 0, endUs, media.Out("mismatch.mp4"), default));
        Assert.Contains("configuration", error.Message);
    }

    [Fact]
    public async Task Full_mix_and_all_sixteen_endpoint_tracks_survive_native_union()
    {
        var (master, endUs) = await GenerateAsync("all-endpoints", audio: true, audioTracks: 17);
        var sources = new[] { media.Out("endpoint-first.mkv"), media.Out("endpoint-second.mkv") };
        Snapshot(master, sources[0], 0, 5_000_000);
        Snapshot(master, sources[1], 4_000_000, endUs);
        string result = media.Out("all-endpoints-union.mp4");
        ReplayOverlapService.VerifyOrPack(sources, sources.Select(SharedReplayStore.ProofPath).ToArray(),
            17, 0, endUs, result, default);
        var info = await MediaInfo.ProbeAsync(result);
        Assert.Equal(17, info.Audio.Count);
        Assert.Equal("QuickClip Full Mix", info.Audio[0].Title);
        Assert.Equal("Endpoint 16", info.Audio[^1].Title);
    }

    [Fact]
    public async Task Dense_128_slice_native_union_matches_original_frame_order_and_rejects_gaps()
    {
        var (master, endUs) = await GenerateAsync("dense-master", audio: false);
        var paths = Enumerable.Range(0, 128).Select(i => media.Out($"dense-{i:D3}.mkv")).ToArray();
        for (int i = 0; i < paths.Length; i++)
        {
            long start = i * 2_300_000L;
            long end = i == paths.Length - 1 ? endUs : start + 2_400_000L;
            Snapshot(master, paths[i], start, end);
        }
        var proofs = paths.Select(SharedReplayStore.ProofPath).ToArray();
        string combined = media.Out("dense-result.mp4");
        ReplayOverlapService.VerifyOrPack(paths, proofs, 17, 0, endUs, combined, default);
        Assert.Equal(await FrameHashesAsync(master), await FrameHashesAsync(combined));
        var shorter = paths.Where((_, index) => index != 50).ToArray();
        Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack(shorter,
            shorter.Select(SharedReplayStore.ProofPath).ToArray(), 17, 0, endUs, media.Out("dense-gap.mp4"), default));
        Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack(paths, proofs, 18, 0, endUs,
            media.Out("dense-wrong-epoch.mp4"), default));
    }

    private async Task<(string Path, long LastVideoUs)> GenerateAsync(string name, bool audio,
        string videoProfile = "high", int audioTracks = 4, int gop = 30, bool stereoNoise = false, string[]? roles = null)
    {
        string master = media.Out(name + ".mp4");
        var args = new List<string> { "-f", "lavfi", "-i", audio ?
            "testsrc2=size=96x64:rate=30:duration=9" : "testsrc2=size=64x48:rate=10:duration=300" };
        roles ??= audioTracks == 4 ? HybridRoles :
            ["QuickClip Full Mix", .. Enumerable.Range(1, audioTracks - 1).Select(i => $"Endpoint {i}")];
        if (audio)
            for (int i = 0; i < roles.Length; i++)
                args.AddRange(["-f", "lavfi", "-i", stereoNoise ?
                    $"anoisesrc=color=pink:sample_rate=48000:duration=9:seed={31 + i * 13}" :
                    $"sine=frequency={439 + 247 * i}:sample_rate=48000:duration=9"]);
        args.AddRange(["-map", "0:v"]);
        if (audio)
            for (int i = 0; i < roles.Length; i++)
                args.AddRange(["-map", $"{i + 1}:a", $"-metadata:s:a:{i}", $"handler_name={roles[i]}"]);
        if (stereoNoise) args.AddRange(["-af", "pan=stereo|c0=c0|c1=0.75*c0"]);
        if (audio) args.AddRange(["-c:a", "aac", "-aac_pns", "0"]);
        args.AddRange(["-c:v", "libx264", "-profile:v", videoProfile, "-g", audio ? gop.ToString() : "10", "-sc_threshold", "0", "-bf", "0",
            "-threads", "2", "-video_track_timescale", audio ? "30" : "10", master]);
        await MediaFixture.Run(args.ToArray());
        return (master, audio ? 8_966_666 : 299_900_000);
    }

    internal static (long First, long Last) Snapshot(string master, string path, long first, long last, long epoch = 17,
        long switchUs = -1, long audioEndUs = -1)
    {
        CaptureEngine.Initialize();
        var error = new char[1024];
        string proof = SharedReplayStore.ProofPath(path);
        int saved = audioEndUs >= 0
            ? qc_test_write_replay_slice_pending_audio(master, path, proof, first, last, epoch, out long start, out long end,
                error, error.Length, audioEndUs)
            : switchUs < 0
            ? qc_test_write_replay_slice(master, path, proof, first, last, epoch, out start, out end, error, error.Length)
            : qc_test_write_replay_slice_after_switch(master, path, proof, first, last, epoch, out start, out end, error, error.Length, switchUs);
        Assert.True(saved != 0, new string(error).TrimEnd('\0'));
        return (start, end);
    }

    internal static void RemoveHistory(string proof)
    {
        byte[] bytes = File.ReadAllBytes(proof);
        int streams = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(32));
        int packets = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(36));
        int offset = 40 + 8 * streams + 64 * packets;
        Assert.True(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset)) > 0);
        bytes.AsSpan(offset, sizeof(int)).Clear();
        File.WriteAllBytes(proof, bytes[..(offset + sizeof(int))]);
    }

    private async Task MatchDecodedAsync(string reference, string result, long endUs, long startUs = 0, int channels = 1,
        string[]? titles = null, bool pendingAudio = false)
    {
        var frames = await FrameHashesAsync(reference);
        Assert.Equal(270, frames.Length);
        int startFrame = (int)Math.Round(startUs * 30 / 1_000_000d);
        int endFrame = (int)Math.Round(endUs * 30 / 1_000_000d);
        Assert.Equal(frames[startFrame..(endFrame + 1)], await FrameHashesAsync(result));
        var info = await MediaInfo.ProbeAsync(result);
        Assert.Equal(0, info.StartTime);
        Assert.Equal(titles ?? HybridRoles, info.Audio.Select(a => a.Title));
        const int frameSamples = 1024;
        // A pending final AAC frame was never in the originals, so it is absent.
        long packets = endUs * 48_000 / (1_000_000L * frameSamples) + (pendingAudio ? 0 : 1);
        long startSample = (long)Math.Round(startUs * 48_000 / 1_000_000d);
        int offset = checked((int)(startSample * channels * sizeof(int)));
        int bytes = checked((int)((packets * frameSamples - startSample) * channels * sizeof(int)));
        for (int i = 0; i < info.Audio.Count; i++)
        {
            var first = media.Out($"expected-{i}.pcm");
            var second = media.Out($"actual-{i}.pcm");
            await MediaFixture.Run(["-i", reference, "-map", $"0:a:{i}", "-c:a", "pcm_s32le", "-f", "s32le", first]);
            await MediaFixture.Run(["-i", result, "-map", $"0:a:{i}", "-c:a", "pcm_s32le", "-f", "s32le", second]);
            byte[] expected = await File.ReadAllBytesAsync(first);
            byte[] actual = await File.ReadAllBytesAsync(second);
            Assert.Equal(bytes, actual.Length);
            Assert.True(expected.AsSpan(offset, bytes).SequenceEqual(actual), $"Track {i} PCM differs from the continuous source.");
        }
    }

    private static async Task<string[]> FrameHashesAsync(string path)
    {
        var (code, text, error) = await Proc.RunAsync(Deps.FFmpeg!,
            ["-v", "error", "-i", path, "-map", "0:v", "-f", "framemd5", "-"]);
        Assert.True(code == 0, error);
        return text.Split('\n').Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => line[(line.LastIndexOf(',') + 1)..].Trim()).ToArray();
    }

    private static async Task MatchPacketsAsync(string reference, string result, long startUs, long endUs,
        bool pendingAudio = false)
    {
        var expected = await ReadAsync(reference);
        var actual = await ReadAsync(result);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        for (int stream = 0; stream < expected.Count; stream++)
        {
            // The master uses one tick per video frame and one per audio sample.
            long first = (long)Math.Round(startUs * (stream == 0 ? 30 : 48_000) / 1_000_000d);
            long last = (long)Math.Round(endUs * (stream == 0 ? 30 : 48_000) / 1_000_000d);
            if (stream != 0) first = (first / 1024 - 1) * 1024;
            long tail = stream != 0 && pendingAudio ? 1024 : 0;
            Assert.Equal(expected[stream].Where(packet => packet.Pts >= first && packet.Pts + tail <= last).Select(packet => packet.Hash),
                actual[stream].Select(packet => packet.Hash));
        }

        static async Task<Dictionary<int, (long Pts, string Hash)[]>> ReadAsync(string path)
        {
            using var list = JsonDocument.Parse(await WaveBContinuityFixture.RunAsync("ffprobe.exe", [
                "-v", "error", "-show_packets", "-show_data_hash", "sha256",
                "-show_entries", "packet=stream_index,pts,data_hash", "-of", "json", path
            ]));
            return list.RootElement.GetProperty("packets").EnumerateArray()
                .GroupBy(packet => packet.GetProperty("stream_index").GetInt32())
                .ToDictionary(track => track.Key, track => track.Select(packet =>
                    (packet.GetProperty("pts").GetInt64(), packet.GetProperty("data_hash").GetString()!)).ToArray());
        }
    }

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode)]
    private static extern int qc_test_write_replay_slice(string master, string path, string proof, long fromUs,
        long toUs, long epoch, out long startUs, out long endUs, [Out] char[] error, int errorLength);

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode)]
    private static extern int qc_test_write_replay_slice_after_switch(string master, string path, string proof, long fromUs,
        long toUs, long epoch, out long startUs, out long endUs, [Out] char[] error, int errorLength, long switchUs);

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode)]
    private static extern int qc_test_write_replay_slice_pending_audio(string master, string path, string proof, long fromUs,
        long toUs, long epoch, out long startUs, out long endUs, [Out] char[] error, int errorLength, long audioEndUs);
}
