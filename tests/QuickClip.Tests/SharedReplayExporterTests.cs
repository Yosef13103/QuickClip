using QuickClip.Media;
using QuickClip.Mpv;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class SharedReplayExporterTests
{
    [Fact]
    public void Two_epochs_normalize_only_on_export_while_preserving_individual_audio_tracks()
    {
        var (manifest, files, sources) = Fixture(multiple: true);
        var plan = SharedReplayExporter.Build(manifest, files, sources,
            @"C:\tmp\clip.mp4", "hevc_nvenc", @"C:\tmp\filters.txt");
        Assert.True(plan.VideoEncode);
        Assert.Equal(3440, plan.Width);
        Assert.Equal(1440, plan.Height);
        Assert.Equal(2, plan.AudioTracks);
        Assert.Equal(60, sources[0].Video!.Fps);
        Assert.Contains("concat=n=2:v=1:a=2", plan.FilterGraph);
        Assert.Contains("pad=3440:1440", plan.FilterGraph);
        Assert.Contains("[0:a:0]atrim=", plan.FilterGraph);
        Assert.Contains("[1:a:1]atrim=", plan.FilterGraph);
        Assert.Contains("handler_name=Game", plan.Arguments);
        Assert.Contains("handler_name=Chat", plan.Arguments);
        Assert.Contains("p2", plan.Arguments);
        Assert.DoesNotContain("copy", plan.Arguments);
    }

    [Fact]
    public void Full_single_source_is_lossless_stream_copy_with_no_video_filter()
    {
        var (manifest, files, sources) = Fixture(multiple: false);
        var plan = SharedReplayExporter.Build(manifest, files, sources,
            @"C:\tmp\clip.mkv", "libx264", null);
        Assert.False(plan.VideoEncode);
        Assert.Null(plan.FilterGraph);
        Assert.Contains("copy", plan.Arguments);
        Assert.Equal("copy", plan.Encoder);
        Assert.Contains("title=Game", plan.Arguments);
    }

    [Fact]
    public void Changed_audio_stem_identity_is_never_silently_mixed()
    {
        var (manifest, files, sources) = Fixture(multiple: true);
        sources[1].Audio[0] = new AudioStreamInfo { Ordinal = 0, Index = 1, Codec = "aac", Title = "Mic" };
        Assert.Throws<ExportException>(() => SharedReplayExporter.Build(manifest, files, sources,
            @"C:\tmp\clip.mp4", "libx264", @"C:\tmp\filters.txt"));
    }

    [Fact]
    public async Task Real_FFmpeg_two_resolution_two_audio_source_export_decodes_and_keeps_stems()
    {
        string? ffmpeg = Deps.FFmpeg;
        if (ffmpeg == null) return; // Developer machine lacks pinned FFmpeg.
        string dir = Directory.CreateTempSubdirectory("qc-physical-shared-export-").FullName;
        try
        {
            string pool = Path.Combine(dir, ".quickclip-sources", "s");
            Directory.CreateDirectory(pool);
            string[] inputs = [Path.Combine(pool, "a.mkv"), Path.Combine(pool, "b.mkv")];
            for (int i = 0; i < 2; i++)
            {
                var create = new[]
                {
                    "-hide_banner", "-nostdin", "-v", "error",
                    "-f", "lavfi", "-i", $"testsrc2=size={(i == 0 ? "640x360" : "320x240")}:rate=30:duration={(i == 0 ? 2 : 3)}",
                    "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={(i == 0 ? 2 : 3)}",
                    "-f", "lavfi", "-i", $"sine=frequency=880:sample_rate=48000:duration={(i == 0 ? 2 : 3)}",
                    "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0",
                    "-c:v", "libx264", "-threads", "2", "-preset", "ultrafast", "-c:a", "aac",
                    "-metadata:s:a:0", "title=Game", "-metadata:s:a:1", "title=Chat",
                    "-y", inputs[i]
                };
                var generated = await Proc.RunAsync(ffmpeg, create);
                Assert.True(generated.ExitCode == 0, generated.StdErr);
            }
            var first = await MediaInfo.ProbeAsync(inputs[0], localOnly: true);
            var second = await MediaInfo.ProbeAsync(inputs[1], localOnly: true);
            var session = Guid.NewGuid();
            SharedReplayManifest.Slice Part(int i, long start, long end)
            {
                var stamp = MediaSource.Capture(inputs[i]).Stamp;
                return new(Guid.NewGuid(), ".quickclip-sources/s/" + (i == 0 ? "a" : "b") + ".mkv",
                    stamp.Identity!, stamp.Created, stamp.Modified, stamp.Bytes,
                    i == 0 ? 0 : 1_000_000, end, start, end,
                    i == 0 ? 640 : 320, i == 0 ? 360 : 240);
            }
            var manifest = new SharedReplayManifest(1, Guid.NewGuid(), session, 1,
                DateTimeOffset.UtcNow, "Game", 0, 4_000_000,
                [Part(0, 0, 2_000_000), Part(1, 2_000_000, 4_000_000)]);
            string outPath = Path.Combine(dir, "combined.mp4");
            string filter = Path.Combine(dir, "filters.txt");
            var plan = SharedReplayExporter.Build(manifest, inputs, [first, second],
                outPath, "libx264", filter);
            await File.WriteAllTextAsync(filter, plan.FilterGraph!);
            var merged = await Proc.RunAsync(ffmpeg, plan.Arguments);
            Assert.True(merged.ExitCode == 0, merged.StdErr);
            var result = await MediaInfo.ProbeAsync(outPath, localOnly: true);
            Assert.Equal(640, result.Video?.Width);
            Assert.Equal(360, result.Video?.Height);
            Assert.Equal(2, result.Audio.Count);
            Assert.Equal("Game", result.Audio[0].Title);
            Assert.Equal("Chat", result.Audio[1].Title);
            Assert.InRange(result.Duration, 3.8, 4.2);
            var decoded = await Proc.RunAsync(ffmpeg,
                ["-hide_banner", "-nostdin", "-v", "error", "-i", outPath, "-f", "null", "NUL"]);
            Assert.True(decoded.ExitCode == 0, decoded.StdErr);

            // Actual bundled libmpv playback of the *virtual* logical clip.
            // This verifies our EDL syntax, decoder, boundary seeking and AAC
            // track visibility, rather than merely trusting an invented URL.
            Assert.Equal(inputs, manifest.VerifiedPaths(dir));
            // The second source contains one second of pre-roll from its IDR.
            // Both mpv EDL and FFmpeg must trim this, not duplicate it.
            Assert.Equal(1_000_000, manifest.Slices[1].FirstUs -
                manifest.Slices[1].SourceFirstUs);
            var loaded = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var player = new MpvPlayer(IntPtr.Zero, new Dictionary<string, string>
            {
                ["vo"] = "null", ["ao"] = "null", ["force-window"] = "no",
                ["hwdec"] = "no", ["pause"] = "yes",
            });
            player.EventReceived += (evt, error) =>
            {
                if (evt == MpvEventId.FileLoaded) loaded.TrySetResult(true);
                if (evt == MpvEventId.EndFile && error < 0) loaded.TrySetResult(false);
            };
            Assert.True(player.CommandAsync("loadfile", manifest.MpvEdl(dir), "replace"));
            Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)),
                "libmpv rejected QuickClip shared timeline EDL");
            Assert.InRange(player.GetDouble("duration") ?? -1, 3.8, 4.2);
            int count = int.TryParse(player.GetString("track-list/count"), out int n) ? n : 0;
            int audioTracks = Enumerable.Range(0, count)
                .Count(i => player.GetString($"track-list/{i}/type") == "audio");
            Assert.Equal(2, audioTracks);

            string logical = manifest.Publish(Path.Combine(dir, "Game"), "waveforms");
            var virtualMedia = await MediaInfo.ProbeAsync(logical, localOnly: true);
            Assert.Equal(4, virtualMedia.Duration);
            Assert.Equal(2, virtualMedia.Audio.Count);
            var wave = new WaveformData(virtualMedia.Duration);
            await Waveform.ExtractAsync(logical, virtualMedia.Audio[0].Index,
                wave, () => { }, CancellationToken.None);
            Assert.True(wave.IsComplete);
            var (peaks, sampled) = wave.Snapshot();
            Assert.InRange(sampled, 1550, 1650);
            Assert.True(peaks.Take(sampled).Max() > 0.05,
                "Audio waveform from shared MKV timeline is silent or empty");
            Assert.Empty(await MediaInfo.KeyframesAsync(virtualMedia));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static (SharedReplayManifest, string[], List<MediaInfo>) Fixture(bool multiple)
    {
        var session = Guid.NewGuid();
        SharedReplayManifest.Slice One(string leaf, long a, long b, long srcFirst, long srcEnd,
            int width, int height) =>
            new(Guid.NewGuid(), ".quickclip-sources/s/" + leaf + ".mkv", "identity", 1, 1, 100,
                srcFirst, srcEnd, a, b, width, height);
        var parts = multiple
            ? new[] { One("a", 0, 10_000_000, 0, 20_000_000, 3440, 1440),
                      One("b", 10_000_000, 20_000_000, 8_000_000, 20_000_000, 1920, 1080) }
            : new[] { One("a", 0, 20_000_000, 0, 20_000_000, 3440, 1440) };
        var manifest = new SharedReplayManifest(1, Guid.NewGuid(), session,
            1, DateTimeOffset.UtcNow, "Game", 0, 20_000_000, parts);
        var files = parts.Select(x => @"C:\tmp\" + x.Source.ToString("N") + ".mkv").ToArray();
        var infos = parts.Select(x =>
        {
            var info = new MediaInfo
            {
                Path = files[Array.IndexOf(parts, x)], Duration = 20, Size = 1000,
                Video = new VideoStreamInfo
                {
                    Codec = "hevc", Width = x.Width, Height = x.Height, Fps = 60
                }
            };
            info.Audio.Add(new AudioStreamInfo { Ordinal = 0, Index = 1, Codec = "aac", Title = "Game" });
            info.Audio.Add(new AudioStreamInfo { Ordinal = 1, Index = 2, Codec = "aac", Title = "Chat" });
            return info;
        }).ToList();
        return (manifest, files, infos);
    }
}
