using QuickClip.Media;
using QuickClip.Mpv;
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
    [CaptureTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_NVENC_two_overlapping_saves_reuse_source_and_export_playable_MKV_timeline(bool explicitEndpoints)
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
        EndpointTrack[]? endpointPlan = null;
        string[] expectedAudio;
        if (explicitEndpoints)
        {
            var devices = CaptureEngine.EnumAudioEndpoints();
            var playback = devices.Where(device => device.Flow == EndpointFlow.Playback).ToArray();
            var game = playback.FirstOrDefault(device =>
                device.Name.Contains("Sonar - Gaming", StringComparison.OrdinalIgnoreCase));
            if (game == null) game = playback.FirstOrDefault(device => device.IsDefault) ??
                throw new InvalidOperationException("No default playback endpoint is available.");
            var chat = playback.FirstOrDefault(device =>
                device.Name.Contains("Sonar - Chat", StringComparison.OrdinalIgnoreCase) &&
                device.Id != game.Id);
            chat ??= playback.FirstOrDefault(device => device.Id != game.Id);
            var mic = devices.Where(device => device.Flow == EndpointFlow.Microphone)
                .OrderByDescending(device =>
                    device.Name.Contains("Sonar - Microphone", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(device => device.IsDefault).FirstOrDefault();
            if (chat == null || mic == null)
                throw new InvalidOperationException("Three distinct playback/chat/microphone endpoints are required.");
            endpointPlan =
            [
                new(EndpointFlow.Playback, game.Id, "Game"),
                new(EndpointFlow.Playback, chat.Id, "Chat"),
                new(EndpointFlow.Microphone, mic.Id, "Mic"),
            ];
            expectedAudio = ["QuickClip Full Mix", "Game", "Chat", "Mic"];
            output.WriteLine($"Endpoint-mode capture: {game.Name}, {chat.Name}, {mic.Name}");
        }
        else
        {
            expectedAudio = ["QuickClip Full Mix", "Desktop", "Chat", "Music", "Mic"];
            output.WriteLine("Legacy per-process audio routing capture");
        }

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
                // null selects legacy source-routing mode; an explicit list
                // selects endpoint mode, preserving each selected Sonar lane.
                false, !explicitEndpoints, !explicitEndpoints,
                explicitEndpoints ? [] : [new("", "Mic")],
                false, endpointPlan,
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
                        latest, out var span, out var video, out _);
                    Assert.Null(failure);
                    Assert.True(span.DurationUs > 0, "Native MKV source must report positive muxed duration.");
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
                        !CaptureEngine.VideoSourceLost(), new object());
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
            foreach (var source in second.Manifest.VerifiedPaths(root).Distinct())
            {
                var sourceInfo = await MediaInfo.ProbeAsync(source, localOnly: true);
                Assert.Equal(expectedAudio,
                    sourceInfo.Audio.Select(a => a.DisplayName).ToArray());
                Assert.All(sourceInfo.Audio, stream => Assert.Equal("aac", stream.Codec));
            }

            var playable = SharedReplayManifest.Read(second.Path);
            var physical = playable.VerifiedPaths(root);
            Assert.Equal(second.Manifest.Slices.Length, physical.Length);
            Assert.True(playable.Duration > 1.5);
            var loaded = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (var player = new MpvPlayer(IntPtr.Zero, new Dictionary<string, string>
            {
                ["vo"] = "null", ["ao"] = "null", ["force-window"] = "no",
                ["hwdec"] = "no", ["pause"] = "yes",
            }))
            {
                player.EventReceived += (evt, error) =>
                {
                    if (evt == MpvEventId.FileLoaded) loaded.TrySetResult(true);
                    if (evt == MpvEventId.EndFile && error < 0) loaded.TrySetResult(false);
                };
                Assert.True(player.CommandAsync("loadfile", playable.MpvEdl(root), "replace"));
                Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)),
                    "libmpv rejected the real captured virtual replay");
                Assert.InRange(player.GetDouble("duration") ?? -1,
                    playable.Duration - .25, playable.Duration + .25);
                int count = int.TryParse(player.GetString("track-list/count"), out int n) ? n : 0;
                Assert.Equal(expectedAudio.Length, Enumerable.Range(0, count)
                    .Count(i => player.GetString($"track-list/{i}/type") == "audio"));
            }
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
            Assert.Equal(expectedAudio,
                info.Audio.Select(a => a.DisplayName).ToArray());
            Assert.All(info.Audio, stream => Assert.Equal("aac", stream.Codec));
            Assert.InRange(info.Duration, saved[1].Manifest.Duration - .3,
                saved[1].Manifest.Duration + .3);
            var (status, _, stderr) = await Proc.RunAsync(Deps.FFmpeg!,
                ["-hide_banner", "-nostdin", "-v", "error", "-i", outputPath,
                    "-map", "0", "-f", "null", "NUL"]);
            Assert.True(status == 0, stderr);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
