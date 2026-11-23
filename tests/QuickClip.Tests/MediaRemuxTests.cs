using QuickClip.Media;

namespace QuickClip.Tests;

public sealed class MediaRemuxTests
{
    [Fact]
    public void Remux_plan_copies_all_compatible_streams_and_restores_audio_track_names()
    {
        var info = new MediaInfo
        {
            Path = @"C:\scratch\clip.mkv", Size = 100_000, Duration = 3,
            Video = new VideoStreamInfo { Codec = "hevc", Width = 1920, Height = 1080 }
        };
        info.Audio.Add(new AudioStreamInfo { Index = 1, Ordinal = 0, Codec = "aac", Title = "QuickClip Full Mix" });
        info.Audio.Add(new AudioStreamInfo { Index = 2, Ordinal = 1, Codec = "aac", Title = "Sonar - Gaming" });
        var args = MediaRemux.Args(info, @"C:\scratch\out.mp4");
        Assert.Contains("copy", args);
        Assert.Contains("0:a?", args);
        Assert.Contains("handler_name=QuickClip Full Mix", args);
        Assert.Contains("handler_name=Sonar - Gaming", args);
        Assert.Contains("+faststart", args);
        Assert.DoesNotContain("libx265", args);
        Assert.DoesNotContain("hevc_nvenc", args);
        Assert.Equal(@"C:\scratch\out.mp4", args.Last());
    }

    [Fact]
    public void Unsupported_video_and_audio_formats_do_not_trigger_hidden_reencodes()
    {
        var info = new MediaInfo
        {
            Path = @"C:\scratch\clip.mkv",
            Video = new VideoStreamInfo { Codec = "vp9", Width = 1920, Height = 1080 }
        };
        Assert.Throws<ExportException>(() => MediaRemux.Args(info, @"C:\scratch\out.mp4"));
        info = new MediaInfo
        {
            Path = @"C:\scratch\clip.mkv",
            Video = new VideoStreamInfo { Codec = "h264", Width = 1920, Height = 1080 }
        };
        info.Audio.Add(new AudioStreamInfo { Codec = "flac", Title = "Microphone" });
        Assert.Throws<ExportException>(() => MediaRemux.Args(info, @"C:\scratch\out.mp4"));
    }
}
