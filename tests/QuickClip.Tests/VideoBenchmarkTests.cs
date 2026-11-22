using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class VideoBenchmarkTests
{
    [Theory]
    [InlineData(null, 20000)]
    [InlineData(500, 500)]
    [InlineData(250000, 250000)]
    public void Explicit_targets_pass_through_and_auto_uses_the_existing_quality_formula(int? requested, int expected)
    {
        VideoBenchmark.Validate(new(AllowDesktopCapture: true, VideoKbps: requested));
        Assert.Equal(expected, RecordingPresets.VideoKbps(RecordingQuality.High, 1920, 1080, 60, "hevc", requested));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(499)]
    [InlineData(250001)]
    [InlineData(int.MaxValue)]
    public void Out_of_range_bitrates_fail_before_capture(int requested)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoBenchmark.Validate(new(AllowDesktopCapture: true, VideoKbps: requested)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingPresets.VideoKbps(RecordingQuality.High, 1920, 1080, 60, "hevc", requested));
    }


    [Fact]
    public void Long_capture_without_media_save_is_never_allowed_even_with_lab_gate()
    {
        Assert.Throws<ArgumentException>(() => VideoBenchmark.Validate(
            new(AllowDesktopCapture: true, Seconds: 65, SaveMedia: false)));
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public void Explicit_media_output_formats_are_constrained(string format) =>
        VideoBenchmark.Validate(new(AllowDesktopCapture: true, SaveMedia: true, SaveFormat: format));

    [Fact]
    public void Unknown_media_output_format_fails_before_capture() =>
        Assert.Throws<ArgumentException>(() => VideoBenchmark.Validate(
            new(AllowDesktopCapture: true, SaveMedia: true, SaveFormat: "qclip")));

    [Theory]
    [InlineData(false, 10, "p4")]
    [InlineData(true, 120, "p4")]
    [InlineData(true, 10, "unsupported")]
    public void Requires_consent_bounded_duration_and_supported_settings(bool consent, int seconds, string preset) =>
        Assert.Throws<ArgumentException>(() => VideoBenchmark.Validate(new(AllowDesktopCapture: consent, Seconds: seconds, Preset: preset)));
}
