using System.Diagnostics;
using System.Globalization;
using System.Text;
using QuickClip.Recording;

namespace QuickClip.Media;

/// <summary>Peak envelope of one audio stream, filled in progressively by Waveform.ExtractAsync.</summary>
public sealed class WaveformData
{
    public const int PeaksPerSecond = 400;
    private const int SampleRate = 16000;
    public const int SamplesPerPeak = SampleRate / PeaksPerSecond;
    public static int DecodeSampleRate => SampleRate;

    private volatile float[] _peaks;
    private volatile int _count;

    public WaveformData(double durationSeconds)
    {
        _peaks = new float[(int)Math.Ceiling((durationSeconds + 1) * PeaksPerSecond)];
    }

    public bool IsComplete { get; set; }

    public (float[] Peaks, int Count) Snapshot()
    {
        int n = _count;
        var p = _peaks;
        return (p, Math.Min(n, p.Length));
    }

    internal void Append(float peak)
    {
        var p = _peaks;
        if (_count >= p.Length)
        {
            var grown = new float[p.Length * 2 + PeaksPerSecond];
            Array.Copy(p, grown, p.Length);
            _peaks = p = grown;
        }
        p[_count] = peak;
        _count++;
    }
}

internal static class Waveform
{
    /// <summary>
    /// Decodes an audio stem to 16 kHz mono PCM while collecting peaks. For a
    /// shared logical clip, concat only audio slices using the same virtual
    /// timeline boundaries—never decode/re-encode the original video.
    /// </summary>
    public static async Task ExtractAsync(string file, int streamIndex, WaveformData data, Action progress, CancellationToken ct)
    {
        if (Deps.FFmpeg == null) return;
        string? filterPath = null;
        string[] args;
        if (AppProfile.IsPersonal && SharedReplayManifest.IsManifest(file))
        {
            var manifest = SharedReplayManifest.Read(file);
            string root = SharedReplayManifest.LocateRoot(file, AppSettings.Current.ClipsFolder);
            string[] sources = manifest.VerifiedPaths(root);
            var argsList = new List<string>
            {
                "-hide_banner", "-nostdin", "-v", "error", "-filter_complex_threads", "2",
            };
            var filters = new List<string>(sources.Length + 1);
            var labels = new StringBuilder();
            string? expectedTitle = null;
            int ordinal = -1;
            for (int i = 0; i < sources.Length; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var info = await MediaInfo.ProbeAsync(sources[i], ct, localOnly: true);
                if (i == 0)
                {
                    ordinal = info.Audio.FindIndex(track => track.Index == streamIndex);
                    if (ordinal < 0) throw new ExportException("This shared audio stem no longer exists.");
                    expectedTitle = info.Audio[ordinal].Title;
                }
                if (ordinal >= info.Audio.Count ||
                    !string.Equals(expectedTitle, info.Audio[ordinal].Title,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ExportException("A shared audio stem changed across recording segments.");
                argsList.AddRange(["-protocol_whitelist", "file", "-i", sources[i]]);
                var part = manifest.Slices[i];
                double from = (part.FirstUs - part.SourceFirstUs) / 1_000_000d;
                double duration = (part.LastUs - part.FirstUs) / 1_000_000d;
                string label = $"[sound{i}]";
                filters.Add($"[{i}:{info.Audio[ordinal].Index}]atrim=start={Fmt.Num(from)}:duration={Fmt.Num(duration)}," +
                    "asetpts=PTS-STARTPTS,aresample=16000,aformat=channel_layouts=mono," +
                    $"apad,atrim=duration={Fmt.Num(duration)}{label}");
                labels.Append(label);
            }
            if (sources.Length == 1)
                filters.Add("[sound0]anull[wave]");
            else
                filters.Add($"{labels}concat=n={sources.Length}:v=0:a=1[wave]");
            Directory.CreateDirectory(AppProfile.TempDirectory);
            filterPath = Path.Combine(AppProfile.TempDirectory, "waveform-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                await File.WriteAllTextAsync(filterPath, string.Join(";\n", filters), ct);
            }
            catch
            {
                try { File.Delete(filterPath); } catch { }
                throw;
            }
            argsList.AddRange(["-/filter_complex", filterPath, "-map", "[wave]",
                "-ac", "1", "-ar", WaveformData.DecodeSampleRate.ToString(CultureInfo.InvariantCulture),
                "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"]);
            args = argsList.ToArray();
        }
        else
        {
            args =
            [
                "-hide_banner", "-nostdin", "-v", "error", "-i", file,
                "-map", $"0:{streamIndex}", "-ac", "1",
                "-ar", WaveformData.DecodeSampleRate.ToString(CultureInfo.InvariantCulture),
                "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1",
            ];
        }

        try
        {
            using var p = Process.Start(Proc.StartInfo(Deps.FFmpeg, args));
            if (p == null) return;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            using var reg = ct.Register(() => Proc.KillQuietly(p));
            var drainErrors = p.StandardError.BaseStream.CopyToAsync(Stream.Null);

            var stream = p.StandardOutput.BaseStream;
            var buffer = new byte[64 * 1024];
            int carry = -1;
            int inPeak = 0;
            int peak = 0;
            long lastReport = Environment.TickCount64;

            while (true)
            {
                int read;
                try { read = await stream.ReadAsync(buffer, ct); }
                catch (OperationCanceledException) { break; }
                catch (IOException) { break; }
                if (read <= 0) break;

                int i = 0;
                if (carry >= 0)
                {
                    Accumulate((short)(carry | (buffer[0] << 8)));
                    carry = -1;
                    i = 1;
                }
                for (; i + 1 < read; i += 2)
                    Accumulate((short)(buffer[i] | (buffer[i + 1] << 8)));
                if (i < read) carry = buffer[i];

                if (Environment.TickCount64 - lastReport > 250)
                {
                    lastReport = Environment.TickCount64;
                    progress();
                }
            }

            if (!ct.IsCancellationRequested)
            {
                if (inPeak > 0) data.Append(peak / 32768f);
                await p.WaitForExitAsync(CancellationToken.None);
                await drainErrors;
                if (p.ExitCode != 0)
                    Log.Event(DiagnosticCategory.Editor, "Waveform decoding failed", DiagnosticSeverity.Error, p.ExitCode);
                data.IsComplete = true;
                progress();
            }

            void Accumulate(short sample)
            {
                int a = sample == short.MinValue ? 32767 : Math.Abs((int)sample);
                if (a > peak) peak = a;
                if (++inPeak == WaveformData.SamplesPerPeak)
                {
                    data.Append(peak / 32768f);
                    peak = 0;
                    inPeak = 0;
                }
            }
        }
        finally
        {
            if (filterPath != null)
                try { File.Delete(filterPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
