using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QuickClip.ObsHost;

// Starts and stops libobs 32.2.2 with no modules, sources, outputs or hooks, in its own process.
// The libobs signatures, structure layouts, constants and destroy-queue drain are adapted from
// Kairos 1.1.2 (2df7237c) src/Kairos/Native/Obs.cs, Engine/ObsHost.cs and Engine/ObsLog.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Kairos's working-directory change, priority raises
// and module loading are deliberately not carried over.
//
// Protocol: stdout lines start with "qc-obs-host: ". The host prints "waiting", loads nothing
// until it reads "start", prints "ready" after video and audio reset, and shuts down on "stop"
// or end of input.
internal static unsafe class Program
{
    private const string Prefix = "qc-obs-host: ";
    private const string ExpectedVersion = "32.2.2";
    private const int Ok = 0, BadArguments = 2, PayloadMismatch = 3, LoadFailed = 4, WrongVersion = 5,
        StartupFailed = 6, AudioFailed = 7, VideoFailed = 8, ProtocolTimeout = 9, Unexpected = 10;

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
        if (!TryParse(args, out string runtime, out string scratch, out int startTimeoutMs))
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
            foreach ((string name, string sha) in Pinned)
            {
                string path = Path.Combine(bin, name);
                FileStream stream;
                try
                {
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                    stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Emit("failed payload-missing " + name);
                    return PayloadMismatch;
                }
                locks.Add(stream);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(sha, StringComparison.Ordinal))
                {
                    Emit("failed payload-mismatch " + name);
                    return PayloadMismatch;
                }
            }
            if (!File.Exists(Path.Combine(data, "default.effect")))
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
            return Host(bin, data, scratch);
        }
        finally
        {
            foreach (FileStream stream in locks) stream.Dispose();
        }
    }

    private static int Host(string bin, string data, string scratch)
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
            else if (ForeignPinnedModule(bin) is string foreign)
            {
                Emit("failed module-origin " + foreign);
                result = LoadFailed;
            }
            else
            {
                Emit($"ready gpu-priority={gpuBefore}->{GpuPriority(self)} priority-class=0x{cpuBefore:X}->0x{GetPriorityClass(self):X}");
                string? line;
                while ((line = Console.In.ReadLine()) is not null && line.Trim() != "stop") { }
                Emit(line is null ? "stopping end-of-input" : "stopping");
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

    private static bool TryParse(string[] args, out string runtime, out string scratch, out int startTimeoutMs)
    {
        runtime = scratch = "";
        startTimeoutMs = 10_000;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--runtime": runtime = args[i + 1]; break;
                case "--scratch": scratch = args[i + 1]; break;
                case "--start-timeout-ms" when int.TryParse(args[i + 1], out int ms) && ms is > 0 and <= 600_000: startTimeoutMs = ms; break;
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

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int __stdio_common_vsprintf(ulong options, byte* buffer, nuint count, IntPtr format, IntPtr locale, IntPtr args);
}
