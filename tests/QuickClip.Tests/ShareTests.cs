using QuickClip.Media;

namespace QuickClip.Tests;

public sealed class SharePlanTests
{
    private static MediaInfo Clip(string codec, int width, int height, double fps, double seconds, double sizeMB, int tracks = 3)
    {
        var info = new MediaInfo
        {
            Path = @"C:\clips\clip.mp4",
            Duration = seconds,
            Size = (long)(sizeMB * 1e6),
            Video = new VideoStreamInfo { Index = 0, Codec = codec, Width = width, Height = height, Fps = fps },
        };
        for (int i = 0; i < tracks; i++)
            info.Audio.Add(new AudioStreamInfo { Index = i + 1, Ordinal = i, Codec = "aac", Channels = 2, Title = $"Track {i + 1}" });
        return info;
    }

    private static ExportRequest Plan(MediaInfo clip) => ShareCopy.Plan(clip, @"C:\out.mp4", "h264_amf");

    [Fact]
    public void A_small_h264_clip_keeps_its_video_and_only_has_its_audio_mixed()
    {
        var r = Plan(Clip("h264", 1920, 1080, 60, 20, 12));
        Assert.Equal(VideoMode.Copy, r.VideoMode);
        Assert.True(r.MergeAudio);
        Assert.Equal(3, r.Tracks.Count);
        Assert.Equal(Containers.Mp4, r.Container);
    }

    [Fact]
    public void A_long_recording_is_compressed_to_30_MB_at_a_smaller_size()
    {
        // A minute of 1440p60 AV1, as QuickClip records it.
        var r = Plan(Clip("av1", 2560, 1440, 60, 60, 290));
        Assert.Equal(VideoMode.Encode, r.VideoMode);
        Assert.Equal("size", r.Quality);
        Assert.Equal(30, r.TargetSizeMB);
        Assert.Equal("h264_amf", r.EncoderId);
        Assert.Equal(0, r.Fps);              // already 60 fps
        Assert.Equal(720, r.MaxShortSide);   // ~3.5 Mbit/s is too little for 1080p60
        Assert.True(r.MergeAudio);
    }

    [Fact]
    public void A_short_clip_keeps_more_of_its_picture()
    {
        var r = Plan(Clip("av1", 2560, 1440, 60, 20, 100));
        Assert.Equal(1080, r.MaxShortSide);
    }

    [Fact]
    public void High_frame_rates_are_capped_at_60()
    {
        var r = Plan(Clip("h264", 1920, 1080, 144, 10, 8));
        Assert.Equal(VideoMode.Encode, r.VideoMode); // small enough, but too many frames to copy
        Assert.Equal(60, r.Fps);
    }

    [Fact]
    public void A_small_clip_in_another_codec_is_not_blown_up_to_30_MB()
    {
        var r = Plan(Clip("av1", 1920, 1080, 60, 10, 4));
        Assert.Equal(VideoMode.Encode, r.VideoMode); // H.264 plays everywhere
        Assert.Equal(4, r.TargetSizeMB, 3);
    }

    [Theory]
    [InlineData(2560, 1440, 60, 20_000_000, 0)]      // plenty of bits: keep the size
    [InlineData(2560, 1440, 60, 3_500_000, 720)]
    [InlineData(1920, 1080, 30, 3_500_000, 0)]
    [InlineData(1280, 720, 60, 100_000, 360)]       // never smaller than 360p
    [InlineData(640, 360, 30, 100_000, 0)]          // already that small
    public void The_picture_shrinks_only_when_the_bitrate_is_too_low_for_it(int w, int h, double fps, double bps, int expected) =>
        Assert.Equal(expected, ShareCopy.ShortSideFor(w, h, fps, bps));

    [Fact]
    public void Only_caps_below_estimated_selection_bytes_are_useful()
    {
        var clip = Clip("hevc", 2576, 1080, 60, 43, 109.17);
        var request = Plan(clip) with { Start = 0, End = 8.168896 };
        Assert.InRange(TargetSizeExport.SourceBudget(request), 20_000_000, 21_000_000);
        Assert.True(TargetSizeExport.IsUsefulLimit(request, 10));
        Assert.False(TargetSizeExport.IsUsefulLimit(request, 30));
        Assert.False(TargetSizeExport.IsUsefulLimit(request, 50));
        Assert.False(TargetSizeExport.IsUsefulLimit(request, 100));
        Assert.False(TargetSizeExport.IsUsefulLimit(request, TargetSizeExport.SourceBudget(request) / 1e6));
        Assert.Equal(TargetSizeExport.Ceiling(request, 50), TargetSizeExport.Ceiling(request, 100));
    }

    [Fact]
    public void Sharing_prefers_a_gpu_h264_encoder()
    {
        Assert.Equal("h264_amf", ShareCopy.Encoder(new HashSet<string> { "libx264", "av1_amf", "h264_amf" }));
        Assert.Equal("libx264", ShareCopy.Encoder(new HashSet<string> { "libx264", "av1_amf" }));
    }
}

[Collection("media")]
public sealed class ShareTests(MediaFixture media)
{
    private sealed class Attempts : IProgress<(int Attempt, double Progress)>
    {
        public int Last;
        public void Report((int Attempt, double Progress) value) => Last = Math.Max(Last, value.Attempt);
    }

    [Fact]
    public async Task Sharing_a_small_clip_mixes_its_tracks_and_leaves_the_original_alone()
    {
        var before = new FileInfo(media.TwoTracks);
        (long size, DateTime written) original = (before.Length, before.LastWriteTimeUtc);
        var clip = await MediaInfo.ProbeAsync(media.TwoTracks);
        string output = media.Out("share-small.mp4");

        long size = await ShareCopy.CreateAsync(clip, output, "libx264", new Attempts(), CancellationToken.None);

        var shared = await MediaInfo.ProbeAsync(output);
        Assert.Equal(size, shared.Size);
        Assert.True(shared.Size <= original.size);
        Assert.Equal("h264", shared.Video!.Codec);
        var track = Assert.Single(shared.Audio);
        Assert.Equal("Mix", track.DisplayName);
        Assert.True(await MediaFixture.BandLevel(output, 0, MediaFixture.MicHz) > -40);
        Assert.True(await MediaFixture.BandLevel(output, 0, MediaFixture.DesktopHz) > -40);
        Assert.Equal(clip.Duration, shared.Duration, 0);

        var after = new FileInfo(media.TwoTracks);
        Assert.Equal(original, (after.Length, after.LastWriteTimeUtc));
    }

    [Fact]
    public async Task Sharing_compresses_until_the_copy_fits_the_limit()
    {
        var clip = await MediaInfo.ProbeAsync(media.TwoTracks);
        string output = media.Out("share-tight.mp4");
        const double limitMB = 0.3; // far smaller than the clip, as 30 MB is for a long recording

        long size = await ShareCopy.CreateAsync(clip, output, "libx264", new Attempts(), CancellationToken.None, limitMB);

        Assert.True(size <= limitMB * 1e6, $"{size} bytes");
        var shared = await MediaInfo.ProbeAsync(output);
        Assert.Equal("h264", shared.Video!.Codec);
        Assert.Single(shared.Audio);
        Assert.Equal(clip.Duration, shared.Duration, 0);
    }

    [Theory]
    [InlineData("libx265", "hevc")]
    [InlineData("libsvtav1", "av1")]
    public async Task Converting_a_compact_modern_codec_never_inflates_source_bytes(string encoder, string family)
    {
        string source = media.Out(family + "-share-input.mkv");
        await MediaFixture.Run(["-i", media.TwoTracks, "-t", "3", "-an", "-c:v", encoder, "-b:v", "600k", source]);
        var clip = await MediaInfo.ProbeAsync(source);
        Assert.Equal(family, clip.Video!.Codec);
        string output = media.Out(family + "-share-output.mp4");
        long size = await ShareCopy.CreateAsync(clip, output, "libx264", new Attempts(), CancellationToken.None, 100);
        var shared = await MediaInfo.ProbeAsync(output);
        Assert.True(size <= clip.Size);
        Assert.Equal("h264", shared.Video!.Codec);
        Assert.Equal(clip.Duration, shared.Duration, 1);
        Assert.True(shared.Video.Width <= clip.Video.Width && shared.Video.Height <= clip.Video.Height);
        Assert.True(shared.Video.Fps <= clip.Video.Fps);
        await MediaFixture.Run(["-xerror", "-i", output, "-f", "null", "-"]);
    }

    [Fact]
    public async Task Edited_share_uses_the_selected_crop_duration_and_audio()
    {
        var clip = await MediaInfo.ProbeAsync(media.TwoTracks);
        string output = media.Out("share-edited.mp4");
        var original = ShareCopy.Plan(clip, output, "libx264");
        var request = ShareCopy.Plan(original with
        {
            Start = 1, End = 4, Crop = (0, 0, 320, 180),
            Tracks = [original.Tracks[1] with { Volume = 0.5 }],
        }, "libx264", 1, allowCopy: true, motionBlur: false);
        long size = await TargetSizeExport.RunAsync(request, request.SizeCeilingBytes!.Value, null, new Attempts(), null, CancellationToken.None);
        var shared = await MediaInfo.ProbeAsync(output);
        Assert.True(size <= request.SizeCeilingBytes);
        Assert.True(shared.Size < clip.Size);
        Assert.Equal((320, 180), (shared.Video!.Width, shared.Video.Height));
        Assert.Equal(3, shared.Duration, 1);
        Assert.Single(shared.Audio);
        Assert.True(await MediaFixture.BandLevel(output, 0, MediaFixture.DesktopHz) > -45);
        Assert.True(await MediaFixture.BandLevel(output, 0, MediaFixture.MicHz) < -55);
        await MediaFixture.Run(["-xerror", "-ss", "1.5", "-i", output, "-t", "0.5", "-f", "null", "-"]);
    }

    [Fact]
    public async Task Impossible_share_stops_before_encoding_and_leaves_no_output()
    {
        var clip = await MediaInfo.ProbeAsync(media.TwoTracks);
        string output = media.Out("impossible-share.mp4");
        var error = await Assert.ThrowsAsync<ExportException>(() =>
            ShareCopy.CreateAsync(clip, output, "libx264", new Attempts(), CancellationToken.None, 0.001));
        Assert.Contains("too small", error.Message);
        Assert.False(File.Exists(output));
    }
}
