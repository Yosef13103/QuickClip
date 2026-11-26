using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using QuickClip.Recording.Obs;

namespace QuickClip.ObsHost;

// Starts and stops libobs 32.2.2 in its own process with no modules, outputs or hooks; the only source is a
// built-in empty private scene shown briefly to prove the render path. The GPU scheduling priority that
// libobs-d3d11 raises during device creation is returned to normal.
// The libobs signatures, structure layouts, constants and destroy-queue drain are adapted from
// Kairos 1.1.2 (2df7237c) src/Kairos/Native/Obs.cs, Engine/ObsHost.cs and Engine/ObsLog.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Kairos's working-directory change, priority raises
// and module loading are deliberately not carried over.
//
// Protocol: stdout lines start with "qc-obs-host: ". The host prints "waiting", loads nothing
// until it reads "start", prints "ready" after video and audio reset, and shuts down on "stop"
// or end of input. Only with "--target-control on" does it consider "target ..." lines (ObsGameTarget.cs): one
// exact window is admitted, re-checked and revoked, but no capture module is loaded, so no source is created.
internal static unsafe class Program
{
    private const string Prefix = "qc-obs-host: ";
    private const string ExpectedVersion = "32.2.2";
    private const int Ok = 0, BadArguments = 2, PayloadMismatch = 3, LoadFailed = 4, WrongVersion = 5,
        StartupFailed = 6, AudioFailed = 7, VideoFailed = 8, ProtocolTimeout = 9, Unexpected = 10,
        PriorityFailed = 11, SourceFailed = 12;

    // Official OBS-Studio-32.2.2-Windows-x64.zip, bin\64bit: obs.dll, its complete non-system import closure, and
    // libobs-winrt.dll, which the libobs graphics thread loads by name (its own imports are obs.dll and System32).
    private static readonly (string Name, string Sha256)[] Pinned =
    [
        ("obs.dll", "9B9A76F64A1D27262209F1CFBEAF6D57A175CC4E823C71882BB7D5B5AB99BDCF"),
        ("libobs-d3d11.dll", "A2A065786F146EEE219031BC9A28845CFF78ABF570296E88DD5AD051ABB8188F"),
        ("w32-pthreads.dll", "C9A86555A0BC49A57E4FABB4D2AE384CE585BF744E41809DF851B5395727A674"),
        ("zlib.dll", "2AD224C19800E03B741DE2BD1364DE9A2A7165B79BC03FB7125D66F7EDD3D0D5"),
        ("avcodec-62.dll", "FC92FDFAB7B36D35ADBE2670238E03DA2FB640B4F84FB575BAA3E5440168C1FF"),
        ("avformat-62.dll", "49735CE444AB91202F5E18FEA57B182C8CBF6D68E5B2474A3D866FD9CF5B6E51"),
        ("avutil-60.dll", "91A0CCADFF6431B58EFD02CCA64B36BEF547D634D79566B9B019232D441B06EE"),
        ("swresample-6.dll", "786BDB932EED3FEB588BA6957D277273A19367CC678E79C628EA7B31CADE49D9"),
        ("swscale-9.dll", "E254F3CB131035214E152146016ABD08CCA3DC12C8D810E2809F27E363654C1C"),
        ("libx264-164.dll", "87BF8A8331691B32CF6C8E9B282C9C2A825ED0B83EBA0F24E539F667C042684E"),
        ("librist.dll", "96463308FF07C31F1BD768CB842B05C4965191CBF080EEADD3B34738D1816059"),
        ("srt.dll", "4BC716719B6F142D60621D992B695E9D83AEACD8019C2C491AE8A7E6ACA00737"),
        ("libobs-winrt.dll", "A77AE0EC5C2C23685D3C6DA15B6CB3339CE3EB7B528E52E969252B8C3F2639F1"),
    ];

    // The complete data\libobs directory of the same archive. libobs compiles these effects on demand, so the
    // exact set is verified and locked rather than the files reset happens to read.
    private static readonly (string Name, string Sha256)[] PinnedData =
    [
        ("area.effect", "3BF632F2AB2056CCAF74C1F56A34CADD5B29812CDB7CF967BF3E53757540CAA8"),
        ("bicubic_scale.effect", "A962B315CD03C3149DEDBFD128F5563CB6DF669DDE198A7632DE76C86E93C055"),
        ("bilinear_lowres_scale.effect", "EEBFD026DE29E8ECF62D90AE9646ECDD55FF2731CBCC366B47B5353C85965FA0"),
        ("color.effect", "5FE89AF99F707429BAE0985B65B93473547513EDC5F83C43738CA09CE3D0EEBE"),
        ("default_rect.effect", "45325B60C89C13FAEFD0533F34EEA048AD7EFB07C68EC5104F6B1F2EA44B615B"),
        ("default.effect", "707EF4C3B382BF55A250BCDF5B3A3A6E02979BD6E39B7F6DB9DD85FD06CB0CAF"),
        ("deinterlace_base.effect", "9C1735216BC3268791F711F821C935A8DE3FDEA0559D4031658050F6EE38221F"),
        ("deinterlace_blend_2x.effect", "A3D8C06245411E3E7A9F1BF0E185848DE8A542A16E42B7EECBF6CCDC4986445A"),
        ("deinterlace_blend.effect", "7CDD736089D0034B62FACFE17EC71DF6C347AEDD729E75C80F3842D50FACAB9C"),
        ("deinterlace_discard_2x.effect", "A67FA144B413473506C05EA923ADF62216D0CA9BCF2457861ED6987A58DE8283"),
        ("deinterlace_discard.effect", "E3F8E4F257CB18815F4E25493D3E385C2A7CB3D940556DD9C5D662561F7D08E9"),
        ("deinterlace_linear_2x.effect", "3F8565706207A1BB0CA672444DC47525C6B7ADC55C5A90A0BCB4044322D56A10"),
        ("deinterlace_linear.effect", "555E40CB29F9DC7CAB478D55A1717468835DFDEA7236D297F829C50AD366BD8D"),
        ("deinterlace_yadif_2x.effect", "AB376F38A814ED99C92133AABF430D9D7B52675BC5439813007A7C2AEAC960AC"),
        ("deinterlace_yadif.effect", "E627A3007DA2A896EFDC38D6FA7BE98A49446CC6B109D6AE0BB0F8F8A55E280D"),
        ("format_conversion.effect", "A11DD9A6D6924BFFE8EAAF52B31354F5714418332A046C8A1A922BC6BA5D5A07"),
        ("lanczos_scale.effect", "1219F404147DE1E0D97E489F7E05477B9CE08E0705B53DBBC3DEF036FACE9EC9"),
        ("opaque.effect", "CA56AFB3EF6D174DF1D5C7286EB5CEB98063D792B377285B6BE0D9421C312BF8"),
        ("premultiplied_alpha.effect", "3E299B84421F31B1E088E1BDC2325A69917A85BF3EB3D8D0D8EC7FAE93EC5600"),
        ("repeat.effect", "CF0A3D164891BC27DD525C3D1530721697892CADD8773D7067DFCC40B1F53194"),
        ("solid.effect", "8785767DDD87A2BE6F7F29FB7C3C2FD71816B0CD120CE2535CEB0C3E575A49AB"),
    ];

    private static int _warnings, _errors, _forwarded;

    private static int Main(string[] args)
    {
        // UTF-8 protocol output without changing the console code page.
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        try { return Run(args); }
        catch (Exception ex)
        {
            Emit("failed unexpected " + ex.GetType().Name);
            return Unexpected;
        }
    }

    private static int Run(string[] args)
    {
        if (!TryParse(args, out string runtime, out string scratch, out int startTimeoutMs, out bool targetControl))
        {
            Emit("failed arguments");
            return BadArguments;
        }
        // libobs looks for data/libobs/ and ../../data/libobs/ in the working directory before the
        // pinned runtime, so the launcher starts the host in a fresh empty directory with neither.
        string cwd = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        if (!string.Equals(cwd, scratch, StringComparison.OrdinalIgnoreCase)
            || Directory.EnumerateFileSystemEntries(scratch).Any()
            || Directory.Exists(Path.Combine(scratch, "..", "..", "data", "libobs")))
        {
            Emit("failed working-directory");
            return BadArguments;
        }

        string bin = Path.Combine(runtime, "bin", "64bit");
        string data = Path.Combine(runtime, "data", "libobs");
        // Held without write or delete sharing until exit, so a verified file cannot be replaced before the loader maps it.
        var locks = new List<FileStream>();
        try
        {
            if (VerifyPins(bin, "", Pinned, locks) is string binFailure)
            {
                Emit(binFailure);
                return PayloadMismatch;
            }
            // Data is verified after the libraries; an extra entry could be picked up by a by-name lookup.
            if (VerifyPins(data, "data/", PinnedData, locks) is string dataFailure)
            {
                Emit(dataFailure);
                return PayloadMismatch;
            }
            try
            {
                var expected = PinnedData.Select(pin => pin.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (Directory.EnumerateFileSystemEntries(data).Select(Path.GetFileName).FirstOrDefault(n => !expected.Contains(n!)) is string extra)
                {
                    Emit("failed payload-extra data/" + (extra.Length <= 64 ? extra : "?"));
                    return PayloadMismatch;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Emit("failed payload-missing data");
                return PayloadMismatch;
            }

            Emit("waiting pid=" + Environment.ProcessId);
            var command = Task.Run(Console.In.ReadLine);
            if (!command.Wait(startTimeoutMs) || command.Result?.Trim() != "start")
            {
                Emit("failed no-start");
                return ProtocolTimeout;
            }
            return Host(bin, data, scratch, targetControl);
        }
        finally
        {
            foreach (FileStream stream in locks) stream.Dispose();
        }
    }

    private static int Host(string bin, string data, string scratch, bool targetControl)
    {
        IntPtr self = GetCurrentProcess();
        int gpuBefore = GpuPriority(self);
        uint cpuBefore = GetPriorityClass(self);

        // Only the application directory, the pinned runtime and System32: never PATH, the working
        // directory or an installed OBS.
        if (!SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs) || AddDllDirectory(bin) == IntPtr.Zero)
        {
            Emit("failed load-policy");
            return LoadFailed;
        }
        IntPtr obs = LoadLibraryExW(Path.Combine(bin, "obs.dll"), IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);
        if (obs == IntPtr.Zero)
        {
            Emit("failed load 0x" + Marshal.GetLastPInvokeError().ToString("X8"));
            return LoadFailed;
        }
        Libobs api;
        try { api = new Libobs(obs); }
        catch (EntryPointNotFoundException)
        {
            Emit("failed exports");
            return LoadFailed;
        }

        api.SetLogHandler(&OnLog, IntPtr.Zero);
        string version = Marshal.PtrToStringUTF8((IntPtr)api.GetVersionString()) ?? "";
        if (version != ExpectedVersion)
        {
            Emit("failed version " + (version.Length <= 32 ? version : "?"));
            return WrongVersion;
        }

        string moduleConfig = scratch.Replace('\\', '/') + "/plugin_config/";
        if (!WithUtf8("en-US", locale => WithUtf8(moduleConfig, config => api.Startup(locale, config, IntPtr.Zero))))
        {
            Emit("failed startup");
            return StartupFailed;
        }
        int result = Ok;
        IntPtr graphics = Marshal.StringToCoTaskMemUTF8("libobs-d3d11");
        try
        {
            WithUtf8(data.Replace('\\', '/') + "/", path => { api.AddDataPath(path); return true; });
            var audio = new ObsAudioInfo { SamplesPerSec = 48000, Speakers = SpeakersStereo };
            var video = new ObsVideoInfo
            {
                GraphicsModule = graphics, FpsNum = 30, FpsDen = 1,
                BaseWidth = 640, BaseHeight = 360, OutputWidth = 640, OutputHeight = 360,
                OutputFormat = VideoFormatNv12, Adapter = 0, GpuConversion = 1,
                Colorspace = VideoCs709, Range = VideoRangePartial, ScaleType = ScaleBicubic,
            };
            int videoResult;
            if (api.ResetAudio(&audio) == 0)
            {
                Emit("failed audio-reset");
                result = AudioFailed;
            }
            else if ((videoResult = api.ResetVideo(&video)) != VideoSuccess)
            {
                Emit("failed video-reset " + videoResult);
                result = VideoFailed;
            }
            else
            {
                // libobs-d3d11 raises this process to REALTIME (HIGH with hardware scheduling) and the device's
                // GPU thread priority while it creates the device. The host must not compete with the game it
                // records, so both are returned to normal and checked again after a source has rendered.
                string raised = Priorities(api, self);
                bool lowered = LowerPriorities(api, self);
                string afterReset = Priorities(api, self);
                uint frames = 0;
                if (!lowered || afterReset != NormalPriorities)
                {
                    Emit($"failed gpu-priority {gpuBefore}->{raised}->{afterReset}");
                    result = PriorityFailed;
                }
                else if (!SceneLifecycle(api, out frames))
                {
                    Emit("failed scene-lifecycle frames=" + frames);
                    result = SourceFailed;
                }
                else if (Priorities(api, self) is var afterScene && afterScene != NormalPriorities)
                {
                    Emit($"failed gpu-priority-after-scene {afterScene}");
                    result = PriorityFailed;
                }
                else if (ForeignPinnedModule(bin) is string foreign)
                {
                    Emit("failed module-origin " + foreign);
                    result = LoadFailed;
                }
                else
                {
                    Emit($"ready gpu-priority={gpuBefore}->{raised}->{afterReset} scene-frames={frames} " +
                         $"priority-class=0x{cpuBefore:X}->0x{GetPriorityClass(self):X}");
                    bool endOfInput = CommandLoop(new ObsTargetControl(targetControl, Win32TargetProbe.Instance, (uint)Environment.ProcessId));
                    Emit((endOfInput ? "stopping end-of-input" : "stopping") + " gpu-priority=" + Priorities(api, self));
                }
            }
        }
        finally
        {
            for (int i = 0; i < 10 && api.WaitForDestroyQueue() != 0; i++) { }
            api.Shutdown();
            Marshal.FreeCoTaskMem(graphics);
        }
        string after = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        Emit($"stopped initialized={api.Initialized()} allocs={api.Allocations()} warnings={_warnings} errors={_errors} " +
             $"cwd={(string.Equals(after, scratch, StringComparison.OrdinalIgnoreCase) ? "unchanged" : "changed")}");
        return result;
    }

    /// <summary>
    /// Reads commands until "stop" (false) or end of input (true). A held target is re-checked every 250 ms and
    /// discarded as soon as it no longer matches; whatever is held is released before the host stops.
    /// </summary>
    private static bool CommandLoop(ObsTargetControl targets)
    {
        Task<string?> pending = Task.Run(Console.In.ReadLine);
        while (true)
        {
            if (!pending.Wait(250))
            {
                if (targets.Poll() is string revoked) Emit(revoked);
                continue;
            }
            string? line = pending.Result?.Trim();
            if (line is null || line == "stop")
            {
                if (targets.Stop(line is null) is string released) Emit(released);
                return line is null;
            }
            if (targets.Handle(line) is string response) Emit(response);
            pending = Task.Run(Console.In.ReadLine);
        }
    }

    private static bool TryParse(string[] args, out string runtime, out string scratch, out int startTimeoutMs, out bool targetControl)
    {
        runtime = scratch = "";
        startTimeoutMs = 10_000;
        targetControl = false;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--runtime": runtime = args[i + 1]; break;
                case "--scratch": scratch = args[i + 1]; break;
                case "--start-timeout-ms" when int.TryParse(args[i + 1], out int ms) && ms is > 0 and <= 600_000: startTimeoutMs = ms; break;
                case "--target-control" when args[i + 1] is "on" or "off": targetControl = args[i + 1] == "on"; break;
                default: return false;
            }
        }
        if (args.Length % 2 != 0 || !Path.IsPathFullyQualified(runtime) || !Path.IsPathFullyQualified(scratch)
            || !Directory.Exists(runtime) || !Directory.Exists(scratch))
            return false;
        runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime));
        scratch = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scratch));
        return true;
    }

    /// <summary>The first pinned library that libobs mapped from anywhere other than the verified runtime.</summary>
    private static string? ForeignPinnedModule(string bin)
    {
        var buffer = new char[1024];
        foreach ((string name, _) in Pinned)
        {
            IntPtr module = GetModuleHandleW(name);
            if (module == IntPtr.Zero) continue; // Not every closure library is mapped by a module-free start.
            uint length = GetModuleFileNameW(module, buffer, (uint)buffer.Length);
            string path = new(buffer, 0, (int)length);
            if (!string.Equals(path, Path.Combine(bin, name), StringComparison.OrdinalIgnoreCase)) return name;
        }
        return null;
    }

    /// <summary>Hashes and share-locks each pinned file in <paramref name="directory"/>; the first failure, or null.</summary>
    private static string? VerifyPins(string directory, string label, (string Name, string Sha256)[] pins, List<FileStream> locks)
    {
        foreach ((string name, string sha) in pins)
        {
            string path = Path.Combine(directory, name);
            FileStream stream;
            try
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "failed payload-missing " + label + name;
            }
            locks.Add(stream);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(sha, StringComparison.Ordinal))
                return "failed payload-mismatch " + label + name;
        }
        return null;
    }

    private const int GpuSchedulingNormal = 2;
    private const string NormalPriorities = "2/0";

    /// <summary>"process/device": the D3DKMT scheduling class of this process and the libobs device's GPU thread priority.</summary>
    private static string Priorities(Libobs api, IntPtr self)
    {
        int device = int.MinValue;
        WithDxgiDevice(api, dxgi =>
        {
            int value;
            if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)VTable(dxgi, 11))(dxgi, &value) >= 0) device = value;
            return true;
        });
        return GpuPriority(self) + "/" + (device == int.MinValue ? "?" : device.ToString());
    }

    private static bool LowerPriorities(Libobs api, IntPtr self) =>
        D3DKMTSetProcessSchedulingPriorityClass(self, GpuSchedulingNormal) == 0
        && WithDxgiDevice(api, dxgi => ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)VTable(dxgi, 10))(dxgi, 0) >= 0);

    /// <summary>Runs <paramref name="use"/> on the libobs device's IDXGIDevice inside the graphics context.</summary>
    private static bool WithDxgiDevice(Libobs api, Func<IntPtr, bool> use)
    {
        api.EnterGraphics();
        try
        {
            IntPtr device = api.GetDeviceObject(); // ID3D11Device*, owned by libobs; not released here.
            if (device == IntPtr.Zero) return false;
            Guid iid = IidDxgiDevice;
            IntPtr dxgi;
            if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VTable(device, 0))(device, &iid, &dxgi) < 0 || dxgi == IntPtr.Zero)
                return false;
            try { return use(dxgi); }
            finally { ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VTable(dxgi, 2))(dxgi); }
        }
        finally
        {
            api.LeaveGraphics();
        }
    }

    private static IntPtr VTable(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

    // IDXGIDevice; vtable 0 QueryInterface, 2 Release, 10 SetGPUThreadPriority, 11 GetGPUThreadPriority.
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    /// <summary>
    /// Shows an empty private libobs scene on output channel 0 until the graphics thread has rendered a few
    /// frames, then clears the channel and releases it. A scene is built into libobs, so no module is loaded.
    /// </summary>
    private static bool SceneLifecycle(Libobs api, out uint frames)
    {
        frames = 0;
        IntPtr name = Marshal.StringToCoTaskMemUTF8("qc-probe-scene");
        IntPtr scene = api.CreatePrivateScene(name);
        Marshal.FreeCoTaskMem(name);
        if (scene == IntPtr.Zero) return false;
        try
        {
            IntPtr source = api.SceneSource(scene);
            if (source == IntPtr.Zero) return false;
            uint start = api.TotalFrames();
            api.SetOutputSource(0, source);
            long deadline = Environment.TickCount64 + 3000;
            while ((frames = api.TotalFrames() - start) < 5 && Environment.TickCount64 < deadline) Thread.Sleep(15);
            api.SetOutputSource(0, IntPtr.Zero);
            return frames >= 5;
        }
        finally
        {
            api.SetOutputSource(0, IntPtr.Zero);
            api.ReleaseScene(scene);
            for (int i = 0; i < 10 && api.WaitForDestroyQueue() != 0; i++) { }
        }
    }

    private static int GpuPriority(IntPtr process) =>
        D3DKMTGetProcessSchedulingPriorityClass(process, out int value) == 0 ? value : -1;

    private static bool WithUtf8(string value, Func<IntPtr, bool> use)
    {
        IntPtr text = Marshal.StringToCoTaskMemUTF8(value);
        try { return use(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    private static void Emit(string message) => Console.Out.WriteLine(Prefix + message);

    // Forwards only libobs warnings and errors, bounded and without the user's folder name. Information lines
    // describe the hardware and system and never leave this process.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLog(int level, IntPtr format, IntPtr args, IntPtr param)
    {
        try
        {
            if (level > LogWarning) return;
            if (level <= LogError) Interlocked.Increment(ref _errors);
            else Interlocked.Increment(ref _warnings);
            if (Interlocked.Increment(ref _forwarded) > 50) return;
            byte* buffer = stackalloc byte[1024];
            int n = __stdio_common_vsprintf(StandardSnprintfBehavior, buffer, 1024, format, IntPtr.Zero, args);
            string text = n < 0 ? "?" : Encoding.UTF8.GetString(buffer, Math.Min(n, 1023));
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length >= 4)
                text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
                    .Replace(profile.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            text = text.ReplaceLineEndings(" ");
            Emit((level <= LogError ? "log error " : "log warning ") + (text.Length <= 240 ? text : text[..240]));
        }
        catch
        {
            // Never let an exception cross back into libobs.
        }
    }

    private const int LogError = 100, LogWarning = 200;
    private const ulong StandardSnprintfBehavior = 0x2;
    private const int VideoFormatNv12 = 2, VideoCs709 = 2, VideoRangePartial = 1, ScaleBicubic = 2, SpeakersStereo = 2, VideoSuccess = 0;
    private const uint LoadLibrarySearchDllLoadDir = 0x100, LoadLibrarySearchDefaultDirs = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ObsVideoInfo
    {
        public IntPtr GraphicsModule;
        public uint FpsNum, FpsDen, BaseWidth, BaseHeight, OutputWidth, OutputHeight;
        public int OutputFormat;
        public uint Adapter;
        public byte GpuConversion;
        public int Colorspace, Range, ScaleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObsAudioInfo
    {
        public uint SamplesPerSec;
        public int Speakers;
    }

    // Resolved from the explicitly loaded obs.dll handle, never by name search.
    private readonly struct Libobs(IntPtr module)
    {
        private readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, byte> _startup = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, byte>)NativeLibrary.GetExport(module, "obs_startup");
        private readonly delegate* unmanaged[Cdecl]<void> _shutdown = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(module, "obs_shutdown");
        private readonly delegate* unmanaged[Cdecl]<byte> _initialized = (delegate* unmanaged[Cdecl]<byte>)NativeLibrary.GetExport(module, "obs_initialized");
        private readonly delegate* unmanaged[Cdecl]<byte> _waitForDestroyQueue = (delegate* unmanaged[Cdecl]<byte>)NativeLibrary.GetExport(module, "obs_wait_for_destroy_queue");
        private readonly delegate* unmanaged[Cdecl]<ObsVideoInfo*, int> _resetVideo = (delegate* unmanaged[Cdecl]<ObsVideoInfo*, int>)NativeLibrary.GetExport(module, "obs_reset_video");
        private readonly delegate* unmanaged[Cdecl]<ObsAudioInfo*, byte> _resetAudio = (delegate* unmanaged[Cdecl]<ObsAudioInfo*, byte>)NativeLibrary.GetExport(module, "obs_reset_audio");
        private readonly delegate* unmanaged[Cdecl]<IntPtr, void> _addDataPath = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(module, "obs_add_data_path");
        private readonly delegate* unmanaged[Cdecl]<byte*> _versionString = (delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(module, "obs_get_version_string");
        private readonly delegate* unmanaged[Cdecl]<long> _allocations = (delegate* unmanaged[Cdecl]<long>)NativeLibrary.GetExport(module, "bnum_allocs");
        private readonly delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, IntPtr, void>, IntPtr, void> _setLogHandler =
            (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, IntPtr, void>, IntPtr, void>)NativeLibrary.GetExport(module, "base_set_log_handler");

        private readonly delegate* unmanaged[Cdecl]<void> _enterGraphics = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(module, "obs_enter_graphics");
        private readonly delegate* unmanaged[Cdecl]<void> _leaveGraphics = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(module, "obs_leave_graphics");
        private readonly delegate* unmanaged[Cdecl]<IntPtr> _deviceObject = (delegate* unmanaged[Cdecl]<IntPtr>)NativeLibrary.GetExport(module, "gs_get_device_obj");
        private readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _createPrivateScene = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)NativeLibrary.GetExport(module, "obs_scene_create_private");
        private readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _sceneSource = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)NativeLibrary.GetExport(module, "obs_scene_get_source");
        private readonly delegate* unmanaged[Cdecl]<IntPtr, void> _releaseScene = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(module, "obs_scene_release");
        private readonly delegate* unmanaged[Cdecl]<uint, IntPtr, void> _setOutputSource = (delegate* unmanaged[Cdecl]<uint, IntPtr, void>)NativeLibrary.GetExport(module, "obs_set_output_source");
        private readonly delegate* unmanaged[Cdecl]<uint> _totalFrames = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(module, "obs_get_total_frames");

        public void EnterGraphics() => _enterGraphics();
        public void LeaveGraphics() => _leaveGraphics();
        public IntPtr GetDeviceObject() => _deviceObject();
        public IntPtr CreatePrivateScene(IntPtr name) => _createPrivateScene(name);
        public IntPtr SceneSource(IntPtr scene) => _sceneSource(scene);
        public void ReleaseScene(IntPtr scene) => _releaseScene(scene);
        public void SetOutputSource(uint channel, IntPtr source) => _setOutputSource(channel, source);
        public uint TotalFrames() => _totalFrames();
        public bool Startup(IntPtr locale, IntPtr moduleConfig, IntPtr store) => _startup(locale, moduleConfig, store) != 0;
        public void Shutdown() => _shutdown();
        public bool Initialized() => _initialized() != 0;
        public byte WaitForDestroyQueue() => _waitForDestroyQueue();
        public int ResetVideo(ObsVideoInfo* info) => _resetVideo(info);
        public byte ResetAudio(ObsAudioInfo* info) => _resetAudio(info);
        public void AddDataPath(IntPtr path) => _addDataPath(path);
        public byte* GetVersionString() => _versionString();
        public long Allocations() => _allocations();
        public void SetLogHandler(delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, IntPtr, void> handler, IntPtr param) => _setLogHandler(handler, param);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string directory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(IntPtr module, [Out] char[] path, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetPriorityClass(IntPtr process);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr process, out int priority);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int __stdio_common_vsprintf(ulong options, byte* buffer, nuint count, IntPtr format, IntPtr locale, IntPtr args);
}
