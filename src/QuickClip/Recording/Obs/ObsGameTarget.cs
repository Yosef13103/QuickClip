using System.Globalization;
using System.Runtime.InteropServices;

// Compiled into QuickClip and, as a linked file, into QuickClip.ObsHost: the owner admits a target before it asks,
// and the host admits it again in its own process and keeps re-checking it, so neither side trusts the other's
// snapshot. Nothing here captures: it only decides whether one exact window of one exact process lifetime may be
// named to the host. Stock win-capture 32.2.2 is not loaded (see P4/P17 evidence), so a held target has no source.
namespace QuickClip.Recording.Obs;

/// <summary>The window's creating thread (and its start time) and class atom: what tells a reused HWND value apart.</summary>
internal readonly record struct WindowIncarnation(uint ThreadId, long ThreadCreated, ushort ClassAtom);

/// <summary>One exact game window: HWND, owning PID, that process's creation time and the window's incarnation.</summary>
internal readonly record struct ObsGameTarget(long Hwnd, uint Pid, long ProcessCreated, WindowIncarnation Window)
{
    internal const string Command = "target";

    internal string ToCommand() => string.Create(CultureInfo.InvariantCulture,
        $"{Command} hwnd={Hwnd} pid={Pid} process-created={ProcessCreated} tid={Window.ThreadId} thread-created={Window.ThreadCreated} atom={Window.ClassAtom}");

    /// <summary>Strict parse of <see cref="ToCommand"/>: exactly these fields, in this order, plain decimal.</summary>
    internal static bool TryParse(string line, out ObsGameTarget target)
    {
        target = default;
        string[] parts = line.Split(' ');
        string[] keys = ["hwnd", "pid", "process-created", "tid", "thread-created", "atom"];
        if (parts.Length != keys.Length + 1 || parts[0] != Command) return false;
        var values = new ulong[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            string prefix = keys[i] + "=";
            if (!parts[i + 1].StartsWith(prefix, StringComparison.Ordinal)
                || !ulong.TryParse(parts[i + 1].AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
                return false;
        }
        if (values[0] > long.MaxValue || values[1] > uint.MaxValue || values[2] > long.MaxValue
            || values[3] > uint.MaxValue || values[4] > long.MaxValue || values[5] > ushort.MaxValue)
            return false;
        target = new ObsGameTarget((long)values[0], (uint)values[1], (long)values[2],
            new WindowIncarnation((uint)values[3], (long)values[4], (ushort)values[5]));
        return true;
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
/// Host side of the opt-in target protocol. At most one target is held; a second one is refused until the first is
/// released. A held target is re-checked on every <see cref="Poll"/> and discarded the moment it stops matching, and
/// released on owner request or stop. With control disabled every target is refused. No capture source is created:
/// the stock capture module stays unloaded until its coexistence, rollback and side effects are verified.
/// </summary>
internal sealed class ObsTargetControl(bool enabled, IWindowTargetProbe probe, uint selfPid)
{
    internal const string Release = "untarget";
    private ObsGameTarget? _held;

    internal ObsGameTarget? Held => _held;

    /// <summary>The response to a protocol line, or null when the line is not a target command.</summary>
    internal string? Handle(string line)
    {
        if (line == Release)
        {
            if (_held is null) return "target-refused none-held";
            _held = null;
            return "target-released owner";
        }
        if (line != ObsGameTarget.Command && !line.StartsWith(ObsGameTarget.Command + " ", StringComparison.Ordinal)) return null;
        if (!enabled) return "target-refused disabled";
        if (!ObsGameTarget.TryParse(line, out ObsGameTarget target)) return "target-refused malformed";
        if (_held is not null) return "target-refused already-held";
        TargetVerdict verdict = ObsTargetAdmission.Evaluate(target, probe, selfPid);
        if (verdict != TargetVerdict.Admitted) return "target-refused " + ObsTargetAdmission.Name(verdict);
        _held = target;
        return "target-held source=none capture-module=blocked";
    }

    /// <summary>Re-checks the held target; the revocation line when it no longer matches (it is then discarded).</summary>
    internal string? Poll()
    {
        if (_held is not ObsGameTarget held) return null;
        TargetVerdict verdict = ObsTargetAdmission.Evaluate(held, probe, selfPid);
        if (verdict == TargetVerdict.Admitted) return null;
        _held = null;
        return "target-revoked " + ObsTargetAdmission.Name(verdict);
    }

    /// <summary>Releases the held target as the host stops.</summary>
    internal string? Stop(bool endOfInput)
    {
        if (_held is null) return null;
        _held = null;
        return endOfInput ? "target-released end-of-input" : "target-released stop";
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
