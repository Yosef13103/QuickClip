using System.Runtime.InteropServices;
using QuickClip.Recording.Obs;

namespace QuickClip.Tests;

/// <summary>
/// Exact game-target admission for the libobs host: mocked windows/processes for every refusal and revocation, and a
/// generated hidden window of this test process for the real Win32 probe. Nothing is captured and no module is loaded.
/// </summary>
public sealed class ObsGameTargetTests
{
    private const uint Game = 4242, Host = 9001;
    private static readonly WindowIncarnation Incarnation = new(77, 1_000_500, 0xC0DE);
    private static readonly ObsGameTarget Target = new(0x1234, Game, 1_000_000, Incarnation);

    private sealed class FakeProbe : IWindowTargetProbe
    {
        public readonly Dictionary<uint, long> Processes = new() { [Game] = Target.ProcessCreated };
        public readonly Dictionary<long, (uint Pid, WindowIncarnation Window)> Windows = new() { [Target.Hwnd] = (Game, Incarnation) };
        public Action? AfterWindowRead;

        public bool TryGetWindow(long hwnd, out uint pid, out WindowIncarnation incarnation)
        {
            bool found = Windows.TryGetValue(hwnd, out var window);
            (pid, incarnation) = found ? window : default;
            AfterWindowRead?.Invoke();
            return found;
        }

        public long ProcessCreated(uint pid) => Processes.GetValueOrDefault(pid);
    }

    [Fact]
    public void The_exact_live_window_of_the_same_process_lifetime_is_admitted()
    {
        Assert.Equal(TargetVerdict.Admitted, ObsTargetAdmission.Evaluate(Target, new FakeProbe(), Host));
    }

    [Theory]
    [InlineData(0L, Game, 1_000_000L, 77u, 1_000_500L, 0xC0DE)]
    [InlineData(0x1234L, 0u, 1_000_000L, 77u, 1_000_500L, 0xC0DE)]
    [InlineData(0x1234L, 4u, 1_000_000L, 77u, 1_000_500L, 0xC0DE)]
    [InlineData(0x1234L, Game, 0L, 77u, 1_000_500L, 0xC0DE)]
    [InlineData(0x1234L, Game, 1_000_000L, 0u, 1_000_500L, 0xC0DE)]
    [InlineData(0x1234L, Game, 1_000_000L, 77u, 0L, 0xC0DE)]
    [InlineData(0x1234L, Game, 1_000_000L, 77u, 1_000_500L, 0)]
    public void An_incomplete_identity_is_ambiguous_and_never_resolved(long hwnd, uint pid, long created, uint tid, long threadCreated, int atom)
    {
        var target = new ObsGameTarget(hwnd, pid, created, new WindowIncarnation(tid, threadCreated, (ushort)atom));
        Assert.Equal(TargetVerdict.Ambiguous, ObsTargetAdmission.Evaluate(target, new FakeProbe(), Host));
    }

    [Fact]
    public void The_evaluating_process_itself_is_forbidden()
    {
        Assert.Equal(TargetVerdict.Forbidden, ObsTargetAdmission.Evaluate(Target, new FakeProbe(), Game));
    }

    [Fact]
    public void Exited_process_reused_pid_and_reused_or_moved_hwnd_are_refused()
    {
        var probe = new FakeProbe();
        probe.Processes.Remove(Game);
        Assert.Equal(TargetVerdict.ProcessGone, ObsTargetAdmission.Evaluate(Target, probe, Host));

        probe.Processes[Game] = Target.ProcessCreated + 1; // A new process was given the same PID.
        Assert.Equal(TargetVerdict.ProcessReused, ObsTargetAdmission.Evaluate(Target, probe, Host));

        probe = new FakeProbe();
        probe.Windows.Remove(Target.Hwnd);
        Assert.Equal(TargetVerdict.NoWindow, ObsTargetAdmission.Evaluate(Target, probe, Host));

        probe.Windows[Target.Hwnd] = (Game + 1, Incarnation); // The HWND value now belongs to another process.
        Assert.Equal(TargetVerdict.WindowMoved, ObsTargetAdmission.Evaluate(Target, probe, Host));

        probe.Windows[Target.Hwnd] = (Game, Incarnation with { ThreadId = 78 });
        Assert.Equal(TargetVerdict.WindowReused, ObsTargetAdmission.Evaluate(Target, probe, Host));
        probe.Windows[Target.Hwnd] = (Game, Incarnation with { ThreadCreated = 1_000_501 });
        Assert.Equal(TargetVerdict.WindowReused, ObsTargetAdmission.Evaluate(Target, probe, Host));
        probe.Windows[Target.Hwnd] = (Game, Incarnation with { ClassAtom = 0xC0DF });
        Assert.Equal(TargetVerdict.WindowReused, ObsTargetAdmission.Evaluate(Target, probe, Host));
    }

    [Fact]
    public void A_pid_reused_while_the_window_was_read_is_refused()
    {
        var probe = new FakeProbe();
        probe.AfterWindowRead = () => probe.Processes[Game] = Target.ProcessCreated + 5;
        Assert.Equal(TargetVerdict.ProcessReused, ObsTargetAdmission.Evaluate(Target, probe, Host));
        probe = new FakeProbe();
        probe.AfterWindowRead = () => probe.Processes.Remove(Game);
        Assert.Equal(TargetVerdict.ProcessGone, ObsTargetAdmission.Evaluate(Target, probe, Host));
    }


    private const string HeldReply = "source=none capture-module=blocked";

    private sealed class FakeWatch : IWindowWatch
    {
        public bool Ended { get; set; }
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeWatcher : IWindowLifetimeWatcher
    {
        public readonly List<FakeWatch> Watches = [];
        public bool Refuse;
        public Action? OnWatch;

        public IWindowWatch? Watch(in ObsGameTarget target)
        {
            if (Refuse) return null;
            var watch = new FakeWatch();
            Watches.Add(watch);
            OnWatch?.Invoke();
            return watch;
        }
    }

    /// <summary>Lines that arrive at fixed times on a fake clock; a read waits until the next one or its timeout.</summary>
    private sealed class TimedInput(params (long At, string? Line)[] script) : IHostLineSource
    {
        private int _next;
        public long Now;
        public Action? OnRead;

        public bool TryRead(int timeoutMs, out string? line)
        {
            line = null;
            if (_next < script.Length && script[_next].At <= Now + timeoutMs)
            {
                Now = Math.Max(Now, script[_next].At);
                line = script[_next++].Line;
                OnRead?.Invoke();
                return true;
            }
            Now += timeoutMs;
            OnRead?.Invoke();
            return false;
        }
    }

    private static ObsGameTarget Other => new(0x5678, Game + 1, 2_000_000, Incarnation with { ThreadId = 90 });

    private static FakeProbe ProbeWithOther()
    {
        var probe = new FakeProbe();
        probe.Processes[Game + 1] = 2_000_000;
        probe.Windows[0x5678] = (Game + 1, Incarnation with { ThreadId = 90 });
        return probe;
    }

    [Fact]
    public void The_command_round_trips_with_its_sequence_and_anything_else_is_malformed()
    {
        string line = Target.ToCommand(7);
        Assert.Equal("target seq=7 hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374", line);
        Assert.True(ObsGameTarget.TryParse(line, out long seq, out ObsGameTarget parsed));
        Assert.Equal((7L, Target), (seq, parsed));

        const string rest = "hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374";
        string[] malformed =
        [
            "target",
            "target " + rest,
            "target seq=0 " + rest,
            "target seq=-1 " + rest,
            "target seq=9223372036854775808 " + rest,
            "target " + rest + " seq=7",
            "target seq=7 hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500",
            line + " atom=1",
            "target seq=7 pid=4242 hwnd=4660 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target seq=7 hwnd=0x1234 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target seq=7 hwnd=-1 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target seq=7 hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=65536",
            "target seq=7 hwnd=4660 pid=4294967296 process-created=1000000 tid=77 thread-created=1000500 atom=1",
            "target  seq=7 " + rest,
            "target seq=7 hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=4937x",
        ];
        foreach (string bad in malformed) Assert.False(ObsGameTarget.TryParse(bad, out _, out _), bad);
    }

    [Fact]
    public void Disabled_control_refuses_every_target_and_ignores_other_lines()
    {
        var watcher = new FakeWatcher();
        var control = new ObsTargetControl(enabled: false, new FakeProbe(), watcher, Host);
        Assert.Equal("target-refused seq=0 disabled", control.Handle(Target.ToCommand(1)));
        Assert.Equal("target-refused seq=0 disabled", control.Handle("target"));
        Assert.Equal("target-refused seq=0 disabled", control.Handle("untarget seq=1"));
        Assert.Null(control.Held);
        Assert.Null(control.Handle("targets"));
        Assert.Null(control.Handle("untargeted"));
        Assert.Null(control.Handle("noise"));
        Assert.Null(control.Poll());
        Assert.Null(control.Stop(endOfInput: false));
        Assert.Empty(watcher.Watches);
    }

    [Fact]
    public void Control_holds_one_correlated_target_refuses_a_second_and_releases_only_the_held_sequence()
    {
        var watcher = new FakeWatcher();
        var control = new ObsTargetControl(enabled: true, ProbeWithOther(), watcher, Host);

        Assert.Equal("target-refused seq=0 malformed", control.Handle(ObsTargetControl.Release));
        Assert.Equal("target-refused seq=0 malformed", control.Handle("untarget seq=0"));
        Assert.Equal("target-refused seq=1 none-held", control.Handle("untarget seq=1"));
        Assert.Equal("target-refused seq=0 malformed", control.Handle("target hwnd=1"));
        Assert.Equal("target-refused seq=1 process-reused", control.Handle((Target with { ProcessCreated = 999 }).ToCommand(1)));
        Assert.Null(control.Held);
        Assert.Empty(watcher.Watches);

        Assert.Equal("target-held seq=2 " + HeldReply, control.Handle(Target.ToCommand(2)));
        Assert.Equal(Target, control.Held);
        Assert.Equal("target-refused seq=3 already-held", control.Handle(Other.ToCommand(3)));
        Assert.Equal("target-refused seq=4 already-held", control.Handle(Target.ToCommand(4)));
        Assert.Null(control.Poll());
        Assert.Equal("target-refused seq=3 stale", control.Handle("untarget seq=3"));
        Assert.Equal(Target, control.Held);

        Assert.Equal("target-released seq=2 owner", control.Handle("untarget seq=2"));
        Assert.Null(control.Held);
        Assert.True(watcher.Watches[0].Disposed);
        Assert.Equal("target-held seq=5 " + HeldReply, control.Handle(Other.ToCommand(5)));
        Assert.Equal("target-released seq=5 stop", control.Stop(endOfInput: false));
        Assert.True(watcher.Watches[1].Disposed);
        Assert.Equal("target-held seq=6 " + HeldReply, control.Handle(Other.ToCommand(6)));
        Assert.Equal("target-released seq=6 end-of-input", control.Stop(endOfInput: true));
        Assert.True(watcher.Watches[2].Disposed);
    }

    [Fact]
    public void Replayed_or_out_of_order_requests_are_stale_and_never_admitted()
    {
        var watcher = new FakeWatcher();
        var control = new ObsTargetControl(enabled: true, new FakeProbe(), watcher, Host);
        Assert.Equal("target-held seq=5 " + HeldReply, control.Handle(Target.ToCommand(5)));
        Assert.Equal("target-released seq=5 owner", control.Handle("untarget seq=5"));
        Assert.Equal("target-refused seq=5 stale", control.Handle(Target.ToCommand(5)));
        Assert.Equal("target-refused seq=3 stale", control.Handle(Target.ToCommand(3)));
        Assert.Null(control.Held);
        Assert.Single(watcher.Watches);
        Assert.Equal("target-held seq=6 " + HeldReply, control.Handle(Target.ToCommand(6)));
    }

    [Theory]
    [InlineData("exit", "process-gone")]
    [InlineData("pid-reuse", "process-reused")]
    [InlineData("destroy", "no-window")]
    [InlineData("hwnd-reuse", "window-reused")]
    [InlineData("hwnd-moved", "window-moved")]
    [InlineData("destroy-event", "window-destroyed")] // Every probed field still matches: an identical-tuple reuse.
    public void A_held_target_is_revoked_and_discarded_when_its_lifetime_ends(string change, string expected)
    {
        var probe = new FakeProbe();
        var watcher = new FakeWatcher();
        var control = new ObsTargetControl(enabled: true, probe, watcher, Host);
        Assert.Equal("target-held seq=1 " + HeldReply, control.Handle(Target.ToCommand(1)));
        switch (change)
        {
            case "exit": probe.Processes.Remove(Game); probe.Windows.Remove(Target.Hwnd); break;
            case "pid-reuse": probe.Processes[Game] = Target.ProcessCreated + 1; break;
            case "destroy": probe.Windows.Remove(Target.Hwnd); break;
            case "hwnd-reuse": probe.Windows[Target.Hwnd] = (Game, Incarnation with { ThreadCreated = 1_000_900 }); break;
            case "hwnd-moved": probe.Windows[Target.Hwnd] = (Game + 7, Incarnation); break;
            case "destroy-event": watcher.Watches[0].Ended = true; break;
        }
        Assert.Equal("target-revoked seq=1 " + expected, control.Poll());
        Assert.Null(control.Held);
        Assert.True(watcher.Watches[0].Disposed);
        Assert.Null(control.Poll());
        Assert.Null(control.Stop(endOfInput: false));
        Assert.Equal("target-refused seq=1 none-held", control.Handle("untarget seq=1"));
        // The same identity is never held again, even once every probed field matches again.
        probe.Processes[Game] = Target.ProcessCreated;
        probe.Windows[Target.Hwnd] = (Game, Incarnation);
        Assert.Equal("target-refused seq=2 discarded", control.Handle(Target.ToCommand(2)));
        Assert.Single(watcher.Watches);
    }

    [Fact]
    public void A_target_whose_destroy_cannot_be_watched_or_that_ends_while_the_watch_starts_is_refused()
    {
        var probe = new FakeProbe();
        var watcher = new FakeWatcher { Refuse = true };
        var control = new ObsTargetControl(enabled: true, probe, watcher, Host);
        Assert.Equal("target-refused seq=1 unwatched", control.Handle(Target.ToCommand(1)));

        watcher.Refuse = false;
        watcher.OnWatch = () => probe.Windows.Remove(Target.Hwnd);
        Assert.Equal("target-refused seq=2 no-window", control.Handle(Target.ToCommand(2)));
        Assert.True(watcher.Watches[0].Disposed);

        probe.Windows[Target.Hwnd] = (Game, Incarnation);
        watcher.OnWatch = () => watcher.Watches[^1].Ended = true;
        Assert.Equal("target-refused seq=3 no-window", control.Handle(Target.ToCommand(3)));
        Assert.True(watcher.Watches[1].Disposed);
        Assert.Null(control.Held);

        watcher.OnWatch = null;
        Assert.Equal("target-held seq=4 " + HeldReply, control.Handle(Target.ToCommand(4)));
    }

    [Fact]
    public void A_continuous_command_stream_cannot_postpone_revocation()
    {
        var watcher = new FakeWatcher();
        var control = new ObsTargetControl(enabled: true, new FakeProbe(), watcher, Host);
        // A command every 10 ms for 2 s: a read never times out, which starved the previous idle-only poll.
        var script = new List<(long, string?)> { (0, Target.ToCommand(1)) };
        for (int t = 10; t < 2000; t += 10) script.Add((t, "untarget seq=99"));
        var input = new TimedInput([.. script, (2000, null)]);
        input.OnRead = () =>
        {
            if (input.Now >= 300 && watcher.Watches.Count > 0) watcher.Watches[0].Ended = true;
        };
        var emitted = new List<(long At, string Line)>();
        bool endOfInput = ObsTargetLoop.Run(control, input, line => emitted.Add((input.Now, line)), () => input.Now);

        Assert.True(endOfInput);
        Assert.Equal("target-held seq=1 " + HeldReply, emitted[0].Line);
        (long at, string revoked) = Assert.Single(emitted, e => e.Line.StartsWith("target-revoked", StringComparison.Ordinal));
        Assert.Equal("target-revoked seq=1 window-destroyed", revoked);
        Assert.InRange(at, 300, 300 + ObsTargetLoop.PollIntervalMs + 10);
        Assert.DoesNotContain(emitted, e => e.Line.StartsWith("target-released", StringComparison.Ordinal));
        Assert.Equal(199, emitted.Count(e => e.Line == "target-refused seq=99 none-held" || e.Line == "target-refused seq=99 stale"));
    }

    [Fact]
    public void The_loop_polls_while_idle_and_releases_on_stop_or_end_of_input()
    {
        var probe = new FakeProbe();
        var control = new ObsTargetControl(enabled: true, probe, new FakeWatcher(), Host);
        var input = new TimedInput((0, Target.ToCommand(1)), (1000, "stop"));
        var emitted = new List<string>();
        Assert.False(ObsTargetLoop.Run(control, input, emitted.Add, () => input.Now));
        Assert.Equal(["target-held seq=1 " + HeldReply, "target-released seq=1 stop"], emitted);

        control = new ObsTargetControl(enabled: true, probe, new FakeWatcher(), Host);
        input = new TimedInput((0, Target.ToCommand(1)), (5000, null));
        input.OnRead = () => { if (input.Now >= 600) probe.Windows.Remove(Target.Hwnd); };
        emitted.Clear();
        Assert.True(ObsTargetLoop.Run(control, input, emitted.Add, () => input.Now));
        Assert.Equal(["target-held seq=1 " + HeldReply, "target-revoked seq=1 no-window"], emitted);
    }

    [Fact]
    public void Owner_counts_a_target_as_held_only_after_the_correlated_acceptance()
    {
        var probe = new FakeProbe();
        var owner = new ObsTargetOwner(() => 0);
        Assert.Null(owner.Release());
        Assert.Equal(Target.ToCommand(1), owner.Request(Target, probe, Host, out string reason));
        Assert.Equal("pending", reason);
        Assert.Equal(OwnerTargetState.Pending, owner.State);
        Assert.False(owner.HostHolds(out _));
        Assert.Null(owner.Request(Target, probe, Host, out reason));
        Assert.Equal("busy", reason);
        Assert.Null(owner.Release());

        Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.True(owner.HostHolds(out ObsGameTarget held));
        Assert.Equal(Target, held);
        Assert.Equal("untarget seq=1", owner.Release());
        Assert.Equal(OwnerTargetState.Releasing, owner.State);
        Assert.False(owner.HostHolds(out _));
        Assert.True(owner.OnReply("target-released seq=1 owner"));
        Assert.Equal(OwnerTargetState.Idle, owner.State);

        Assert.Equal(Target.ToCommand(2), owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-refused seq=2 unwatched"));
        Assert.Equal((OwnerTargetState.Idle, "unwatched"), (owner.State, owner.Reason));

        // Local refusal sends nothing and consumes no sequence number.
        Assert.Null(owner.Request(Target, probe, Game, out reason));
        Assert.Equal("forbidden", reason);
        Assert.Equal(OwnerTargetState.Idle, owner.State);
        Assert.Equal(Target.ToCommand(3), owner.Request(Target, probe, Host, out _));
    }

    [Theory]
    [InlineData("target-held seq=2 source=none capture-module=blocked")]
    [InlineData("target-held seq=0 source=none capture-module=blocked")]
    [InlineData("target-held seq=1 source=window-capture")]
    [InlineData("target-held")]
    [InlineData("target-held seq=x source=none capture-module=blocked")]
    [InlineData("target-refused seq=1 already-held")]
    [InlineData("target-refused seq=1 stale")]
    [InlineData("target-refused seq=1 something-new")]
    [InlineData("target-refused seq=0 malformed")]
    [InlineData("target-revoked seq=1 no-window")]
    [InlineData("target-released seq=1 owner")]
    public void Owner_faults_on_any_reply_that_does_not_answer_its_pending_request(string reply)
    {
        var probe = new FakeProbe();
        var owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.False(owner.OnReply(reply));
        Assert.Equal(OwnerTargetState.Faulted, owner.State);
        Assert.False(owner.HostHolds(out _));
        // Terminal: a later valid-looking acceptance does not resurrect it and nothing more is requested.
        Assert.False(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.False(owner.HostHolds(out _));
        Assert.Null(owner.Request(Target, probe, Host, out string reason));
        Assert.Equal("closed", reason);
        Assert.Null(owner.Release());
    }

    [Fact]
    public void Owner_faults_on_stale_duplicate_or_unsolicited_replies_after_settling()
    {
        var probe = new FakeProbe();
        var owner = new ObsTargetOwner(() => 0);
        Assert.False(owner.OnReply("target-revoked seq=1 no-window"));
        Assert.Equal((OwnerTargetState.Faulted, "unsolicited"), (owner.State, owner.Reason));

        owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-refused seq=1 no-window"));
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.False(owner.OnReply("target-refused seq=1 no-window")); // A late duplicate of the previous refusal.
        Assert.Equal(OwnerTargetState.Faulted, owner.State);

        owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.False(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.Equal(OwnerTargetState.Faulted, owner.State);

        owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.False(owner.OnReply("target-released seq=1 stop")); // The owner never asked the host to stop.
        Assert.Equal(OwnerTargetState.Faulted, owner.State);
    }

    [Fact]
    public void Owner_discards_a_revoked_target_including_one_revoked_while_it_was_being_released()
    {
        FakeProbe probe = ProbeWithOther();
        var owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.True(owner.OnReply("target-revoked seq=1 window-destroyed"));
        Assert.Equal((OwnerTargetState.Idle, "window-destroyed"), (owner.State, owner.Reason));
        Assert.Null(owner.Request(Target, probe, Host, out string reason));
        Assert.Equal("discarded", reason);

        Assert.Equal(Other.ToCommand(2), owner.Request(Other, probe, Host, out _));
        Assert.True(owner.OnReply("target-held seq=2 " + HeldReply));
        Assert.Equal("untarget seq=2", owner.Release());
        Assert.True(owner.OnReply("target-revoked seq=2 process-gone"));
        Assert.Equal(OwnerTargetState.Releasing, owner.State);
        Assert.False(owner.HostHolds(out _));
        Assert.True(owner.OnReply("target-refused seq=2 none-held"));
        Assert.Equal((OwnerTargetState.Idle, "process-gone"), (owner.State, owner.Reason));
        Assert.Null(owner.Request(Other, probe, Host, out reason));
        Assert.Equal("discarded", reason);
    }

    [Fact]
    public void Owner_fails_closed_on_timeout_exit_and_stop()
    {
        var probe = new FakeProbe();
        long now = 0;
        var owner = new ObsTargetOwner(() => now, replyTimeoutMs: 2000);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        now = 1999;
        Assert.False(owner.Expire());
        now = 2000;
        Assert.True(owner.Expire());
        Assert.Equal((OwnerTargetState.Faulted, "timeout"), (owner.State, owner.Reason));
        Assert.False(owner.OnReply("target-held seq=1 " + HeldReply));

        now = 0;
        owner = new ObsTargetOwner(() => now, replyTimeoutMs: 2000);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
        Assert.NotNull(owner.Release());
        Assert.Equal(OwnerTargetState.Releasing, owner.WaitSettled(TimeSpan.FromMilliseconds(20)));
        now = 4000;
        Assert.Equal(OwnerTargetState.Faulted, owner.WaitSettled(TimeSpan.FromSeconds(5)));

        foreach (string reason in new[] { "exit", "stop" })
        {
            owner = new ObsTargetOwner(() => 0);
            Assert.NotNull(owner.Request(Target, probe, Host, out _));
            Assert.True(owner.OnReply("target-held seq=1 " + HeldReply));
            owner.Close(reason);
            Assert.Equal((OwnerTargetState.Closed, reason), (owner.State, owner.Reason));
            Assert.False(owner.HostHolds(out _));
            Assert.Null(owner.Release());
            Assert.True(owner.OnReply("target-released seq=1 stop")); // Ignored once closed.
            Assert.Null(owner.Request(Target, probe, Host, out string refused));
            Assert.Equal("closed", refused);
        }

        owner = new ObsTargetOwner(() => 0);
        Assert.NotNull(owner.Request(Target, probe, Host, out _));
        owner.Close("exit");
        Assert.Equal(OwnerTargetState.Closed, owner.WaitSettled(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Owner_wait_returns_when_the_reply_arrives()
    {
        var owner = new ObsTargetOwner(ObsTargetLoop.MonotonicMs, replyTimeoutMs: 10_000);
        Assert.NotNull(owner.Request(Target, new FakeProbe(), Host, out _));
        var reply = new Thread(() =>
        {
            Thread.Sleep(50);
            owner.OnReply("target-held seq=1 " + HeldReply);
        });
        reply.Start();
        Assert.Equal(OwnerTargetState.Held, owner.WaitSettled(TimeSpan.FromSeconds(5)));
        reply.Join();
    }

    [Fact]
    public void Generated_window_is_described_exactly_held_under_a_destroy_watch_and_revoked_when_destroyed()
    {
        var probe = Win32TargetProbe.Instance;
        IntPtr hwnd = CreateWindowExW(0, "STATIC", "qc-generated-target", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        bool destroyed = false;
        try
        {
            ObsGameTarget target = Assert.NotNull(ObsTargetAdmission.Describe(hwnd, probe));
            Assert.Equal((uint)Environment.ProcessId, target.Pid);
            Assert.Equal(GetCurrentThreadId(), target.Window.ThreadId);
            Assert.True(target.ProcessCreated > 0 && target.Window.ThreadCreated > 0 && target.Window.ClassAtom != 0);

            // The owner may never name itself; a host (another process) may hold it.
            Assert.Equal(TargetVerdict.Forbidden, ObsTargetAdmission.Evaluate(target, probe, (uint)Environment.ProcessId));
            Assert.Equal(TargetVerdict.ProcessReused, ObsTargetAdmission.Evaluate(target with { ProcessCreated = target.ProcessCreated - 1 }, probe, Host));
            Assert.Equal(TargetVerdict.WindowReused, ObsTargetAdmission.Evaluate(target with { Window = target.Window with { ThreadCreated = target.Window.ThreadCreated + 1 } }, probe, Host));

            using IWindowWatch watch = Assert.IsAssignableFrom<IWindowWatch>(WinEventLifetimeWatcher.Instance.Watch(target));
            Assert.False(watch.Ended);
            var control = new ObsTargetControl(enabled: true, probe, WinEventLifetimeWatcher.Instance, Host);
            Assert.Equal("target-held seq=1 " + HeldReply, control.Handle(target.ToCommand(1)));
            Assert.Null(control.Poll());

            Assert.True(DestroyWindow(hwnd));
            destroyed = true;
            // The system's own destroy notification, not the probe, latches the watch.
            Assert.True(SpinWait.SpinUntil(() => watch.Ended, 2000));
            Assert.Matches("^target-revoked seq=1 (window-destroyed|no-window)$", control.Poll());
            Assert.Null(control.Held);
            Assert.Null(ObsTargetAdmission.Describe(hwnd, probe));
        }
        finally
        {
            if (!destroyed) DestroyWindow(hwnd);
        }
    }

    [Fact]
    public void Real_watcher_refuses_a_thread_that_no_longer_exists()
    {
        uint tid = 0;
        var thread = new Thread(() => tid = GetCurrentThreadId());
        thread.Start();
        thread.Join();
        var target = new ObsGameTarget(0x1234, (uint)Environment.ProcessId, 1, new WindowIncarnation(tid, 1, 1));
        // No hook can be installed, so the target is unwatched and never held.
        Assert.Null(WinEventLifetimeWatcher.Instance.Watch(target));
        WindowIncarnation gone = Incarnation with { ThreadId = tid };
        var probe = new FakeProbe();
        probe.Windows[Target.Hwnd] = (Game, gone);
        var control = new ObsTargetControl(enabled: true, probe, WinEventLifetimeWatcher.Instance, Host);
        Assert.Equal("target-refused seq=1 unwatched", control.Handle((Target with { Window = gone }).ToCommand(1)));
    }

    [Fact]
    public void Generated_window_on_an_exited_thread_is_gone()
    {
        IntPtr hwnd = IntPtr.Zero;
        var thread = new Thread(() => hwnd = CreateWindowExW(0, "STATIC", "qc-generated-target", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
        thread.Start();
        thread.Join();
        Assert.NotEqual(IntPtr.Zero, hwnd);
        // Windows destroys a thread's windows when it exits.
        Assert.False(Win32TargetProbe.Instance.TryGetWindow(hwnd, out _, out _));
        Assert.Null(ObsTargetAdmission.Describe(hwnd, Win32TargetProbe.Instance));
    }

    [Fact]
    public void Real_probe_refuses_nonexistent_handles_and_processes()
    {
        Assert.False(Win32TargetProbe.Instance.TryGetWindow(0, out _, out _));
        Assert.Equal(0, Win32TargetProbe.Instance.ProcessCreated(0));
        Assert.True(Win32TargetProbe.Instance.ProcessCreated((uint)Environment.ProcessId) > 0);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
