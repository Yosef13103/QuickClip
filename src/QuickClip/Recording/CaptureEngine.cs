using System.Runtime.InteropServices;
using QuickClip.Recording.Companion;

namespace QuickClip.Recording;

/// <summary>P/Invoke surface of QuickClipCapture.dll (src/QuickClip.Capture). Struct layouts mirror Engine.h.</summary>
internal static partial class CaptureEngine
{
    internal enum MonitorBackend { Automatic, DesktopDuplication, GraphicsCapture, MonitorOnlyDuplication, MonitorOnlyGraphics, DiscordDwmMirror, GameWindowGraphics, GameDisplayFallback }
    internal enum VideoLoss { None, Interrupted, WindowChanged, WindowMinimized, WindowOccluded, WindowHidden }
    internal readonly record struct StartResult(string? Error, bool WindowUnavailable = false);
    internal enum NvencSpeed { BalancedP4, FasterP3, FastestP2 }
    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoOptions
    {
        public MonitorBackend Backend;
        public NvencSpeed Preset;
        public int Diagnostics;
    }
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GameWindow(IntPtr Handle, uint Thread, uint Process, long Started, IntPtr Monitor = default);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DiscordConfig(int MainWidth, int AllowWide, IntPtr ImagePath, long GrantUntil);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct DiscordLayout(long Sequence, long FrameUs, int SourceRevision,
        int DrawableMask, int DrawableCount, int MainDrawable, int Wide, int Width, int Height, int Placeholder);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct DiscordTile(int Left, int Top, int Right, int Bottom);

    private const string Dll = "QuickClipCapture.dll";

    [StructLayout(LayoutKind.Sequential)]
    public struct Config
    {
        public IntPtr MonitorDevice;
        public int Fps;
        public int OutWidth;
        public int OutHeight;
        public int AspectWidth, AspectHeight;
        public IntPtr Encoder;
        public int VideoKbps;
        public int AudioKbps;
        public int BufferSeconds;
        public int CaptureCursor;
        public int SplitChat;
        public int SplitMusic;
        public int MicCount;
        public IntPtr MicDeviceIds;
        public IntPtr MicTitles;
        public int MicSeparate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Stats
    {
        public int Running;
        public int Width;
        public int Height;
        public double Fps;
        public long BufferBytes;
        public double BufferSeconds;
        public long DroppedFrames;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayMemoryStats
    {
        public long VideoPayloadBytes, AudioPayloadBytes, VideoPackets, AudioPackets;
        public long RetainedSpanUs, VideoSpanUs, ReferencedBufferBytes, SideDataBytes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct Output
    {
        public int Adapter;
        public int OutputIndex;
        public int Left, Top, Right, Bottom;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string AdapterName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct AudioDevice
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        public int IsDefault;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EndpointConfig
    {
        public int Flow;
        public IntPtr DeviceId;
        public IntPtr Title;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void LogCallback(DiagnosticCategory category, DiagnosticSeverity severity, IntPtr message, int code);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate void EndpointCallback(int flow, [MarshalAs(UnmanagedType.LPWStr)] string id,
        [MarshalAs(UnmanagedType.LPWStr)] string name, int isDefault);

    private static class DiagnosticCallback
    {
        internal static readonly LogCallback Handle = (category, severity, message, code) =>
        {
            if (!Log.Enabled) return;
            if (Marshal.PtrToStringUTF8(message) is { } summary)
                Log.Native(category, severity, summary, code == 0 ? null : code);
        };
    }
    private static readonly object InitializationGate = new();
    private static bool _initialized;
    private static bool _diagnosticLogging;

    public static bool IsAvailable => File.Exists(Path.Combine(AppContext.BaseDirectory, Dll));

    /// <summary>Points the loader at the bundled FFmpeg DLLs the engine links against. Call before any other method.</summary>
    public static void Initialize()
    {
        lock (InitializationGate)
        {
            if (_initialized) return;
            SetDllDirectory(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
            _diagnosticLogging = Log.Enabled;
            qc_set_diagnostic_log(_diagnosticLogging ? DiagnosticCallback.Handle : null);
            Volatile.Write(ref _initialized, true);
        }
    }

    internal static void UpdateDiagnosticLogging()
    {
        lock (InitializationGate)
        {
            bool enabled = Log.Enabled;
            if (!_initialized || _diagnosticLogging == enabled) return;
            qc_set_diagnostic_log(enabled ? DiagnosticCallback.Handle : null);
            _diagnosticLogging = enabled;
        }
    }

    public static IReadOnlyList<Output> EnumOutputs()
    {
        var buffer = new Output[16];
        int n = qc_enum_outputs(buffer, buffer.Length);
        return buffer.Take(Math.Min(n, buffer.Length)).ToList();
    }

    public static IReadOnlyList<AudioDevice> EnumMicrophones()
    {
        var buffer = new AudioDevice[32];
        int n = qc_enum_microphones(buffer, buffer.Length);
        return buffer.Take(Math.Min(n, buffer.Length)).ToList();
    }

    public static IReadOnlyList<AudioEndpoint> EnumAudioEndpoints()
    {
        var endpoints = new List<AudioEndpoint>();
        qc_enum_audio_endpoints((flow, id, name, isDefault) => endpoints.Add(new AudioEndpoint((EndpointFlow)flow, id, name, isDefault != 0)));
        return endpoints;
    }

    /// <param name="aspect">Record only the centered part of the monitor with this shape ("16:9"), or "" for all of it.
    /// The engine works the area out itself, again after a display change.</param>
    /// <param name="outWidth">Size to scale the area to, or 0 for its native size.</param>
    /// <param name="mics">Microphones to record (see <see cref="Microphones.Plan"/>).</param>
    /// <param name="separateMics">Each microphone on its own track, named by its title, instead of all on one Mic track.</param>
    public static string? Start(string monitorDevice, string aspect, int fps, int outWidth, int outHeight, string encoder, int videoKbps,
        int audioKbps, int bufferSeconds, bool cursor, bool splitChat, bool splitMusic, IReadOnlyList<Microphones.Input> mics,
        bool separateMics, IReadOnlyList<EndpointTrack>? endpointTracks = null, VideoOptions video = default, string? displayIdentity = null, WindowOwner? game = null,
        DiscordGroupDecision? companion = null, DiscordCompositionOptions? composition = null, long discordGrantUntil = 0) =>
        StartWithStatus(monitorDevice, aspect, fps, outWidth, outHeight, encoder, videoKbps, audioKbps,
            bufferSeconds, cursor, splitChat, splitMusic, mics, separateMics, endpointTracks, video,
            displayIdentity, game, companion, composition, discordGrantUntil).Error;

    internal static StartResult StartWithStatus(string monitorDevice, string aspect, int fps, int outWidth, int outHeight,
        string encoder, int videoKbps, int audioKbps, int bufferSeconds, bool cursor, bool splitChat, bool splitMusic,
        IReadOnlyList<Microphones.Input> mics, bool separateMics, IReadOnlyList<EndpointTrack>? endpointTracks,
        VideoOptions video, string? displayIdentity, WindowOwner? game, DiscordGroupDecision? companion,
        DiscordCompositionOptions? composition = null, long discordGrantUntil = 0,
        Func<WindowOwner, IntPtr>? discordMonitor = null)
    {
        var strings = new List<IntPtr>();
        IntPtr Uni(string? s) { var p = s == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(s); strings.Add(p); return p; }
        IntPtr UniArray(IEnumerable<string> items)
        {
            var pointers = items.Select(Uni).ToList();
            var array = Marshal.AllocHGlobal(IntPtr.Size * Math.Max(1, pointers.Count));
            strings.Add(array);
            for (int i = 0; i < pointers.Count; i++) Marshal.WriteIntPtr(array, i * IntPtr.Size, pointers[i]);
            return array;
        }
        try
        {
            var config = new Config
            {
                MonitorDevice = Uni(monitorDevice),
                Fps = fps,
                OutWidth = outWidth,
                OutHeight = outHeight,
                AspectWidth = RecordingPresets.ParseAspect(aspect).Width,
                AspectHeight = RecordingPresets.ParseAspect(aspect).Height,
                Encoder = Marshal.StringToHGlobalAnsi(encoder),
                VideoKbps = videoKbps,
                AudioKbps = audioKbps,
                BufferSeconds = bufferSeconds,
                CaptureCursor = cursor ? 1 : 0,
                SplitChat = splitChat ? 1 : 0,
                SplitMusic = splitMusic ? 1 : 0,
                MicCount = mics.Count,
                MicDeviceIds = UniArray(mics.Select(m => m.DeviceId)),
                MicTitles = UniArray(mics.Select(m => m.Title)),
                MicSeparate = separateMics ? 1 : 0,
            };
            strings.Add(config.Encoder);
            var error = new char[1024];
            var tracks = (endpointTracks ?? []).Select(t => new EndpointConfig
                {
                    Flow = (int)t.Flow,
                    DeviceId = Uni(t.DeviceId),
                    Title = Uni(t.Label),
                }).ToArray();
            int count = endpointTracks == null ? -1 : tracks.Length;
            if (video.Backend == MonitorBackend.DiscordDwmMirror && companion == null)
                return new("Experimental Discord mirroring requires authorized companion windows.");
            if (companion != null && (game != null || displayIdentity != null || discordMonitor == null || !ValidDiscordGroup(companion)))
                return new("The authorized companion window group is unavailable.");
            composition ??= DiscordCompositionOptions.Default;
            int started = companion != null
                ? qc_start_discord_group(ref config, tracks, count, ref video, DiscordWindows(companion, discordMonitor!),
                    companion.Targets.Count, companion.Main?.Handle ?? IntPtr.Zero,
                    new(composition.MainWidth, composition.AllowWide ? 1 : 0,
                        Uni(composition.ImagePath), discordGrantUntil), error, error.Length)
                : game is { } owner
                ? qc_start_with_source(ref config, tracks, count, ref video, displayIdentity,
                    new GameWindow(owner.Handle, owner.ThreadId, owner.ProcessId, owner.Started), error, error.Length)
                : qc_start_with_display(ref config, tracks, count, ref video, displayIdentity, error, error.Length);
            return started > 0 ? default : new(new string(error).TrimEnd('\0'), started == -1);
        }
        finally
        {
            foreach (var p in strings) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        }
    }

    private static bool ValidDiscordGroup(DiscordGroupDecision group, bool allowPlaceholder = false) =>
        group.Status == DiscordGroupStatus.Eligible &&
        ((allowPlaceholder && group.PlaceholderOnly && group.Targets.Count == 0 && group.Main == null) ||
         (!group.PlaceholderOnly && group.Targets.Count >= 1 && group.Targets.Count <= (group.Main == null
            ? DiscordGroupPolicy.MaxPopouts : DiscordGroupPolicy.MaxWindows))) &&
        (group.Main == null || group.Targets.Contains(group.Main.Value)) &&
        group.Targets.Select(owner => owner.Handle).Distinct().Count() == group.Targets.Count &&
        group.Targets.All(GameDetector.IsCurrent);

    private static GameWindow[] DiscordWindows(DiscordGroupDecision group, Func<WindowOwner, IntPtr> monitor) =>
        group.Targets.Select(owner => new GameWindow(owner.Handle, owner.ThreadId, owner.ProcessId, owner.Started, monitor(owner))).ToArray();

    internal static bool UpdateCompanionWindows(DiscordGroupDecision group, Func<WindowOwner, IntPtr> monitor) =>
        ValidDiscordGroup(group, allowPlaceholder: true) &&
        qc_update_discord_group(DiscordWindows(group, monitor), group.Targets.Count, group.Main?.Handle ?? IntPtr.Zero) != 0;

    internal static DiscordLayout? GetDiscordLayout() =>
        qc_get_discord_layout(out var layout) != 0 ? layout : null;

    internal static int PlanDiscordPreview(int width, int height, bool allowWide, int mainWidth,
        int mainSlot, int mask, DiscordTile[] tiles)
    {
        if (!IsAvailable || tiles.Length != DiscordGroupPolicy.MaxWindows) return 0;
        // Settings can be the first consumer of the engine on a fresh, disarmed profile.
        Initialize();
        return qc_plan_discord_layout(width, height, allowWide ? 1 : 0, mainWidth, mainSlot, mask, tiles);
    }

    public static void Stop() => qc_stop();

    internal static bool VideoSourceLost() => qc_video_source_lost() != 0;
    internal static VideoLoss VideoSourceLoss() => (VideoLoss)qc_video_source_lost();
    internal static bool HasVideoOutput() => qc_has_video_output() != 0;
    internal static bool TestAuthorizedVideoInvalidation(bool stall) => qc_test_authorized_video_invalidation(stall ? 1 : 0) != 0;
    internal static bool TestWindowItemRefusal(int hr) => qc_test_window_item_refusal(hr) != 0;
    internal static bool TestGameVideoInvalidation(MonitorBackend backend, bool stall) => qc_test_game_video_invalidation((int)backend, stall ? 1 : 0) != 0;

    /// <summary>Starts screen capture again (the display changed, so the running capture may have gone stale).</summary>
    public static void RestartVideo() => qc_restart_video();

    /// <summary>Records <paramref name="window"/> (a game's) instead of the monitor at this size and bitrate; zero goes back to the monitor.</summary>
    public static void SetCaptureWindow(IntPtr window, int width, int height, int videoKbps) =>
        qc_set_capture_window((ulong)window.ToInt64(), width, height, videoKbps);

    /// <summary>Tests: makes the capture thread hang, the way a stuck capture call would.</summary>
    internal static void TestFreezeVideo(int milliseconds) => qc_test_freeze_video(milliseconds);

    /// <summary>Tests: counts keyframes smaller than this many bytes as a flat (black) picture.</summary>
    internal static void TestFlatBelow(int bytes) => qc_test_flat_below(bytes);

    /// <summary>Tests: where a process's sound was found in Desktop's capture to take it out, or null while it isn't.</summary>
    internal static long? TestSubtractOffset(uint pid) => qc_test_subtract_offset(pid) is var offset && offset != long.MinValue ? offset : null;

    /// <summary>Tests: plays quiet noise from this process for a while (returns at once).</summary>
    internal static void TestPlayNoise(int milliseconds, float amplitude) => qc_test_play_noise(milliseconds, amplitude);

    /// <summary>Mirrors qc::ProcessLoopbackProbe.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessLoopbackProbe
    {
        public int Build, Gate, Activate, Initialize, Start, Read;
        public long Packets, NonzeroPackets;
        public float Peak;
    }

    /// <summary>Tests: plays generated noise from this process and captures it through process loopback,
    /// including <paramref name="pid"/>'s tree (0 = this process) or everything but it. Blocks for the duration.</summary>
    internal static ProcessLoopbackProbe TestProcessLoopback(uint pid, bool include, int milliseconds, float amplitude)
    {
        qc_test_process_loopback(pid, include ? 1 : 0, milliseconds, amplitude, out var probe);
        return probe;
    }

    /// <summary>Tests: folds interleaved 7.1 float frames to stereo as process loopback capture does.</summary>
    internal static float[] TestDownmix71(float[] surround)
    {
        var stereo = new float[surround.Length / 8 * 2];
        qc_test_downmix71(surround, surround.Length / 8, stereo);
        return stereo;
    }

    /// <summary>Which apps each track records; see <see cref="AudioRouting"/>.</summary>
    public static void SetAudioProcesses(AudioRouting.Plan plan) =>
        qc_set_audio_processes(plan.Exclude, [.. plan.Desktop], plan.Desktop.Count, [.. plan.Chat], plan.Chat.Count, [.. plan.Music], plan.Music.Count,
            [.. plan.Subtract], plan.Subtract.Count);

    public static string? Save(string path, int seconds, string title)
    {
        var error = new char[1024];
        return qc_save(path, seconds, title, error, error.Length) != 0 ? null : new string(error).TrimEnd('\0');
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayPosition
    {
        public long Session, EventUs, FrameUs, Sequence, FirstSequence, Source;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplaySpan
    {
        public long FirstUs, LastUs, AvailableUs, DurationUs, FirstSource, LastSource;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayAnchor
    {
        public long Sequence, OffsetUs;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayVideo
    {
        public int Width, Height, FpsNumerator, FpsDenominator;
    }

    internal static ReplayPosition? GetReplayPosition() =>
        qc_get_replay_position(out var position) != 0 ? position : null;

    internal static ReplayPosition? GetReplayEpochPosition(out long sourceStartUs) =>
        qc_get_replay_epoch_position(out var position, out sourceStartUs) != 0 ? position : null;

    internal static string? SaveReplay(string path, int seconds, string title, ReplayPosition position, bool bounded,
        ReplayAnchor[] anchors, out ReplaySpan span) =>
        SaveReplay(path, seconds, title, position, bounded, anchors, out span, out _);

    internal static string? SaveReplay(string path, int seconds, string title, ReplayPosition position, bool bounded,
        ReplayAnchor[] anchors, out ReplaySpan span, out ReplayVideo video)
    {
        var error = new char[1024];
        return qc_save_replay_with_video(path, seconds, title, position.Session, bounded ? position.EventUs : -1, out span,
            anchors, anchors.Length, out video, error, error.Length) != 0 ? null : new string(error).TrimEnd('\0');
    }

    /// <summary>Save the minimal decodable MKV source covering a session-relative
    /// interval. The returned first keyframe may predate fromUs: trim only the
    /// logical manifest interval, never assume frame-aligned file boundaries.</summary>
    internal static string? SaveReplayRange(string path, long fromUs, long toUs,
        string title, ReplayPosition position, out ReplaySpan span, out ReplayVideo video,
        out bool shortenedAtSessionStart, ReplayAnchor[]? standaloneAnchors = null, string? packetProof = null,
        bool roundStartForward = true)
    {
        if (position.Session == 0 || position.Source <= 0 || fromUs < 0 || toUs <= fromUs ||
            toUs > position.EventUs || Path.GetExtension(path) != ".mkv")
            throw new ArgumentOutOfRangeException(nameof(fromUs), "Invalid shared source interval.");
        var error = new char[1024];
        int status = qc_save_replay_epoch_range_with_video(path, fromUs, toUs, title, position.Session, position.Source,
            out span, out video, standaloneAnchors, standaloneAnchors?.Length ?? 0,
            standaloneAnchors != null && roundStartForward ? 1 : 0, error, error.Length, packetProof);
        shortenedAtSessionStart = status == 2;
        return status != 0 ? null : new string(error).TrimEnd('\0');
    }

    public static Stats GetStats()
    {
        qc_get_stats(out var stats);
        return stats;
    }

    internal static bool TryGetReplayMemoryStats(out ReplayMemoryStats stats)
    {
        stats = default;
        return Volatile.Read(ref _initialized) && qc_try_get_replay_memory_stats(out stats) != 0;
    }

    public static string VideoDiagnostics()
    {
        var text = new char[8192];
        qc_video_diagnostics(text, text.Length);
        return new string(text).TrimEnd('\0');
    }

    public static string DisplayDiagnostics()
    {
        var text = new char[8192];
        qc_display_diagnostics(text, text.Length);
        return new string(text).TrimEnd('\0');
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool SetDllDirectory(string path);
    [DllImport(Dll)] private static extern void qc_set_diagnostic_log(LogCallback? callback);
    [DllImport(Dll)] private static extern int qc_enum_outputs([Out] Output[] outputs, int max);
    [DllImport(Dll)] private static extern int qc_enum_microphones([Out] AudioDevice[] devices, int max);
    [DllImport(Dll)] private static extern void qc_enum_audio_endpoints(EndpointCallback callback);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_start(ref Config config, [Out] char[] error, int errorLength);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_start_endpoints(ref Config config, [In] EndpointConfig[] endpoints,
        int count, [Out] char[] error, int errorLength);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_start_with_display(ref Config config, [In] EndpointConfig[] endpoints,
        int count, ref VideoOptions video, string? displayIdentity, [Out] char[] error, int errorLength);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern void qc_video_diagnostics([Out] char[] text, int length);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern void qc_display_diagnostics([Out] char[] text, int length);
    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int qc_start_discord_group(ref Config config,
        [In] EndpointConfig[] endpoints, int count, ref VideoOptions video,
        [In] GameWindow[] windows, int windowCount, IntPtr main, in DiscordConfig composition,
        [Out] char[] error, int errorLength);
    [DllImport(Dll)]
    private static extern int qc_update_discord_group([In] GameWindow[] windows, int count, IntPtr main);
    [DllImport(Dll)]
    private static extern int qc_get_discord_layout(out DiscordLayout layout);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int qc_plan_discord_layout(int width, int height, int allowWide, int mainWidth,
        int mainSlot, int mask, [Out] DiscordTile[] tiles);
    [DllImport(Dll)] private static extern void qc_stop();
    [DllImport(Dll)] private static extern void qc_restart_video();
    [DllImport(Dll)] private static extern void qc_set_capture_window(ulong window, int width, int height, int videoKbps);
    [DllImport(Dll)] private static extern void qc_test_freeze_video(int milliseconds);
    [DllImport(Dll)] private static extern void qc_test_flat_below(int bytes);
    [DllImport(Dll)] private static extern void qc_set_audio_processes(uint desktopExclude, uint[] desktopInclude, int desktopCount,
        uint[] chat, int chatCount, uint[] music, int musicCount, uint[] subtract, int subtractCount);
    [DllImport(Dll)] private static extern long qc_test_subtract_offset(uint pid);
    [DllImport(Dll)] private static extern void qc_test_process_loopback(uint pid, int include, int milliseconds, float amplitude,
        out ProcessLoopbackProbe probe);
    [DllImport(Dll)] private static extern void qc_test_downmix71(float[] surround, int frames, [Out] float[] stereo);
    [DllImport(Dll)] private static extern void qc_test_play_noise(int milliseconds, float amplitude);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_start_with_source(ref Config config,
        [In] EndpointConfig[] endpoints, int count, ref VideoOptions video, string? displayIdentity, in GameWindow game,
        [Out] char[] error, int errorLength);
    [DllImport(Dll)] private static extern int qc_video_source_lost();
    [DllImport(Dll)] private static extern int qc_has_video_output();
    [DllImport(Dll)] private static extern int qc_test_authorized_video_invalidation(int stall);
    [DllImport(Dll)] private static extern int qc_test_window_item_refusal(int hr);
    [DllImport(Dll)] private static extern int qc_test_game_video_invalidation(int backend, int stall);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_save(string path, int seconds, string title, [Out] char[] error, int errorLength);
    [DllImport(Dll)] private static extern int qc_get_stats(out Stats stats);
    [DllImport(Dll)] private static extern int qc_try_get_replay_memory_stats(out ReplayMemoryStats stats);
    [DllImport(Dll)] private static extern int qc_get_replay_position(out ReplayPosition position);
    [DllImport(Dll)] private static extern int qc_get_replay_epoch_position(out ReplayPosition position, out long sourceStartUs);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_save_replay_epoch_range_with_video(
        string path, long fromUs, long toUs, string title, long session, long source,
        out ReplaySpan span, out ReplayVideo video, [In, Out] ReplayAnchor[]? anchors, int count, int roundStartForward,
        [Out] char[] error, int errorLength, string? packetProof);
    [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int qc_save_replay_with_video(string path, int seconds, string title,
        long session, long requestUs, out ReplaySpan span, [In, Out] ReplayAnchor[] anchors, int count, out ReplayVideo video,
        [Out] char[] error, int errorLength);
}
