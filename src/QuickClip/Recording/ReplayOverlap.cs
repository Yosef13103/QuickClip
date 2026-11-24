using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal static class ReplayOverlap
{
    internal const int DefaultLimitSeconds = 600;
    internal const int MaxClips = 128;
    internal const int MaxSourcePackets = 1_000_000;
    internal const string SourcePacketLimitMessage =
        "The selected clips exceed the 1,000,000 source packet limit, including overlap. Select fewer or shorter clips.";

    internal sealed record Candidate(LibraryIndex.GalleryRow Row, MediaSource Media, SharedReplayManifest Manifest)
    {
        internal string Title => Row.Details.Title ?? Path.GetFileNameWithoutExtension(Row.Path);
        internal ReplaySegmentCatalog.PacketSource[] PacketSources { get; init; } = [];
        internal bool IsStandard => !SharedReplayManifest.IsManifest(Media.Path);
    }

    internal sealed record Group(Candidate[] Clips)
    {
        internal long FirstUs => Clips[0].Manifest.FirstUs;
        internal long LastUs => Clips.Max(clip => clip.Manifest.LastUs);
        internal long SourcePackets => CountSourcePackets(Clips.SelectMany(clip => clip.PacketSources));
    }

    internal static long CountSourcePackets(IEnumerable<ReplaySegmentCatalog.PacketSource> sources) =>
        sources.DistinctBy(source => source.Source.Id).Sum(source => (long)source.PacketCount);

    internal static Group[] Find(IEnumerable<Candidate> candidates)
    {
        var groups = new List<Group>();
        foreach (var session in candidates.GroupBy(clip => (clip.Manifest.Session, clip.Manifest.Epoch, clip.IsStandard)))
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
            if (clip.IsStandard != clips[0].IsStandard ||
                manifest.Session != first.Session || manifest.Epoch != first.Epoch || manifest.FirstUs > end)
                throw new InvalidDataException("The selected clips do not cover one continuous recording source.");
            end = Math.Max(end, manifest.LastUs);
        }
        if (end - first.FirstUs > Math.Clamp(limitSeconds, 30, 3600) * 1_000_000L)
            throw new InvalidDataException("The selected footage exceeds the combined duration limit.");
        var group = new Group(clips);
        if (group.SourcePackets > MaxSourcePackets) throw new InvalidDataException(SourcePacketLimitMessage);
        return group;
    }

    private static IOrderedEnumerable<Candidate> Chronological(IEnumerable<Candidate> clips) =>
        clips.OrderBy(clip => clip.Manifest.FirstUs).ThenByDescending(clip => clip.Manifest.LastUs)
            .ThenBy(clip => clip.Row.Details.IndexId);
}
