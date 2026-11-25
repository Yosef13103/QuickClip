using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace QuickClip.Recording.Companion;

internal sealed record ProbeResult(bool Complete, int Processes, int MicrophoneOwners,
    int UdpOwners, int MatchingOwners, int? Windows, string Error, long ProbeMs)
{
    internal WindowOwner[] Targets { get; init; } = [];
    internal WindowOwner[] MainCandidates { get; init; } = [];
    internal HashSet<WindowOwner>? Visible { get; init; }
    // Frameless (fullscreen) content windows that may only continue a known identity.
    internal HashSet<WindowOwner>? RetainOnly { get; init; }
    internal bool HasCompleteWindows => Complete && Windows == Targets.Length;
}

internal static class ActivityProbe
{
    private static readonly string[] Names = ["Discord", "DiscordPTB", "DiscordCanary"];
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr p);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint WindowStyle(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, [Out] char[] name, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out WindowBounds value, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out WindowBounds bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds
    {
        public int Left, Top, Right, Bottom;
    }

    internal static (int Width, int Height)? DrawableDimensions(WindowOwner owner, bool mirror)
    {
        if (!IsDrawable(owner)) return null;
        WindowBounds bounds = default;
        if ((mirror || DwmGetWindowAttribute(owner.Handle, 9, out bounds, Marshal.SizeOf<WindowBounds>()) != 0 ||
                bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) && !GetWindowRect(owner.Handle, out bounds))
            return null;
        return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top && IsDrawable(owner)
            ? (bounds.Right - bounds.Left, bounds.Bottom - bounds.Top) : null;
    }

    // Install-path recognition only, not publisher attestation or permission.
    private static Dictionary<uint, long> Processes(string name)
    {
        using var self = Process.GetCurrentProcess();
        var found = new Dictionary<uint, long>();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Names.Contains(name, StringComparer.Ordinal)) throw new ArgumentException("Unsupported Discord edition");
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var p in processes)
                {
                    if (p.SessionId != self.SessionId) continue;
                    long started = ProcessScan.StartTime((uint)p.Id);
                    if (started == 0) throw new InvalidOperationException("Process identity unavailable");
                    string path = p.MainModule?.FileName ?? throw new InvalidOperationException("Process identity unavailable");
                    string root = Path.Combine(local, name) + Path.DirectorySeparatorChar;
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                        !Regex.IsMatch(path[root.Length..], @"^app-[0-9][0-9.a-zA-Z-]*\\Discord(?:PTB|Canary)?\.exe$", RegexOptions.IgnoreCase) ||
                        !string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Unrecognized Discord installation");
                    if (p.HasExited || ProcessScan.StartTime((uint)p.Id) != started)
                        throw new InvalidOperationException("Process changed");
                    found.Add((uint)p.Id, started);
                }
            }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        return found;
    }

    private static HashSet<uint> MicrophoneOwners(HashSet<uint> ids)
    {
        var active = new HashSet<uint>();
        var refs = new List<object>();
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumerator(); refs.Add(en);
            Marshal.ThrowExceptionForHR(en.EnumAudioEndpoints(1, 1, out var devices)); refs.Add(devices);
            devices.GetCount(out uint count);
            if (count == 0) throw new InvalidOperationException("No active capture endpoints");
            for (uint d = 0; d < count; d++)
            {
                var dev = devices.Item(d); refs.Add(dev);
                Guid iid = typeof(IAudioSessionManager2).GUID;
                dev.Activate(ref iid, 0x17, IntPtr.Zero, out object manager); refs.Add(manager);
                var sessions = ((IAudioSessionManager2)manager).GetSessionEnumerator(); refs.Add(sessions);
                for (int i = 0, n = sessions.GetCount(); i < n; i++)
                {
                    var ctl = sessions.GetSession(i); refs.Add(ctl);
                    var session = (IAudioSessionControl2)ctl;
                    int hr = session.GetProcessId(out uint pid);
                    Marshal.ThrowExceptionForHR(hr);
                    if (!ids.Contains(pid)) continue;
                    if (hr != 0) throw new InvalidOperationException("Shared audio session ownership");
                    Marshal.ThrowExceptionForHR(session.GetState(out int state));
                    if (state == 1) active.Add(pid);
                }
            }
        }
        finally
        {
            for (int i = refs.Count - 1; i >= 0; i--) Marshal.ReleaseComObject(refs[i]);
        }
        return active;
    }

    private static void UdpOwners(int family, int rowSize, HashSet<uint> ids, HashSet<uint> owners)
    {
        int len = 0;
        uint initial = GetExtendedUdpTable(IntPtr.Zero, ref len, false, family, 1, 0);
        if (initial != 122 && initial != 0) throw new InvalidOperationException("UDP enumeration unavailable");
        for (int tries = 0; tries < 3; tries++)
        {
            if (len < 4 || len > 32 * 1024 * 1024) throw new InvalidOperationException("UDP table size");
            IntPtr p = Marshal.AllocHGlobal(len);
            try
            {
                int actual = len;
                uint rc = GetExtendedUdpTable(p, ref actual, false, family, 1, 0);
                if (rc == 122) { len = actual; continue; }
                if (rc != 0 || actual < 4 || actual > len) throw new InvalidOperationException("UDP table unavailable");
                int n = Marshal.ReadInt32(p);
                if (n < 0 || n > (actual - 4) / rowSize) throw new InvalidOperationException("UDP table bounds");
                for (int i = 0; i < n; i++)
                {
                    uint pid = unchecked((uint)Marshal.ReadInt32(p, 4 + i * rowSize + rowSize - 4));
                    if (ids.Contains(pid)) owners.Add(pid);
                }
                return;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        throw new InvalidOperationException("UDP table changed repeatedly");
    }

    internal static bool IsDrawable(WindowOwner owner) =>
        GameDetector.IsCurrent(owner) && IsWindowVisible(owner.Handle) && !IsIconic(owner.Handle) &&
        DwmGetWindowAttribute(owner.Handle, 14, out int cloaked, 4) == 0 && cloaked == 0;

    internal static (bool Eligible, bool MainCandidate, bool RetainOnly) ClassifyWindow(
        ReadOnlySpan<char> windowClass, long style, long extendedStyle, bool owned)
    {
        const long child = 0x40000000, frameOrSystemMenu = 0x00CC0000, minAndMaxButtons = 0x00030000;
        const long toolOrNonactivating = 0x08000080;
        // Electron top-level content windows. Tool windows, child widgets and
        // nonactivating overlays cannot enter the capture group.
        bool content = windowClass.SequenceEqual("Chrome_WidgetWin_1") &&
            (style & child) == 0 && (extendedStyle & toolOrNonactivating) == 0;
        bool eligible = content && (style & frameOrSystemMenu) != 0;
        // HTML fullscreen strips the frame. Such a window may only continue an
        // exact identity already in the group; it never starts or joins one.
        return (eligible, eligible && !owned && (style & minAndMaxButtons) == minAndMaxButtons, content && !eligible);
    }

    private sealed record Windows(WindowOwner[] Targets, WindowOwner[] MainCandidates, HashSet<WindowOwner> Visible,
        HashSet<WindowOwner> RetainOnly);

    private static Windows? ReadWindows(Dictionary<uint, long> owners)
    {
        var windows = new List<WindowOwner>();
        var mains = new List<WindowOwner>();
        var visible = new HashSet<WindowOwner>();
        var retainOnly = new HashSet<WindowOwner>();
        var windowClass = new char[64];
        bool valid = true;
        bool ok = EnumWindows((hwnd, _) =>
        {
            uint thread = GetWindowThreadProcessId(hwnd, out uint pid);
            if (thread != 0 && owners.TryGetValue(pid, out long started))
            {
                int length = GetClassName(hwnd, windowClass, windowClass.Length);
                var role = ClassifyWindow(windowClass.AsSpan(0, length), WindowStyle(hwnd, -16),
                    WindowStyle(hwnd, -20), GetWindow(hwnd, 4) != IntPtr.Zero);
                if (!role.Eligible && !role.RetainOnly) return true;
                var owner = new WindowOwner(hwnd, thread, pid, started);
                if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) != 0) valid = false;
                else
                {
                    windows.Add(owner);
                    if (role.MainCandidate) mains.Add(owner);
                    if (role.RetainOnly) retainOnly.Add(owner);
                    if (cloaked == 0 && IsWindowVisible(hwnd)) visible.Add(owner);
                }
            }
            return true;
        }, IntPtr.Zero);
        return ok && valid && windows.All(GameDetector.IsCurrent)
            ? new(windows.ToArray(), mains.ToArray(), visible, retainOnly) : null;
    }

    public static ProbeResult Read(string edition = "Discord", bool requireCallEvidence = true)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var before = Processes(edition);
            var ids = before.Keys.ToHashSet();
            if (ids.Count == 0)
                return new(true, 0, 0, 0, 0, 0, "", watch.ElapsedMilliseconds);
            var mic = requireCallEvidence ? MicrophoneOwners(ids) : new HashSet<uint>();
            var udp = new HashSet<uint>();
            if (requireCallEvidence) { UdpOwners(2, 12, ids, udp); UdpOwners(23, 28, ids, udp); }
            var windows = ReadWindows(before);
            var after = Processes(edition);
            if (before.Count != after.Count || before.Any(pair => !after.TryGetValue(pair.Key, out long started) || started != pair.Value))
                return new(false, 0, 0, 0, 0, null, "Discord processes changed during sampling", watch.ElapsedMilliseconds);
            if (windows == null)
                return new(false, ids.Count, mic.Count, udp.Count, mic.Count(udp.Contains), null,
                    "Discord window enumeration incomplete", watch.ElapsedMilliseconds);
            return new(true, ids.Count, mic.Count, udp.Count, mic.Count(udp.Contains), windows.Targets.Length,
                "", watch.ElapsedMilliseconds)
            {
                Targets = windows.Targets, MainCandidates = windows.MainCandidates, Visible = windows.Visible,
                RetainOnly = windows.RetainOnly
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never include file paths, endpoint IDs, window titles or network addresses.
            return new(false, 0, 0, 0, 0, null, "Probe incomplete (" + ex.GetType().Name + ")", watch.ElapsedMilliseconds);
        }
    }
}
