using System.Runtime.InteropServices;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class ReplayRuntimeTests
{
    [Theory]
    [InlineData(10, 30)]
    [InlineData(60, 120)]
    public void Overlong_requests_use_the_configured_window_and_preserve_three_track_ranges(int buffer, int request)
    {
        int last = buffer + 12;
        TestFrame[] frames = Enumerable.Range(0, last + 1).Select(s => Frame(s, key: s % 2 == 0)).ToArray();
        var (ok, _, span, offsets, counts, memory) = Snapshot(frames, buffer, request, last * Second, 5, 11, 13, last + 1);
        Assert.True(ok);
        Assert.Equal(12 * Second, span.FirstUs);
        Assert.Equal(buffer * Second, span.LastUs - span.FirstUs);
        Assert.Equal((buffer + 2) * Second, span.AvailableUs);
        Assert.Equal(-1, span.DurationUs); // the packet fixture does not mux a file
        Assert.Equal([-1, -1, 0, buffer * Second], offsets);
        Assert.Equal([buffer + 1, buffer + 1, buffer + 1, buffer + 1], counts);
        // The ring keeps the two-second keyframe margin after the old packets are evicted.
        AssertMemory(memory, buffer + 3, buffer + 2);
    }

    [Fact]
    public void Warmup_and_keyframe_alignment_report_the_selected_picture_span()
    {
        TestFrame[] frames = Enumerable.Range(0, 7).Select(s => Frame(s, key: s % 2 == 0)).ToArray();
        var (ok, position, warmup, _, _, memory) = Snapshot(frames, 60, 30, 6 * Second + 50_000);
        Assert.True(ok);
        Assert.Equal(6 * Second, warmup.AvailableUs);
        Assert.Equal(6 * Second, position.FrameUs);
        Assert.Equal(6 * Second + 50_000, position.EventUs);
        AssertMemory(memory, 7, 6);
        var (aligned, _, span, offsets, _, _) = Snapshot(frames, 60, 3, 6 * Second, 3, 5, 7);
        Assert.True(aligned);
        Assert.Equal(4 * Second, span.FirstUs);
        Assert.Equal([-1, 0, 2 * Second], offsets);
    }

    [Fact]
    public void Retained_span_includes_audio_outside_the_saved_video_range()
    {
        var last = Frame(2);
        last.AudioOffsetUs = 3_000_000;
        var (ok, _, span, _, counts, memory) = Snapshot([Frame(0), last], 60, 60, 2 * Second);
        Assert.True(ok);
        Assert.Equal(2 * Second, span.LastUs);
        Assert.Equal([2, 1, 1, 1], counts);
        Assert.Equal(6, memory.AudioPackets);
        Assert.Equal(2 * Second, memory.VideoSpanUs);
        Assert.Equal(5 * Second, memory.RetainedSpanUs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resume_after_a_gap_preserves_only_anchors_still_in_the_snapshot(bool clear)
    {
        TestFrame[] frames = [Frame(0), Frame(1, key: false), Frame(2), Frame(32, source: 2, clear: clear), Frame(33, key: false, source: 2)];
        var (ok, position, span, offsets, _, memory) = Snapshot(frames, 60, 60, 33 * Second + 100_000, 3, 4, 5);
        Assert.True(ok);
        Assert.Equal(5, position.Sequence);
        Assert.Equal(2, position.Source);
        Assert.Equal(clear ? 2 : 1, span.FirstSource);
        Assert.Equal(2, span.LastSource);
        Assert.Equal(clear ? -1 : 2 * Second, offsets[0]);
        Assert.Equal(clear ? 0 : 32 * Second, offsets[1]);
        Assert.Equal(clear ? Second : 33 * Second, offsets[2]);
        AssertMemory(memory, clear ? 2 : 5, clear ? 1 : 33);
        var (shortOk, _, shortSpan, _, _, _) = Snapshot(frames, 60, 15, 33 * Second + 100_000);
        Assert.True(shortOk);
        Assert.Equal(32 * Second, shortSpan.FirstUs);
        var (staleOk, stale, _, _, _, _) = Snapshot(frames, 60, 15, 55 * Second);
        Assert.False(staleOk);
        Assert.Equal(0, stale.Sequence);
    }

    [Fact]
    public void Encoder_transfer_and_concurrent_snapshots_preserve_packet_ownership_through_eviction_and_clear()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, qc_test_replay_packet_ownership());
    }

    [Fact]
    public void Stopping_the_engine_releases_replay_payload_even_when_a_worker_still_owns_shared_state()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, qc_test_stopped_replay_ownership());
    }

    [Fact]
    public void Audio_pushed_without_video_stays_bounded_by_the_replay_window()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, qc_test_audio_only_ring_bound());
    }

    [Fact]
    public void Audio_stays_bounded_when_video_stalls_after_initial_frames()
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        Assert.Equal(1, qc_test_stalled_video_audio_bound());
    }

    private static void AssertMemory(CaptureEngine.ReplayMemoryStats memory, int frames, int seconds)
    {
        Assert.Equal(100L * frames, memory.VideoPayloadBytes);
        Assert.Equal(6L * frames, memory.AudioPayloadBytes);
        Assert.Equal(frames, memory.VideoPackets);
        Assert.Equal(3L * frames, memory.AudioPackets);
        Assert.Equal(4L * frames, memory.SideDataBytes);
        Assert.Equal((106L + 4 * 64) * frames, memory.ReferencedBufferBytes); // FFmpeg's 64-byte input padding per packet.
        Assert.Equal(seconds * Second, memory.RetainedSpanUs);
        Assert.Equal(seconds * Second, memory.VideoSpanUs);
    }

    [Fact]
    public void Repeated_marker_presses_are_bounded_and_expire_by_frame_identity()
    {
        var buffer = new ReplayMarkers();
        var session = Guid.NewGuid();
        var position = new CaptureEngine.ReplayPosition { Sequence = 10, FirstSequence = 1, Source = 2, EventUs = 125, FrameUs = 100 };
        for (int i = 0; i < ReplayMarkers.Capacity + 2; i++) Assert.NotNull(buffer.Add(position, session, "Game", "Window", $" {i} "));
        var retained = buffer.Snapshot(position, session);
        Assert.Equal(ReplayMarkers.Capacity, retained.Length);
        Assert.Equal("2", retained[0].Marker.Label);
        Assert.Equal(TimeSpan.FromTicks(1250), retained[0].Marker.EventTime);
        Assert.Equal(ReplayMarkers.Capacity, retained.Select(x => x.Marker.Id).Distinct().Count());
        position.FirstSequence = 11;
        Assert.Empty(buffer.Snapshot(position, session));
    }

    [Fact]
    public void Successful_save_is_only_visible_in_later_overlapping_replay_windows()
    {
        var markers = new ReplayMarkers();
        var session = Guid.NewGuid();
        var atFirstSave = new CaptureEngine.ReplayPosition
        {
            Session = 7, Sequence = 100, FirstSequence = 41, Source = 1,
            EventUs = 60_000_000, FrameUs = 60_000_000,
        };
        Assert.Empty(markers.Snapshot(atFirstSave, session)); // the first clip contains no self-marker
        Assert.NotNull(markers.AddSavedClip(atFirstSave, atFirstSave, session, "Terraria", "Entire display"));
        var atSecondSave = atFirstSave;
        atSecondSave.Sequence = 132;
        atSecondSave.FirstSequence = 72;
        atSecondSave.EventUs = 92_000_000;
        atSecondSave.FrameUs = 92_000_000;
        var candidate = Assert.Single(markers.Snapshot(atSecondSave, session));
        Assert.Equal("Clip saved", candidate.Marker.Label);
        Assert.Equal(100, candidate.Sequence);
        var anchors = new[] { new CaptureEngine.ReplayAnchor { Sequence = 100, OffsetUs = 28_000_000 } };
        Assert.Equal(TimeSpan.FromSeconds(28), Assert.Single(ReplayMarkers.Match([candidate], anchors, TimeSpan.FromSeconds(60))).Offset);

        // A new recording graph or an expired replay frame cannot inherit a prior save.
        var nextSession = atSecondSave;
        nextSession.Session++;
        Assert.Null(markers.AddSavedClip(atFirstSave, nextSession, session, "Terraria", "Entire display"));
        nextSession.Session = atFirstSave.Session;
        nextSession.FirstSequence = 101;
        Assert.Null(markers.AddSavedClip(atFirstSave, nextSession, session, "Terraria", "Entire display"));
        Assert.Empty(markers.Snapshot(nextSession, session));
    }

    [Fact]
    public void Receipts_accept_only_matched_offsets_inside_the_finalized_track()
    {
        var buffer = new ReplayMarkers();
        var session = Guid.NewGuid();
        for (int i = 1; i <= 4; i++)
            buffer.Add(new CaptureEngine.ReplayPosition { Sequence = i, FirstSequence = 1 }, session, "Game", "Window", null);
        var candidates = buffer.Snapshot(default, session);
        CaptureEngine.ReplayAnchor[] anchors =
        [
            new() { Sequence = 1, OffsetUs = -1 },
            new() { Sequence = 2, OffsetUs = 0 },
            new() { Sequence = 3, OffsetUs = 250_000 },
            new() { Sequence = 4, OffsetUs = Second },
        ];
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMilliseconds(250)], ReplayMarkers.Match(candidates, anchors, TimeSpan.FromSeconds(1)).Select(m => m.Offset));
        Assert.Empty(buffer.Snapshot(default, Guid.NewGuid()));
    }

    [Fact]
    public async Task Cancelled_replay_requests_never_start_a_save()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Recorder.Instance.SaveReplayAsync(15, cancellation.Token));
    }

    [Fact]
    public async Task Save_gate_rejects_overlap_and_releases_after_cancellation()
    {
        var gate = new ReplaySaveGate();
        var first = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int?> running = gate.RunAsync(() => first.Task, CancellationToken.None);
        bool busy = false;
        Assert.Null(await gate.RunAsync<int>(() => throw new InvalidOperationException("Overlapping save ran"),
            CancellationToken.None, () => busy = true));
        Assert.True(busy);
        first.SetCanceled();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(42, await gate.RunAsync(() => Task.FromResult<int?>(42), CancellationToken.None));
    }

    [Fact]
    public async Task Save_preparation_runs_off_the_request_thread_and_busy_bursts_are_acknowledged()
    {
        var gate = new ReplaySaveGate();
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int requestThread = Environment.CurrentManagedThreadId;
        Task<int?> request = gate.RunAsync<int>(() =>
        {
            entered.SetResult(Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult<int?>(42);
        }, CancellationToken.None);

        try
        {
            Assert.False(request.IsCompleted);
            Assert.NotEqual(requestThread, await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            int busy = 0;
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
                Assert.Null(await gate.RunAsync<int>(() => throw new InvalidOperationException("Overlapping save ran"),
                    CancellationToken.None, () => Interlocked.Increment(ref busy))))));
            Assert.Equal(16, busy);
        }
        finally { release.Set(); }

        Assert.Equal(42, await request);
    }

    private const long Second = 1_000_000;
    private static TestFrame Frame(int seconds, bool key = true, long source = 1, bool clear = false) =>
        new() { TimeUs = seconds * Second, Source = source, Key = key ? 1 : 0, ClearBefore = clear ? 1 : 0 };

    private static (bool Ok, CaptureEngine.ReplayPosition Position, CaptureEngine.ReplaySpan Span, long[] Offsets, int[] Counts,
        CaptureEngine.ReplayMemoryStats Memory)
        Snapshot(TestFrame[] frames, int buffer, int request, long requestUs, params long[] sequences)
    {
        Assert.True(CaptureEngine.IsAvailable);
        CaptureEngine.Initialize();
        var anchors = sequences.Select(s => new CaptureEngine.ReplayAnchor { Sequence = s, OffsetUs = -1 }).ToArray();
        var counts = new int[4];
        bool ok = qc_test_replay_ring(frames, frames.Length, buffer, request, requestUs, out var position, out var span,
            anchors, anchors.Length, counts, out var memory) != 0;
        return (ok, position, span, anchors.Select(a => a.OffsetUs).ToArray(), counts, memory);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestFrame
    {
        public long TimeUs, Source;
        public int Key, ClearBefore, AudioOffsetUs;
    }

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_replay_ring([In] TestFrame[] frames, int frameCount, int bufferSeconds,
        int requestedSeconds, long requestUs, out CaptureEngine.ReplayPosition position, out CaptureEngine.ReplaySpan span,
        [In, Out] CaptureEngine.ReplayAnchor[] anchors, int anchorCount, [Out] int[] streamCounts,
        out CaptureEngine.ReplayMemoryStats memory);

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_replay_packet_ownership();

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_stopped_replay_ownership();

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_audio_only_ring_bound();

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_stalled_video_audio_bound();
}
