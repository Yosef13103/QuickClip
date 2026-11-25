using System.Windows.Media;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

/// <summary>
/// Records the main monitor for a few seconds through the native engine and checks the saved clip's streams (never
/// what they show). Needs a GPU encoder; on machines without one the tests pass without doing anything.
/// </summary>
[Collection("media")]
public sealed class CaptureEngineTests(MediaFixture media, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void Authorized_replay_discards_native_packets_on_stall_or_source_loss()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        Assert.True(CaptureEngine.TestAuthorizedVideoInvalidation(stall: true));
        Assert.True(CaptureEngine.TestAuthorizedVideoInvalidation(stall: false));
    }

    [Fact]
    public void Process_loopback_folds_7_1_to_stereo_with_BS775_weights_and_drops_LFE()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        if (!CaptureEngine.IsAvailable) return;
        //                 FL   FR   FC   LFE  BL   BR   SL   SR
        float[] surround = [0.1f, 0.2f, 0.4f, 9f, 0.3f, 0.05f, 0.2f, 0.1f,
                            0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f];
        var stereo = CaptureEngine.TestDownmix71(surround);
        const float k = 0.70710677f;
        Assert.Equal(4, stereo.Length);
        Assert.Equal(0.1f + k * 0.4f + k * (0.3f + 0.2f), stereo[0], 5);
        Assert.Equal(0.2f + k * 0.4f + k * (0.05f + 0.1f), stereo[1], 5);
        Assert.Equal(0f, stereo[2]);
        Assert.Equal(0f, stereo[3]);
    }

    /// <summary>
    /// The real Windows round trip: this process plays generated noise at -80 dB and captures only its own process
    /// tree through process loopback (nothing else on the machine is captured). Proves the 19041 gate on this build.
    /// </summary>
    [OptInFact("QUICKCLIP_TEST_PROCESS_LOOPBACK")]
    public void Process_loopback_captures_this_processes_generated_audio()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        var probe = CaptureEngine.TestProcessLoopback(0, include: true, milliseconds: 1500, amplitude: 1e-4f);
        output.WriteLine($"build {probe.Build} gate {probe.Gate} activate 0x{probe.Activate:X8} initialize 0x{probe.Initialize:X8} " +
            $"start 0x{probe.Start:X8} read 0x{probe.Read:X8} packets {probe.Packets} nonzero {probe.NonzeroPackets} peak {probe.Peak:G3}");
        Assert.True(probe.Build >= 19041);
        Assert.Equal(1, probe.Gate);
        Assert.Equal(0, probe.Activate);
        Assert.Equal(0, probe.Initialize);
        Assert.Equal(0, probe.Start);
        Assert.Equal(0, probe.Read);
        Assert.True(probe.NonzeroPackets > 0);
        Assert.InRange(probe.Peak, 1e-6f, 1e-3f);
    }

    [Theory]
    [InlineData((int)CaptureEngine.MonitorBackend.GameWindowGraphics, true)]
    [InlineData((int)CaptureEngine.MonitorBackend.GameWindowGraphics, false)]
    [InlineData((int)CaptureEngine.MonitorBackend.GameDisplayFallback, true)]
    [InlineData((int)CaptureEngine.MonitorBackend.GameDisplayFallback, false)]
    public void Authorized_game_backends_clear_synthetic_video_and_audio_on_loss(int backend, bool stall)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.True(CaptureEngine.TestGameVideoInvalidation((CaptureEngine.MonitorBackend)backend, stall));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070057), true)] // E_INVALIDARG
    [InlineData(unchecked((int)0x80004001), true)] // E_NOTIMPL
    [InlineData(unchecked((int)0x80070032), true)] // ERROR_NOT_SUPPORTED
    [InlineData(unchecked((int)0x80070005), false)] // E_ACCESSDENIED
    [InlineData(unchecked((int)0x8007000E), false)] // E_OUTOFMEMORY
    [InlineData(unchecked((int)0x80004005), false)] // E_FAIL
    [InlineData(0, false)]
    public void Only_specific_item_acquisition_refusals_allow_fallback(int hr, bool refused)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(refused, CaptureEngine.TestWindowItemRefusal(hr));
    }

    [Fact]
    public void Display_dimensions_use_physical_source_modes_and_report_all_apis()
    {
        Assert.Equal((1920, 1080), Monitors.PhysicalSize(2400, 1350, 1920, 1080));
        Assert.Equal((3440, 1440), Monitors.PhysicalSize(3440, 1440, 0, 0));
        Assert.Equal((1080, 1920), Monitors.PhysicalSize(1350, 2400, 1080, 1920));
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        output.WriteLine(Monitors.Diagnostics());
        Assert.All(Monitors.List(), m => Assert.True(m.Width > 0 && m.Height > 0));
    }

    [Fact]
    public void Game_source_requires_a_verified_window_and_fixed_authorized_backend()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var owner = new WindowOwner(IntPtr.Zero, 10, 20, 30);
        CaptureEngine.StartResult Start(WindowOwner? game, CaptureEngine.MonitorBackend backend, string? identity = "fixture-identity") =>
            CaptureEngine.StartWithStatus("fixture-display", "", 30, 320, 240, "libx264", 2000,
                RecordingPresets.AudioKbps, 10, false, false, false, [], false, [],
                new() { Backend = backend }, identity, game, null);
        Assert.Equal("Authorized capture requires a named physical display and a fixed source.",
            Start(owner, CaptureEngine.MonitorBackend.MonitorOnlyGraphics).Error);
        foreach (var backend in new[] { CaptureEngine.MonitorBackend.MonitorOnlyDuplication,
            CaptureEngine.MonitorBackend.GameWindowGraphics, CaptureEngine.MonitorBackend.GameDisplayFallback })
        {
            Assert.Equal(new CaptureEngine.StartResult("The game window and its authorized display could not be verified."), Start(owner, backend));
        }
        foreach (var backend in new[] { CaptureEngine.MonitorBackend.GameWindowGraphics, CaptureEngine.MonitorBackend.GameDisplayFallback })
        {
            Assert.False(Start(null, backend).WindowUnavailable);
            Assert.NotNull(Start(null, backend).Error);
            Assert.NotNull(Start(owner with { Handle = new IntPtr(1) }, backend, identity: null).Error);
        }
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Duplication_scales_on_GPU_and_saves_valid_video_only_clip()
    {
        CaptureEngine.Initialize();
        var monitor = Monitors.List().First(m => m.IsPrimary);
        var size = RecordingPresets.OutputSize(monitor.Width, monitor.Height, 720);
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "", 60, size.Width, size.Height, "hevc_nvenc", 6000,
            192, 5, false, false, false, [], false, [], new() { Backend = CaptureEngine.MonitorBackend.DesktopDuplication, Diagnostics = 1 }));
        var path = media.Out("gpu-scaled.mp4");
        try
        {
            await Task.Delay(5500);
            string diagnostics = CaptureEngine.VideoDiagnostics();
            output.WriteLine(diagnostics);
            Assert.Contains("Desktop Duplication", diagnostics);
            Assert.Contains("6000 kbps target", diagnostics);
            Assert.Contains("same-slot rejects", diagnostics);
            Assert.Contains("replay insertion", diagnostics);
            Assert.InRange(CaptureEngine.GetStats().Fps, 50, 65);
            Assert.Null(CaptureEngine.Save(path, 2, "GPU scaling smoke"));
        }
        finally { CaptureEngine.Stop(); }
        var info = await MediaInfo.ProbeAsync(path);
        Assert.Equal((size.Width, size.Height), (info.Video!.Width, info.Video.Height));
        Assert.Empty(info.Audio);
        Assert.InRange(info.Duration, 1.8, 3.5);
        // Decode all frames, catching invalid stream parameters and bad NVENC surfaces.
        await MediaFixture.Run(["-v", "error", "-i", path, "-f", "null", "-"]);
    }

    [Fact]
    public void Lists_both_endpoint_flows_and_rejects_duplicate_ids_before_starting_capture()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1")
            Assert.True(CaptureEngine.IsAvailable, "Strict CI requires the bundled native capture DLL.");
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var endpoints = CaptureEngine.EnumAudioEndpoints();
        Assert.All(endpoints, endpoint =>
        {
            Assert.False(string.IsNullOrWhiteSpace(endpoint.Id));
            Assert.True(Enum.IsDefined(endpoint.Flow));
        });
        Assert.Equal(endpoints.Count, endpoints.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(CaptureEngine.EnumMicrophones().Select(e => e.Id), endpoints
            .Where(e => e.Flow == EndpointFlow.Microphone).Take(32).Select(e => e.Id));
        output.WriteLine("Windows reports {0} playback and {1} capture endpoints.",
            endpoints.Count(e => e.Flow == EndpointFlow.Playback), endpoints.Count(e => e.Flow == EndpointFlow.Microphone));

        var duplicate = new EndpointTrack(EndpointFlow.Playback, "explicit-device", "Game");
        var error = CaptureEngine.Start("missing monitor", "", 30, 0, 0, "libx264", 2000,
            RecordingPresets.AudioKbps, 10, false, false, false, [], false, [duplicate, duplicate with { Label = "Chat" }]);
        Assert.Equal("An audio endpoint can only be recorded once.", error);
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Explicit_endpoint_tracks_are_named_ordered_and_do_not_include_desktop()
    {
        Assert.True(CaptureEngine.IsAvailable, "Native capture DLL is required.");
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        Assert.NotNull(encoder);
        var monitor = Monitors.List().First(m => m.IsPrimary);
        var playback = CaptureEngine.EnumAudioEndpoints().First(e => e.Flow == EndpointFlow.Playback && e.IsDefault);
        EndpointTrack[] tracks =
        [
            new(EndpointFlow.Playback, playback.Id, "Game"),
            new(EndpointFlow.Playback, "test-device-is-unavailable", "Chat"),
            new(EndpointFlow.Microphone, "test-mic-is-unavailable", "Mic"),
        ];
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "", 30, 0, 0, encoder.Id, 4000,
            RecordingPresets.AudioKbps, 10, false, false, false, [], false, tracks));

        string clip = media.Out("explicit-endpoints.mp4");
        CaptureEngine.ReplaySpan span = default;
        try
        {
            await Task.Delay(1500);
            CaptureEngine.TestPlayNoise(2100, 0.07f);
            await Task.Delay(2600);
            var position = CaptureEngine.GetReplayPosition();
            Assert.NotNull(position);
            Assert.True(position.Value.Sequence > 0);
            CaptureEngine.ReplayAnchor[] anchors = [new() { Sequence = position.Value.Sequence, OffsetUs = -1 }];
            Assert.Null(await Task.Run(() => CaptureEngine.SaveReplay(clip, 2, "Endpoint test", position.Value, true, anchors, out span)));
            Assert.InRange(anchors[0].OffsetUs, 0, span.DurationUs - 1);
        }
        finally
        {
            CaptureEngine.Stop();
        }
        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal(["QuickClip Full Mix", "Game", "Chat", "Mic"], info.Audio.Select(a => a.DisplayName));
        Assert.Equal(["Game", "Chat", "Mic"], info.Audio.Skip(1).Select(a => a.DisplayName));
        Assert.InRange(span.DurationUs, 950_000, 2_050_000);
        Assert.InRange(Math.Abs(info.Duration - span.DurationUs / 1e6), 0, 0.15);
        double game = await MediaFixture.BandLevel(clip, 1, 2000);
        double chat = await MediaFixture.BandLevel(clip, 2, 2000);
        Assert.True(game > -65 && game - chat > 20, $"Game {game:0.0} dB, unavailable Chat {chat:0.0} dB.");
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Records_and_saves_a_clip_with_named_audio_tracks()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return; // no GPU encoder, or no screen (a disconnected remote session)

        // The 16:9 center (all of a 16:9 monitor) at its own size: Desktop Duplication, which sends frames at a steady
        // rate even when the screen doesn't change, so the clip's length doesn't depend on what's on screen.
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        var (w, h) = (area.Width, area.Height);
        var captureStarted = DateTimeOffset.UtcNow.AddSeconds(-1);
        string? error = CaptureEngine.Start(monitor.DeviceName, "16:9", 30, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, w, h, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: true, splitMusic: true, mics: [new("", "Mic")], separateMics: false);
        Assert.Null(error);
        string clip = media.Out("engine-clip.mp4");
        try
        {
            // Keyframes can be irregular for a moment after the encoder starts; keep that out of the saved 2 s.
            await Task.Delay(3000);
            // Switch Desktop to recording app by app (as with a chat and a music app running) mid-capture.
            uint self = (uint)Environment.ProcessId;
            var explorer = ProcessScan.Snapshot().FirstOrDefault(p => p.ExeName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase));
            CaptureEngine.SetAudioProcesses(new AudioRouting.Plan(0, [self], [], explorer.Pid != 0 ? [explorer.Pid] : []));
            await Task.Delay(2000);
            var stats = CaptureEngine.GetStats();
            Assert.Equal(1, stats.Running);
            Assert.True(stats.BufferBytes > 0);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 2, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal(encoder.Family, info.Video!.Codec);
        Assert.Equal((w, h), (info.Video.Width, info.Video.Height));
        Assert.InRange(info.Duration, 1.9, 3.2); // starts on the keyframe before the 2 s mark
        Assert.NotNull(info.EmbeddedCreationTime);
        Assert.InRange(info.EmbeddedCreationTime.Value, captureStarted, DateTimeOffset.UtcNow);
        Assert.Equal(["QuickClip Full Mix", "Desktop", "Chat", "Music", "Mic"], info.Audio.Select(a => a.DisplayName));
        Assert.Equal(4, info.Audio.Count - 1);
        File.Delete(clip);
    }

    [CaptureTheory]
    [InlineData(true, new[] { "Desktop", "Mic (Yeti)", "Mic (Headset)" })]
    [InlineData(false, new[] { "Desktop", "Mic" })]
    public async Task Several_microphones_record_on_their_own_tracks_or_one_shared_track(bool separate, string[] tracks)
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return; // no GPU encoder, or no screen (a disconnected remote session)

        // The second microphone isn't there, so its track stays silent the way an unplugged one's does.
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "16:9", 30, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: false,
            mics: [new("", "Mic (Yeti)"), new(@"{0.0.1.00000000}.{not-a-real-microphone}", "Mic (Headset)")], separateMics: separate));
        string clip = media.Out($"engine-mics-{separate}.mp4");
        try
        {
            await Task.Delay(2500);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 1, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal(["QuickClip Full Mix", .. tracks], info.Audio.Select(a => a.DisplayName));
        Assert.Equal(tracks, info.Audio.Skip(1).Select(a => a.DisplayName));
        Assert.All(info.Audio, a => Assert.Equal("aac", a.Codec));
        File.Delete(clip);
    }

    /// <summary>
    /// With a chat and a music app, Desktop is everything but the chat app, less the music app's sound subtracted
    /// sample for sample. Here this test is the "music app", playing noise at -80 dB (too quiet to hear), and a
    /// sleeping process stands in for the chat app: the noise has to be on Music and gone from Desktop.
    /// </summary>
    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Desktop_takes_an_apps_sound_out_by_subtracting_it()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return;

        using var chat = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        uint self = (uint)Environment.ProcessId;
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "16:9", 30, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: true, mics: [], separateMics: false));
        string clip = media.Out("engine-subtract.mp4");
        long? offset = null;
        try
        {
            CaptureEngine.SetAudioProcesses(new AudioRouting.Plan((uint)chat.Id, [], [], [self]) { Subtract = [self] });
            CaptureEngine.TestPlayNoise(19000, 1e-4f);
            for (int i = 0; i < 150 && offset == null; i++)
            {
                await Task.Delay(100);
                offset = CaptureEngine.TestSubtractOffset(self);
            }
            await Task.Delay(3500);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 3, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
            try { chat.Kill(); } catch { }
        }
        Assert.NotNull(offset);

        // How much of Music is in Desktop, at the best match within ±50 ms (each track is timed by its own capture).
        // Changes from sample to sample are compared, which the noise is full of and most real sound isn't.
        var desktop = Changes(await Pcm(clip, 1));
        var music = Changes(await Pcm(clip, 2));
        File.Delete(clip);
        int from = 2400, length = Math.Min(desktop.Length, music.Length) - 2 * from;
        double musicEnergy = 0, desktopEnergy = 0, best = 0;
        for (int i = from; i < from + length; i++)
        {
            musicEnergy += music[i] * music[i];
            desktopEnergy += desktop[i] * desktop[i];
        }
        Assert.True(musicEnergy > 0, "the noise wasn't recorded on Music");
        for (int lag = -from; lag <= from; lag++)
        {
            double dot = 0;
            for (int i = from; i < from + length; i++) dot += desktop[i + lag] * music[i];
            best = Math.Max(best, Math.Abs(dot / musicEnergy));
        }
        // Other sound playing on this PC is in Desktop too, and blurs the measurement by about its level against the
        // app's over the square root of the samples compared; allow three times that.
        double blur = 3 * Math.Sqrt(desktopEnergy / musicEnergy / length);
        output.WriteLine($"found at offset {offset}; {best:P2} of the app's sound left on Desktop (give or take {blur:P2}); " +
                         $"Desktop's other sound {10 * Math.Log10(desktopEnergy / musicEnergy):0.0} dB against the app's");
        Assert.True(best < 0.05 + blur, $"{best:P1} of the app's sound is still on Desktop");
    }

    private async Task<float[]> Pcm(string clip, int track)
    {
        string raw = media.Out($"track{track}.f32");
        await MediaFixture.Run(["-i", clip, "-map", $"0:a:{track}", "-ac", "1", "-ar", "48000", "-f", "f32le", raw]);
        var bytes = await File.ReadAllBytesAsync(raw);
        File.Delete(raw);
        var samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
        return samples;
    }

    private static double[] Changes(float[] s)
    {
        var d = new double[Math.Max(0, s.Length - 1)];
        for (int i = 0; i < d.Length; i++) d[i] = s[i + 1] - s[i];
        return d;
    }

    /// <summary>
    /// The graphics card's encoder through Windows, used when the card's own route can't be: FFmpeg's NVENC needs NVIDIA
    /// driver 610, which GTX 900 and 10 series cards never get. Runs for each one this PC's card offers.
    /// </summary>
    [CaptureTheory]
    [InlineData("h264_mf")]
    [InlineData("hevc_mf")]
    [InlineData("av1_mf")]
    public async Task Records_through_the_graphics_cards_encoder_in_Windows(string encoderId)
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (monitor == null || !(await VideoEncoders.GetAvailableAsync()).Contains(encoderId)) return;

        var encoder = VideoEncoders.Find(encoderId)!;
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "16:9", 30, 0, 0, encoderId,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: false, mics: [], separateMics: false));
        string clip = media.Out($"engine-{encoderId}.mp4");
        try
        {
            await Task.Delay(4000);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 2, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal(encoder.Family, info.Video!.Codec);
        Assert.Equal((area.Width, area.Height), (info.Video.Width, info.Video.Height));
        Assert.InRange(info.Duration, 1.9, 3.2); // starts on the keyframe before the 2 s mark
        File.Delete(clip);
    }

    /// <summary>
    /// Above 60 fps the engine records through Windows Graphics Capture: Desktop Duplication tops out around 75 fps of
    /// 120 on some PCs. A tiny window flickering on every screen refresh keeps the picture changing, as a game would.
    /// </summary>
    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Records_120_fps_at_full_speed()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return;

        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        using var flicker = TestWindow.Show(monitor.Left + area.X, monitor.Top + area.Y, 3, 3, Colors.Black, Colors.DimGray, topmost: true);
        string? error = CaptureEngine.Start(monitor.DeviceName, "16:9", 120, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 120, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: false, mics: [], separateMics: false);
        Assert.Null(error);
        string clip = media.Out("engine-120.mp4");
        try
        {
            await Task.Delay(5000);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 3, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var (code, stdout, err) = await Proc.RunAsync(Deps.FFprobe!,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", clip]);
        Assert.True(code == 0, err);
        var pts = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => double.Parse(l.Trim(), System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        double fps = (pts.Count - 1) / (pts[^1] - pts[0]);
        Assert.True(fps > 110, $"{pts.Count} frames over {pts[^1] - pts[0]:0.00} s is {fps:0.0} fps");
        File.Delete(clip);
    }

    /// <summary>
    /// Recording a game's window records just it: a window on top of it (an overlay) isn't in the picture. Checked by
    /// colour alone: the "game" is blue, the window over a quarter of it red.
    /// </summary>
    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task A_game_window_is_recorded_without_the_windows_on_top_of_it()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return;

        using var game = TestWindow.Show(monitor.Left + 120, monitor.Top + 120, 320, 240, Colors.Blue, Colors.DarkBlue, topmost: false);
        using var overlay = TestWindow.Show(monitor.Left + 200, monitor.Top + 180, 160, 120, Colors.Red, Colors.Red, topmost: true);
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "", 30, 0, 0, encoder.Id, 2000, RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: false, splitChat: false, splitMusic: false, mics: [], separateMics: false));
        string clip = media.Out("engine-window.mp4");
        try
        {
            CaptureEngine.SetCaptureWindow(game.Handle, 320, 240, 2000);
            await Task.Delay(3500);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 2, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal((320, 240), (info.Video!.Width, info.Video.Height));
        // Blues carry a lot of U (Cb) and little V (Cr); red carries lots of V. A quarter of red would lift V past 140.
        var (u, v) = await AverageChroma(clip);
        Assert.True(u > 170 && v < 135, $"average U {u:0}, V {v:0}");
        File.Delete(clip);
    }

    private static async Task<(double U, double V)> AverageChroma(string clip)
    {
        var (code, _, err) = await Proc.RunAsync(Deps.FFmpeg!,
            ["-hide_banner", "-nostdin", "-i", clip, "-vf", "signalstats,metadata=mode=print", "-f", "null", "-"]);
        Assert.True(code == 0, err);
        double Average(string key) => System.Text.RegularExpressions.Regex.Matches(err, $@"lavfi\.signalstats\.{key}=([\d.]+)")
            .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Average();
        return (Average("UAVG"), Average("VAVG"));
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Saving_during_a_resolution_switch_never_muxes_incompatible_packets()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        Assert.NotNull(encoder);
        var monitor = Monitors.List().First(m => m.IsPrimary);
        using var first = TestWindow.Show(monitor.Left + 80, monitor.Top + 80, 320, 240, Colors.Blue, Colors.DarkBlue, false);
        using var second = TestWindow.Show(monitor.Left + 460, monitor.Top + 80, 480, 270, Colors.Green, Colors.DarkGreen, false);
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "", 30, 0, 0, encoder.Id, 2000, RecordingPresets.AudioKbps,
            10, false, false, false, [], false, []));
        try
        {
            CaptureEngine.SetCaptureWindow(first.Handle, 320, 240, 2000);
            await Task.Delay(2200);
            Assert.Equal(320, CaptureEngine.GetStats().Width);
            string during = media.Out("during-switch.mp4");
            var save = Task.Run(() => CaptureEngine.Save(during, 2, "Transition"));
            CaptureEngine.SetCaptureWindow(second.Handle, 480, 270, 2000);
            string? error = await save;
            if (error == null) await MediaFixture.Run(["-xerror", "-i", during, "-map", "0:v:0", "-f", "null", "-"]);
            else Assert.Equal("Nothing has been recorded yet.", error);

            await Task.Delay(2200);
            string after = media.Out("after-switch.mp4");
            Assert.Null(await Task.Run(() => CaptureEngine.Save(after, 2, "Transition")));
            var info = await MediaInfo.ProbeAsync(after);
            Assert.Equal((480, 270), (info.Video!.Width, info.Video.Height));
            await MediaFixture.Run(["-xerror", "-i", after, "-map", "0:v:0", "-f", "null", "-"]);
        }
        finally { CaptureEngine.Stop(); }
    }

    /// <summary>A borderless window that alternates between two colours on every screen refresh, so it always has new frames.</summary>
    private sealed class TestWindow : IDisposable
    {
        private readonly System.Windows.Threading.Dispatcher _dispatcher;

        private TestWindow(System.Windows.Threading.Dispatcher dispatcher, IntPtr handle) => (_dispatcher, Handle) = (dispatcher, handle);

        public IntPtr Handle { get; }

        public static TestWindow Show(int x, int y, int width, int height, Color a, Color b, bool topmost)
        {
            var ready = new TaskCompletionSource<TestWindow>();
            var thread = new Thread(() =>
            {
                var brushes = new[] { new SolidColorBrush(a), new SolidColorBrush(b) };
                var window = new System.Windows.Window
                {
                    WindowStyle = System.Windows.WindowStyle.None, ResizeMode = System.Windows.ResizeMode.NoResize, ShowInTaskbar = false,
                    Topmost = topmost, ShowActivated = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                    Left = x, Top = y, Width = width, Height = height, Background = brushes[0],
                };
                int n = 0;
                CompositionTarget.Rendering += (_, _) => window.Background = brushes[n++ & 1];
                window.Show();
                ready.SetResult(new TestWindow(System.Windows.Threading.Dispatcher.CurrentDispatcher, new System.Windows.Interop.WindowInteropHelper(window).Handle));
                System.Windows.Threading.Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return ready.Task.GetAwaiter().GetResult();
        }

        public void Dispose() => _dispatcher.InvokeShutdown();
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Scaled_recordings_crop_before_scaling()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return; // no GPU encoder, or no screen (a disconnected remote session)

        // Windows Graphics Capture crops and scales; it only sends frames when the screen changes.
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        var (w, h) = RecordingPresets.OutputSize(area.Width, area.Height, 720);
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "16:9", 30, w, h, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, w, h, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: false, mics: [], separateMics: false));
        string clip = media.Out("engine-scaled.mp4");
        string? error;
        try
        {
            await Task.Delay(4000);
            error = await Task.Run(() => CaptureEngine.Save(clip, 3, "Test"));
        }
        finally
        {
            CaptureEngine.Stop();
        }
        if (error == "Nothing has been recorded yet.") return; // an idle screen gave it nothing to record
        Assert.Null(error);
        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal((w, h), (info.Video!.Width, info.Video.Height));
        File.Delete(clip);
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Records_the_center_of_the_monitor_at_full_size()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return; // no GPU encoder, or no screen (a disconnected remote session)

        // Unscaled, so Desktop Duplication copies just this rectangle. 4:3 crops any widescreen monitor.
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "4:3");
        string? error = CaptureEngine.Start(monitor.DeviceName, "4:3", 30, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 10, cursor: true, splitChat: false, splitMusic: false, mics: [], separateMics: false);
        Assert.Null(error);
        string clip = media.Out("engine-center.mp4");
        try
        {
            await Task.Delay(2500);
            Assert.Null(await Task.Run(() => CaptureEngine.Save(clip, 1, "Test")));
        }
        finally
        {
            CaptureEngine.Stop();
        }

        var info = await MediaInfo.ProbeAsync(clip);
        Assert.Equal((area.Width, area.Height), (info.Video!.Width, info.Video.Height));
        File.Delete(clip);
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task A_stuck_capture_is_replaced_and_the_picture_comes_back()
    {
        if (await RecordAsync(async () =>
        {
            await Task.Delay(2000);
            CaptureEngine.TestFreezeVideo(4000); // hangs like a stuck capture call
            await Task.Delay(11000);
        }, saveSeconds: 12) is not var (frames, error)) return;
        Assert.Null(error);
        // The watchdog notices after 3 s and starts a new capture thread. While the frozen one still holds Desktop
        // Duplication the new one may have to start on Graphics Capture (few frames on an idle screen), then it
        // switches back. Either way the picture is back well before the end, and the frozen thread adds nothing.
        Assert.True(LargestGap(frames) < 10, $"gap of {LargestGap(frames):0.0} s");
        Assert.True(frames[^1] > 11, $"the picture didn't come back (last frame at {frames[^1]:0.0} s of 12)");
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task Capture_restarts_on_request_without_losing_the_buffer()
    {
        if (await RecordAsync(async () =>
        {
            await Task.Delay(3000);
            CaptureEngine.RestartVideo(); // as after a display change
            await Task.Delay(3000);
        }, saveSeconds: 5) is not var (frames, error)) return;
        Assert.Null(error);
        Assert.InRange(frames[0], 0, 0.5);    // the frames from before the restart are still there
        Assert.True(LargestGap(frames) < 1.5, $"gap of {LargestGap(frames):0.00} s");
    }

    [OptInFact("QUICKCLIP_TEST_CAPTURE")]
    public async Task A_flat_picture_starts_capture_again()
    {
        Log.SetEnabled(true);
        try
        {
            if (await RecordAsync(async () =>
            {
                await Task.Delay(1000);
                CaptureEngine.TestFlatBelow(int.MaxValue); // every keyframe now looks like a black screen
                await Task.Delay(7500);
            }, saveSeconds: 6) is not var (frames, error)) return;
            Assert.Null(error);
            Assert.True(LargestGap(frames) < 1.5, $"gap of {LargestGap(frames):0.00} s");

            DiagnosticCursor cursor = default;
            Assert.Contains(Log.Read(ref cursor)!.Entries, entry => entry.Category == DiagnosticCategory.Capture &&
                entry.Severity == DiagnosticSeverity.Warning && entry.Message == "Flat picture detected; restarting capture");
        }
        finally { Log.SetEnabled(false); }
    }

    /// <summary>
    /// Records the 16:9 center at 30 fps while <paramref name="during"/> runs, then saves; returns the video frame
    /// times, or null on a machine without a GPU encoder.
    /// </summary>
    private async Task<(List<double> Frames, string? Error)?> RecordAsync(Func<Task> during, int saveSeconds)
    {
        if (!CaptureEngine.IsAvailable) return null;
        CaptureEngine.Initialize();
        var encoder = RecordingPresets.DefaultEncoder(await VideoEncoders.GetAvailableAsync());
        var monitor = Monitors.List().FirstOrDefault(m => m.IsPrimary);
        if (encoder == null || monitor == null) return null;
        var area = RecordingPresets.Area(monitor.Width, monitor.Height, "16:9");
        Assert.Null(CaptureEngine.Start(monitor.DeviceName, "16:9", 30, 0, 0, encoder.Id,
            RecordingPresets.VideoKbps(RecordingQuality.Low, area.Width, area.Height, 30, encoder.Family), RecordingPresets.AudioKbps,
            bufferSeconds: 30, cursor: true, splitChat: false, splitMusic: false, mics: [], separateMics: false));
        string clip = media.Out($"engine-{Guid.NewGuid():N}.mp4");
        string? error;
        try
        {
            await during();
            error = await Task.Run(() => CaptureEngine.Save(clip, saveSeconds, "Test"));
        }
        finally
        {
            CaptureEngine.Stop();
        }
        var (_, packets, _) = await Proc.RunAsync(Deps.FFprobe!, ["-v", "error", "-select_streams", "v", "-show_entries", "packet=pts_time", "-of", "csv=p=0", clip]);
        var frames = packets.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => double.Parse(t.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        File.Delete(clip);
        return (frames, error);
    }

    private static double LargestGap(List<double> frames) => frames.Zip(frames.Skip(1), (a, b) => b - a).DefaultIfEmpty(0).Max();
}
