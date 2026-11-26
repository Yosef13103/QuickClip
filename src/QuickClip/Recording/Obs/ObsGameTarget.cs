using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

// Compiled into QuickClip and, as a linked file, into QuickClip.ObsHost: the owner admits a target before it asks,
// and the host admits it again in its own process and keeps re-checking it, so neither side trusts the other's
// snapshot. Nothing here captures: it only decides whether one exact window of one exact process lifetime may be
// named to the host. Stock win-capture 32.2.2 is not loaded (see P4/P17 evidence), so a held target has no source.
// Kairos (2df7237c) has no counterpart: it runs libobs in-process and names game windows by OBS "window" strings,
// so this protocol is QuickClip's own; its stock source wiring is reused from Kairos in the later capture slice.
namespace QuickClip.Recording.Obs;

/// <summary>The window's creating thread (and its start time) and class atom: what tells a reused HWND value apart.</summary>
internal readonly record struct WindowIncarnation(uint ThreadId, long ThreadCreated, ushort ClassAtom);

/// <summary>One exact game window: HWND, owning PID, that process's creation time and the window's incarnation.</summary>
internal readonly record struct ObsGameTarget(long Hwnd, uint Pid, long ProcessCreated, WindowIncarnation Window)
{
    internal const string Command = "target";

    /// <summary>The request for this target, correlated by <paramref name="seq"/> (positive, strictly increasing per owner).</summary>
    internal string ToCommand(long seq) => string.Create(CultureInfo.InvariantCulture,
        $"{Command} seq={seq} hwnd={Hwnd} pid={Pid} process-created={ProcessCreated} tid={Window.ThreadId} thread-created={Window.ThreadCreated} atom={Window.ClassAtom}");

    /// <summary>Strict parse of <see cref="ToCommand"/>: exactly these fields, in this order, plain decimal, seq positive.</summary>
    internal static bool TryParse(string line, out long seq, out ObsGameTarget target)
    {
        seq = 0;
        target = default;
        string[] parts = line.Split(' ');
        string[] keys = ["seq", "hwnd", "pid", "process-created", "tid", "thread-created", "atom"];
        if (parts.Length != keys.Length + 1 || parts[0] != Command) return false;
        var values = new ulong[keys.Length];
        for (int i = 0; i < keys.Length; i++)
            if (!TryField(parts[i + 1], keys[i], out values[i])) return false;
        if (values[0] is 0 or > long.MaxValue || values[1] > long.MaxValue || values[2] > uint.MaxValue || values[3] > long.MaxValue
            || values[4] > uint.MaxValue || values[5] > long.MaxValue || values[6] > ushort.MaxValue)
            return false;
        seq = (long)values[0];
        target = new ObsGameTarget((long)values[1], (uint)values[2], (long)values[3],
            new WindowIncarnation((uint)values[4], (long)values[5], (ushort)values[6]));
        return true;
    }

    /// <summary>"key=decimal" with no sign, spaces, hex or separators.</summary>
    internal static bool TryField(string part, string key, out ulong value)
    {
        value = 0;
        return part.Length > key.Length + 1 && part.StartsWith(key, StringComparison.Ordinal) && part[key.Length] == '='
            && ulong.TryParse(part.AsSpan(key.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

internal enum TargetVerdict { Admitted, Ambiguous, Forbidden, ProcessGone, ProcessReused, NoWindow, WindowMoved, WindowReused }

/// <summary>Live facts about windows and processes. Mocked in tests; <see cref="Win32TargetProbe"/> otherwise.</summary>
internal interface IWindowTargetProbe
{
    /// <summary>False when <paramref name="hwnd"/> is not a window now.</summary>
    bool TryGetWindow(long hwnd, out uint pid, out WindowIncarnation incarnation);

    /// <summary>Creation time of the running process <paramref name="pid"/>, or 0 when it is gone, exited or unreadable.</summary>
    long ProcessCreated(uint pid);
}

/// <summary>A latch that the system's own destroy notification for one exact window has been seen.</summary>
internal interface IWindowWatch : IDisposable
{
    bool Ended { get; }
}

/// <summary>Starts a destroy watch for a target window, or null when one cannot be installed (the target is then refused).</summary>
internal interface IWindowLifetimeWatcher
{
    IWindowWatch? Watch(in ObsGameTarget target);
}

internal static class ObsTargetAdmission
{
    /// <summary>
    /// Whether <paramref name="target"/> still names exactly the same live window of the same process lifetime.
    /// Every field must be present; a PID reused by a new process, an HWND value now owned by another process or a
    /// different window incarnation is refused, never re-resolved. <paramref name="forbiddenPid"/> is the caller itself.
    /// </summary>
    internal static TargetVerdict Evaluate(in ObsGameTarget target, IWindowTargetProbe probe, uint forbiddenPid)
    {
        if (target.Hwnd == 0 || target.Pid is 0 or 4 || target.ProcessCreated <= 0
            || target.Window.ThreadId == 0 || target.Window.ThreadCreated <= 0 || target.Window.ClassAtom == 0)
            return TargetVerdict.Ambiguous;
        if (target.Pid == forbiddenPid) return TargetVerdict.Forbidden;
        long created = probe.ProcessCreated(target.Pid);
        if (created == 0) return TargetVerdict.ProcessGone;
        if (created != target.ProcessCreated) return TargetVerdict.ProcessReused;
        if (!probe.TryGetWindow(target.Hwnd, out uint owner, out WindowIncarnation incarnation)) return TargetVerdict.NoWindow;
        if (owner != target.Pid) return TargetVerdict.WindowMoved;
        if (incarnation != target.Window) return TargetVerdict.WindowReused;
        // The process may have exited and its PID been reused while the window was read.
        long again = probe.ProcessCreated(target.Pid);
        if (again == 0) return TargetVerdict.ProcessGone;
        return again == target.ProcessCreated ? TargetVerdict.Admitted : TargetVerdict.ProcessReused;
    }

    /// <summary>The exact target for a live window, or null when its window or process can't be read consistently.</summary>
    internal static ObsGameTarget? Describe(long hwnd, IWindowTargetProbe probe)
    {
        if (!probe.TryGetWindow(hwnd, out uint pid, out WindowIncarnation incarnation)) return null;
        long created = probe.ProcessCreated(pid);
        if (created == 0) return null;
        var target = new ObsGameTarget(hwnd, pid, created, incarnation);
        return Evaluate(target, probe, 0) == TargetVerdict.Admitted ? target : null;
    }

    internal static string Name(TargetVerdict verdict) => verdict switch
    {
        TargetVerdict.Admitted => "admitted",
        TargetVerdict.Ambiguous => "ambiguous",
        TargetVerdict.Forbidden => "forbidden",
        TargetVerdict.ProcessGone => "process-gone",
        TargetVerdict.ProcessReused => "process-reused",
        TargetVerdict.NoWindow => "no-window",
        TargetVerdict.WindowMoved => "window-moved",
        _ => "window-reused",
    };
}

/// <summary>
/// Host side of the opt-in target protocol. Every request and reply carries the owner's sequence number; a request
/// whose number is not above every earlier one is refused as stale, and a release must name the held number. At most
/// one target is held. Before it is held its system destroy notification is watched and the target is re-admitted
/// after the watch is in place; a held target is re-checked on every <see cref="Poll"/> and discarded the moment
/// its window is destroyed or it stops matching. A revoked identity is never held again, even when an identical
/// tuple reappears (HWND value, thread and class reuse). With control disabled every target is refused. No capture
/// source is created: the stock capture module stays unloaded until its coexistence, rollback and effects are verified.
/// </summary>
internal sealed class ObsTargetControl(bool enabled, IWindowTargetProbe probe, IWindowLifetimeWatcher watcher, uint selfPid)
{
    internal const string Release = "untarget";
    internal const string HeldDetail = "source=none capture-module=blocked";
    private const int MaxDiscarded = 64;

    private readonly Queue<ObsGameTarget> _discardOrder = new();
    private readonly HashSet<ObsGameTarget> _discarded = [];
    private ObsGameTarget? _held;
    private IWindowWatch? _watch;
    private long _heldSeq, _lastSeq;

    internal ObsGameTarget? Held => _held;

    /// <summary>The response to a protocol line, or null when the line is not a target command.</summary>
    internal string? Handle(string line)
    {
        if (line == Release || line.StartsWith(Release + " ", StringComparison.Ordinal))
        {
            if (!enabled) return Reply("target-refused", 0, "disabled");
            string[] parts = line.Split(' ');
            if (parts.Length != 2 || !ObsGameTarget.TryField(parts[1], "seq", out ulong raw) || raw is 0 or > long.MaxValue)
                return Reply("target-refused", 0, "malformed");
            long release = (long)raw;
            if (_held is null) return Reply("target-refused", release, "none-held");
            if (release != _heldSeq) return Reply("target-refused", release, "stale");
            Drop();
            return Reply("target-released", release, "owner");
        }
        if (line != ObsGameTarget.Command && !line.StartsWith(ObsGameTarget.Command + " ", StringComparison.Ordinal)) return null;
        if (!enabled) return Reply("target-refused", 0, "disabled");
        if (!ObsGameTarget.TryParse(line, out long seq, out ObsGameTarget target)) return Reply("target-refused", 0, "malformed");
        if (seq <= _lastSeq) return Reply("target-refused", seq, "stale");
        _lastSeq = seq;
        if (_held is not null) return Reply("target-refused", seq, "already-held");
        if (_discarded.Contains(target)) return Reply("target-refused", seq, "discarded");
        TargetVerdict verdict = ObsTargetAdmission.Evaluate(target, probe, selfPid);
        if (verdict != TargetVerdict.Admitted) return Reply("target-refused", seq, ObsTargetAdmission.Name(verdict));
        IWindowWatch? watch = watcher.Watch(target);
        if (watch is null) return Reply("target-refused", seq, "unwatched");
        // Re-admitted after the watch is in place, so a destroy after this check cannot go unseen.
        verdict = watch.Ended ? TargetVerdict.NoWindow : ObsTargetAdmission.Evaluate(target, probe, selfPid);
        if (verdict != TargetVerdict.Admitted)
        {
            watch.Dispose();
            return Reply("target-refused", seq, ObsTargetAdmission.Name(verdict));
        }
        (_held, _heldSeq, _watch) = (target, seq, watch);
        return Reply("target-held", seq, HeldDetail);
    }

    /// <summary>Re-checks the held target; the revocation line when it no longer matches (it is then discarded).</summary>
    internal string? Poll()
    {
        if (_held is not ObsGameTarget held) return null;
        string reason;
        if (_watch!.Ended) reason = "window-destroyed";
        else
        {
            TargetVerdict verdict = ObsTargetAdmission.Evaluate(held, probe, selfPid);
            if (verdict == TargetVerdict.Admitted) return null;
            reason = ObsTargetAdmission.Name(verdict);
        }
        long seq = _heldSeq;
        Drop();
        if (_discarded.Add(held))
        {
            _discardOrder.Enqueue(held);
            if (_discardOrder.Count > MaxDiscarded) _discarded.Remove(_discardOrder.Dequeue());
        }
        return Reply("target-revoked", seq, reason);
    }

    /// <summary>Releases the held target as the host stops.</summary>
    internal string? Stop(bool endOfInput)
    {
        if (_held is null) return null;
        long seq = _heldSeq;
        Drop();
        return Reply("target-released", seq, endOfInput ? "end-of-input" : "stop");
    }

    private void Drop()
    {
        _watch?.Dispose();
        (_held, _heldSeq, _watch) = (null, 0, null);
    }

    private static string Reply(string kind, long seq, string detail) => string.Create(CultureInfo.InvariantCulture, $"{kind} seq={seq} {detail}");
}

/// <summary>Bounded line input: true with the line (null at end of input) when one arrived within the timeout.</summary>
internal interface IHostLineSource
{
    bool TryRead(int timeoutMs, out string? line);
}

internal static class ObsTargetLoop
{
    internal const int PollIntervalMs = 250;

    /// <summary>
    /// Reads commands until "stop" (false) or end of input (true). The held target is re-checked on a monotonic
    /// schedule whether or not commands keep arriving, and before the command that arrives when a check is due, so a
    /// continuous command stream cannot postpone revocation. Whatever is held is released before the host stops.
    /// </summary>
    internal static bool Run(ObsTargetControl targets, IHostLineSource input, Action<string> emit, Func<long> nowMs, int intervalMs = PollIntervalMs)
    {
        long due = nowMs() + intervalMs;
        while (true)
        {
            bool got = input.TryRead((int)Math.Clamp(due - nowMs(), 0, intervalMs), out string? line);
            long now = nowMs();
            if (now >= due)
            {
                if (targets.Poll() is string revoked) emit(revoked);
                due = now + intervalMs;
            }
            if (!got) continue;
            line = line?.Trim();
            if (line is null || line == "stop")
            {
                if (targets.Stop(line is null) is string released) emit(released);
                return line is null;
            }
            if (targets.Handle(line) is string response) emit(response);
        }
    }

    internal static long MonotonicMs() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
}

/// <summary>Console input with one outstanding read, so a timed-out wait never loses or reorders a line.</summary>
internal sealed class ConsoleLineSource(TextReader reader) : IHostLineSource
{
    private Task<string?>? _pending;

    public bool TryRead(int timeoutMs, out string? line)
    {
        line = null;
        _pending ??= Task.Run(reader.ReadLine);
        if (!_pending.Wait(timeoutMs)) return false;
        line = _pending.Result;
        _pending = null;
        return true;
    }
}

/// <summary>
/// Watches one window with an out-of-context EVENT_OBJECT_DESTROY hook filtered to the target's process and thread,
/// pumped by a dedicated thread. The system's destroy notification latches <see cref="IWindowWatch.Ended"/> for that
/// HWND even if the same value is later reused by the same thread and class. Delivery is asynchronous and its latency
/// is not bounded, and a destroy before the hook exists is not reported (admission re-checks after installation), so
/// this narrows but does not prove window lifetime; capture stays blocked.
/// </summary>
internal sealed class WinEventLifetimeWatcher : IWindowLifetimeWatcher
{
    internal static readonly WinEventLifetimeWatcher Instance = new();

    public IWindowWatch? Watch(in ObsGameTarget target) => Win32WindowWatch.Start(target);

    private sealed class Win32WindowWatch : IWindowWatch
    {
        private const uint EventObjectDestroy = 0x8001, WmQuit = 0x0012, PmNoRemove = 0;
        private readonly IntPtr _hwnd;
        private readonly uint _pid, _tid;
        private readonly WinEventProc _proc;
        private readonly ManualResetEventSlim _started = new();
        private Thread? _thread;
        private uint _pumpThread;
        private bool _hooked, _disposed;
        private volatile bool _ended;

        private Win32WindowWatch(in ObsGameTarget target)
        {
            (_hwnd, _pid, _tid) = (new IntPtr(target.Hwnd), target.Pid, target.Window.ThreadId);
            _proc = OnEvent;
        }

        public bool Ended => _ended;

        internal static Win32WindowWatch? Start(in ObsGameTarget target)
        {
            var watch = new Win32WindowWatch(target);
            watch._thread = new Thread(watch.Pump) { IsBackground = true, Name = "qc-obs-target-watch" };
            watch._thread.Start();
            if (watch._started.Wait(2000) && watch._hooked) return watch;
            watch.Dispose();
            return null;
        }

        private void Pump()
        {
            _pumpThread = GetCurrentThreadId();
            PeekMessageW(out _, IntPtr.Zero, 0, 0, PmNoRemove); // Creates this thread's queue before the hook.
            IntPtr hook = SetWinEventHook(EventObjectDestroy, EventObjectDestroy, IntPtr.Zero, _proc, _pid, _tid, 0);
            _hooked = hook != IntPtr.Zero;
            _started.Set();
            if (!_hooked) return;
            try
            {
                while (GetMessageW(out Msg msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(in msg);
            }
            finally { UnhookWinEvent(hook); }
        }

        private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (evt == EventObjectDestroy && hwnd == _hwnd && idObject == 0 && idChild == 0) _ended = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _started.Wait(2000);
            if (_hooked) PostThreadMessageW(_pumpThread, WmQuit, IntPtr.Zero, IntPtr.Zero);
            _thread?.Join(2000);
            _started.Dispose();
        }

        private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam, LParam;
            public uint Time;
            public int X, Y;
            public uint Private;
        }

        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out Msg msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(in Msg msg);
        [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    }
}

/// <summary>Reads windows and processes with query-only access; it never opens a process for anything else.</summary>
internal sealed class Win32TargetProbe : IWindowTargetProbe
{
    internal static readonly Win32TargetProbe Instance = new();

    public bool TryGetWindow(long hwnd, out uint pid, out WindowIncarnation incarnation)
    {
        pid = 0;
        incarnation = default;
        var handle = new IntPtr(hwnd);
        if (hwnd == 0 || !IsWindow(handle)) return false;
        uint tid = GetWindowThreadProcessId(handle, out pid);
        if (tid == 0 || pid == 0) return false;
        ushort atom = (ushort)(long)GetClassLongPtrW(handle, GcwAtom);
        IntPtr thread = OpenThread(ThreadQueryLimitedInformation, false, tid);
        if (thread == IntPtr.Zero) return false;
        try
        {
            // A thread's windows are destroyed when it exits, so the re-check below covers an exited thread.
            if (!GetThreadTimes(thread, out long created, out _, out _, out _)) return false;
            incarnation = new WindowIncarnation(tid, created, atom);
        }
        finally { CloseHandle(thread); }
        // The window must still be the same one after its thread was read.
        return IsWindow(handle) && GetWindowThreadProcessId(handle, out uint again) == tid && again == pid;
    }

    public long ProcessCreated(uint pid)
    {
        if (pid == 0) return 0;
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return 0;
        try
        {
            // The exit time is undefined while a process runs; the exit code is the documented liveness check.
            return GetExitCodeProcess(process, out uint code) && code == StillActive
                && GetProcessTimes(process, out long created, out _, out _, out _) ? created : 0;
        }
        finally { CloseHandle(process); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000, ThreadQueryLimitedInformation = 0x0800, StillActive = 259;
    private const int GcwAtom = -32;

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetClassLongPtrW(IntPtr hwnd, int index);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
