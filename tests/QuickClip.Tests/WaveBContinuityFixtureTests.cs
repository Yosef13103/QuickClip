using System.Globalization;
using System.Text.Json;
using static QuickClip.Tests.WaveBContinuityFixture;

namespace QuickClip.Tests;

public sealed class WaveBContinuityFixtureTests(WaveBContinuityFixture fixture) : IClassFixture<WaveBContinuityFixture>
{
    [Fact]
    public async Task Every_reference_frame_has_distinct_content()
    {
        string hashes = await RunFfmpegAsync([
            "-i", fixture.ReferencePath, "-map", "0:v:0", "-f", "framemd5", "-"
        ]);
        var frames = hashes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line[(line.LastIndexOf(',') + 1)..].Trim())
            .ToArray();
        Assert.Equal(Union.Duration * FramesPerSecond, frames.Length);
        Assert.Equal(frames.Length, frames.Distinct().Count());
    }

    [Theory]
    [InlineData(0, 0, 2)]
    [InlineData(1, 1, 3)]
    [InlineData(2, 2, 4)]
    public async Task Each_save_matches_its_source_interval(int saveIndex, int start, int end)
    {
        var save = fixture.Saves[saveIndex];
        Assert.Equal(new Interval(start, end), save.Interval);
        Assert.Empty(await fixture.CompareAsync(save.Path, save.Interval));
    }

    [Fact]
    public async Task Adjacent_lossless_saves_match_the_continuous_reference()
    {
        string output = await ConcatAsync(fixture.Saves[0].Path, fixture.Saves[2].Path, "adjacent.mkv");

        Assert.Empty(await fixture.CompareAsync(output, Union));
    }

    [Fact]
    public async Task Same_duration_overlapping_concat_repeats_video_and_all_four_audio_tracks()
    {
        string output = await ConcatAsync(fixture.Saves[0].Path, fixture.Saves[1].Path, "overlap.mkv");

        Assert.Equal(await DurationAsync(fixture.ReferencePath), await DurationAsync(output), precision: 3);
        var errors = await fixture.CompareAsync(output, Union);
        Assert.Equal(5, errors.Count);
        Assert.StartsWith("Video frame 50 (source 50)", errors[0]);
        foreach (string track in new[] { "Full Mix", "Game", "Chat", "Mic" })
            Assert.Contains(errors, error => error.StartsWith(track + " PCM differs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Software_video_encode_matches_with_a_bounded_pixel_tolerance()
    {
        string output = Path.Combine(fixture.DirectoryPath, "software-encode.mkv");
        await RunFfmpegAsync([
            "-i", fixture.ReferencePath, "-map", "0", "-c:v", "libx264", "-crf", "19",
            "-preset", "veryfast", "-threads:v", "1", "-c:a", "copy", output
        ]);

        var tolerance = new Tolerance(VideoMae: 1, PcmRms: 0);
        Assert.Empty(await fixture.CompareAsync(output, Union, tolerance));
        string wrongFrames = await ConcatAsync(fixture.Saves[0].Path, fixture.Saves[1].Path, "wrong-frames.mkv");
        Assert.Contains(await fixture.CompareAsync(wrongFrames, Union, tolerance),
            error => error.StartsWith("Video frame 50 (source 50)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Adjacent_aac_packet_concat_can_keep_duration_and_video_but_damage_pcm()
    {
        string continuous = Path.Combine(fixture.DirectoryPath, "continuous-aac.mp4");
        string first = Path.Combine(fixture.DirectoryPath, "first-aac.mp4");
        string last = Path.Combine(fixture.DirectoryPath, "last-aac.mp4");
        await fixture.WriteWindowAsync(continuous, Union, aac: true);
        await fixture.WriteWindowAsync(first, fixture.Saves[0].Interval, aac: true);
        await fixture.WriteWindowAsync(last, fixture.Saves[2].Interval, aac: true);
        var referenceErrors = await fixture.CompareAsync(continuous, Union, AacReference);
        Assert.True(referenceErrors.Count == 0, string.Join(Environment.NewLine, referenceErrors));

        string output = await ConcatAsync(first, last, "adjacent-aac.mp4");

        // The second input's priming packet survives at the interior join.
        var packets = await AudioPacketHashesAsync(output);
        Assert.Equal((await AudioPacketHashesAsync(first)).Concat(await AudioPacketHashesAsync(last)), packets);
        Assert.Equal((await AudioPacketHashesAsync(continuous)).Length + 1, packets.Length);

        // The extra AAC packet fits within a one-frame video duration tolerance.
        double duration = await DurationAsync(continuous);
        Assert.InRange(await DurationAsync(output), duration - 1.0 / FramesPerSecond, duration + 1.0 / FramesPerSecond);
        var errors = await fixture.CompareAsync(output, Union, AacReference);
        Assert.DoesNotContain(errors, error => error.StartsWith("Video", StringComparison.Ordinal));
        foreach (string track in new[] { "Full Mix", "Game", "Chat", "Mic" })
            Assert.Contains(errors, error => error.StartsWith(track + " PCM differs", StringComparison.Ordinal));
    }

    private async Task<string> ConcatAsync(string first, string second, string outputName)
    {
        string output = Path.Combine(fixture.DirectoryPath, outputName);
        string list = output + ".ffconcat";
        await File.WriteAllLinesAsync(list, [
            "ffconcat version 1.0", $"file {Path.GetFileName(first)}", $"file {Path.GetFileName(second)}"
        ]);
        await RunFfmpegAsync(["-f", "concat", "-i", list, "-map", "0", "-c", "copy", output]);
        return output;
    }

    private static async Task<double> DurationAsync(string path)
    {
        string duration = await RunAsync("ffprobe.exe", [
            "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path
        ]);
        return double.Parse(duration, CultureInfo.InvariantCulture);
    }

    private static async Task<string[]> AudioPacketHashesAsync(string path)
    {
        using var packets = JsonDocument.Parse(await RunAsync("ffprobe.exe", [
            "-v", "error", "-select_streams", "a:0", "-show_packets", "-show_data_hash", "sha256",
            "-show_entries", "packet=data_hash", "-of", "json", path
        ]));
        return packets.RootElement.GetProperty("packets").EnumerateArray()
            .Select(packet => packet.GetProperty("data_hash").GetString()!)
            .ToArray();
    }
}
