using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using QuickClip.Discovery;
using QuickClip.Recording;
using QuickClip.Updates;
using QuickClip.Views;

namespace QuickClip.Shell;

/// <summary>
/// The part of QuickClip that lives while no window is open: a hidden window that owns the tray icon and
/// the global "save clip" hotkey, and drives the recorder.
/// </summary>
internal sealed class AppHost : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int TrayCallback = 0x8000 + 1; // WM_APP + 1
    private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private HwndSource? _window;
    private IntPtr _icon;
    private readonly Dictionary<RecordingBadge, IntPtr> _statusIcons = [];
    private bool _iconAdded;
    private DispatcherOperation? _trayOpen;
    private DispatcherTimer? _updateTimer;
    private DispatcherTimer? _shareCleanupTimer;
    private bool _sourceBalloonShown;
    private string? _lastSourceGuidance;
    private bool _updateBalloonShown;   // the last notification was about an update
    private AppVersion? _notifiedVersion;
    private readonly ClipNotificationOverlay _clipOverlay = new();
    private ClipNotificationOverlay? _clipImageOverlay;
    private readonly RecordingIndicator _recordingIndicator = new();
    private readonly CaptureAlertPolicy _captureAlerts = new();
    private DispatcherTimer? _captureAlertTimer;
    private RecorderState? _recentRecorderState;
    private Dictionary<RecordingCommand, HotkeyRegistration> _hotkeys = [];
    private readonly Dictionary<RecordingCommand, int> _hotkeyIds = [];
    private Action<Hotkey>? _captureHotkey;
    private bool _replayEnabled;
    private bool _desktopRunning;
    private long? _announcedGameEpoch;

    public event Action? OpenRequested;
    /// <summary>The user clicked the "update available" notification.</summary>
    public event Action? UpdateRequested;
    public event Action? RecordingSettingsRequested;
    public event Action? QuitRequested;
    internal Func<bool>? CanRefresh { get; set; }
    internal event Action? RefreshRequested;

    /// <summary>True if the configured shortcut is registered (false if another app already uses it).</summary>
    public bool HotkeyActive => HotkeyState(RecordingCommand.SaveClip) == HotkeyRegistration.Registered;
    internal HotkeyRegistration HotkeyState(RecordingCommand command) => _hotkeys.GetValueOrDefault(command);

    internal Hotkey? ActiveSaveShortcut => HotkeyActive
        ? RecordingHotkeys.Read(AppSettings.Current, RecordingCommand.SaveClip) : null;

    public void Start()
    {
        _window = new HwndSource(new HwndSourceParameters("QuickClip host")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
        });
        _window.AddHook(WndProc);
        ExtractIconEx(Environment.ProcessPath ?? "", 0, IntPtr.Zero, out _icon, 1);
        AddTrayIcon();
        RegisterHotkey();

        var recorder = Recorder.Instance;
        _replayEnabled = AppSettings.Current.RecordingEnabled;
        recorder.ReplaySaved += OnReplaySaved;
        ReplayAutoConsolidation.Current.ReleaseViewersAsync = ReleaseReplayViewersAsync;
        ReplayAutoConsolidation.Current.Combined += OnAutomaticReplayCombined;
        recorder.SaveFailed += OnSaveFailed;
        recorder.StateChanged += OnRecorderState;
        _ = recorder.ApplySettingsAsync();
        if (AppProfile.IsPersonal) GameCatalogRuntime.Discovery.Start();

        _shareCleanupTimer = new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background,
            (_, _) => ClipSharing.CleanupExpired(), _dispatcher);
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ClipSharing.CleanupExpired));
        if (!Updater.IsEnabled) return;
        // Look for a new release shortly after start (not during it), then once a day while running.
        _updateTimer = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, async (_, _) =>
        {
            _updateTimer!.Interval = TimeSpan.FromHours(24);
            if (AppSettings.Current.CheckForUpdates) await CheckForUpdateAsync();
        }, _dispatcher);
    }

    private async Task CheckForUpdateAsync()
    {
        var release = await Updater.CheckAsync();
        if (release == null || release.Version == _notifiedVersion) return;
        _notifiedVersion = release.Version;
        Notify("Update available", $"QuickClip {release.Version.Display} is ready to install. Click to see what's new.");
        _updateBalloonShown = true;
    }

    private void RegisterHotkey()
    {
        _hotkeys = RecordingHotkeys.Register(AppSettings.Current, AppProfile.IsPersonal, (command, key) =>
            RegisterShortcut((int)command, key));
        UpdateTooltip();
    }

    private bool RegisterShortcut(int id, Hotkey key) =>
        _window != null && RegisterHotKey(_window.Handle, id, (uint)key.Modifiers | 0x4000 /* MOD_NOREPEAT */, (uint)key.VirtualKey);

    private bool UnregisterShortcut(int id) => _window != null && UnregisterHotKey(_window.Handle, id);

    internal void CaptureShortcut(Action<Hotkey>? capture) => _captureHotkey = capture;

    internal HotkeyRegistration SetHotkey(RecordingCommand command, Hotkey key)
    {
        if (_window == null || !_hotkeys.ContainsKey(command)) return HotkeyRegistration.Unavailable;
        var settings = AppSettings.Current;
        var validation = RecordingHotkeys.Validate(key);
        if (validation is HotkeyRegistration.Invalid or HotkeyRegistration.Reserved) return validation;
        if (!key.IsEmpty && _hotkeys.Keys.Any(other => other != command && RecordingHotkeys.Read(settings, other) == key))
            return HotkeyRegistration.Duplicate;

        var status = HotkeyState(command);
        if (key == RecordingHotkeys.Read(settings, command) &&
            status is HotkeyRegistration.Registered or HotkeyRegistration.Unbound) return status;

        int id = _hotkeyIds.GetValueOrDefault(command, (int)command);
        var result = RecordingHotkeys.Replace(key, ref id, status == HotkeyRegistration.Registered,
            RegisterShortcut, UnregisterShortcut);
        if (result == HotkeyRegistration.Unavailable) return result;
        _hotkeyIds[command] = id;
        _hotkeys[command] = result;
        RecordingHotkeys.Write(settings, command, key.IsEmpty ? default : key);
        settings.Save();
        UpdateTooltip();
        return result;
    }

    public void Notify(string title, string text, bool warning = false)
    {
        _updateBalloonShown = _sourceBalloonShown = false;
        var data = NewIconData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = (warning ? NIIF_WARNING : NIIF_INFO) | NIIF_NOSOUND;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    internal void NotifyShare(string title, string message, bool warning)
    {
        var settings = AppSettings.Current;
        if (!settings.ClipNotificationsEnabled) return;
        if (settings.ClipWindowsNotification) Notify(title, message, warning);
        if (settings.ClipOverlay is { Enabled: true, HideSavedBannerFromCapture: false } overlay)
            _ = ShowOverlayAsync(overlay.Banner() with { Seconds = Math.Max(3, overlay.Seconds) }, title, !warning, null, message);
    }

    private Task<bool> ReleaseReplayViewersAsync(IReadOnlyList<Media.MediaSource> clips, CancellationToken token) =>
        _dispatcher.InvokeAsync(() => Application.Current.MainWindow is MainWindow window
            ? window.ReleaseAutomaticReplayViewersAsync(clips, token)
            : Task.FromResult(true), DispatcherPriority.Background, token).Task.Unwrap();

    private void OnAutomaticReplayCombined(string _) => _dispatcher.BeginInvoke(() =>
    {
        var settings = AppSettings.Current;
        if (_window != null && settings.ClipNotificationsEnabled && settings.ClipWindowsNotification &&
            settings.ClipEvents.Saved)
            Notify("Clips combined", "Use Undo combine in Gallery to restore the originals.");
    });

    private void OnReplaySaved(ReplaySaveReceipt receipt) => _dispatcher.BeginInvoke(() =>
    {
        string source = receipt.GameContext is { Length: > 0 } ? $"Game · {receipt.SourceDescription}" :
            receipt.DesktopSource != null ? $"Desktop · {receipt.SourceDescription}" : receipt.SourceDescription;
        string label = AppProfile.IsPersonal
            ? receipt.GameContext is { } game ? $"{game} · {receipt.SourceDescription}" : receipt.SourceDescription
            : receipt.Game;
        string message = receipt.ActualVideoDuration is { } actual
            ? $"{label} · {Fmt.FriendlyDuration(actual.TotalSeconds)} saved" : label;
        if (receipt.IsShorterThanRequested == true) message += " · Only the available buffer was saved";
        var details = new ClipNotificationDetails(receipt.GameContext, Path.GetFileNameWithoutExtension(receipt.Path),
            source,
            receipt.ActualVideoDuration is { } duration ? Fmt.CompactDuration(duration.TotalSeconds) : null,
            receipt.VideoOutput is { Width: > 0, Height: > 0 } video ? $"{video.Width} × {video.Height}" : null,
            receipt.VideoOutput?.AverageFps is > 0 and var fps && double.IsFinite(fps) ? $"{fps:0.##} FPS" : null,
            HotkeyActive ? $"Save clip · {new Hotkey(AppSettings.Current.HotkeyModifiers, AppSettings.Current.HotkeyKey)}" : null);
        ShowClipFeedback(ClipEvent.Saved, message, details);
    });

    private void OnRecorderState(RecorderState state) => _dispatcher.BeginInvoke(() =>
    {
        if (_window == null) return;
        UpdateTooltip();
        if (AppProfile.IsPersonal)
        {
            bool enabled = AppSettings.Current.RecordingEnabled;
            if (enabled && !_replayEnabled)
                ShowClipFeedback(ClipEvent.ReplayEnabled, "Ready to buffer eligible games.",
                    new(null, null, null, null, Hotkey: HotkeyActive
                        ? $"Save clip · {new Hotkey(AppSettings.Current.HotkeyModifiers, AppSettings.Current.HotkeyKey)}" : null));
            _replayEnabled = enabled;
            var current = Recorder.Instance.Feedback;
            bool desktopRunning = current?.Mode == RecordingMode.ManualDesktop;
            if (desktopRunning != _desktopRunning)
            {
                ShowClipFeedback(desktopRunning ? ClipEvent.DesktopStarted : ClipEvent.DesktopStopped,
                    desktopRunning ? current!.Summary : "Manual desktop capture has ended.");
                _desktopRunning = desktopRunning;
            }
            _recordingIndicator.Refresh(current);
            if (TryAnnounceGame(current, ref _announcedGameEpoch))
            {
                ShowClipFeedback(ClipEvent.GameStarted, current!.Summary);
            }
        }
        // Critical recorder failures use independently enabled Windows and overlay channels.
        // The old source guidance path is Windows-only, so exclude these modes to avoid
        // an early Windows toast and a later duplicate critical alert.
        _recentRecorderState = state;
        if (state.Mode == RecordingMode.Recovering)
        {
            _captureAlertTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(5),
                DispatcherPriority.Background, (_, _) =>
                {
                    if (_recentRecorderState is { } latest) CheckCaptureAlert(latest);
                }, _dispatcher);
            _captureAlertTimer.Start();
        }
        else _captureAlertTimer?.Stop();

        CheckCaptureAlert(state);
        string? guidance = state.Mode is RecordingMode.Recovering or RecordingMode.Unavailable
            ? null : state.Running ? null : SourceGuidance(state.Error);
        if (guidance != null && guidance != _lastSourceGuidance)
            NotifySource("Recording source unavailable", guidance);
        _lastSourceGuidance = guidance;
    });

    private void CheckCaptureAlert(RecorderState state)
    {
        var alert = _captureAlerts.Observe(state.Mode, AppSettings.Current.RecordingEnabled,
            !string.IsNullOrWhiteSpace(state.Error));
        if (alert == CaptureAlertKind.None || _window == null) return;
        bool interrupted = alert == CaptureAlertKind.Interrupted;
        string title = interrupted ? "QuickClip recording interrupted" : "QuickClip recording restored";
        string message = interrupted
            ? state.Mode == RecordingMode.Recovering
                ? "Capture has not recovered. QuickClip is retrying automatically. The old replay buffer was cleared. " + state.Error
                : "QuickClip cannot record the authorized source. Check Recording settings. " + state.Error
            : "Capture resumed on an authorized display with a fresh replay buffer.";

        var channels = CriticalCaptureChannels(AppSettings.Current);
        if (channels.Windows) Notify(title, message, warning: interrupted);
        if (channels.Overlay)
        {
            // A serious warning must stay readable even when the normal clip style is
            // image-only, a custom GIF/WebM, or a tiny short-duration badge.
            var options = CriticalCaptureOverlayOptions(AppSettings.Current.ClipOverlay);
            _ = ShowOverlayAsync(options, title, !interrupted, null, message);
        }
    }

    internal static (bool Windows, bool Overlay) CriticalCaptureChannels(AppSettings settings) =>
        (settings.ClipWindowsNotification, settings.ClipOverlay?.Enabled == true);

    internal static ClipOverlayOptions CriticalCaptureOverlayOptions(ClipOverlayOptions? configured) =>
        (configured ?? new()).Banner() with
        {
            Style = OverlayStyle.Compact,
            ImageOnly = false,
            ImagePath = null,
            Seconds = 5,
            Size = Math.Max(72, (configured ?? new()).Size),
        };

    private static string? SourceGuidance(string? error) => AppProfile.IsPersonal ? error : null;

    private void NotifySource(string title, string message)
    {
        Notify(title, message);
        _sourceBalloonShown = true;
    }

    internal static bool SuppressIdleClipWarning(bool isPersonal, bool notifyWhenInactive, RecordingMode mode) =>
        isPersonal && !notifyWhenInactive && mode is RecordingMode.Off or RecordingMode.Armed;

    private void OnSaveFailed(string error)
    {
        var state = Recorder.Instance.State;
        var kind = AppProfile.IsPersonal && !state.Running && state.Error == null &&
            state.Mode is RecordingMode.Off or RecordingMode.Armed ? ClipEvent.Inactive : ClipEvent.Failed;
        _dispatcher.BeginInvoke(() => ShowClipFeedback(kind, error));
    }

    internal static bool TryAnnounceGame(ReadyCapture? current, ref long? lastEpoch)
    {
        if (current is not { Mode: RecordingMode.GameTriggered } || lastEpoch == current.Epoch) return false;
        lastEpoch = current.Epoch;
        return true;
    }

    internal void RefreshRecordingIndicator() => _recordingIndicator.Refresh();
    internal string RecordingIndicatorStatus => _recordingIndicator.Status;
    internal string PreviewRecordingIndicator(bool warning = false) => _recordingIndicator.Preview(warning);

    private void ShowClipFeedback(ClipEvent kind, string message, ClipNotificationDetails? details = null)
    {
        if (_window == null)
        {
            if (kind == ClipEvent.Saved) Log.Event(DiagnosticCategory.General, "Saved notification skipped: host window unavailable");
            return;
        }
        var settings = AppSettings.Current;
        var feedback = ClipFeedback.From(settings, kind, message);
        if (kind == ClipEvent.Saved)
        {
            Log.Event(DiagnosticCategory.General, "Saved notification evaluated");
            if (feedback.BannerOverlay != null) Log.Event(DiagnosticCategory.General, "Saved notification banner selected");
            else Log.Event(DiagnosticCategory.General, "Saved notification banner not selected");
            if (feedback.ImageOverlay != null) Log.Event(DiagnosticCategory.General, "Saved notification image selected");
            else Log.Event(DiagnosticCategory.General, "Saved notification image not selected");
            if (feedback.Sound) Log.Event(DiagnosticCategory.General, "Saved notification sound selected");
            if (feedback.Windows) Log.Event(DiagnosticCategory.General, "Saved notification Windows channel selected");
        }
        if (feedback.Sound) _ = ClipSound.PlayAsync(settings.ClipSoundOutputId, settings.ClipSoundVolume, settings.ClipSoundFilePath);
        if (feedback.Windows) Notify(feedback.Title, feedback.Message);
        if (feedback.BannerOverlay is { } banner)
            _ = ShowOverlayAsync(banner, feedback.Title, feedback.Success, details,
                details == null ? feedback.Message : null, saved: kind == ClipEvent.Saved);
        if (feedback.ImageOverlay is { } image)
            _ = ShowOverlayAsync(image, feedback.Title, feedback.Success, details,
                saved: true, imageChannel: true);
    }

    internal void HideClipOverlay()
    {
        _clipOverlay.Hide();
        _clipImageOverlay?.Hide();
    }

    internal void TestClipOverlay(bool banner = false, bool image = false, bool savedBanner = false)
    {
        var options = (AppSettings.Current.ClipOverlay ?? new()).Migrate();
        var details = new ClipNotificationDetails("Terraria", "Example clip", "Game · Entire display", "30 s", "1920 × 1080", "60 FPS", "Alt+F10");
        if (banner)
        {
            _ = ShowOverlayAsync(options.Banner(), "Instant replay enabled", true, null, "Waiting for an eligible game.");
            return;
        }
        if (savedBanner || image)
        {
            if (savedBanner)
                _ = ShowOverlayAsync(options.Banner(options.Style == OverlayStyle.Detailed) with { HideSavedBannerFromCapture = false }, "Clip saved", true, details, saved: true);
            if (image)
                _ = ShowOverlayAsync(options.Image(), "Clip saved", true, details, saved: true, imageChannel: true);
            return;
        }
        var feedback = ClipFeedback.From(AppSettings.Current, ClipEvent.Saved, "Example clip");
        if (feedback.BannerOverlay is { } saved)
            _ = ShowOverlayAsync(saved, "Clip saved", true, details, saved: true);
        if (feedback.ImageOverlay is { } celebration)
            _ = ShowOverlayAsync(celebration, "Clip saved", true, details, saved: true, imageChannel: true);
        // Settings preview must never emit a real Windows notification.
        // For Windows-only preference, show a clearly synthetic local overlay instead.
        if (feedback.Windows && feedback.BannerOverlay == null && feedback.ImageOverlay == null)
            _ = ShowOverlayAsync(options.Banner() with { HideSavedBannerFromCapture = false },
                "Clip saved (preview)", true, details, saved: true);
    }

    private async Task ShowOverlayAsync(ClipOverlayOptions options, string title, bool success,
        ClipNotificationDetails? details, string? message = null, ClipOverlayOptions? missingImageFallback = null,
        bool saved = false, bool imageChannel = false)
    {
        try
        {
            var overlay = imageChannel ? (_clipImageOverlay ??= new ClipNotificationOverlay()) : _clipOverlay;
            await overlay.ShowAsync(options, title, success, details, message, missingImageFallback,
                saved);
        }
        catch (Exception ex) { Log.Failure(DiagnosticCategory.General, "Clip overlay unavailable", ex); }
    }

    private void UpdateTooltip()
    {
        if (!_iconAdded) return;
        var r = Recorder.Instance;
        string state = r.IsRunning
            ? (ActiveSaveShortcut is { } shortcut ? $"Recording · {shortcut} saves a clip" : "Recording")
            : r.State.Mode == RecordingMode.Recovering ? "Recovering display capture…"
            : r.Error != null ? "Not recording: " + r.Error
            : r.State.Mode == RecordingMode.Armed ? "Waiting for a game · not capturing" : "Recording is off";
        var data = NewIconData();
        data.uFlags = NIF_TIP | NIF_SHOWTIP;
        if (AppProfile.IsPersonal)
        {
            var badge = RecordingStatusIcon.From(AppSettings.Current.RecordingEnabled, r.State);
            if (badge != RecordingBadge.Off && !_statusIcons.ContainsKey(badge))
                _statusIcons[badge] = RecordingStatusIcon.MakeTrayIcon(_icon, badge);
            var icon = _statusIcons.GetValueOrDefault(badge);
            data.hIcon = icon != IntPtr.Zero ? icon : _icon;
            data.uFlags |= NIF_ICON;
        }
        data.szTip = Truncate(AppProfile.Name + " — " + state, 127);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void AddTrayIcon()
    {
        var data = NewIconData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = TrayCallback;
        data.hIcon = _icon;
        data.szTip = AppProfile.Name;
        _iconAdded = Shell_NotifyIcon(NIM_ADD, ref data);
        data.uTimeoutOrVersion = 4; // NOTIFYICON_VERSION_4: event in LOWORD(lParam)
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
        UpdateTooltip();
    }

    private NOTIFYICONDATAW NewIconData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window?.Handle ?? IntPtr.Zero,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            var command = (RecordingCommand)(id & 0xFF);
            var chord = lParam.ToInt32();
            var key = new Hotkey(chord & 0xF, (chord >> 16) & 0xFFFF);
            if (id == _hotkeyIds.GetValueOrDefault(command, (int)command) &&
                HotkeyState(command) == HotkeyRegistration.Registered &&
                RecordingHotkeys.Read(AppSettings.Current, command) == key)
            {
                if (_captureHotkey is { } capture) capture(key);
                else if (RecordingHotkeys.CanDispatch(command, AppSettings.Current, AppProfile.IsPersonal, Recorder.Instance.IsRunning))
                    RunRecordingCommand(command);
                handled = true;
            }
        }
        else if (msg == TrayCallback)
        {
            switch (lParam.ToInt32() & 0xFFFF)
            {
                case 0x0202: // WM_LBUTTONUP
                case 0x0400: // NIN_SELECT
                case 0x0401: // NIN_KEYSELECT
                    QueueTrayOpen();
                    break;
                case 0x0405: // NIN_BALLOONUSERCLICK
                    if (_sourceBalloonShown) RecordingSettingsRequested?.Invoke();
                    else if (_updateBalloonShown) UpdateRequested?.Invoke();
                    else OpenRequested?.Invoke();
                    break;
                case 0x007B: // WM_CONTEXTMENU
                case 0x0205: // WM_RBUTTONUP
                    ShowMenu();
                    break;
            }
            handled = true;
        }
        else if (msg == TaskbarCreated)
        {
            AddTrayIcon(); // Explorer restarted
        }
        return IntPtr.Zero;
    }

    // Let Explorer finish dispatching the notification-area callback before
    // opening/activating our WPF window. Never manipulate Explorer's flyout.
    private void QueueTrayOpen()
    {
        if (_trayOpen?.Status == DispatcherOperationStatus.Pending) return;
        _trayOpen = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _trayOpen = null;
            if (_window != null && !App.IsQuittingForUpdate) OpenRequested?.Invoke();
        }));
    }

    private void ShowMenu()
    {
        var recorder = Recorder.Instance;
        var s = AppSettings.Current;
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        menu.Items.Add(Item("Open " + AppProfile.Name, QueueTrayOpen, bold: true));
        if (CanRefresh?.Invoke() == true) menu.Items.Add(Item("Refresh visible page", () => RefreshRequested?.Invoke()));
        if (!recorder.IsRunning && SourceGuidance(recorder.Error) is { } guidance)
        {
            var sourceItem = Item("Recording source unavailable · Settings…", () => RecordingSettingsRequested?.Invoke());
            sourceItem.ToolTip = guidance;
            menu.Items.Add(sourceItem);
        }
        menu.Items.Add(Item(ActiveSaveShortcut is { } shortcut ? $"Save clip ({shortcut})" : "Save clip",
            () => RunRecordingCommand(RecordingCommand.SaveClip), enabled: recorder.IsRunning));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(s.RecordingEnabled ? "Turn recording off" : "Turn recording on",
            () => RunRecordingCommand(RecordingCommand.ToggleMaster)));
        if (AppProfile.IsPersonal)
        {
            bool manualRequested = recorder.ManualDesktopRequested;
            menu.Items.Add(Item(manualRequested ? "Stop manual desktop capture" : "Start manual desktop capture…",
                () => SetManualDesktop(recorder, start: !manualRequested), enabled: s.RecordingEnabled));
            if (manualRequested)
            {
                menu.Items.Add(Item("Switch to next authorized display", () => RunRecordingCommand(RecordingCommand.SwitchMonitor)));
                var authorize = new MenuItem { Header = "Switch desktop display…" };
                foreach (var monitor in Monitors.List().Where(m => m.CaptureIdentity is { } identity &&
                    CaptureSourcePolicy.AllowsRecordingDisplay(AppSettings.Current, identity)))
                    authorize.Items.Add(Item(monitor.Label, () => SwitchManualDisplay(recorder, monitor)));
                authorize.IsEnabled = authorize.Items.Count > 0;
                menu.Items.Add(authorize);
            }
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit", () => QuitRequested?.Invoke()));
        if (_window != null) SetForegroundWindow(_window.Handle); // so the menu closes when clicking elsewhere
        menu.IsOpen = true;
    }

    private void RunRecordingCommand(RecordingCommand command)
    {
        if (App.IsQuittingForUpdate) return;
        var recorder = Recorder.Instance;
        var settings = AppSettings.Current;
        switch (command)
        {
            case RecordingCommand.SaveClip:
                _ = recorder.SaveClipAsync();
                break;
            case RecordingCommand.ToggleMaster when AppProfile.IsPersonal:
                _ = ToggleRecordingMasterAsync(recorder);
                break;
            case RecordingCommand.ToggleMaster:
                settings.RecordingEnabled = !settings.RecordingEnabled;
                settings.Save();
                _ = recorder.ApplySettingsAsync();
                break;
            case RecordingCommand.ToggleDesktop when AppProfile.IsPersonal:
                SetManualDesktop(recorder, start: !recorder.ManualDesktopRequested);
                break;
            case RecordingCommand.SwitchMonitor when AppProfile.IsPersonal:
                _ = SwitchMonitorAsync(recorder);
                break;
        }
    }

    private async Task ToggleRecordingMasterAsync(Recorder recorder)
    {
        if (!await recorder.ChangeRecordingEnabledAsync())
            NotifySource("Could not save recording setting", "The recording setting has not changed.");
    }

    private async Task SwitchMonitorAsync(Recorder recorder)
    {
        if (!await recorder.CycleManualDisplayAsync())
            NotifySource("No other authorized display", "Choose another connected display in the manual desktop capture tray menu.");
    }

    internal void SetManualDesktop(Recorder recorder, bool start)
    {
        if (!start)
        {
            _ = recorder.SetManualDesktopAsync(null);
            return;
        }
        if (recorder.ManualDesktopRequested) return;
        var settings = AppSettings.Current;
        int revision = settings.RecordingDisableRevision;
        if (!settings.AllowsManualDesktop(revision))
        {
            NotifySource("Recording is off", "Enable QuickClip recording before starting manual desktop capture.");
            return;
        }
        var selected = ResolveManualTarget(settings, Monitors.List());
        if (selected == null)
        {
            NotifySource("Choose a display", "Select a connected display in Recording settings before starting desktop capture.");
            RecordingSettingsRequested?.Invoke();
            return;
        }
        RequestManualDisplay(recorder, selected, revision, onlyIfActive: false);
    }

    internal static MonitorInfo? ResolveManualTarget(AppSettings settings, IReadOnlyList<MonitorInfo> connected)
    {
        // A single physical display needs no redundant manual-target picker.
        // This does not grant permission; RequestManualDisplay checks it separately.
        if (!HasManualTargetPreference(settings) && connected.Count == 1 &&
            !string.IsNullOrWhiteSpace(connected[0].CaptureIdentity))
            return connected[0];
        return CaptureSourcePolicy.StoredManualTarget(settings, connected);
    }

    internal static bool HasManualTargetPreference(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.RecordMonitor) || !string.IsNullOrWhiteSpace(settings.RecordMonitorIdentity);

    internal static bool CanRequestManualDisplay(AppSettings settings, MonitorInfo? selected, int revision) =>
        settings.AllowsManualDesktop(revision) && selected?.CaptureIdentity is { } identity &&
        CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity);

    private void SwitchManualDisplay(Recorder recorder, MonitorInfo selected)
    {
        int revision = AppSettings.Current.RecordingDisableRevision;
        var connected = Monitors.List().FirstOrDefault(m =>
            string.Equals(m.DeviceName, selected.DeviceName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.CaptureIdentity, selected.CaptureIdentity, StringComparison.OrdinalIgnoreCase));
        if (connected == null)
        {
            NotifySource("Display changed", "Open the tray menu again to select a connected display.");
            return;
        }
        RequestManualDisplay(recorder, connected, revision, onlyIfActive: true);
    }

    // The deliberate switch or display selection grants only this physical target
    // for the current manual session. No recurring confirmation dialog is needed.
    private void RequestManualDisplay(Recorder recorder, MonitorInfo selected, int revision, bool onlyIfActive)
    {
        var settings = AppSettings.Current;
        if (!settings.AllowsManualDesktop(revision)) return;
        if (!CanRequestManualDisplay(settings, selected, revision))
        {
            NotifySource("Display permission required", "Allow recording on this display in Recording settings first.");
            return;
        }
        _ = recorder.SetManualDesktopAsync(selected.CaptureIdentity, revision, onlyIfActive);
    }

    private static MenuItem Item(string text, Action action, bool bold = false, bool enabled = true)
    {
        var item = new MenuItem { Header = text, IsEnabled = enabled };
        if (bold) item.FontWeight = FontWeights.SemiBold;
        item.Click += (_, _) => action();
        return item;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        _trayOpen?.Abort();
        _trayOpen = null;
        if (AppProfile.IsPersonal) GameCatalogRuntime.Discovery.Dispose();
        _updateTimer?.Stop();
        _shareCleanupTimer?.Stop();
        _captureAlertTimer?.Stop();
        Recorder.Instance.ReplaySaved -= OnReplaySaved;
        ReplayAutoConsolidation.Current.ReleaseViewersAsync = null;
        ReplayAutoConsolidation.Current.Combined -= OnAutomaticReplayCombined;
        Recorder.Instance.SaveFailed -= OnSaveFailed;
        Recorder.Instance.StateChanged -= OnRecorderState;
        _recordingIndicator.Dispose();
        _clipOverlay.Dispose();
        _clipImageOverlay?.Dispose();
        _clipImageOverlay = null;
        if (_window == null) return;
        _captureHotkey = null;
        foreach (var (command, status) in _hotkeys)
            if (status == HotkeyRegistration.Registered)
                UnregisterShortcut(_hotkeyIds.GetValueOrDefault(command, (int)command));
        var data = NewIconData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        foreach (var icon in _statusIcons.Values) if (icon != IntPtr.Zero) DestroyIcon(icon);
        _statusIcons.Clear();
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _window.Dispose();
        _window = null;
    }

    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const int NIIF_INFO = 0x1, NIIF_WARNING = 0x2, NIIF_NOSOUND = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATAW data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
}
