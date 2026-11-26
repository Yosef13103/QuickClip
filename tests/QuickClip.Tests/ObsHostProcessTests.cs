using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using QuickClip.Recording.Obs;
using Xunit.Abstractions;

namespace QuickClip.Tests;

public sealed class ObsHostProcessTests(ITestOutputHelper output)
{
    private static readonly string HostPath = Path.Combine(AppContext.BaseDirectory, "QuickClip.ObsHost.exe");

    [Fact]
    public void Launcher_requires_absolute_paths_and_a_new_working_directory()
    {
        string root = NewDirectory();
        try
        {
            Assert.Throws<ArgumentException>(() => ObsHostProcess.Start(HostPath, "runtime", Path.Combine(root, "s"), TimeSpan.FromSeconds(5)));
            Assert.Throws<IOException>(() => ObsHostProcess.Start(HostPath, root, root, TimeSpan.FromSeconds(5)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false, "failed payload-missing obs.dll", false)]
    [InlineData(true, "failed payload-mismatch obs.dll", false)]
    [InlineData(false, "failed payload-missing obs.dll", true)]
    public void Host_refuses_an_unverified_runtime_before_it_can_be_told_to_load(bool present, string expected, bool targetControl)
    {
        Assert.True(File.Exists(HostPath), "QuickClip.ObsHost.exe is not in the test output.");
        string root = NewDirectory();
        try
        {
            string bin = Directory.CreateDirectory(Path.Combine(root, "runtime", "bin", "64bit")).FullName;
            if (present) File.WriteAllBytes(Path.Combine(bin, "obs.dll"), "MZ generated, not libobs"u8.ToArray());

            var (host, outcome) = ObsHostProcess.Start(HostPath, Path.Combine(root, "runtime"), Path.Combine(root, "scratch"), TimeSpan.FromSeconds(30),
                targetControl);
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.Exited, outcome);
                Assert.Equal(3, host.ExitCode); // A payload refusal, not a usage error: the control flag was accepted.
                if (targetControl) Assert.False(host.ReleaseTarget()); // Nothing can be told to an exited host.
                else Assert.Throws<InvalidOperationException>(() => host.SendTarget(default, Win32TargetProbe.Instance));
                Assert.Contains(ObsHostProcess.Prefix + expected, host.Lines);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "waiting", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [OptInFact("QUICKCLIP_TEST_OBS_HOST")]
    public void Host_starts_and_stops_libobs_without_modules_sources_or_side_effects()
    {
        string runtime = Runtime();
        string root = NewDirectory();
        string scratch = Path.Combine(root, "scratch");
        try
        {
            string before = Snapshot(runtime);
            int ownPriority = GpuPriority(Process.GetCurrentProcess().Handle);
            var (host, outcome) = ObsHostProcess.Start(HostPath, runtime, scratch, TimeSpan.FromSeconds(30));
            int pid = host.ProcessId;
            using (host)
            {
                Assert.True(outcome == ObsHostOutcome.Ready, $"Host did not become ready ({outcome}, exit {host.ExitCode}): {string.Join(" | ", host.Lines)}");

                // libobs-d3d11 raises the host to REALTIME/HIGH while creating the device; the host must have
                // lowered the process class and the device GPU thread priority to normal, after reset and after
                // the built-in scene rendered. Read independently from outside the host as well.
                string ready = Assert.Single(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "ready", StringComparison.Ordinal));
                Assert.Matches(@"gpu-priority=\d->\d/-?\d->2/0 scene-frames=([5-9]|\d\d+) ", ready);
                using (var observed = Process.GetProcessById(pid))
                    Assert.Equal(NormalGpuPriority, GpuPriority(observed.Handle));
                output.WriteLine($"host GPU scheduling class read by the test while ready: {NormalGpuPriority}");

                CheckModules(pid, runtime);
                Assert.Equal(0, Endpoints(pid));
                output.WriteLine("network endpoints owned by host while ready: 0 (TCP/UDP, IPv4/IPv6)");

                var timer = Stopwatch.StartNew();
                Assert.True(host.Stop(TimeSpan.FromSeconds(2)), "Host needed to be killed after the cooperative stop window.");
                output.WriteLine($"cooperative stop: {timer.ElapsedMilliseconds} ms");
                Log(host);
                Assert.Equal(0, host.ExitCode);
                string stopped = Assert.Single(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "stopped", StringComparison.Ordinal));
                Assert.Contains("initialized=False", stopped);
                Assert.Contains("cwd=unchanged", stopped);
                Assert.Contains(host.Lines, line => line == ObsHostProcess.Prefix + "stopping gpu-priority=2/0");
            }
            Assert.Equal(ownPriority, GpuPriority(Process.GetCurrentProcess().Handle));
            output.WriteLine($"test process GPU scheduling class unchanged: {ownPriority}");
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid).Dispose());
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Equal(before, Snapshot(runtime));
            output.WriteLine("registry/AppData/ProgramData/payload snapshot: unchanged; scratch: empty");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The target loop under real libobs, with no source: the owner refuses its own window and an ambiguous one
    // locally, so nothing reaches the host, and a cooperative stop still ends the loop and libobs.
    [OptInFact("QUICKCLIP_TEST_OBS_HOST")]
    public void Host_with_target_control_stays_source_free_and_stops_cooperatively()
    {
        string runtime = Runtime();
        string root = NewDirectory();
        IntPtr hwnd = CreateWindowExW(0, "STATIC", "qc-generated-target", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        try
        {
            var (host, outcome) = ObsHostProcess.Start(HostPath, runtime, Path.Combine(root, "scratch"), TimeSpan.FromSeconds(30), targetControl: true);
            using (host)
            {
                Assert.True(outcome == ObsHostOutcome.Ready, $"Host did not become ready ({outcome}, exit {host.ExitCode}): {string.Join(" | ", host.Lines)}");
                ObsGameTarget own = Assert.NotNull(ObsTargetAdmission.Describe(hwnd, Win32TargetProbe.Instance));
                Assert.Equal("forbidden", host.SendTarget(own, Win32TargetProbe.Instance));
                Assert.Equal("ambiguous", host.SendTarget(own with { Hwnd = 0 }, Win32TargetProbe.Instance));
                Assert.Equal(OwnerTargetState.Idle, host.TargetState);
                Assert.False(host.ReleaseTarget());
                CheckModules(host.ProcessId, runtime);

                Assert.True(host.Stop(TimeSpan.FromSeconds(2)), "Host needed to be killed after the cooperative stop window.");
                Log(host);
                Assert.Equal(0, host.ExitCode);
                Assert.Equal(OwnerTargetState.Closed, host.TargetState);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "target-", StringComparison.Ordinal));
                Assert.Contains(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "stopped", StringComparison.Ordinal));
            }
        }
        finally
        {
            DestroyWindow(hwnd);
            Directory.Delete(root, recursive: true);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);

    [OptInFact("QUICKCLIP_TEST_OBS_HOST")]
    public void Host_is_killed_when_the_startup_deadline_passes()
    {
        string runtime = Runtime();
        string root = NewDirectory();
        try
        {
            var (host, outcome) = ObsHostProcess.Start(HostPath, runtime, Path.Combine(root, "scratch"), TimeSpan.FromMilliseconds(1));
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.TimedOut, outcome);
                Assert.True(host.HasExited);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "ready", StringComparison.Ordinal));
                Assert.Throws<ArgumentException>(() => Process.GetProcessById(host.ProcessId).Dispose());
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The libraries are copied unchanged from the verified runtime into a generated fixture so the data checks
    // that follow them are reached; only the fixture's copy of data\libobs is altered.
    [OptInTheory("QUICKCLIP_TEST_OBS_HOST")]
    [InlineData("mismatch", "failed payload-mismatch data/default.effect")]
    [InlineData("missing", "failed payload-missing data/solid.effect")]
    [InlineData("extra", "failed payload-extra data/extra.effect")]
    public void Host_refuses_altered_or_extra_libobs_data(string change, string expected)
    {
        string runtime = Runtime();
        string root = NewDirectory();
        try
        {
            string fixture = Path.Combine(root, "runtime");
            string bin = Directory.CreateDirectory(Path.Combine(fixture, "bin", "64bit")).FullName;
            foreach (string name in PinnedLibraries) File.Copy(Path.Combine(runtime, "bin", "64bit", name), Path.Combine(bin, name));
            string data = Directory.CreateDirectory(Path.Combine(fixture, "data", "libobs")).FullName;
            foreach (string file in Directory.EnumerateFiles(Path.Combine(runtime, "data", "libobs"))) File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
            switch (change)
            {
                case "mismatch": File.AppendAllText(Path.Combine(data, "default.effect"), "\n// generated change\n"); break;
                case "missing": File.Delete(Path.Combine(data, "solid.effect")); break;
                default: File.WriteAllText(Path.Combine(data, "extra.effect"), "// generated extra\n"); break;
            }

            var (host, outcome) = ObsHostProcess.Start(HostPath, fixture, Path.Combine(root, "scratch"), TimeSpan.FromSeconds(30));
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.Exited, outcome);
                Assert.Equal(3, host.ExitCode);
                Assert.Contains(ObsHostProcess.Prefix + expected, host.Lines);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "waiting", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A stock module is asked for explicitly; the runtime's libobs pins are still checked first, and only the one
    // module name the gate knows is accepted at all.
    [Theory]
    [InlineData("win-capture", 3, "failed payload-missing obs.dll")]
    [InlineData("obs-browser", 2, "failed arguments")]
    [InlineData("WIN-CAPTURE", 2, "failed arguments")]
    public void Host_checks_a_requested_stock_module_only_after_the_libobs_payload(string module, int exitCode, string expected)
    {
        Assert.True(File.Exists(HostPath), "QuickClip.ObsHost.exe is not in the test output.");
        string root = NewDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "runtime", "bin", "64bit"));
            var (host, outcome) = ObsHostProcess.Start(HostPath, Path.Combine(root, "runtime"), Path.Combine(root, "scratch"), TimeSpan.FromSeconds(30),
                stockModule: module);
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.Exited, outcome);
                Assert.Equal(exitCode, host.ExitCode);
                Assert.Contains(ObsHostProcess.Prefix + expected, host.Lines);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "waiting", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The real pinned runtime with win-capture requested: its files verify, its module ABI resolves, and the gate
    // refuses it before obs_startup because no machine-wide initialization effect is approved. Nothing is opened,
    // initialized or written, and libobs is never started.
    [OptInFact("QUICKCLIP_TEST_OBS_HOST")]
    public void Host_refuses_stock_win_capture_before_libobs_starts_and_changes_nothing()
    {
        string runtime = Runtime();
        string root = NewDirectory();
        string scratch = Path.Combine(root, "scratch");
        try
        {
            string before = Snapshot(runtime);
            var (host, outcome) = ObsHostProcess.Start(HostPath, runtime, scratch, TimeSpan.FromSeconds(30), stockModule: "win-capture");
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.Exited, outcome);
                Assert.Equal(13, host.ExitCode);
                string refused = Assert.Single(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "module-refused win-capture abi=ok ", StringComparison.Ordinal));
                foreach (string effect in ObsStockModuleGate.WinCaptureInitEffects) Assert.Contains("effect:" + effect, refused);
                Assert.Contains(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "waiting", StringComparison.Ordinal));
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "ready", StringComparison.Ordinal)
                    || line.StartsWith(ObsHostProcess.Prefix + "stopped", StringComparison.Ordinal)
                    || line.StartsWith(ObsHostProcess.Prefix + "module-loaded", StringComparison.Ordinal));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Equal(before, Snapshot(runtime));
            output.WriteLine("registry/AppData/ProgramData/payload snapshot: unchanged; scratch: empty");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A generated fixture with the verified libobs payload and the win-capture files; one module file is altered.
    [OptInTheory("QUICKCLIP_TEST_OBS_HOST")]
    [InlineData("dll", "failed payload-mismatch module/obs-plugins/64bit/win-capture.dll")]
    [InlineData("hook", "failed payload-mismatch module/data/obs-plugins/win-capture/graphics-hook64.dll")]
    [InlineData("missing", "failed payload-missing module/data/obs-plugins/win-capture/compatibility.json")]
    public void Host_refuses_an_altered_stock_module_before_it_can_be_told_to_load(string change, string expected)
    {
        string runtime = Runtime();
        string root = NewDirectory();
        try
        {
            string fixture = Path.Combine(root, "runtime");
            string bin = Directory.CreateDirectory(Path.Combine(fixture, "bin", "64bit")).FullName;
            foreach (string name in PinnedLibraries) File.Copy(Path.Combine(runtime, "bin", "64bit", name), Path.Combine(bin, name));
            string data = Directory.CreateDirectory(Path.Combine(fixture, "data", "libobs")).FullName;
            foreach (string file in Directory.EnumerateFiles(Path.Combine(runtime, "data", "libobs"))) File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
            string plugins = Directory.CreateDirectory(Path.Combine(fixture, "obs-plugins", "64bit")).FullName;
            File.Copy(Path.Combine(runtime, "obs-plugins", "64bit", "win-capture.dll"), Path.Combine(plugins, "win-capture.dll"));
            string moduleData = Directory.CreateDirectory(Path.Combine(fixture, "data", "obs-plugins", "win-capture", "locale")).FullName;
            moduleData = Path.GetDirectoryName(moduleData)!;
            foreach (string file in Directory.EnumerateFiles(Path.Combine(runtime, "data", "obs-plugins", "win-capture"))) File.Copy(file, Path.Combine(moduleData, Path.GetFileName(file)));
            File.Copy(Path.Combine(runtime, "data", "obs-plugins", "win-capture", "locale", "en-US.ini"), Path.Combine(moduleData, "locale", "en-US.ini"));
            switch (change)
            {
                case "dll": File.AppendAllText(Path.Combine(plugins, "win-capture.dll"), "generated change"); break;
                case "hook": File.AppendAllText(Path.Combine(moduleData, "graphics-hook64.dll"), "generated change"); break;
                default: File.Delete(Path.Combine(moduleData, "compatibility.json")); break;
            }

            var (host, outcome) = ObsHostProcess.Start(HostPath, fixture, Path.Combine(root, "scratch"), TimeSpan.FromSeconds(30), stockModule: "win-capture");
            using (host)
            {
                Log(host);
                Assert.Equal(ObsHostOutcome.Exited, outcome);
                Assert.Equal(3, host.ExitCode);
                Assert.Contains(ObsHostProcess.Prefix + expected, host.Lines);
                Assert.DoesNotContain(host.Lines, line => line.StartsWith(ObsHostProcess.Prefix + "waiting", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static readonly string[] PinnedLibraries =
    [
        "obs.dll", "libobs-d3d11.dll", "w32-pthreads.dll", "zlib.dll", "avcodec-62.dll", "avformat-62.dll", "avutil-60.dll",
        "swresample-6.dll", "swscale-9.dll", "libx264-164.dll", "librist.dll", "srt.dll", "libobs-winrt.dll",
    ];

    private const int NormalGpuPriority = 2;

    private static int GpuPriority(IntPtr process) =>
        D3DKMTGetProcessSchedulingPriorityClass(process, out int value) == 0 ? value : -1;

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr process, out int priority);

    private static string Runtime()
    {
        string? runtime = Environment.GetEnvironmentVariable("QUICKCLIP_OBS_RUNTIME");
        Assert.False(string.IsNullOrEmpty(runtime), "Set QUICKCLIP_OBS_RUNTIME to the extracted official OBS 32.2.2 portable payload.");
        return Path.GetFullPath(runtime!);
    }

    private static string NewDirectory()
    {
        string parent = Environment.GetEnvironmentVariable("QUICKCLIP_PERSONAL_DATA_DIR") is { Length: > 0 } fixture ? fixture : Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(parent, "obs-host-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    private void Log(ObsHostProcess host)
    {
        foreach (string line in host.Lines) output.WriteLine(line);
        output.WriteLine($"exit code: {host.ExitCode}");
    }

    // libobs and its closure come only from the verified runtime; no plugin, hook or installed OBS is mapped.
    // Other modules are counted, not named, so the evidence carries no software inventory.
    private void CheckModules(int pid, string runtime)
    {
        string bin = Path.Combine(runtime, "bin", "64bit") + "\\";
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        // The .NET install root (shared\Microsoft.NETCore.App\<version>\ is three levels below it) also holds hostfxr.
        string dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..")) + "\\";
        string[] forbidden =
        [
            Path.Combine(runtime, "obs-plugins") + "\\",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "obs-studio") + "\\",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "obs-studio-hook") + "\\",
        ];
        int payload = 0, system = 0, runtimeFiles = 0, hostFiles = 0, other = 0;
        var names = new List<string>();
        using var process = Process.GetProcessById(pid);
        foreach (ProcessModule module in process.Modules)
        {
            string path = module.FileName;
            Assert.DoesNotContain(forbidden, prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("graphics-hook", Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
            if (path.StartsWith(bin, StringComparison.OrdinalIgnoreCase)) { payload++; names.Add(Path.GetFileName(path)); }
            else if (path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) system++;
            else if (path.StartsWith(dotnet, StringComparison.OrdinalIgnoreCase)) runtimeFiles++;
            else if (path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)) hostFiles++;
            else
            {
                other++;
                output.WriteLine($"module outside the expected roots: {OtherRoot(path)}");
            }
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        output.WriteLine($"modules: payload {payload} [{string.Join(", ", names)}], Windows {system}, .NET {runtimeFiles}, host {hostFiles}, other {other}");
        Assert.Contains("obs.dll", names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("libobs-d3d11.dll", names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("w32-pthreads.dll", names, StringComparer.OrdinalIgnoreCase);
    }

    // Names only the kind of location, never the file, so injected third-party modules are noticed without an inventory.
    private static string OtherRoot(string path)
    {
        foreach ((Environment.SpecialFolder folder, string label) in new[]
        {
            (Environment.SpecialFolder.ProgramFiles, "Program Files"),
            (Environment.SpecialFolder.ProgramFilesX86, "Program Files (x86)"),
            (Environment.SpecialFolder.CommonApplicationData, "ProgramData"),
            (Environment.SpecialFolder.UserProfile, "user profile"),
        })
        {
            if (path.StartsWith(Environment.GetFolderPath(folder) + "\\", StringComparison.OrdinalIgnoreCase)) return label;
        }
        return "elsewhere";
    }

    // A digest of read-only observations libobs or an OBS installer could change; only equality is reported.
    private static string Snapshot(string runtime)
    {
        var text = new StringBuilder();
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (string path in new[] { @"Software\Khronos\Vulkan\ImplicitLayers", @"Software\OBS Studio" })
            {
                using RegistryKey? key = hive.OpenSubKey(path);
                text.Append(hive.Name).Append('\\').Append(path).Append('=')
                    .AppendJoin('|', key is null ? new[] { "absent" } : key.GetValueNames().Concat(key.GetSubKeyNames()).Order(StringComparer.Ordinal).ToArray()).Append('\n');
            }
        }
        foreach (string directory in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "obs-studio"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "obs-studio-hook"),
        })
        {
            text.Append(directory).Append('=').Append(Directory.Exists(directory) ? Directory.GetLastWriteTimeUtc(directory).Ticks : -1).Append('\n');
        }
        foreach (string file in Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            text.Append(Path.GetRelativePath(runtime, file)).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        text.Append("runtime-directories=").Append(Directory.EnumerateDirectories(runtime, "*", SearchOption.AllDirectories).Count());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static int Endpoints(int pid) =>
        Count(pid, tcp: true, 2, 20, 24) + Count(pid, tcp: true, 23, 52, 56) + Count(pid, tcp: false, 2, 8, 12) + Count(pid, tcp: false, 23, 24, 28);

    // Rows owned by pid in the TCP (all states) or UDP owner-PID table for one address family.
    private static int Count(int pid, bool tcp, int family, int pidOffset, int rowSize)
    {
        int size = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            IntPtr buffer = size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(size);
            try
            {
                uint status = tcp ? GetExtendedTcpTable(buffer, ref size, false, family, 5, 0) : GetExtendedUdpTable(buffer, ref size, false, family, 1, 0);
                if (status == 122) continue; // ERROR_INSUFFICIENT_BUFFER: size now holds the requirement.
                Assert.Equal(0u, status);
                int rows = Marshal.ReadInt32(buffer), owned = 0;
                for (int i = 0; i < rows; i++)
                    if (Marshal.ReadInt32(buffer, 4 + i * rowSize + pidOffset) == pid) owned++;
                return owned;
            }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        }
        throw new InvalidOperationException("The endpoint table kept growing.");
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
}
