using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using QuickClip.Themes;
using static QuickClip.Mpv.MpvNative;

namespace QuickClip.Mpv;

/// <summary>
/// Thin libmpv wrapper. mpv renders into a child window of <c>wid</c>; events are raised on a
/// background thread, so subscribers must marshal to the UI thread themselves.
/// </summary>
internal sealed class MpvPlayer : IDisposable
{
    private IntPtr _ctx;
    private readonly Thread _eventThread;
    private volatile bool _disposing;
    private string _letterboxColor;
    private readonly object _playbackGate = new();
    private readonly Dictionary<long, IDisposable> _sourceReads = [];
    private long _requestedEntry, _startedEntry;
    private bool _eventOrderLost;
    private List<IDisposable>? _unmatchedReads;

    /// <summary>Raised on the mpv event thread. Value is double, bool, long, string or null.</summary>
    public event Action<string, object?>? PropertyChanged;

    /// <summary>Raised on the mpv event thread for lifecycle events (file-loaded, end-file, ...).</summary>
    public event Action<MpvEventId, int>? EventReceived;
    internal event Action<long, int>? PreviewReadyOrFailed;
    internal event Action<long, string, object?>? PlaybackPropertyChanged;

    internal long RequestedEntry => Interlocked.Read(ref _requestedEntry);

    /// <param name="wid">Window to render into, or zero for no embedding.</param>
    /// <param name="overrides">Options applied after the defaults (used by tests for headless playback).</param>
    public MpvPlayer(IntPtr wid, IReadOnlyDictionary<string, string>? overrides = null)
        : this(wid, overrides, mpv_initialize, mpv_terminate_destroy) { }

    internal MpvPlayer(IntPtr wid, IReadOnlyDictionary<string, string>? overrides,
        Func<IntPtr, int> initialize, Action<IntPtr> destroyFailedContext)
    {
        _ctx = mpv_create();
        if (_ctx == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create failed.");

        try
        {
            _letterboxColor = Configure(wid, overrides);
            Check(initialize(_ctx), "mpv_initialize");

            Observe("time-pos", MpvFormat.Double);
            Observe("duration", MpvFormat.Double);
            Observe("pause", MpvFormat.Flag);
            Observe("eof-reached", MpvFormat.Flag);
            Observe("idle-active", MpvFormat.Flag);
            Observe("osd-dimensions", MpvFormat.None);
            Observe("video-out-params", MpvFormat.None);

            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv events" };
            _eventThread.Start();
        }
        catch
        {
            var failedContext = _ctx;
            _ctx = IntPtr.Zero;
            destroyFailedContext(failedContext);
            throw;
        }
    }

    private string Configure(IntPtr wid, IReadOnlyDictionary<string, string>? overrides)
    {
        // mpv wants the HWND as an unsigned 32-bit value.
        if (wid != IntPtr.Zero)
            SetOption("wid", ((uint)wid.ToInt64()).ToString(CultureInfo.InvariantCulture));
        SetOption("vo", "gpu-next");
        SetOption("hwdec", "auto-safe");
        SetOption("force-window", "yes");
        SetOption("idle", "yes");
        SetOption("keep-open", "always");
        SetOption("prefetch-playlist", "no");
        SetOption("pause", "yes");
        SetOption("hr-seek", "yes");
        SetOption("hr-seek-framedrop", "no");
        SetOption("audio-display", "no");
        SetOption("osc", "no");
        SetOption("osd-bar", "no");
        SetOption("osd-on-seek", "no");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");
        SetOption("input-cursor", "no");
        SetOption("cursor-autohide", "no");
        SetOption("drag-and-drop", "no");
        SetOption("load-scripts", "no");
        SetOption("ytdl", "no");
        // mpv gpu-next owns the native letterbox surface, not WPF.
        // Use the palette's surface color without touching video pixels or exports.
        SetOption("border-background", "color");
        var letterboxColor = ThemeLetterboxColor(AppSettings.Current);
        SetOption("background-color", letterboxColor);
        SetOption("demuxer-max-back-bytes", "200MiB");
        // The volume mixer shows the audio stream under these (by default "<file> - mpv").
        SetOption("audio-client-name", "QuickClip");
        SetOption("title", "QuickClip");
        if (overrides != null)
            foreach (var (name, value) in overrides)
                SetOption(name, value);

        return letterboxColor;
    }

    internal static string ThemeLetterboxColor(AppSettings settings)
    {
        if (!AppProfile.IsPersonal) return "#282828";
        if (SystemParameters.HighContrast) return ThemePalette.Hex(SystemColors.WindowColor);
        var theme = ThemeResources.ThemeChoiceFrom(settings.Theme);
        if (theme == ThemeChoice.Custom)
        {
            var custom = ThemeResources.ReadSaved(settings.CustomThemeJson);
            return custom != null && !ThemePalette.ReadabilityWarnings(custom.Palette).Any()
                ? ThemePalette.Hex(custom.Palette[ThemeColor.Surface])
                : ThemePalette.Hex(ThemePalette.Get(ThemeChoice.Dark)[ThemeColor.Surface]);
        }
        return ThemePalette.Hex(ThemePalette.Get(theme)[ThemeColor.Surface]);
    }

    internal void RefreshTheme()
    {
        string color = ThemeLetterboxColor(AppSettings.Current);
        if (color != _letterboxColor && SetProperty("background-color", color))
            _letterboxColor = color;
    }

    public void SetOption(string name, string value)
    {
        int r = mpv_set_option_string(_ctx, name, value);
        if (r < 0) Log.Event(DiagnosticCategory.Editor, "mpv option failed", DiagnosticSeverity.Error, r);
    }

    public bool SetProperty(string name, string value)
    {
        if (_ctx == IntPtr.Zero) return false;
        int r = mpv_set_property_string(_ctx, name, value);
        if (r < 0) Log.Event(DiagnosticCategory.Editor, "mpv property update failed", DiagnosticSeverity.Error, r);
        return r >= 0;
    }

    public bool SetProperty(string name, double value) => SetProperty(name, value.ToString("0.######", CultureInfo.InvariantCulture));

    public bool SetProperty(string name, bool value) => SetProperty(name, value ? "yes" : "no");

    /// <summary>Sets a list option such as audio-files item by item (as one string, "" would be a list of one empty path).</summary>
    public void SetList(string name, IEnumerable<string> items)
    {
        Command("change-list", name, "clr", "");
        foreach (var item in items) Command("change-list", name, "append", item);
    }

    public double? GetDouble(string name)
    {
        if (_ctx == IntPtr.Zero) return null;
        return mpv_get_property(_ctx, name, MpvFormat.Double, out double v) >= 0 ? v : null;
    }

    public string? GetString(string name)
    {
        if (_ctx == IntPtr.Zero) return null;
        IntPtr p = mpv_get_property_string(_ctx, name);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { mpv_free(p); }
    }

    /// <summary>Runs a command synchronously. Keep these short; the UI thread waits for mpv's core.</summary>
    public bool Command(params string[] args) => RunCommand(args, async: false);

    /// <summary>Like <see cref="Command"/>, but an expected failure isn't logged.</summary>
    public bool TryCommand(params string[] args) => RunCommand(args, async: false, logFailure: false);

    /// <summary>Queues a command without waiting for it to finish.</summary>
    public bool CommandAsync(params string[] args) => RunCommand(args, async: true);

    // Ownership transfers even if the native command is rejected.
    internal long LoadPlayback(string input, IDisposable? sources, CancellationToken token = default)
    {
        lock (_playbackGate)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (_disposing || !RunCommand(["loadfile", input, "replace"], async: false, replyUserdata: 0,
                    returnPlaylistEntry: true, out long entry)) return 0;
                if (entry == 0)
                {
                    // An unexpected result can still be opening the file.
                    if (sources != null) (_unmatchedReads ??= []).Add(sources);
                    sources = null;
                    StopPlayback();
                    return 0;
                }
                if (sources != null) _sourceReads.Add(entry, sources);
                sources = null;
                Interlocked.Exchange(ref _requestedEntry, entry);
                return entry;
            }
            finally { sources?.Dispose(); }
        }
    }

    internal void StopPlayback()
    {
        lock (_playbackGate)
        {
            long entry = Interlocked.Exchange(ref _requestedEntry, 0);
            if (_disposing || !Command("stop") || entry == 0 || _sourceReads.Count == 0) return;
            // stop removes queued entries but doesn't wait for the demuxer.
            // The reply follows any earlier StartFile events. Entries that
            // actually started retain their reads until EndFile.
            RunCommand(["ignore"], async: true, replyUserdata: (ulong)entry);
        }
    }

    private void ReleaseSkippedReads(long lastEntry)
    {
        if (_eventOrderLost || _sourceReads.Count == 0) return;
        foreach (long entry in _sourceReads.Keys.Where(id => id <= lastEntry && id != _startedEntry).ToArray())
            ReleaseReads(entry);
    }

    private void ReleaseReads(long entry)
    {
        if (_sourceReads.Remove(entry, out var sources)) sources.Dispose();
    }

    private bool RunCommand(string[] args, bool async, bool logFailure = true, ulong replyUserdata = 0) =>
        RunCommand(args, async, replyUserdata, returnPlaylistEntry: false, out _, logFailure);

    private bool RunCommand(string[] args, bool async, ulong replyUserdata, bool returnPlaylistEntry,
        out long entry, bool logFailure = true)
    {
        entry = 0;
        if (_ctx == IntPtr.Zero) return false;
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            int r;
            if (returnPlaylistEntry)
            {
                r = mpv_command_ret(_ctx, ptrs, out var result);
                if (r >= 0)
                {
                    try { entry = PlaylistEntry(result); }
                    finally { mpv_free_node_contents(ref result); }
                }
            }
            else r = async ? mpv_command_async(_ctx, replyUserdata, ptrs) : mpv_command(_ctx, ptrs);
            if (r < 0 && logFailure) Log.Event(DiagnosticCategory.Editor, "mpv command failed", DiagnosticSeverity.Error, r);
            return r >= 0;
        }
        finally
        {
            foreach (var p in ptrs)
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    private static long PlaylistEntry(MpvNode node)
    {
        if (node.Format != MpvFormat.NodeMap || node.Value == 0) return 0;
        var list = Marshal.PtrToStructure<MpvNodeList>(new IntPtr(node.Value));
        for (int i = 0; i < list.Count; i++)
        {
            if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Keys, i * IntPtr.Size)) != "playlist_entry_id") continue;
            var id = Marshal.PtrToStructure<MpvNode>(list.Values + i * Marshal.SizeOf<MpvNode>());
            return id.Format == MpvFormat.Int64 && id.Value > 0 ? id.Value : 0;
        }
        return 0;
    }

    private void Observe(string name, MpvFormat format) => mpv_observe_property(_ctx, 0, name, format);

    private void EventLoop()
    {
        long entryId = 0;
        bool loaded = false;
        while (!_disposing)
        {
            IntPtr evPtr = mpv_wait_event(_ctx, -1);
            if (_disposing) break;
            var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
            try
            {
                switch (ev.EventId)
                {
                    case MpvEventId.None:
                        break;
                    case MpvEventId.Shutdown:
                        return;
                    case MpvEventId.PropertyChange:
                        HandlePropertyChange(ev, entryId);
                        break;
                    case MpvEventId.StartFile:
                        entryId = Marshal.ReadInt64(ev.Data);
                        loaded = false;
                        lock (_playbackGate)
                        {
                            _startedEntry = entryId;
                            ReleaseSkippedReads(entryId - 1);
                        }
                        EventReceived?.Invoke(ev.EventId, ev.Error);
                        break;
                    case MpvEventId.FileLoaded:
                        loaded = true;
                        EventReceived?.Invoke(ev.EventId, ev.Error);
                        break;
                    case MpvEventId.PlaybackRestart:
                        if (loaded)
                        {
                            loaded = false;
                            PreviewReadyOrFailed?.Invoke(entryId, 0);
                        }
                        EventReceived?.Invoke(ev.EventId, ev.Error);
                        break;
                    case MpvEventId.EndFile:
                        var end = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                        lock (_playbackGate)
                        {
                            ReleaseReads(end.PlaylistEntryId);
                            if (_startedEntry == end.PlaylistEntryId) _startedEntry = 0;
                        }
                        if (entryId == end.PlaylistEntryId) entryId = 0;
                        if (end.Reason == 4) PreviewReadyOrFailed?.Invoke(end.PlaylistEntryId, end.Error);
                        EventReceived?.Invoke(ev.EventId, end.Reason == 4 ? end.Error : 0); // 4 = MPV_END_FILE_REASON_ERROR
                        break;
                    case MpvEventId.CommandReply:
                        if (ev.ReplyUserdata != 0 && ev.Error >= 0)
                            lock (_playbackGate) ReleaseSkippedReads((long)ev.ReplyUserdata);
                        if (ev.Error < 0) Log.Event(DiagnosticCategory.Editor, "mpv async command failed", DiagnosticSeverity.Error, ev.Error);
                        break;
                    case MpvEventId.QueueOverflow:
                        // Keep any uncertain reads until native teardown.
                        lock (_playbackGate) _eventOrderLost = true;
                        break;
                    default:
                        EventReceived?.Invoke(ev.EventId, ev.Error);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Failure(DiagnosticCategory.Editor, "mpv event handler failed", ex);
            }
        }
    }

    private void HandlePropertyChange(MpvEvent ev, long entryId)
    {
        var prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
        string name = Marshal.PtrToStringUTF8(prop.Name) ?? "";
        object? value = prop.Format switch
        {
            MpvFormat.Double => Marshal.PtrToStructure<double>(prop.Data),
            MpvFormat.Flag => Marshal.ReadInt32(prop.Data) != 0,
            MpvFormat.Int64 => Marshal.ReadInt64(prop.Data),
            MpvFormat.String => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(prop.Data)),
            _ => null,
        };
        PropertyChanged?.Invoke(name, value);
        if (entryId != 0 && entryId == RequestedEntry) PlaybackPropertyChanged?.Invoke(entryId, name, value);
    }

    private static void Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"{what} failed: {ErrorString(r)}");
    }

    /// <summary>
    /// Shuts mpv down. Call this off the UI thread: mpv destroys its child window during teardown,
    /// which needs the parent's thread to keep pumping messages.
    /// </summary>
    public void Dispose()
    {
        lock (_playbackGate)
        {
            if (_disposing) return;
            _disposing = true;
            Interlocked.Exchange(ref _requestedEntry, 0);
        }
        mpv_wakeup(_ctx);
        _eventThread.Join(2000);
        var ctx = _ctx;
        _ctx = IntPtr.Zero;
        mpv_terminate_destroy(ctx);
        lock (_playbackGate)
        {
            foreach (var sources in _sourceReads.Values) sources.Dispose();
            _sourceReads.Clear();
            if (_unmatchedReads != null)
                foreach (var sources in _unmatchedReads) sources.Dispose();
            _unmatchedReads = null;
        }
    }
}
