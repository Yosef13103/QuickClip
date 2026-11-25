using QuickClip.Views;

namespace QuickClip.Tests;

public sealed class EditorPlaybackTests
{
    [Fact]
    public void Clip_navigation_respects_gallery_order_boundaries_and_current_identity()
    {
        string[] ordered = ["newest.mp4", "middle.mp4", "oldest.mp4"];
        Assert.Equal("newest.mp4", EditorView.AdjacentClip(ordered, "MIDDLE.mp4", -1));
        Assert.Equal("oldest.mp4", EditorView.AdjacentClip(ordered, "middle.mp4", 1));
        Assert.Null(EditorView.AdjacentClip(ordered, "newest.mp4", -1));
        Assert.Null(EditorView.AdjacentClip(ordered, "oldest.mp4", 1));
        Assert.Null(EditorView.AdjacentClip(ordered, "imported.mp4", 1));
        Assert.Null(EditorView.AdjacentClip(ordered, null, -1));
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(true, 2, true)]
    [InlineData(true, 3, true)]
    [InlineData(true, 4, false)]
    [InlineData(true, 6, false)]
    [InlineData(false, 3, false)]
    public void Native_ab_loop_only_arms_inside_an_explicit_selection(bool enabled, double position, bool active)
    {
        var loop = EditorView.LoopForPosition(enabled, position, 2, 4);
        Assert.Equal(active, loop.HasValue);
        if (loop is { } range) Assert.Equal((2d, 4d), range);
    }

    [Fact]
    public void Trim_stop_is_one_shot_and_explicit_seek_rearms_it()
    {
        var stop = new EditorTrimPlayback();
        stop.Reset(4, 19);
        Assert.False(stop.ShouldPause(18.99, 19, 60, true, false, false));
        Assert.True(stop.ShouldPause(19.08, 19, 60, true, false, false));
        stop.MarkPaused();
        Assert.True(stop.PausedAtOut);
        // Playback may report a frame just before Out after the exact seek.
        Assert.False(stop.ShouldPause(18.98, 19, 60, true, false, false));
        Assert.False(stop.ShouldPause(20, 19, 60, true, false, false));
        stop.Reset(4, 19);
        Assert.False(stop.PausedAtOut);
        Assert.True(stop.ShouldPause(19, 19, 60, true, false, false));
    }

    [Theory]
    [InlineData(false, false, false, 19, 60)]
    [InlineData(true, true, false, 19, 60)]
    [InlineData(true, false, true, 19, 60)]
    [InlineData(true, false, false, 60, 60)]
    public void Trim_stop_leaves_paused_looping_seeking_and_natural_eof_alone(
        bool playing, bool looping, bool seeking, double end, double duration)
    {
        var stop = new EditorTrimPlayback();
        stop.Reset(4, end);
        Assert.False(stop.ShouldPause(end, end, duration, playing, looping, seeking));
    }

    [Theory]
    [InlineData(19)]
    [InlineData(45)]
    public void Explicit_navigation_to_or_beyond_out_does_not_arm_stop(double position)
    {
        var stop = new EditorTrimPlayback();
        stop.Reset(position, 19);
        Assert.False(stop.ShouldPause(position + 0.1, 19, 60, true, false, false));
        Assert.False(stop.PausedAtOut);
    }

    [Fact]
    public void Changing_selection_arms_new_boundary_and_near_eof_trim_remains_resumable()
    {
        var stop = new EditorTrimPlayback();
        stop.Reset(4, 19);
        stop.MarkPaused();
        stop.Reset(20, 59.98);
        Assert.True(stop.ShouldPause(59.99, 59.98, 60, true, false, false));
        stop.MarkPaused();
        Assert.True(stop.PausedAtOut);
        Assert.False(stop.ShouldPause(60, 59.98, 60, true, false, false));
    }
}
