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

    [Fact]
    public void The_command_round_trips_and_anything_else_is_malformed()
    {
        string line = Target.ToCommand();
        Assert.Equal("target hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374", line);
        Assert.True(ObsGameTarget.TryParse(line, out ObsGameTarget parsed));
        Assert.Equal(Target, parsed);

        string[] malformed =
        [
            "target",
            "target hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500",
            line + " atom=1",
            "target pid=4242 hwnd=4660 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target hwnd=0x1234 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target hwnd=-1 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=65536",
            "target hwnd=4660 pid=4294967296 process-created=1000000 tid=77 thread-created=1000500 atom=1",
            "target  hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=49374",
            "target hwnd=4660 pid=4242 process-created=1000000 tid=77 thread-created=1000500 atom=4937x",
        ];
        foreach (string bad in malformed) Assert.False(ObsGameTarget.TryParse(bad, out _), bad);
    }

    [Fact]
    public void Disabled_control_refuses_every_target_and_ignores_other_lines()
    {
        var control = new ObsTargetControl(enabled: false, new FakeProbe(), Host);
        Assert.Equal("target-refused disabled", control.Handle(Target.ToCommand()));
        Assert.Equal("target-refused disabled", control.Handle("target"));
        Assert.Null(control.Held);
        Assert.Null(control.Handle("targets"));
        Assert.Null(control.Handle("noise"));
        Assert.Null(control.Poll());
        Assert.Null(control.Stop(endOfInput: false));
    }

    [Fact]
    public void Control_holds_one_target_refuses_a_second_and_releases_on_request()
    {
        var probe = new FakeProbe();
        probe.Processes[Game + 1] = 2_000_000;
        probe.Windows[0x5678] = (Game + 1, Incarnation with { ThreadId = 90 });
        var other = new ObsGameTarget(0x5678, Game + 1, 2_000_000, Incarnation with { ThreadId = 90 });
        var control = new ObsTargetControl(enabled: true, probe, Host);

        Assert.Equal("target-refused none-held", control.Handle(ObsTargetControl.Release));
        Assert.Equal("target-refused malformed", control.Handle("target hwnd=1"));
        Assert.Equal("target-refused process-reused", control.Handle((Target with { ProcessCreated = 999 }).ToCommand()));
        Assert.Null(control.Held);

        Assert.Equal("target-held source=none capture-module=blocked", control.Handle(Target.ToCommand()));
        Assert.Equal(Target, control.Held);
        Assert.Equal("target-refused already-held", control.Handle(other.ToCommand()));
        Assert.Equal("target-refused already-held", control.Handle(Target.ToCommand()));
        Assert.Equal(Target, control.Held);
        Assert.Null(control.Poll());

        Assert.Equal("target-released owner", control.Handle(ObsTargetControl.Release));
        Assert.Null(control.Held);
        Assert.Equal("target-held source=none capture-module=blocked", control.Handle(other.ToCommand()));
        Assert.Equal("target-released stop", control.Stop(endOfInput: false));
        Assert.Null(control.Held);
        Assert.Equal("target-held source=none capture-module=blocked", control.Handle(other.ToCommand()));
        Assert.Equal("target-released end-of-input", control.Stop(endOfInput: true));
    }

    [Theory]
    [InlineData("exit", "target-revoked process-gone")]
    [InlineData("pid-reuse", "target-revoked process-reused")]
    [InlineData("destroy", "target-revoked no-window")]
    [InlineData("hwnd-reuse", "target-revoked window-reused")]
    [InlineData("hwnd-moved", "target-revoked window-moved")]
    public void A_held_target_is_revoked_and_discarded_when_its_lifetime_ends(string change, string expected)
    {
        var probe = new FakeProbe();
        var control = new ObsTargetControl(enabled: true, probe, Host);
        Assert.StartsWith("target-held", control.Handle(Target.ToCommand()));
        switch (change)
        {
            case "exit": probe.Processes.Remove(Game); probe.Windows.Remove(Target.Hwnd); break;
            case "pid-reuse": probe.Processes[Game] = Target.ProcessCreated + 1; break;
            case "destroy": probe.Windows.Remove(Target.Hwnd); break;
            case "hwnd-reuse": probe.Windows[Target.Hwnd] = (Game, Incarnation with { ThreadCreated = 1_000_900 }); break;
            case "hwnd-moved": probe.Windows[Target.Hwnd] = (Game + 7, Incarnation); break;
        }
        Assert.Equal(expected, control.Poll());
        Assert.Null(control.Held);
        Assert.Null(control.Poll());
        Assert.Null(control.Stop(endOfInput: false));
        // The same identity is not silently re-admitted after the lifetime it named has ended.
        Assert.StartsWith("target-refused", control.Handle(Target.ToCommand()));
    }

    [Fact]
    public void Generated_window_is_described_exactly_held_and_revoked_when_destroyed()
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

            var control = new ObsTargetControl(enabled: true, probe, Host);
            Assert.Equal("target-held source=none capture-module=blocked", control.Handle(target.ToCommand()));
            Assert.Null(control.Poll());

            Assert.True(DestroyWindow(hwnd));
            destroyed = true;
            Assert.Equal("target-revoked no-window", control.Poll());
            Assert.Null(control.Held);
            Assert.Null(ObsTargetAdmission.Describe(hwnd, probe));
        }
        finally
        {
            if (!destroyed) DestroyWindow(hwnd);
        }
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
