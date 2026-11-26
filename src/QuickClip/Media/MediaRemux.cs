using QuickClip.Gallery;

namespace QuickClip.Media;

/// <summary>
/// Lossless, full-source Matroska-to-MP4 copy. No decoding, resize, crop or
/// video/audio re-encode. Explicitly preserves named AAC tracks as MP4 handler
/// names; ordinary editor Export handles actual trims, mixes and transformations.
/// </summary>
internal static class MediaRemux
{
    internal static string[] Args(MediaInfo source, string destination)
    {
        if (Path.GetExtension(source.Path).ToLowerInvariant() != ".mkv" ||
            Path.GetExtension(destination).ToLowerInvariant() != ".mp4" ||
            source.Video is not { Codec: "h264" or "hevc" or "av1" } ||
            source.Audio.Count > 16 ||
            source.Audio.Any(a => a.Codec != "aac"))
            throw new ExportException("Fast remux requires MKV with compatible H.264/HEVC/AV1 video and AAC audio.");
        var args = new List<string>
        {
            // MediaStaging already reserves this unique output. Overwrite only
            // that staged file, never an existing user destination.
            "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
            "-protocol_whitelist", "file", "-i", source.Path,
            "-map", "0:v:0", "-map", "0:a?", "-c", "copy", "-movflags", "+faststart"
        };
        for (int i = 0; i < source.Audio.Count; i++)
        {
            string name = source.Audio[i].Title ?? source.Audio[i].DisplayName;
            if (name.Length is > 0 and <= 128 && !name.Any(char.IsControl))
                args.AddRange(["-metadata:s:a:" + i, "handler_name=" + name]);
        }
        args.Add(destination);
        return args.ToArray();
    }

    internal static (Guid Id, Task<MediaJobView> Completion) Submit(
        string source, string destination, ClipDetails? details = null)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        var media = MediaSource.Capture(source);
        return MediaJobs.Current.Submit(new MediaJobRequest(
            Path.GetFileName(source), false, [media], destination,
            async (job, ct) =>
            {
                if (Deps.FFmpeg == null || Deps.FFprobe == null)
                    throw new ExportException("FFmpeg and FFprobe are required for MP4 remuxing.");
                var original = await MediaInfo.ProbeAsync(source, ct, localOnly: true);
                MediaProcessing.CheckFreeSpace(Path.GetDirectoryName(destination)!, media.Stamp.Bytes);
                return await MediaProcessing.PublishAsync(destination, ".mp4", details,
                    async staged =>
                    {
                        var (code, _, error) = await Proc.RunAsync(Deps.FFmpeg,
                            Args(original, staged), ct);
                        if (code != 0)
                            throw new ExportException("Remux failed: " +
                                (string.IsNullOrWhiteSpace(error) ? "FFmpeg rejected the source." :
                                error.Trim()[..Math.Min(error.Trim().Length, 800)]));
                        job.Validating();
                        var result = await MediaInfo.ProbeAsync(staged, ct, localOnly: true);
                        if (original.Video?.Codec != result.Video?.Codec ||
                            result.Video?.Width != original.Video?.Width ||
                            result.Video?.Height != original.Video?.Height ||
                            result.Audio.Count != original.Audio.Count ||
                            original.Audio.Where((t, i) => t.Codec != result.Audio[i].Codec).Any() ||
                            original.Audio.Where((t, i) => t.Title != null &&
                                t.Title != result.Audio[i].Title).Any() ||
                            !double.IsFinite(result.Duration) || result.Duration <= 0 ||
                            Math.Abs(original.Duration - result.Duration) > 0.2)
                            throw new ExportException("Remux validation failed: media streams or duration changed.");
                    }, ct, trackNew: true);
            }));
    }
}
