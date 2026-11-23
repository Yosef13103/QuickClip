using System.Globalization;
using System.Text.Json;

namespace QuickClip.Tests;

/// <summary>A four-second source timeline for replay union tests. Each fixture second represents 30 replay seconds.</summary>
public sealed class WaveBContinuityFixture : IAsyncLifetime
{
    public const int FramesPerSecond = 25;
    public const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int Width = 96;
    private const int Height = 64;
    private const int FrameBytes = Width * Height * 3 / 2;
    private const int PcmWindow = 256;
    private static readonly string[] TrackNames = ["Full Mix", "Game", "Chat", "Mic"];

    /// <summary>A half-open interval on the compressed source timeline, in fixture seconds.</summary>
    public readonly record struct Interval(int Start, int End)
    {
        public int Duration => End - Start;
    }

    public readonly record struct Save(Interval Interval, string Path);

    /// <summary>
    /// Per-frame YUV mean absolute error and per-channel PCM window RMS error in int16 units.
    /// Tail padding is only for AAC output whose container retains the final padded frame.
    /// </summary>
    public readonly record struct Tolerance(double VideoMae, double PcmRms, int AacTailPadding = 0);

    /// <summary>Reference tolerance for the fixture's 192 kbps AAC round trip with unchanged video.</summary>
    public static Tolerance AacReference { get; } = new(VideoMae: 0, PcmRms: 1800, AacTailPadding: 1023);

    public static Interval Union { get; } = new(0, 4);
    private static readonly Interval[] SaveIntervals = [new(0, 2), new(1, 3), new(2, 4)];
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("quickclip-wave-b-");
    private Decoded reference = null!;

    public string DirectoryPath => scratch.FullName;
    public string ReferencePath => Path.Combine(DirectoryPath, "continuous.mkv");
    public IReadOnlyList<Save> Saves { get; private set; } = [];

    public async Task InitializeAsync()
    {
        try
        {
            // Seven wide luma bars encode the source frame number. Even adjacent frames
            // differ by a large block, so a controlled lossy encode can still be checked.
            string frameId = "geq=lum='48+144*mod(floor(N/pow(2,floor(X/14))),2)':cb=128:cr=128";
            List<string> inputs = ["-f", "lavfi", "-i", $"nullsrc=s={Width}x{Height}:r={FramesPerSecond}:d=4,{frameId}"];
            foreach (var (hz, sweep) in new[] { (431, 191), (887, 283), (1549, 397) })
            {
                const string fade = "min(1,min(t,4-t)*40)";
                string left = $"0.24*{fade}*sin(2*PI*t*({hz}+{sweep}*t))";
                string right = $"0.20*{fade}*sin(2*PI*t*({hz + 113}+{sweep}*t)+0.7)";
                inputs.AddRange(["-f", "lavfi", "-i", $"aevalsrc='{left}|{right}':s={SampleRate}:c=stereo:d=4"]);
            }
            await RunFfmpegAsync([
                .. inputs, "-filter_complex", "[1:a][2:a][3:a]amix=inputs=3:normalize=1[mix]",
                "-map", "0:v:0", "-map", "[mix]", "-map", "1:a:0", "-map", "2:a:0", "-map", "3:a:0",
                .. LosslessVideo, "-c:a", "pcm_s16le", .. TrackMetadata("title"), ReferencePath
            ]);
            reference = await DecodeAsync(ReferencePath);
            var saves = new List<Save>();
            foreach (var interval in SaveIntervals)
            {
                string path = Path.Combine(DirectoryPath, $"save-{interval.Start}-{interval.End}.mkv");
                await WriteWindowAsync(path, interval);
                saves.Add(new(interval, path));
            }
            Saves = saves.AsReadOnly();
        }
        catch
        {
            scratch.Delete(recursive: true);
            throw;
        }
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(DirectoryPath))
            scratch.Delete(recursive: true);
        return Task.CompletedTask;
    }

    private static readonly string[] LosslessVideo =
        ["-c:v", "libx264", "-preset", "ultrafast", "-qp", "0", "-bf", "0", "-g", "25", "-threads:v", "1", "-pix_fmt", "yuv420p"];

    /// <summary>Writes an independently encoded excerpt. Use MKV for PCM and MP4 for AAC.</summary>
    internal async Task WriteWindowAsync(string path, Interval interval, bool aac = false, bool keepAacPriming = false)
    {
        CheckInterval(interval);
        string video = $"trim=start_frame={interval.Start * FramesPerSecond}:end_frame={interval.End * FramesPerSecond}";
        string audio = $"atrim=start_sample={interval.Start * SampleRate}:end_sample={interval.End * SampleRate}";
        string audioClock = keepAacPriming ? "asetpts=N/SR/TB+1024" : "asetpts=N/SR/TB";
        await RunFfmpegAsync([
            "-i", ReferencePath, "-map", "0:v:0", "-map", "0:a",
            "-vf", video + ",setpts=PTS-STARTPTS", "-af", audio + "," + audioClock,
            .. LosslessVideo, .. aac ? ["-c:a", "aac", "-b:a", "192k"] : new[] { "-c:a", "pcm_s16le" },
            .. TrackMetadata(aac ? "handler_name" : "title"), path
        ]);
    }

    /// <summary>
    /// Compares a physical replay output to a continuous reference interval. Empty errors mean it matches.
    /// Checks video in decoded presentation order and every channel of all four PCM tracks without
    /// realigning, resampling, or skipping edit boundaries. The default comparison is exact.
    /// </summary>
    public async Task<IReadOnlyList<string>> CompareAsync(string path, Interval interval, Tolerance tolerance = default)
    {
        CheckInterval(interval);
        if (!double.IsFinite(tolerance.VideoMae) || tolerance.VideoMae < 0 ||
            !double.IsFinite(tolerance.PcmRms) || tolerance.PcmRms < 0 ||
            tolerance.AacTailPadding is < 0 or > 1023)
            throw new ArgumentOutOfRangeException(nameof(tolerance));

        Decoded actual = await DecodeAsync(path);
        var errors = new List<string>();
        CompareVideo(actual.Video, interval, tolerance.VideoMae, errors);
        for (int track = 0; track < TrackNames.Length; track++)
        {
            int padding = actual.AudioCodecs[track] == "aac" ? tolerance.AacTailPadding : 0;
            ComparePcm(actual.Audio[track], reference.Audio[track], TrackNames[track], interval, tolerance.PcmRms, padding, errors);
        }
        return errors;
    }

    internal async Task AssertPackedContinuityAsync(string path, string uninterrupted, long lastVideoUs)
    {
        var actual = await DecodeAsync(path);
        var expected = await DecodeAsync(uninterrupted);
        var errors = new List<string>();
        CompareVideo(actual.Video, Union, 0, errors);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        Assert.Equal(expected.Video, actual.Video);
        Assert.Equal(expected.AudioCodecs, actual.AudioCodecs);
        const int aacFrame = 1024;
        int samples = checked((int)(lastVideoUs * SampleRate / (1_000_000L * aacFrame) + 1) * aacFrame * Channels);
        for (int track = 0; track < TrackNames.Length; track++)
        {
            Assert.Equal(samples, actual.Audio[track].Length);
            Assert.True(expected.Audio[track].AsSpan(0, samples).SequenceEqual(actual.Audio[track]),
                $"{TrackNames[track]} PCM differs from the continuous source decode.");
        }
    }

    private void CompareVideo(byte[] actual, Interval interval, double tolerance, List<string> errors)
    {
        int count = interval.Duration * FramesPerSecond;
        if (actual.Length != count * FrameBytes)
        {
            errors.Add($"Video length: expected {count} frames, got {actual.Length / (double)FrameBytes}.");
            return;
        }

        for (int frame = 0; frame < count; frame++)
        {
            int sourceFrame = interval.Start * FramesPerSecond + frame;
            var expected = reference.Video.AsSpan(sourceFrame * FrameBytes, FrameBytes);
            var decoded = actual.AsSpan(frame * FrameBytes, FrameBytes);
            if (expected.SequenceEqual(decoded))
                continue;
            double mae = MeanAbsoluteError(expected, decoded);
            if (mae > tolerance)
            {
                errors.Add(FormattableString.Invariant($"Video frame {frame} (source {sourceFrame}): YUV MAE {mae:F3} exceeds {tolerance:F3}."));
                return;
            }
        }
    }

    private static double MeanAbsoluteError(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> decoded)
    {
        int error = 0;
        for (int i = 0; i < expected.Length; i++)
            error += Math.Abs(expected[i] - decoded[i]);
        return error / (double)expected.Length;
    }

    private static void ComparePcm(short[] actual, short[] reference, string track, Interval interval, double tolerance,
        int padding, List<string> errors)
    {
        int samples = interval.Duration * SampleRate;
        if (actual.Length % Channels != 0 || actual.Length / Channels < samples || actual.Length / Channels > samples + padding)
            errors.Add($"{track} PCM length: expected {samples} samples/channel (+{padding} tail maximum), got {actual.Length / (double)Channels}.");

        // Compare available samples even if lengths differ, to expose internal damage
        // independently of an AAC stream's extra decoded samples at EOF.
        int comparable = Math.Min(samples, actual.Length / Channels);
        int referenceStart = interval.Start * SampleRate;
        double worst = 0;
        int worstWindow = 0;
        int worstChannel = 0;
        // Half-window strides check the samples on both sides of each integer-second seam.
        for (int start = 0; start < comparable; start += PcmWindow / 2)
        {
            int end = Math.Min(start + PcmWindow, comparable);
            for (int channel = 0; channel < Channels; channel++)
            {
                long squaredError = 0;
                for (int sample = start; sample < end; sample++)
                {
                    long delta = actual[sample * Channels + channel] - reference[(referenceStart + sample) * Channels + channel];
                    squaredError += delta * delta;
                }
                double rms = Math.Sqrt(squaredError / (double)(end - start));
                if (rms > worst)
                    (worst, worstWindow, worstChannel) = (rms, start, channel);
            }
        }
        if (worst > tolerance)
            errors.Add(FormattableString.Invariant($"{track} PCM differs at source sample {referenceStart + worstWindow}, channel {worstChannel}: RMS {worst:F1} exceeds {tolerance:F1}."));
    }

    private static void CheckInterval(Interval interval)
    {
        if (interval.Start < Union.Start || interval.End > Union.End || interval.Start >= interval.End)
            throw new ArgumentOutOfRangeException(nameof(interval));
    }

    private sealed record Decoded(byte[] Video, short[][] Audio, string[] AudioCodecs);

    private static async Task<Decoded> DecodeAsync(string path)
    {
        using var info = JsonDocument.Parse(await RunAsync("ffprobe.exe", [
            "-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height,sample_rate,channels:stream_tags=title,handler_name",
            "-of", "json", path
        ]));
        var streams = info.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = Assert.Single(streams, stream => stream.GetProperty("codec_type").GetString() == "video");
        Assert.Equal(Width, video.GetProperty("width").GetInt32());
        Assert.Equal(Height, video.GetProperty("height").GetInt32());
        var audio = streams.Where(stream => stream.GetProperty("codec_type").GetString() == "audio").ToArray();
        Assert.Equal(TrackNames.Length, audio.Length);
        var codecs = new string[audio.Length];
        for (int track = 0; track < audio.Length; track++)
        {
            var tags = audio[track].GetProperty("tags");
            Assert.Equal(TrackNames[track], (tags.TryGetProperty("title", out var title) ? title : tags.GetProperty("handler_name")).GetString());
            Assert.Equal(SampleRate.ToString(CultureInfo.InvariantCulture), audio[track].GetProperty("sample_rate").GetString());
            Assert.Equal(Channels, audio[track].GetProperty("channels").GetInt32());
            codecs[track] = audio[track].GetProperty("codec_name").GetString()!;
        }

        // Bound each raw output. The limits exceed the fixture length, so oversized
        // candidates still fail length checks instead of being trimmed to a match.
        var decoded = Directory.CreateTempSubdirectory("quickclip-wave-b-decode-");
        try
        {
            string rawVideo = Path.Combine(decoded.FullName, "video.yuv");
            var args = new List<string> {
                "-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-frames:v", "101",
                "-pix_fmt", "yuv420p", "-threads:v", "1", "-f", "rawvideo", rawVideo
            };
            string[] rawAudio = new string[audio.Length];
            for (int track = 0; track < audio.Length; track++)
            {
                rawAudio[track] = Path.Combine(decoded.FullName, $"{track}.pcm");
                args.AddRange(["-map", $"0:a:{track}", "-t", "5", "-c:a", "pcm_s16le", "-f", "s16le", rawAudio[track]]);
            }
            await RunFfmpegAsync(args);
            var samples = new short[audio.Length][];
            for (int track = 0; track < audio.Length; track++)
            {
                byte[] pcm = await File.ReadAllBytesAsync(rawAudio[track]);
                samples[track] = new short[pcm.Length / sizeof(short)];
                Buffer.BlockCopy(pcm, 0, samples[track], 0, pcm.Length);
            }
            return new(await File.ReadAllBytesAsync(rawVideo), samples, codecs);
        }
        finally
        {
            decoded.Delete(recursive: true);
        }
    }

    internal static IEnumerable<string> TrackMetadata(string tag)
        => TrackNames.SelectMany((name, track) => new[] { $"-metadata:s:a:{track}", $"{tag}={name}" });

    internal static Task<string> RunFfmpegAsync(IEnumerable<string> args)
        => RunAsync("ffmpeg.exe", ["-hide_banner", "-nostdin", "-n", "-v", "error",
            "-filter_threads", "1", "-filter_complex_threads", "1", .. args]);

    internal static async Task<string> RunAsync(string executable, IEnumerable<string> args)
    {
        // Deps.FFmpeg can fall back to PATH. Use the same bundled directory that
        // QuickClip's build fills from the repository's pinned dependency recipe.
        string tool = Path.Combine(Deps.AppDir, "ffmpeg", executable);
        Assert.True(File.Exists(tool), $"Bundled {executable} is missing. Prepare the repository's pinned dependencies first.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (exitCode, stdout, stderr) = await Proc.RunAsync(tool, args, timeout.Token);
        Assert.True(exitCode == 0, $"{executable} exited {exitCode}: {stderr}");
        return stdout;
    }
}
