using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class ReplayOverlapTests
{
    [Fact]
    public void Chained_and_contained_clips_share_one_union_with_no_duplicate_duration()
    {
        var session = Guid.NewGuid();
        var a = Clip(session, 1, 0, 60);
        var b = Clip(session, 1, 30, 90);
        var c = Clip(session, 1, 60, 120);
        var contained = Clip(session, 1, 42, 55);
        var group = Assert.Single(ReplayOverlap.Find([c, b, contained, a]));
        Assert.Equal(new[] { a, b, contained, c }, group.Clips);
        Assert.Equal(120_000_000, ReplayOverlap.Select(group.Clips, 120).LastUs);
        Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select(group.Clips, 119));
        Assert.Equal(120_000_000, ReplayOverlap.Select([a, c], 120).LastUs);
    }

    [Fact]
    public void A_microsecond_gap_or_session_or_epoch_change_never_connects_clips()
    {
        var session = Guid.NewGuid();
        var a = Clip(session, 1, 0, 60);
        var b = Clip(session, 1, 60, 120);
        b = b with { Manifest = b.Manifest with { FirstUs = b.Manifest.FirstUs + 1 } };
        var otherSource = Clip(session, 2, 30, 90);
        var otherSession = Clip(Guid.NewGuid(), 1, 30, 90);
        Assert.Empty(ReplayOverlap.Find([a, b, otherSource, otherSession]));
        Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select([a, b], 600));
        Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select([a, otherSource], 600));
        Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select([a, otherSession], 600));
    }

    [Fact]
    public void Dense_history_can_be_reviewed_in_subsets_with_a_bounded_selection()
    {
        var session = Guid.NewGuid();
        var clips = Enumerable.Range(0, 241).Select(second => Clip(session, 1, second, second + 60)).ToArray();
        var group = Assert.Single(ReplayOverlap.Find(clips.Reverse()));
        Assert.Equal(300_000_000, group.LastUs);
        Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select(clips, 600));
        Assert.Equal(187_000_000, ReplayOverlap.Select(clips.Take(128), 600).LastUs);
        Assert.Equal(300_000_000, ReplayOverlap.Select(clips.Skip(113), 600).LastUs);
    }

    [Fact]
    public void Selection_counts_overlap_in_distinct_sources_but_counts_shared_files_once()
    {
        var session = Guid.NewGuid();
        // 600 seconds at 60 fps and 17 AAC tracks, plus one pre-roll packet per track.
        const int sourcePackets = 600 * 60 + 17 * (600 * 48_000 / 1024 + 1);
        var a = Clip(session, 1, 0, 600);
        var b = Clip(session, 1, 300, 900);
        var first = Source(a);
        a = a with { PacketSources = [first] };
        b = b with { PacketSources = [Source(b)] };
        var error = Assert.Throws<InvalidDataException>(() => ReplayOverlap.Select([a, b], 3600));
        Assert.Equal(ReplayOverlap.SourcePacketLimitMessage, error.Message);
        Assert.Equal(sourcePackets, ReplayOverlap.Select([a, b with { PacketSources = [first] }], 3600).SourcePackets);

        ReplaySegmentCatalog.PacketSource Source(ReplayOverlap.Candidate clip) =>
            new(new(clip.Manifest.Id, session, clip.Manifest.FirstUs, clip.Manifest.LastUs, 1, 1, 96, 64, clip.Media),
                clip.Media, sourcePackets, true);
    }

    private static ReplayOverlap.Candidate Clip(Guid session, long epoch, long start, long end)
    {
        var details = new ClipDetails(DateTimeOffset.UnixEpoch, "Fixture") { IndexId = Guid.NewGuid() };
        return new(new("fixture.qclip", default, details, end - start, null), new("fixture.qclip", default),
            new(SharedReplayManifest.CurrentVersion, Guid.NewGuid(), session, epoch, details.CapturedAt, details.Game,
                start * 1_000_000, end * 1_000_000, []));
    }
}
