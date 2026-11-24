using System.Globalization;
using System.Text;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>
/// Exports a virtual shared timeline to ordinary MKV/MP4. Original sources
/// remain untouched. Stream-copy only when every requested packet is already
/// one complete compatible source; multi-source/precise trim exports decode
/// and normalize video once, on demand, never during a hotkey save.
/// </summary>
internal static class SharedReplayExporter
{
    internal sealed record Plan(string[] Arguments, string? FilterGraph, bool VideoEncode,
        int Width, int Height, int AudioTracks, double Duration, string Encoder);

    private static string F(double number) =>
        number.ToString("0.######", CultureInfo.InvariantCulture);

    internal static Plan Build(SharedReplayManifest manifest, string[] paths,
        IReadOnlyList<MediaInfo> sources, string output, string encoder, string? graphFile)
    {
        manifest.Validate();
        if (paths.Length != manifest.Slices.Length || sources.Count != paths.Length ||
            sources.Count == 0 || Path.GetExtension(output).ToLowerInvariant() is not (".mp4" or ".mkv"))
            throw new ExportException("Unsupported shared clip destination or source count.");
        int audio = sources[0].Audio.Count;
        // Personal can record 16 independent endpoints plus its generated Full Mix.
        if (audio > 17 || sources.Any(s => s.Video == null || s.Audio.Count != audio))
            throw new ExportException("Shared source video or audio tracks are missing.");

        var original = sources[0];
        for (int i = 1; i < sources.Count; i++)
        {
            for (int t = 0; t < audio; t++)
                if (!string.Equals(original.Audio[t].Title, sources[i].Audio[t].Title,
                        StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(original.Audio[t].Codec, sources[i].Audio[t].Codec,
                        StringComparison.OrdinalIgnoreCase) ||
                    original.Audio[t].Channels != sources[i].Audio[t].Channels ||
                    !string.Equals(original.Audio[t].ChannelLayout, sources[i].Audio[t].ChannelLayout,
                        StringComparison.OrdinalIgnoreCase))
                    throw new ExportException("Shared source audio track identities or channel layouts changed; automatic mixing is unsafe.");
        }
        int width = sources.Max(x => x.Video!.Width);
        int height = sources.Max(x => x.Video!.Height);
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192 ||
            (long)width * height > 34_000_000)
            throw new ExportException("Unsupported shared video canvas dimensions.");
        // AAC/video streams keep their independent channels; only dimensions
        // and cadence are normalized to a common export canvas.
        width += width % 2;
        height += height % 2;
        double sourceFps = sources.Select(x => x.Video!.Fps)
            .Where(double.IsFinite).Where(x => x > 0).DefaultIfEmpty(60).Max();
        int fps = (int)Math.Clamp(Math.Round(sourceFps), 1, 240);

        // Encoder packet duration can extend a final frame just past the
        // logical hotkey endpoint. One frame of end padding is harmless, and
        // allows the most common single-source export to be true stream-copy.
        double lastFrameUs = 1_000_000d / fps;
        bool directCopy = sources.Count == 1 &&
            manifest.Slices[0].FirstUs == manifest.Slices[0].SourceFirstUs &&
            manifest.Slices[0].SourceLastUs >= manifest.Slices[0].LastUs &&
            manifest.Slices[0].SourceLastUs - manifest.Slices[0].LastUs <=
                Math.Max(50_000, lastFrameUs + 1000) &&
            (Path.GetExtension(output).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                original.Video!.Codec is "h264" or "hevc" or "av1" &&
                original.Audio.All(a => a.Codec == "aac"));
        if (!directCopy && (string.IsNullOrWhiteSpace(graphFile) || encoder.Length == 0))
            throw new ExportException("A normalized multi-source export requires an explicit encoder.");

        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y", "-v", "error",
            "-filter_threads", "2", "-filter_complex_threads", "2"
        };
        foreach (string path in paths)
            args.AddRange(["-protocol_whitelist", "file", "-i", path]);

        string? graph = null;
        if (directCopy)
            args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-c", "copy"]);
        else
        {
            var filters = new List<string>();
            var inputs = new StringBuilder();
            for (int i = 0; i < sources.Count; i++)
            {
                var part = manifest.Slices[i];
                double start = (part.FirstUs - part.SourceFirstUs) / 1_000_000d;
                double duration = (part.LastUs - part.FirstUs) / 1_000_000d;
                filters.Add($"[{i}:v:0]trim=start={F(start)}:duration={F(duration)}," +
                    $"setpts=PTS-STARTPTS,scale={width}:{height}:force_original_aspect_ratio=decrease:flags=bicubic," +
                    $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black,setsar=1,fps={fps},format=yuv420p[v{i}]");
                inputs.Append($"[v{i}]");
                for (int t = 0; t < audio; t++)
                {
                    filters.Add($"[{i}:a:{t}]atrim=start={F(start)}:duration={F(duration)}," +
                        $"asetpts=PTS-STARTPTS,aresample=48000:async=1:first_pts=0," +
                        $"apad,atrim=duration={F(duration)}[a{i}_{t}]");
                    inputs.Append($"[a{i}_{t}]");
                }
            }
            var outputLabels = new StringBuilder("[vout]");
            for (int t = 0; t < audio; t++) outputLabels.Append($"[aout{t}]");
            filters.Add($"{inputs}concat=n={sources.Count}:v=1:a={audio}{outputLabels}");
            graph = string.Join(";\n", filters) + "\n";
            // FFmpeg 9 removed -filter_complex_script. The documented -/option
            // syntax loads a graph from disk without Windows' command-line
            // length limit for long multi-segment timelines.
            args.AddRange(["-/filter_complex", graphFile!]);
            args.AddRange(["-map", "[vout]"]);
            for (int t = 0; t < audio; t++) args.AddRange(["-map", $"[aout{t}]"]);
            args.AddRange(["-c:v", encoder, "-pix_fmt", "yuv420p"]);
            if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
                args.AddRange(["-preset", "p2", "-rc", "vbr", "-cq", "20", "-b:v", "0"]);
            else if (encoder == "libx264")
                args.AddRange(["-preset", "veryfast", "-crf", "19", "-threads", "2"]);
            else args.AddRange(["-q:v", "3"]);
            if (audio > 0) args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
        }

        for (int t = 0; t < audio; t++)
        {
            string name = original.Audio[t].Title ?? original.Audio[t].DisplayName;
            if (name.Length is <= 128 && name.Length > 0 && !name.Any(char.IsControl))
                args.AddRange(["-metadata:s:a:" + t,
                    (Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                        ? "handler_name=" : "title=") + name]);
        }
        // Logical trims and stitched sources need a new frame timeline.
        args.AddRange(["-metadata", "QUICKCLIP_DISCORD_LAYOUT="]);
        args.AddRange(["-metadata", "creation_time=" +
            manifest.CapturedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)]);
        if (Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-movflags", "+faststart"]);
        args.Add(output);
        return new(args.ToArray(), graph, !directCopy,
            width, height, audio, manifest.Duration, directCopy ? "copy" : encoder);
    }

    internal static async Task<string> ExportAsync(string manifestPath, string destination,
        MediaJobContext? job, CancellationToken ct = default)
    {
        string ffmpeg = Deps.FFmpeg ??
            throw new ExportException("FFmpeg is required for shared clip export.");
        var manifestSource = MediaSource.Capture(manifestPath);
        using var manifestRead = manifestSource.OpenVerified();
        var manifest = SharedReplayManifest.Read(manifestPath);
        var originals = manifest.ResolveSources(manifestPath, AppSettings.Current);
        // Project folder copies can call the exporter outside the media-job queue.
        using var originalReads = MediaSource.HoldVerifiedReads(originals, ct);
        string[] paths = originals.Select(source => source.Path).ToArray();
        var sources = new List<MediaInfo>(paths.Length);
        foreach (string path in paths) sources.Add(await MediaInfo.ProbeAsync(path, ct, localOnly: true));
        var available = await VideoEncoders.GetAvailableAsync().WaitAsync(ct);
        string encoder = sources[0].Video?.Codec == "hevc" && available.Contains("hevc_nvenc")
            ? "hevc_nvenc" : available.Contains("h264_nvenc") ? "h264_nvenc" : "libx264";
        string directory = Path.GetDirectoryName(destination)!;
        long estimate = paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .Sum(path => new FileInfo(path).Length);
        MediaProcessing.RequireSafeDirectory(directory);
        MediaProcessing.CheckFreeSpace(directory, estimate);
        return await MediaProcessing.PublishAsync(destination, Path.GetExtension(destination), null,
            async staged =>
            {
                Directory.CreateDirectory(AppProfile.TempDirectory);
                string graphPath = Path.Combine(AppProfile.TempDirectory,
                    "shared-filter-" + Guid.NewGuid().ToString("N") + ".txt");
                try
                {
                    var plan = Build(manifest, paths, sources, staged, encoder, graphPath);
                    if (plan.FilterGraph != null)
                        await File.WriteAllTextAsync(graphPath, plan.FilterGraph, ct);
                    async Task Run()
                    {
                        var (exit, _, error) = await Proc.RunAsync(ffmpeg, plan.Arguments, ct);
                        if (exit != 0)
                            throw new ExportException("Shared clip export failed: " +
                                (string.IsNullOrWhiteSpace(error) ? "FFmpeg exited with an error." :
                                error.Trim()[..Math.Min(800, error.Trim().Length)]));
                    }
                    if (job != null) await job.EncodeAsync(encoder, async () => { await Run(); return true; }, ct);
                    else await Run();
                    job?.Validating();
                    var finished = await MediaInfo.ProbeAsync(staged, ct, localOnly: true);
                    if (finished.Video?.Width != plan.Width || finished.Video?.Height != plan.Height ||
                        finished.Audio.Count != plan.AudioTracks ||
                        Math.Abs(finished.Duration - manifest.Duration) > 0.3)
                        throw new ExportException("The exported shared clip failed timeline or stream validation.");
                }
                finally { try { File.Delete(graphPath); } catch (IOException) { } }
            }, ct);
    }
}
