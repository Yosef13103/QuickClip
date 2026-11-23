using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal static class ReplayOverlap
{
    internal const int DefaultLimitSeconds = 600;
    internal const int MaxClips = 128;

    internal sealed record Candidate(LibraryIndex.GalleryRow Row, MediaSource Media, SharedReplayManifest Manifest)
    {
        internal string Title => Row.Details.Title ?? Path.GetFileNameWithoutExtension(Row.Path);
    }

    internal sealed record Group(Candidate[] Clips)
    {
        internal long FirstUs => Clips[0].Manifest.FirstUs;
        internal long LastUs => Clips.Max(clip => clip.Manifest.LastUs);
    }

    internal static Group[] Find(IEnumerable<Candidate> candidates)
    {
        var groups = new List<Group>();
        foreach (var session in candidates.GroupBy(clip => (clip.Manifest.Session, clip.Manifest.Epoch)))
        {
            var current = new List<Candidate>();
            long end = -1;
            foreach (var clip in Chronological(session))
            {
                if (clip.Manifest.FirstUs > end)
                {
                    if (current.Count >= 2) groups.Add(new(current.ToArray()));
                    current.Clear();
                }
                current.Add(clip);
                end = Math.Max(end, clip.Manifest.LastUs);
            }
            if (current.Count >= 2) groups.Add(new(current.ToArray()));
        }
        return groups.OrderByDescending(g => g.Clips[0].Row.Details.CapturedAt).ToArray();
    }

    internal static Group Select(IEnumerable<Candidate> selection, int limitSeconds)
    {
        var clips = Chronological(selection).ToArray();
        if (clips.Length is < 2 or > MaxClips)
            throw new InvalidDataException($"Select 2–{MaxClips} clips.");
        var first = clips[0].Manifest;
        var end = first.LastUs;
        foreach (var clip in clips.Skip(1))
        {
            var manifest = clip.Manifest;
            if (manifest.Session != first.Session || manifest.Epoch != first.Epoch || manifest.FirstUs > end)
                throw new InvalidDataException("The selected clips do not cover one continuous recording source.");
            end = Math.Max(end, manifest.LastUs);
        }
        if (end - first.FirstUs > Math.Clamp(limitSeconds, 30, 3600) * 1_000_000L)
            throw new InvalidDataException("The selected footage exceeds the combined duration limit.");
        return new(clips);
    }

    private static IOrderedEnumerable<Candidate> Chronological(IEnumerable<Candidate> clips) =>
        clips.OrderBy(clip => clip.Manifest.FirstUs).ThenByDescending(clip => clip.Manifest.LastUs)
            .ThenBy(clip => clip.Row.Details.IndexId);
}
