using System.Runtime.InteropServices;
using QuickClip.Recording;

namespace QuickClip.Tests;

/// <summary>Native packet-ring source-range verification without a desktop/GPU.</summary>
public sealed class NativeSharedRangeTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Frame(long timeUs, long source, int key, int clearBefore)
    {
        public long TimeUs = timeUs, Source = source;
        public int Key = key, ClearBefore = clearBefore;
    }

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_replay_ring_range(
        [In] Frame[] frames, int frameCount, int bufferSeconds,
        long fromUs, long toUs, out CaptureEngine.ReplaySpan span, [Out] int[] streamCounts);

    [Theory]
    [InlineData(100_000)]
    [InlineData(183_333)]
    public void Only_zero_origin_ranges_report_a_shortened_session_start(long firstUs)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Frame[] frames = [new(firstUs, 1, 1, 0), new(30_000_000, 1, 1, 0)];
        int[] counts = new int[4];
        Assert.Equal(2, qc_test_replay_ring_range(frames, frames.Length, 60,
            0, 30_000_000, out var span, counts));
        Assert.Equal(firstUs, span.FirstUs);
        Assert.Equal([2, 2, 2, 2], counts);
        Assert.Equal(1, qc_test_replay_ring_range(frames, frames.Length, 60,
            1, 30_000_000, out span, counts));
        Assert.Equal(firstUs, span.FirstUs);
    }

    [Theory]
    [InlineData(64_000_000, 1, 0, 1)] // eviction
    [InlineData(3_000_000, 1, 1, 1)] // clear without a change in source ID
    [InlineData(3_000_000, 2, 1, 1)] // new epoch after a clear
    [InlineData(3_000_000, 2, 0, 0)] // original epoch produced no video
    public void A_later_ring_start_cannot_prove_startup(long firstUs, long source, int clear, int earlier)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Frame[] frames = earlier != 0
            ? [new(100_000, 1, 1, 0), new(firstUs, source, 1, clear)]
            : [new(firstUs, source, 1, clear)];
        Assert.Equal(1, qc_test_replay_ring_range(frames, frames.Length, 60,
            0, firstUs + 1_000_000, out var span, new int[4]));
        Assert.Equal(firstUs, span.FirstUs);
    }

    [Fact]
    public void Native_range_includes_previous_IDR_and_all_four_audio_video_stems()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        Frame[] frames =
        [
            new(0, 123, 1, 0),
            new(1_000_000, 123, 0, 0),
            new(2_000_000, 123, 1, 0),
            new(3_000_000, 123, 0, 0),
            new(4_000_000, 123, 0, 0),
            new(5_000_000, 123, 1, 0),
        ];
        int[] counts = new int[4];
        Assert.Equal(1, qc_test_replay_ring_range(frames, frames.Length, 20,
            3_000_000, 4_000_000, out var span, counts));
        Assert.Equal(2_000_000, span.FirstUs); // previous IDR pre-roll is included
        Assert.Equal(4_000_000, span.LastUs);
        Assert.Equal(123, span.FirstSource);
        Assert.Equal(123, span.LastSource);
        Assert.Equal([3, 3, 3, 3], counts);
    }

    [Fact]
    public void Native_range_respects_exclusive_after_end_bound_and_source_clear()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        Frame[] frames =
        [
            new(0, 1, 1, 0),
            new(1_000_000, 1, 0, 0),
            new(2_000_000, 1, 1, 0),
            new(3_000_000, 2, 1, 1),
            new(4_000_000, 2, 0, 0),
            new(5_000_000, 2, 0, 0),
        ];
        int[] counts = new int[4];
        Assert.Equal(1, qc_test_replay_ring_range(frames, frames.Length, 20,
            3_500_000, 4_000_000, out var span, counts));
        Assert.Equal(3_000_000, span.FirstUs);
        Assert.Equal(4_000_000, span.LastUs);
        Assert.Equal(2, span.FirstSource);
        Assert.Equal(2, span.LastSource);
        Assert.Equal([2, 2, 2, 2], counts);
    }

    [Fact]
    public void Native_empty_or_inverted_range_cannot_become_a_source()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        Frame[] frame = [new(1_000_000, 1, 1, 0)];
        Assert.Equal(0, qc_test_replay_ring_range(frame, frame.Length, 10,
            2_000_000, 2_000_000, out _, new int[4]));
        Assert.Equal(0, qc_test_replay_ring_range(frame, frame.Length, 10,
            -1, 1_000_000, out _, new int[4]));
    }
}
