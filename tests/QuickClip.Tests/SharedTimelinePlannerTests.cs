using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class SharedTimelinePlannerTests
{
    private static ReplaySegmentCatalog.Source Source(long from, long to, long epoch = 1) =>
        new(Guid.NewGuid(), Guid.NewGuid(), from, to, epoch, epoch, 1920, 1080, null!);

    [Fact]
    public void Later_hotkey_save_reuses_old_video_and_requests_only_uncovered_tail()
    {
        var a = Source(0, 30_000_000);
        var b = Source(28_000_000, 50_000_000);
        var first = SharedTimelinePlanner.Build(20_000_000, 50_000_000, [a], 1);
        Assert.Collection(first.Reused, p =>
        {
            Assert.Equal(a.Id, p.SourceId);
            Assert.Equal(20_000_000, p.FromUs);
            Assert.Equal(30_000_000, p.ToUs);
        });
        Assert.Equal(new SharedTimelinePlanner.Range(30_000_000, 50_000_000),
            Assert.Single(first.Missing));
        Assert.Equal(new[] { a.Id, b.Id },
            SharedTimelinePlanner.Stitch(first, [a, b], 1).Select(p => p.SourceId));
    }

    [Fact]
    public void Earlier_and_later_missing_sections_stay_explicit()
    {
        var a = Source(10_000_000, 20_000_000);
        var b = Source(25_000_000, 30_000_000);
        var p = SharedTimelinePlanner.Build(0, 40_000_000, [a, b], 1);
        Assert.Equal(new[]
        {
            new SharedTimelinePlanner.Range(0, 10_000_000),
            new SharedTimelinePlanner.Range(20_000_000, 25_000_000),
            new SharedTimelinePlanner.Range(30_000_000, 40_000_000),
        }, p.Missing);
        Assert.Throws<InvalidDataException>(() =>
            SharedTimelinePlanner.Stitch(p, [a, b], 1));
    }

    [Fact]
    public void Wrong_epoch_never_leaks_into_a_new_recording()
    {
        var fromOtherEpoch = Source(0, 30_000_000, epoch: 2);
        var p = SharedTimelinePlanner.Build(10_000_000, 20_000_000,
            [fromOtherEpoch], requiredSourceId: 1);
        Assert.False(p.Complete);
        Assert.Empty(p.Reused);
        Assert.Equal(new SharedTimelinePlanner.Range(10_000_000, 20_000_000),
            Assert.Single(p.Missing));
    }

    [Fact]
    public void Overlapping_sources_are_partitioned_without_duplicate_time()
    {
        var a = Source(0, 30_000_000);
        var b = Source(10_000_000, 50_000_000);
        var c = Source(29_000_000, 60_000_000);
        var p = SharedTimelinePlanner.Build(5_000_000, 55_000_000,
            [a, b, c], 1);
        Assert.True(p.Complete);
        Assert.Equal(50_000_000, p.Reused.Sum(x => x.ToUs - x.FromUs));
        Assert.Equal(5_000_000, p.Reused[0].FromUs);
        Assert.Equal(55_000_000, p.Reused[^1].ToUs);
        for (int i = 1; i < p.Reused.Count; ++i)
            Assert.Equal(p.Reused[i - 1].ToUs, p.Reused[i].FromUs);
    }

    [Fact]
    public void Invalid_empty_intervals_fail_closed()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedTimelinePlanner.Build(-1, 10, [], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedTimelinePlanner.Build(10, 10, [], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedTimelinePlanner.Build(0, 10, [], 0));
    }
}
