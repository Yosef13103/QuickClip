using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

/// <summary>
/// Opt-in: captures a real monitor for a few seconds at 720p30 with its normal
/// audio, without changing display resolution, user settings or user clips.
/// Exercises the actual native range muxer + shared source store + MP4 export.
/// Never run in parallel with another live recorder.
/// </summary>
[Collection("media")]
public sealed class SharedReplayCaptureAcceptanceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Live_NVENC_two_overlapping_saves_reuse_source_and_export_playable_MKV_timeline()
    {
        Assert.True(CaptureEngine.IsAvailable, "Native capture DLL must be present.");
        CaptureEngine.Initialize();
        var available = await VideoEncoders.GetAvailableAsync();
        var encoder = VideoEncoders.Find("hevc_nvenc");
        if (encoder == null || !available.Contains(encoder.Id))
            encoder = VideoEncoders.Find("h264_nvenc");
        Assert.NotNull(encoder);
        Assert.Contains(encoder!.Id, available);
        var monitor = Monitors.List().First(m => m.IsPrimary);
        var size = RecordingPresets.OutputSize(monitor.Width, monitor.Height, 720);

        string root = Directory.CreateTempSubdirectory("qc-shared-live-").FullName;
        var catalog = new ReplaySegmentCatalog(Path.Combine(root, "index", "sources.sqlite3"));
        var store = new SharedReplayStore(root, catalog);
        Guid session = Guid.NewGuid();
        var saved = new List<SharedReplayStore.Result>();
        var latest = default(CaptureEngine.ReplayPosition);
        bool captureCompleted = false;
        try
        {
            Assert.Null(CaptureEngine.Start(monitor.DeviceName, "", 30, size.Width, size.Height,
                encoder.Id, 4500, RecordingPresets.AudioKbps, 10,
                false, false, false, [], false, [],
                new() { Backend = CaptureEngine.MonitorBackend.DesktopDuplication }));
            await Task.Delay(3500);

            SharedReplayStore.Result Capture(int n, int lookback)
            {
                var position = CaptureEngine.GetReplayPosition();
                Assert.NotNull(position);
                latest = position.Value;
                Assert.True(latest.Source > 0 && latest.FrameUs > 0,
                    "No encoded replay frames were available.");
                long end = latest.FrameUs, start = Math.Max(0, end - lookback * 1_000_000L);
                ReplaySaveReceipt Write(string stage, SharedTimelinePlanner.Range missing)
                {
                    string? failure = CaptureEngine.SaveReplayRange(stage,
                        missing.FirstUs, missing.LastUs, "Shared live source",
                        latest, out var span, out var video);
                    Assert.Null(failure);
                    output.WriteLine($"Saved source {missing.FirstUs}..{missing.LastUs}; native {span.FirstUs}..{span.LastUs} duration={span.DurationUs} WxH={video.Width}x{video.Height}");
                    return new ReplaySaveReceipt(stage, "Live", session, lookback,
                        span.DurationUs > 0 ? TimeSpan.FromTicks(span.DurationUs * 10) : null,
                        TimeSpan.FromTicks(span.AvailableUs * 10),
                        TimeSpan.FromTicks(span.FirstUs * 10),
                        TimeSpan.FromTicks(span.LastUs * 10),
                        span.FirstSource, span.LastSource,
                        DateTimeOffset.UtcNow, [])
                    {
                        VideoOutput = new ReplayVideoOutput(video.Width, video.Height,
                            video.FpsDenominator > 0
                                ? (double)video.FpsNumerator / video.FpsDenominator : null),
                    };
                }
                return store.Save(session, latest.Source, start, end,
                    Path.Combine(root, "Live"), $"clip-{n}", DateTimeOffset.UtcNow,
                    "Live", Write, () => CaptureEngine.GetReplayPosition() is { } current &&
                        current.Session == latest.Session && current.Source == latest.Source &&
                        !CaptureEngine.VideoSourceLost());
            }

            var first = Capture(1, 3);
            saved.Add(first);
            await Task.Delay(1600);
            var second = Capture(2, 3);
            saved.Add(second);
            Assert.Equal(1, first.NewSources);
            Assert.Equal(1, second.NewSources);
            Assert.True(second.Manifest.Slices.Length >= 2, "The second hotkey clip did not reuse encoded footage.");
            Assert.Equal(2, Directory.GetFiles(SharedReplayManifest.Pool(root),
                "*.mkv", SearchOption.AllDirectories).Length);
            Assert.Equal(2, store.LiveReferences().Count);

            var playable = SharedReplayManifest.Read(second.Path);
            var physical = playable.VerifiedPaths(root);
            Assert.Equal(second.Manifest.Slices.Length, physical.Length);
            Assert.True(playable.Duration > 1.5);
            output.WriteLine($"Live shared clip duration={playable.Duration:F3}s; slices={physical.Length}; new bytes={second.NewBytes}");
            captureCompleted = true;
        }
        finally
        {
            CaptureEngine.Stop();
            // Even an unavailable desktop or encoder must not leave copies
            // of captured screen content inside the machine's temp folder.
            if (!captureCompleted && Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        try
        {
            string target = Path.Combine(root, "exported.mp4");
            string outputPath = await SharedReplayExporter.ExportAsync(saved[1].Path, target, null);
            var info = await MediaInfo.ProbeAsync(outputPath, localOnly: true);
            Assert.True(info.Video is { Width: > 0, Height: > 0 });
            Assert.InRange(info.Duration, saved[1].Manifest.Duration - .3,
                saved[1].Manifest.Duration + .3);
            var (status, _, stderr) = await Proc.RunAsync(Deps.FFmpeg!,
                ["-hide_banner", "-nostdin", "-v", "error", "-i", outputPath, "-f", "null", "NUL"]);
            Assert.True(status == 0, stderr);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
