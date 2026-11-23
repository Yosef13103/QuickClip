using System.Buffers.Binary;
using System.Runtime.InteropServices;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

[Collection("media")]
public sealed class ReplayOverlapMediaTests(MediaFixture media)
{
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
        Assert.True(await index.UndoReplayUnionAsync(settings, default));
        await index.ReconcileAsync(rootId);
        var restored = await index.ReadGalleryAsync(rootId, null);
        Assert.Equal(originalRows.Values.Select(row => row.Details.IndexId).Order(),
            restored.Select(row => row.Details.IndexId).Order());
        Assert.Equal(1, Assert.Single(restored.Single(row => row.Path == b.Path).Details.Bookmarks).Seconds);
        Assert.Equal(editDraft.Serialize(), (await index.ReadEditDraftAsync(b.Path, originals[1].Stamp))?.Payload);
        Assert.True(File.Exists(combined.Path) && File.Exists(packed));
        Assert.False(await index.UndoReplayUnionAsync(settings, default));

        // Two saves with coverage in the same physical source use zero-copy playback.
        var oneSource = Assert.Single(await service.FindAsync([a.Path, contained.Path], default));
        await service.CombineAsync(oneSource, settings, 600, default);
        var sharedResult = (await index.ReadGalleryAsync(rootId, null))
            .Single(row => SharedReplayManifest.IsCombinedPath(row.Path));
        Assert.Equal(a.Manifest.VerifiedPaths(root).Single(),
            SharedReplayManifest.Read(sharedResult.Path).VerifiedPaths(root).Single());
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

    [Fact]
    public async Task Keyframe_inside_an_AAC_packet_is_rejected_before_a_lossy_union_can_publish()
    {
        var (master, _) = await GenerateAsync("unaligned-aac", audio: true);
        string reference = media.Out("unaligned-first-128.pcm");
        // 48,000 is inside the packet starting at 47,104. The next packet
        // starts at 48,128. Decode those leading samples from the continuous source.
        await MediaFixture.Run(["-i", master, "-map", "0:a:0", "-af", "atrim=start_sample=48000:end_sample=48128",
            "-c:a", "pcm_s32le", "-f", "s32le", reference]);
        Assert.Equal(128 * sizeof(int), new FileInfo(reference).Length);
        Assert.Contains(await File.ReadAllBytesAsync(reference), sample => sample != 0);

        string[] clips = [media.Out("unaligned-a.mkv"), media.Out("unaligned-b.mkv")];
        Snapshot(master, clips[0], 1_000_000, 3_000_000);
        Snapshot(master, clips[1], 2_000_000, 4_000_000);
        var error = Assert.Throws<ExportException>(() => ReplayOverlapService.VerifyOrPack(clips,
            clips.Select(SharedReplayStore.ProofPath).ToArray(), 17, 1_000_000, 4_000_000,
            media.Out("unaligned-union.mp4"), default));
        Assert.Contains("aligned AAC start", error.Message);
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
        string videoProfile = "high", int audioTracks = 4)
    {
        string master = media.Out(name + ".mp4");
        var args = new List<string> { "-f", "lavfi", "-i", audio ?
            "testsrc2=size=96x64:rate=30:duration=9" : "testsrc2=size=64x48:rate=10:duration=300" };
        string[] roles = audioTracks == 4 ? ["QuickClip Full Mix", "Game", "Chat", "Mic"] :
            ["QuickClip Full Mix", .. Enumerable.Range(1, audioTracks - 1).Select(i => $"Endpoint {i}")];
        if (audio)
            for (int i = 0; i < roles.Length; i++)
                args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={439 + 247 * i}:sample_rate=48000:duration=9"]);
        args.AddRange(["-map", "0:v"]);
        if (audio)
            for (int i = 0; i < roles.Length; i++)
                args.AddRange(["-map", $"{i + 1}:a", $"-metadata:s:a:{i}", $"handler_name={roles[i]}"]);
        // Keep the AAC encoder's first packet at PTS zero, as on a capture clock.
        if (audio) args.AddRange(["-af", "asetpts=PTS+1024"]);
        args.AddRange(["-c:v", "libx264", "-profile:v", videoProfile, "-g", audio ? "30" : "10", "-sc_threshold", "0", "-bf", "0",
            "-threads", "2", "-video_track_timescale", audio ? "30" : "10", "-c:a", "aac", master]);
        await MediaFixture.Run(args.ToArray());
        return (master, audio ? 8_966_666 : 299_900_000);
    }

    internal static (long First, long Last) Snapshot(string master, string path, long first, long last, long epoch = 17)
    {
        CaptureEngine.Initialize();
        var error = new char[1024];
        Assert.True(qc_test_write_replay_slice(master, path, SharedReplayStore.ProofPath(path), first, last,
            epoch, out long start, out long end, error, error.Length) != 0, new string(error).TrimEnd('\0'));
        return (start, end);
    }

    private async Task MatchDecodedAsync(string reference, string result, long endUs)
    {
        var frames = await FrameHashesAsync(reference);
        Assert.Equal(270, frames.Length);
        Assert.Equal(frames, await FrameHashesAsync(result));
        var info = await MediaInfo.ProbeAsync(result);
        Assert.Equal(new[] { "QuickClip Full Mix", "Game", "Chat", "Mic" }, info.Audio.Select(a => a.Title));
        const int frameSamples = 1024;
        long packets = endUs * 48_000 / (1_000_000L * frameSamples) + 1;
        int bytes = checked((int)(packets * frameSamples * sizeof(int)));
        for (int i = 0; i < info.Audio.Count; i++)
        {
            var first = media.Out($"expected-{i}.pcm");
            var second = media.Out($"actual-{i}.pcm");
            await MediaFixture.Run(["-i", reference, "-map", $"0:a:{i}", "-c:a", "pcm_s32le", "-f", "s32le", first]);
            await MediaFixture.Run(["-i", result, "-map", $"0:a:{i}", "-c:a", "pcm_s32le", "-f", "s32le", second]);
            byte[] expected = await File.ReadAllBytesAsync(first);
            byte[] actual = await File.ReadAllBytesAsync(second);
            Assert.Equal(bytes, actual.Length);
            Assert.True(expected.AsSpan(0, bytes).SequenceEqual(actual), $"Track {i} PCM differs from the continuous source.");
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

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode)]
    private static extern int qc_test_write_replay_slice(string master, string path, string proof, long fromUs,
        long toUs, long epoch, out long startUs, out long endUs, [Out] char[] error, int errorLength);
}
