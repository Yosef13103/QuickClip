using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.Win32;
using QuickClip.Discovery;
using QuickClip.Gallery;
using QuickClip.Media;
using QuickClip.Shell;

namespace QuickClip.Recording;

public sealed record SavedClip(string Path, string Folder, int Seconds);

/// <summary>What the recorder is currently doing, for the UI.</summary>
public sealed record RecorderState(bool Running, string? Error, string Summary, IReadOnlyList<string> ChatApps, IReadOnlyList<string> MusicApps)
{
    public RecordingMode Mode { get; init; }
    internal long? ReadyEpoch { get; init; }
}

internal sealed record ReadyCapture(long Epoch, RecordingMode Mode, string Device, string Summary, long StartedAt, string[] Microphones,
    string? SourceLabel = null);

/// <summary>Instant-replay service: keeps the capture engine running per the settings and saves clips on demand.</summary>
internal sealed partial class Recorder
{
    public static Recorder Instance { get; } = new();

    private readonly object _gate = new();
    private readonly ReplaySaveGate _saveGate = new();
    private Voice.VoiceClipping? _voiceClipping;
    private readonly ReplayMarkers _replayMarkers = new();
    private Guid _replaySession;
    private long _replayGeneration;
    private int _replayBufferSeconds;
    private RecordingVideoOptions? _activeVideoOptions;
    private ImmutableArray<EndpointTrack> _runningEndpointPlan = [];
    private readonly GameDetector _games = new();
    private readonly ForegroundGameHandoff _gameHandoff = new();
    private Timer? _poll;
    private int _pollPeriod;
    private int _pollGeneration;
    private readonly RecordingLifecycle _lifecycle;
    private GameCaptureObservation? _observedGame;
    private string? _manualDisplay;
    private int _manualConsentRevision;
    private long _manualRequestSequence;
    private readonly HashSet<string> _manualAuthorized = new(StringComparer.OrdinalIgnoreCase);
    private string? _sessionGameId;
    private string? _sessionGameExecutable;
    private string? _sessionGame;
    private string? _sessionDisplay;
    private string? _actualMonitorName;
    private string? _captureDevice;
    private string? _captureDisplayIdentity;
    private ReadyCapture? _readyCapture;
    private string[] _captureMicrophones = [];
    private long _captureStartedAt;
    internal bool ManualDesktopRequested => Volatile.Read(ref _manualDisplay) != null
        && AppSettings.Current.AllowsManualDesktop(Volatile.Read(ref _manualConsentRevision));
    private IReadOnlyList<string> _chatApps = [], _musicApps = [];
    private string _summary = "";
    private int? _routingError;
    private string? _lastSaveTiming;

    internal string? LastSaveTiming => AppSettings.Current.RecordingDiagnostics ? Volatile.Read(ref _lastSaveTiming) : null;
    private readonly Dictionary<uint, string> _audioProcesses = [];  // running processes that have had audio
    private string _family = "h264";
    private GameWindowTarget? _captureTarget;
    private string _monitorTarget = "";
    private ReplayDesktopSource? _desktopSource;
    private bool _gameWindowSource;
    private string? _gameFallbackReason;
    private string? _gameWindowLoss;
    private (int Width, int Height) _captureWindowSize;

    public bool IsRunning { get; private set; }
    public string? Error { get; private set; }
    public int VideoKbps { get; private set; }
    public int AudioTracks { get; private set; }
    /// <summary>The currently active graph's target, including per-game FPS overrides.</summary>
    internal int ActiveTargetFps
    {
        get { lock (_gate) return _activeVideoOptions?.Fps ?? AppSettings.Current.RecordFps; }
    }

    /// <summary>Raised (on a worker thread) when recording starts, stops, fails or chat or music apps change.</summary>
    public event Action<RecorderState>? StateChanged;
    public event Action<SavedClip>? ClipSaved;
    public event Action<ReplaySaveReceipt>? ReplaySaved;
    public event Action<string>? SaveFailed;

    internal RunningEndpointLane[] ReadRunningEndpointAudio()
    {
        lock (_gate)
        {
            return !IsRunning || _runningEndpointPlan.IsEmpty ? [] :
                EndpointAudio.RunningLanes(_runningEndpointPlan, CaptureEngine.ReadEndpointStatus());
        }
    }

    /// <summary>The active source and its actual capture scope.</summary>
    internal static string CaptureStatusLabel(RecordingMode mode, string? game, string? display, string fallback,
        bool gameWindow = false, string? gameFallback = null) =>
        mode switch
        {
            RecordingMode.GameTriggered when gameWindow =>
                $"Game: {game} · Game window only · Windows Graphics Capture (Windows border)",
            RecordingMode.GameTriggered when gameFallback != null =>
                $"Game: {game} · Entire display {DisplayLabel(display)} · Desktop Duplication fallback. {gameFallback}",
            RecordingMode.GameTriggered when !string.IsNullOrWhiteSpace(game) =>
                $"Game: {game} · Entire display {DisplayLabel(display)} · Desktop Duplication",
            RecordingMode.Companion => "Discord: authorized windows only",
            RecordingMode.ManualDesktop => $"Desktop recording · {DisplayLabel(display)}",
            _ => fallback,
        };

    // Discord captures independent HWNDs, but the optional HUD needs a real
    // monitor device. Resolve only from already-authorized source windows;
    // never invent a display or treat "Discord" as a Windows monitor.
    internal static string? ResolveFeedbackDisplay(IReadOnlyList<WindowOwner>? companion,
        string? monitorDevice, Func<WindowOwner, string?> forWindow)
    {
        if (companion == null) return monitorDevice;
        foreach (var owner in companion)
            if (forWindow(owner) is { Length: > 0 } device) return device;
        return null;
    }

    private static string DisplayLabel(string? display)
    {
        if (string.IsNullOrWhiteSpace(display)) return "(unknown display)";
        const string prefix = @"\\.\DISPLAY";
        return display.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? "Display " + display[prefix.Length..] : display;
    }

    public RecorderState State => new(IsRunning, Error,
        IsRunning
            ? AppProfile.IsPersonal
                ? CaptureStatusLabel(_discordActive ? RecordingMode.Companion : _lifecycle.Mode,
                    _sessionGame, _sessionDisplay,
                    $"{_summary} · {_captureTarget?.Game ?? _monitorTarget}", _gameWindowSource, _gameFallbackReason)
                : $"{_summary} · {_captureTarget?.Game ?? _monitorTarget}"
            : _summary, _chatApps, _musicApps)
    {
        Mode = AppProfile.IsPersonal ? (_discordActive ? RecordingMode.Companion : _lifecycle.Mode) :
            IsRunning ? RecordingMode.ManualDesktop : RecordingMode.Off,
        ReadyEpoch = Volatile.Read(ref _readyCapture)?.Epoch,
    };

    internal ReadyCapture? Feedback => AppSettings.Current.RecordingEnabled ? Volatile.Read(ref _readyCapture) : null;

    private Recorder()
    {
        _lifecycle = new(StartPersonalGraph, StopGraph, canRetry: () => CaptureEngine.IsAvailable);
        // A display change (a resolution change, a game switching modes) or a sleep can leave the screen capture
        // stale, sending black frames or none; start it again. The replay buffer is kept.
        SystemEvents.DisplaySettingsChanged += (_, _) => RestartCapture();
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume) RestartCapture();
        };
    }

    private void RestartCapture()
    {
        Interlocked.Increment(ref _displayTopologyRevision);
        _ = Task.Run(() =>
        {
            RecorderState before, after;
            lock (_gate)
            {
                before = State;
                Guid session = _replaySession;
                if (AppProfile.IsPersonal && _poll != null)
                {
                    if (IsRunning && !_discordActive) CaptureEngine.RestartVideo();
                    // A companion restart needs a fresh window observation.
                    ResetDiscordObservation(stop: true);
                    ReconcilePersonal();
                }
                else if (IsRunning && _replaySession == session)
                {
                    Log.Event(DiagnosticCategory.Capture, "Restarting screen capture after a system event");
                    CaptureEngine.RestartVideo();
                }
                after = State;
            }
            if (after != before) StateChanged?.Invoke(after);
        });
    }

    /// <summary>(Re)starts recording from the current settings, or stops it if recording is turned off.</summary>
    public Task ApplySettingsAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            bool enabled = AppSettings.Current.RecordingEnabled;
            StopCore(forgetGame: !enabled);
            Error = null;
            if (enabled)
            {
                if (AppProfile.IsPersonal) ReconcilePersonal();
                else StartCore();
                StartPolling();
            }
            else
            {
                _manualDisplay = null;
                _manualAuthorized.Clear();
                _observedGame = null;
            }
        }
        StateChanged?.Invoke(State);
    });

    internal Task<bool> SetGameCaptureSourceAsync(AutomaticGameCaptureSource source, string? confirmedDisplay = null) => Task.Run(() =>
    {
        lock (_gate)
        {
            var settings = AppSettings.Current;
            var previous = settings.AutomaticGameCaptureSource;
            var previousDisplay = settings.Windows10GameDisplayIdentity;
            var next = source;
            if (!CaptureSourcePolicy.GameWindowOptionsAvailable)
            {
                if (source != AutomaticGameCaptureSource.Automatic || confirmedDisplay == null ||
                    !CaptureSourcePolicy.AllowsRecordingDisplay(settings, confirmedDisplay) ||
                    Monitors.FindPhysicalDisplay(Monitors.List(), confirmedDisplay) == null) return false;
                settings.Windows10GameDisplayIdentity = confirmedDisplay;
                next = previous;
            }
            if (previous == next && previousDisplay == settings.Windows10GameDisplayIdentity) return true;
            settings.AutomaticGameCaptureSource = next;
            if (!settings.TrySave())
            {
                settings.AutomaticGameCaptureSource = previous;
                settings.Windows10GameDisplayIdentity = previousDisplay;
                return false;
            }
            _gameWindowLoss = null;
            if (_lifecycle.Mode is RecordingMode.GameTriggered or RecordingMode.Recovering or RecordingMode.Unavailable &&
                _manualDisplay == null)
            {
                _lifecycle.Reset(forgetGame: false);
                ReconcilePersonal();
            }
            else if (_lifecycle.Mode == RecordingMode.Armed) Error = null;
        }
        StateChanged?.Invoke(State);
        return true;
    });

    // A saved profile edit may restart only the current authorized game graph.
    // Re-read its effective settings under the same gate as source transitions.
    internal Task RefreshActiveProfileAsync() => Task.Run(() =>
    {
        RecorderState before, after;
        lock (_gate)
        {
            if (!AppProfile.IsPersonal || !AppSettings.Current.RecordingEnabled ||
                _lifecycle.Mode != RecordingMode.GameTriggered || !IsRunning || _sessionGameId == null) return;
            before = State;
            try
            {
                var settings = AppSettings.Current;
                var next = RecordingVideoOptions.Resolve(settings, RecordingVideoOptions.LoadPolicy(_sessionGameId, settings));
                if (next == _activeVideoOptions) return;
                // Invalidate only the graph, preserving handoff and polling state.
                _lifecycle.InvalidateGraph();
                ReconcilePersonal();
            }
            catch (Exception ex)
            {
                // Do not continue recording silently with a rejected profile.
                _lifecycle.FailActive("The current game's recording profile could not be applied.");
                Error = _lifecycle.Error;
                Log.Essential(DiagnosticCategory.Capture, "Applying game recording profile failed", ex);
            }
            after = State;
        }
        if (after != before) StateChanged?.Invoke(after);
    });

    // Permission changes re-evaluate the active source without unconditionally
    // restarting a still-authorized game or a separately confirmed manual capture.
    internal Task<bool> UpdateDisplayPermissionsAsync(Action<AppSettings> update) => Task.Run(() =>
    {
        lock (_gate)
        {
            if (!AppProfile.IsPersonal || !TryUpdateDisplayPermission(AppSettings.Current, update, settings => settings.TrySave()))
                return false;
            ReconcilePersonal();
            if (AppSettings.Current.RecordingEnabled && _poll == null) StartPolling();
        }
        StateChanged?.Invoke(State);
        return true;
    });

    internal static bool TryUpdateDisplayPermission(AppSettings settings, Action<AppSettings> update, Func<AppSettings, bool> save)
    {
        var previous = (settings.AllowedRecordingDisplays, settings.ExcludedGameDisplays, settings.AllowRecordingDisplaysByDefault);
        update(settings);
        if (save(settings)) return true;
        (settings.AllowedRecordingDisplays, settings.ExcludedGameDisplays, settings.AllowRecordingDisplaysByDefault) = previous;
        return false;
    }

    internal async Task<bool> ChangeRecordingEnabledAsync(bool? enabled = null)
    {
        bool saved = await Task.Run(() =>
        {
            lock (_gate)
            {
                var settings = AppSettings.Current;
                return settings.TrySave(enabled ?? !settings.RecordingEnabled);
            }
        }).ConfigureAwait(false);
        if (saved) await ApplySettingsAsync().ConfigureAwait(false);
        return saved;
    }

    public Task StopAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            _manualDisplay = null;
            _manualAuthorized.Clear();
            _observedGame = null;
            if (AppProfile.IsPersonal && !IsRunning) CaptureEngine.DrainAudioOnShutdown();
            StopCore();
            Error = null;
        }
        StateChanged?.Invoke(State);
    });

    internal Task SetManualDesktopAsync(string? confirmedDisplay, int consentRevision = -1, bool onlyIfActive = false)
    {
        long sequence = Interlocked.Increment(ref _manualRequestSequence);
        return Task.Run(() =>
        {
        lock (_gate)
        {
            if (!AppProfile.IsPersonal || sequence != Volatile.Read(ref _manualRequestSequence) ||
                (onlyIfActive && !ManualDesktopRequested)) return;
            var requested = string.IsNullOrWhiteSpace(confirmedDisplay) ? null : confirmedDisplay;
            if (requested == null)
            {
                if (_manualDisplay == null) return;
                _manualAuthorized.Clear();
            }
            else
            {
                if (!AppSettings.Current.AllowsManualDesktop(consentRevision) ||
                    !CaptureSourcePolicy.AllowsRecordingDisplay(AppSettings.Current, requested)) return;
                if (!ManualDesktopRequested) _manualAuthorized.Clear();
                else if (requested == _manualDisplay) return;
                _manualConsentRevision = consentRevision;
                _manualAuthorized.Add(requested);
            }
            _manualDisplay = requested;
            _gameHandoff.Reset();
            ReconcilePersonal();
        }
        StateChanged?.Invoke(State);
    });

    }

    internal Task<bool> CycleManualDisplayAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            if (!AppProfile.IsPersonal || !ManualDesktopRequested || _manualDisplay == null) return false;
            var allowed = _manualAuthorized.Where(identity => CaptureSourcePolicy.AllowsRecordingDisplay(AppSettings.Current, identity))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? next = CaptureSourcePolicy.NextAuthorizedDisplay(Monitors.List(), allowed, _manualDisplay);
            if (next == null) return false;
            _manualDisplay = next;
            ReconcilePersonal();
        }
        StateChanged?.Invoke(State);
        return true;
    });

    private void StartPolling()
    {
        int generation = ++_pollGeneration;
        _pollPeriod = PollPeriodMs(_discordActive);
        _poll = new Timer(_ => Poll(generation), null, _pollPeriod, _pollPeriod);
    }

    private void ReconcilePersonal(bool submitDiscordProbe = true)
    {
        var s = AppSettings.Current;
        IReadOnlyList<MonitorInfo>? displays = null;
        IReadOnlyList<MonitorInfo> Displays() => displays ??= Monitors.List();
        bool AllowsDisplay(string identity) => CaptureSourcePolicy.AllowsRecordingDisplay(s, identity);
        bool AllowsGameDisplay(string identity) => CaptureSourcePolicy.AllowsGameDisplay(s, identity, CaptureSourcePolicy.GameWindowOptionsAvailable);
        string? AuthorizedDisplay(GameCaptureObservation game) =>
            CaptureSourcePolicy.ResolveGameDisplay(game, Displays(), Monitors.ForWindow)?.CaptureIdentity is { } identity &&
                AllowsGameDisplay(identity) ? identity : null;

        if (s.RecordingEnabled)
            _observedGame = _games.ObserveEligibleGame(_observedGame, (retained, foreground) =>
                _gameHandoff.PreferForeground(retained, foreground, AuthorizedDisplay));
        else
        {
            _observedGame = null;
            _gameHandoff.Reset();
            _gameWindowLoss = null;
        }

        // An exclusion revokes the current manual grant and any remembered cycle target.
        _manualAuthorized.RemoveWhere(identity => !CaptureSourcePolicy.AllowsRecordingDisplay(s, identity));
        if (_manualDisplay != null && (!ManualDesktopRequested || !CaptureSourcePolicy.AllowsRecordingDisplay(s, _manualDisplay)))
        {
            _manualDisplay = null;
            _manualAuthorized.Clear();
        }

        bool higherPriority = _manualDisplay != null || _observedGame != null;
        if (_discordActive && (higherPriority || !s.DiscordCaptureEnabled))
            StopGraph();
        var loss = IsRunning ? CaptureEngine.VideoSourceLoss() : CaptureEngine.VideoLoss.None;
        if (loss != CaptureEngine.VideoLoss.None)
        {
            Log.Essential(DiagnosticCategory.Capture, "Active capture source was lost");
            if (_discordActive) { ScheduleDiscordRetry(); StopGraph(); }
            else
            {
                if (_gameWindowSource || _gameFallbackReason != null)
                    _gameWindowLoss = loss switch
                    {
                        CaptureEngine.VideoLoss.WindowChanged => "The game window closed, moved, or changed.",
                        CaptureEngine.VideoLoss.WindowMinimized => "The game window is minimized.",
                        CaptureEngine.VideoLoss.WindowOccluded => "The game window is covered by another window.",
                        CaptureEngine.VideoLoss.WindowHidden => "The game window is hidden or has no visible content.",
                        _ => _gameWindowSource ? "Windows Graphics Capture stopped delivering game-window video."
                            : "Display fallback stopped delivering video.",
                    };
                _lifecycle.FailActive(_gameWindowLoss ?? "The display capture was interrupted. QuickClip will retry.");
            }
        }
        else if (IsRunning && Environment.TickCount64 - _captureStartedAt >= 15_000 && CaptureEngine.HasVideoOutput())
            _lifecycle.MarkHealthy();
        _lifecycle.Reconcile(s.RecordingEnabled, _manualDisplay, _observedGame,
            s.RecordingEnabled && (_observedGame != null || _manualDisplay != null) ? Displays() : [],
            Monitors.ForWindow, _manualDisplay != null ? AllowsDisplay : AllowsGameDisplay);
        Error = _lifecycle.Error ?? (_lifecycle.Mode == RecordingMode.Armed ? _gameWindowLoss : null);
        ReconcileDiscord(s, higherPriority || _lifecycle.Mode is RecordingMode.Unavailable or RecordingMode.Recovering, submitDiscordProbe);
        if (IsRunning && _readyCapture == null && _captureDevice is { } device && CaptureEngine.HasVideoOutput())
            Volatile.Write(ref _readyCapture, new(_replayGeneration,
                _discordActive ? RecordingMode.Companion : _lifecycle.Mode, device, State.Summary,
                _captureStartedAt, _captureMicrophones, _gameWindowSource ? "Game window · WGC" :
                    _gameFallbackReason != null ? "Display (DDA) · WGC unavailable" :
                    _lifecycle.Mode == RecordingMode.GameTriggered ? "Display · DDA" : null));
        UpdatePollCadence();
    }

    private static bool Eligible(GameCaptureObservation observation) =>
        CaptureSourcePolicy.IsEligibleGame(observation with { IsForeground = GameDetector.IsForegroundOwner(observation.Owner) },
            GameDetector.IsObservableOwner, GameCatalogRuntime.Match);

    private string? StartPersonalGraph(CaptureActivation activation)
    {
        var game = activation.GameOwner is { } owner && _observedGame?.Owner == owner ? _observedGame : null;
        var s = AppSettings.Current;
        string? Validate()
        {
            bool permitted = s.RecordingEnabled && CaptureSourcePolicy.AllowsRecordingDisplay(s, activation.Display.Identity);
            if (activation.GameOwner == null)
                return permitted && ManualDesktopRequested ? null : "Manual desktop permission has expired.";
            if (!permitted || !CaptureSourcePolicy.AllowsGameDisplay(s, activation.Display.Identity, CaptureSourcePolicy.GameWindowOptionsAvailable))
                return "Choose an allowed display for automatic game capture.";
            return game != null && Eligible(game) ? null : "The eligible game window is no longer available.";
        }
        CaptureEngine.StartResult Start(CaptureEngine.MonitorBackend backend) => StartCore(activation.Display.Device,
            backend, activation.Display.Identity, activation.GameOwner, activation.GameId);
        var source = activation.GameOwner != null && CaptureSourcePolicy.GameWindowOptionsAvailable
            ? s.AutomaticGameCaptureSource : AutomaticGameCaptureSource.Automatic;
        var result = CaptureSourcePolicy.StartGame(source, Validate, Start);
        if (result.Error != null) return result.Error;
        if (!IsRunning) return "The selected source could not be recorded.";
        if (Validate() is { } invalid)
        {
            StopGraph();
            return invalid;
        }
        _gameFallbackReason = result.FallbackReason;
        _gameWindowLoss = null;
        _sessionGame = game?.VerifiedTarget?.Game;
        _sessionGameId = activation.GameId;
        _sessionGameExecutable = game?.Executable;
        _sessionDisplay = _actualMonitorName ?? activation.Display.Device;
        _captureStartedAt = Environment.TickCount64;
        return null;
    }

    private CaptureEngine.StartResult StartCore(string? display = null, CaptureEngine.MonitorBackend? fixedBackend = null,
        string? displayIdentity = null, WindowOwner? gameOwner = null, string? gameId = null,
        Companion.DiscordGroupDecision? companion = null, Companion.DiscordCompositionOptions? discordComposition = null)
    {
        var s = AppSettings.Current;
        Error = null;
        var backend = fixedBackend ?? s.CaptureBackend;
        if (!CaptureEngine.IsAvailable)
        {
            Error = "The recording engine (QuickClipCapture.dll) is missing.";
            return new(Error);
        }
        try
        {
            var policy = AppProfile.IsPersonal && gameOwner != null ? RecordingVideoOptions.LoadPolicy(gameId, s) : null;
            var videoOptions = RecordingVideoOptions.Resolve(s, policy);
            CaptureEngine.Initialize();
            var monitor = companion == null
                ? CaptureSourcePolicy.SelectMonitor(Monitors.List(), display ?? s.RecordMonitor, AppProfile.IsPersonal)
                : null;
            if (companion == null && (monitor == null || (displayIdentity != null &&
                !string.Equals(monitor.CaptureIdentity, displayIdentity, StringComparison.OrdinalIgnoreCase))))
            {
                Error = "The selected monitor is unavailable. Choose a connected display to start recording.";
                return new(Error);
            }

            var available = VideoEncoders.GetAvailableAsync().GetAwaiter().GetResult();
            string? encoder = videoOptions.SelectEncoder(available, policy?.EncoderId is { Length: > 0 });
            if (encoder == null)
            {
                Error = policy?.EncoderId is { Length: > 0 } || policy?.Codec is GameRecordingCodec.H264 or GameRecordingCodec.Hevc or GameRecordingCodec.Av1
                    ? "The game profile encoder is unavailable. Choose another encoder or reset its override."
                    : "No graphics card video encoder works on this PC (NVIDIA, AMD or Intel). Updating the graphics driver may help.";
                return new(Error);
            }

            // The aspect ratio is for the monitor: a game recorded by its window is taken as it is.
            string aspect = videoOptions.Aspect;
            bool gameWindow = backend == CaptureEngine.MonitorBackend.GameWindowGraphics;
            bool cloakedMirror = companion != null && s.DiscordCloakedMirror &&
                Environment.OSVersion.Version.Build < 20348;
            var (sourceWidth, sourceHeight) = companion == null ? (monitor!.Width, monitor.Height)
                : (discordComposition ?? Companion.DiscordCompositionOptions.Default).InitialCanvas(companion,
                    videoOptions.Resolution, Companion.ActivityProbe.IsDrawable,
                    owner => Companion.ActivityProbe.DrawableDimensions(owner, cloakedMirror));
            if (gameWindow && gameOwner is { } owner)
            {
                (sourceWidth, sourceHeight) = GameDetector.WindowSize(owner.Handle);
                sourceWidth &= ~7;
                sourceHeight &= ~1;
            }
            if (companion != null || gameWindow) aspect = "";
            var area = RecordingPresets.Area(sourceWidth, sourceHeight, aspect);
            bool cropped = aspect != "" && (area.Width != sourceWidth || area.Height != sourceHeight);
            var (w, h) = RecordingPresets.OutputSize(area.Width, area.Height, videoOptions.Resolution);
            if (w < 16 || h < 16)
            {
                Error = gameWindow ? "The game window is minimized or too small to record." : "The configured capture area is too small for this display.";
                return new(Error);
            }
            bool scaled = w != area.Width || h != area.Height;
            int captureFps = companion == null ? videoOptions.Fps : Math.Min(60, videoOptions.Fps);
            string family = VideoEncoders.Find(encoder)?.Family ?? "h264";
            VideoKbps = RecordingPresets.VideoKbps(videoOptions.Quality, w, h, captureFps, family, videoOptions.TargetKbps);
            var endpoints = EndpointAudio.Plan(s);
            var mics = endpoints == null && s.RecordMic ? Microphones.Plan(s.MicDeviceIds, CaptureEngine.EnumMicrophones()) : [];
            bool separateMics = s.SeparateMicTracks && mics.Count > 1;
            bool splitChat = RecordingPresets.SplitChat(s), splitMusic = RecordingPresets.SplitMusic(s);
            AudioTracks = endpoints?.Count ?? (1 + (splitChat ? 1 : 0) + (splitMusic ? 1 : 0) + (separateMics ? mics.Count : Math.Min(mics.Count, 1)));

            if (companion != null && (!_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt) ||
                _discordTopologyRevision != Volatile.Read(ref _displayTopologyRevision)))
                return new("The Discord capture authorization has expired.");
            var result = CaptureEngine.StartWithStatus(monitor?.DeviceName ?? "", aspect, captureFps,
                companion != null || gameWindow || scaled ? w : 0, companion != null || gameWindow || scaled ? h : 0, encoder, VideoKbps,
                RecordingPresets.AudioKbps, videoOptions.ReplaySeconds, s.CaptureCursor, splitChat, splitMusic, mics, separateMics, endpoints,
                new() { Backend = cloakedMirror ? CaptureEngine.MonitorBackend.DiscordDwmMirror : backend,
                    Preset = videoOptions.NvencPreset, Diagnostics = s.RecordingDiagnostics ? 1 : 0 },
                displayIdentity, gameOwner, companion, discordComposition,
                companion == null ? 0 : _discordEvidence.GrantUntil, _discordDisplays.Monitor);
            Error = result.Error;
            if (Error != null)
            {
                Log.Essential(DiagnosticCategory.Capture, "Capture engine failed to start");
                return result;
            }
            if (mics.Count > 0 || endpoints?.Count > 0)
                Log.Event(DiagnosticCategory.Audio, "Capture audio tracks configured");

            _runningEndpointPlan = endpoints?.ToImmutableArray() ?? [];
            _replaySession = Guid.NewGuid();
            Interlocked.Increment(ref _replayGeneration);
            IsRunning = true;
            _replayBufferSeconds = videoOptions.ReplaySeconds;
            _activeVideoOptions = videoOptions;
            _family = family;
            _captureTarget = null;
            _gameWindowSource = gameWindow;
            _desktopSource = companion == null ? backend switch
            {
                CaptureEngine.MonitorBackend.MonitorOnlyDuplication or CaptureEngine.MonitorBackend.GameDisplayFallback =>
                    new(monitor!.DeviceName, ReplayCaptureBackend.DesktopDuplication),
                CaptureEngine.MonitorBackend.MonitorOnlyGraphics => new(monitor!.DeviceName, ReplayCaptureBackend.WindowsGraphicsCapture),
                _ => null,
            } : null;
            // Discord captures windows rather than monitors, but the optional
            // recording HUD is placed on a physical display. Never pass "Discord"
            // as its device name: ClipNotificationOverlay requires a real GDI
            // display such as \\.\DISPLAY2.
            _captureDevice = ResolveFeedbackDisplay(companion?.Targets, monitor?.DeviceName, Monitors.ForWindow);
            _captureDisplayIdentity = displayIdentity;
            _captureMicrophones = QuickClip.Shell.MicrophoneIndicatorSignal.SelectedMicrophones(s);
            _actualMonitorName = companion != null ? "Discord" :
                string.IsNullOrWhiteSpace(monitor!.FriendlyName) ? monitor.DeviceName : monitor.FriendlyName;
            _monitorTarget = gameWindow ? "Game window · Windows Graphics Capture" :
                cloakedMirror ? "Discord - authorized windows (experimental DWM mirror)" :
                companion != null ? "Discord - authorized windows" : _desktopSource?.Backend switch
            {
                ReplayCaptureBackend.DesktopDuplication => $"Desktop · {monitor!.Label} · Desktop Duplication",
                ReplayCaptureBackend.WindowsGraphicsCapture => $"Desktop · {monitor!.Label} · Windows Graphics Capture (capture border may appear)",
                _ => monitor!.Label,
            };
            _captureWindowSize = default;
            if (endpoints != null) (_chatApps, _musicApps) = ([], []);
            lock (_audioProcesses) _audioProcesses.Clear();
            _summary = $"{h}p{captureFps}{(cropped ? $" {aspect}" : "")} · {family.ToUpperInvariant()} · {RecordingPresets.Label(videoOptions.Quality)}" +
                       (endpoints == null ? "" : endpoints.Count == 0 ? " · video only" : $" · {endpoints.Count} endpoint audio tracks");
            Log.Event(DiagnosticCategory.Capture, "Recorder started");
            Volatile.Read(ref _voiceClipping)?.Connect();
            return default;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Log.Essential(DiagnosticCategory.Capture, "Starting the recorder failed", ex);
            if (IsRunning) StopGraph();
            return new(Error);
        }
    }

    private void StopCore(bool forgetGame = true)
    {
        Volatile.Write(ref _lastSaveTiming, null);
        ++_pollGeneration;
        _poll?.Dispose();
        _poll = null;
        _gameHandoff.Reset();
        ResetDiscordObservation(stop: true);
        _discordManualRequested = false;
        if (AppProfile.IsPersonal)
        {
            _lifecycle.Reset(forgetGame);
            if (forgetGame) _gameWindowLoss = null;
        }
        else StopGraph();
    }

    private void StopGraph()
    {
        // Before the recording (and its microphone stem) goes away: nothing more is heard or saved by voice.
        Volatile.Read(ref _voiceClipping)?.Disconnect();
        Volatile.Write(ref _readyCapture, null);
        Interlocked.Increment(ref _replayGeneration);
        bool stopNative = IsRunning;
        IsRunning = false;
        if (_discordActive)
        {
            _discordEvidence.Revoke();
            _discordLeaseTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        _discordActive = false;
        _discordDisplays.Clear();
        if (stopNative) CaptureEngine.Stop();
        _runningEndpointPlan = [];
        _replaySession = Guid.Empty;
        _activeVideoOptions = null;
        _replayMarkers.Clear();
        (_sessionGame, _sessionGameId, _sessionDisplay, _desktopSource) = (null, null, null, null);
        (_gameWindowSource, _gameFallbackReason) = (false, null);
        _sessionGameExecutable = null;
        _actualMonitorName = null;
        _captureDevice = null;
        _captureDisplayIdentity = null;
        _captureMicrophones = [];
        (_chatApps, _musicApps) = ([], []);
        _summary = "";
    }

    private void Poll(int generation)
    {
        // Wait briefly instead of skipping a whole cycle when a save or status
        // read holds the gate; a skipped cycle ages the Discord observation.
        if (!Monitor.TryEnter(_gate, PollGateWaitMs)) return;
        var before = State;
        try
        {
            if (generation != _pollGeneration) return;
            var s = AppSettings.Current;
            if (AppProfile.IsPersonal) ReconcilePersonal();
            if (!IsRunning) return;
            if (!AppProfile.IsPersonal)
            {
                _games.Poll();
                if (s.PreferGameWindow) UpdateCaptureWindow(s);
            }
            if (s.UseAudioEndpoints) return;

            var processes = ProcessScan.Snapshot();
            var chat = ChatApps.Find(processes);
            var music = MusicApps.Find(processes);
            List<uint> chatPids = RecordingPresets.SplitChat(s) ? [.. chat.Select(c => c.Pid)] : [];
            List<uint> musicPids = RecordingPresets.SplitMusic(s) ? [.. music.Select(m => m.Pid)] : [];
            var plan = PlanAudio(processes, chatPids, musicPids);
            CaptureEngine.SetAudioProcesses(plan);
            var chatNames = chat.Select(c => c.Name).Distinct().ToList();
            var musicNames = music.Select(m => m.Name).Distinct().ToList();
            if (!chatNames.SequenceEqual(_chatApps) || !musicNames.SequenceEqual(_musicApps))
            {
                (_chatApps, _musicApps) = (chatNames, musicNames);
            }
        }
        catch (Exception ex)
        {
            Log.Essential(DiagnosticCategory.Capture, "Recorder poll failed", ex);
            if (AppProfile.IsPersonal)
            {
                _lifecycle.FailActive("Capture stopped because the current source could not be verified.");
                Error = _lifecycle.Error;
            }
        }
        finally
        {
            var after = State;
            Monitor.Exit(_gate);
            if (after != before) StateChanged?.Invoke(after);
        }
    }

    /// <summary>
    /// "Prefer game window capture": the game in the foreground is recorded by its window, still when you tab out of
    /// it, until it closes; the monitor otherwise. Only starting or leaving a game switches, so the replay buffer
    /// isn't cut short by tabbing out.
    /// </summary>
    private void UpdateCaptureWindow(AppSettings s)
    {
        var target = GameDetector.SelectTarget(_captureTarget, _games.ForegroundGame, GameDetector.IsCurrent);
        IntPtr window = target?.Owner.Handle ?? IntPtr.Zero;
        var size = window != IntPtr.Zero ? GameDetector.WindowSize(window) : default;
        if (window != IntPtr.Zero && (size.Width < 64 || size.Height < 64)) return; // minimized: carry on as it was
        if (target?.Owner == _captureTarget?.Owner && size == _captureWindowSize) return;
        _captureTarget = target;
        _captureWindowSize = size;
        if (window == IntPtr.Zero)
        {
            CaptureEngine.SetCaptureWindow(IntPtr.Zero, 0, 0, 0);
            Log.Event(DiagnosticCategory.Capture, "Recording the monitor again after the game window closed");
            StateChanged?.Invoke(State);
            return;
        }
        var options = _activeVideoOptions ?? RecordingVideoOptions.Resolve(s, null);
        var (w, h) = RecordingPresets.OutputSize(size.Width & ~7, size.Height & ~1, options.Resolution);
        int kbps = RecordingPresets.VideoKbps(options.Quality, w, h, options.Fps, _family, options.TargetKbps);
        CaptureEngine.SetCaptureWindow(window, w, h, kbps);
        Log.Event(DiagnosticCategory.Capture, "Recorder switched to game window capture");
        StateChanged?.Invoke(State);
    }

    private AudioRouting.Plan PlanAudio(IReadOnlyList<ProcessScan.Entry> processes, List<uint> chat, List<uint> music)
    {
        uint self = (uint)Environment.ProcessId;
        try
        {
            lock (_audioProcesses)
            {
                // Without chat or music apps, Desktop is simply everything else.
                if (chat.Count + music.Count > 0) AudioRouting.Remember(_audioProcesses, processes, CoreAudio.SessionProcessIds());
                else _audioProcesses.Clear();
                var plan = AudioRouting.Make(processes, chat, music, () => _audioProcesses.Keys.ToHashSet(), ProcessScan.ExePath, self);
                _routingError = null;
                return plan;
            }
        }
        catch (Exception ex)
        {
            // Can't list the apps with audio: leave out just the first separated app, as with only one.
            if (ex.HResult != _routingError) Log.Failure(DiagnosticCategory.Audio, "Listing the apps with audio failed", ex);
            _routingError = ex.HResult;
            return new AudioRouting.Plan(chat.Concat(music).DefaultIfEmpty(self).First(), [], chat, music);
        }
    }

    public CaptureEngine.Stats Stats() => IsRunning ? CaptureEngine.GetStats() : default;

    /// <summary>Marks the most recent encoded frame. A marker alone does not keep footage in the replay buffer.</summary>
    public LiveReplayMarker? TryAddReplayMarker(string? label = null)
    {
        lock (_gate)
        {
            if (!IsRunning || (AppProfile.IsPersonal && !AppSettings.Current.RecordingEnabled) ||
                CaptureEngine.GetReplayPosition() is not { } position) return null;
            var game = _discordActive ? "Discord" : _captureTarget?.Game;
            return _replayMarkers.Add(position, _replaySession, game ?? "Desktop", game ?? _monitorTarget, label);
        }
    }

    /// <summary>
    /// Voice clipping connected to each recording's selected microphone stem from start to stop. None by default:
    /// only an explicit opt-in attaches one. Replacing or removing it disconnects the previous one.
    /// </summary>
    internal void AttachVoiceClipping(Voice.VoiceClipping? clipping)
    {
        var previous = Interlocked.Exchange(ref _voiceClipping, clipping);
        if (ReferenceEquals(previous, clipping)) return;
        previous?.Disconnect();
        if (clipping != null && IsRunning) clipping.Connect();
    }

    /// <summary>Voice clipping on the native recording's selected microphone stem that saves through <see cref="SaveClipAsync"/>.</summary>
    internal Voice.VoiceClipping CreateVoiceClipping(Voice.VoiceTrigger trigger, Action<string>? diagnostic = null) =>
        new(trigger, new Voice.NativeVoiceMicSource(), () => SaveClipAsync(), diagnostic, ownsTrigger: true);

    /// <summary>Saves the buffer to the clips folder, under the game being played.</summary>
    public async Task<SavedClip?> SaveClipAsync() => (await SaveCoreAsync(null, CancellationToken.None))?.Clip;

    /// <summary>Saves the available portion of a requested replay. Cancellation is honored until publication.</summary>
    public async Task<ReplaySaveReceipt?> SaveReplayAsync(int requestedSeconds, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedSeconds);
        return (await SaveCoreAsync(requestedSeconds, cancellationToken))?.Receipt;
    }

    private async Task<(SavedClip Clip, ReplaySaveReceipt Receipt)?> SaveCoreAsync(int? requestedSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long? requestedAtTick = AppSettings.Current.RecordingDiagnostics ? Stopwatch.GetTimestamp() : null;
        long generation = Volatile.Read(ref _replayGeneration);
        if (!IsRunning)
        {
            SaveFailed?.Invoke(Error ?? (State.Mode == RecordingMode.Armed
                ? "No recording is active. Start an eligible game or turn on manual desktop capture." : "Recording is turned off."));
            return null;
        }
        return await _saveGate.RunAsync(() => Task.FromResult(SaveOnWorker(requestedSeconds, generation, requestedAtTick, cancellationToken)),
            cancellationToken, () => SaveFailed?.Invoke("A replay save is already in progress.")).ConfigureAwait(false);
    }

    private (SavedClip Clip, ReplaySaveReceipt Receipt)? SaveOnWorker(int? requestedSeconds, long generation,
        long? requestedAtTick, CancellationToken cancellationToken)
    {
        using var activity = QuickClip.Shell.BackgroundActivity.Begin("Saving clip");
        string? staged = null;
        bool complete = false;
        try
        {
            var s = AppSettings.Current;
            int seconds;
            CaptureEngine.ReplayPosition position;
            long sourceStartUs = 0;
            ReplayMarkers.Candidate[] candidates;
            Guid sessionId;
            int gameLookback;
            ReplayDesktopSource? desktopSource;
            bool gameWindowSource;
            string? gameContext;
            string? gameId;
            Guid? collectionId;
            bool gameTriggered;
            EndpointTrack[] savedEndpointPlan;
            EndpointTrack[] savedEndpointPreferences;
            bool discordCapture;
            long? discordGrant;
            lock (_gate)
            {
                discordCapture = _discordActive;
                discordGrant = discordCapture ? _discordEvidence.SaveGrant : null;
                if (!IsRunning || generation != _replayGeneration ||
                    (AppProfile.IsPersonal && !(discordCapture ? MaySaveDiscord(AppSettings.Current, discordGrant) :
                    MaySaveFromDisplay(s, _lifecycle.Mode, _captureDisplayIdentity, ManualDesktopRequested))))
                    throw new IOException("The recording session has ended.");
                if ((AppProfile.IsPersonal ? CaptureEngine.GetReplayEpochPosition(out sourceStartUs) :
                        CaptureEngine.GetReplayPosition()) is not { } active)
                    throw new IOException("No decodable replay interval is available for the current recording source yet.");
                // The active graph, not a mutable global setting, owns its replay length.
                seconds = requestedSeconds ?? _replayBufferSeconds;
                position = active;
                sessionId = _replaySession;
                desktopSource = _desktopSource;
                gameWindowSource = _gameWindowSource;
                candidates = _replayMarkers.Snapshot(position, sessionId);
                gameLookback = requestedSeconds.HasValue ? Math.Min(seconds, _replayBufferSeconds) : seconds;
                gameContext = AppProfile.IsPersonal ? _sessionGame : _captureTarget?.Game ?? _games.GameForClip(gameLookback);
                gameId = _sessionGameId;
                gameTriggered = _lifecycle.Mode == RecordingMode.GameTriggered;
                collectionId = AppProfile.IsPersonal && gameTriggered
                    ? Library.RecordingCollections.Resolve(s, gameId, _sessionGameExecutable) : null;
                savedEndpointPlan = _runningEndpointPlan.ToArray();
                savedEndpointPreferences = s.EndpointTracks.ToArray();
            }
            var initialAudioMix = AppProfile.IsPersonal
                ? RecordingAudioMix.Capture(savedEndpointPlan, savedEndpointPreferences) : null;
            long positionAtTick = requestedAtTick.HasValue ? Stopwatch.GetTimestamp() : 0;
            var anchors = candidates.Select(item => new CaptureEngine.ReplayAnchor { Sequence = item.Sequence, OffsetUs = -1 }).ToArray();
            string folder = gameContext ?? "Desktop";
            string mediaTitle = desktopSource != null || gameWindowSource
                ? $"{folder} · {ReplaySaveReceipt.DescribeSource(desktopSource, false, gameWindowSource)}"
                : folder;
            string folderName = ClipNaming.SafeComponent(folder, 64);
            if (ClipLibrary.IsExcluded(folderName, null)) folderName += " (game)";
            string dir = AppProfile.IsPersonal && gameTriggered
                ? Library.RecordingCollections.SaveDirectory(s, gameId, folderName)
                : Path.Combine(s.ClipsFolder, folderName);
            if (ClipLibrary.IsMomentsPath(dir)) throw new IOException("Choose a clips folder outside the Moments archive.");
            Directory.CreateDirectory(dir);
            DateTimeOffset requestedAt = DateTimeOffset.Now;
            if (AppProfile.IsPersonal) _ = SaveStem(s.ClipFilenameTemplate, folder, requestedAt);

            long toUs = position.FrameUs;
            // An epoch can begin off the frame grid while older packets remain in the ring.
            long fromUs = Math.Max(sourceStartUs, toUs - seconds * 1_000_000L);
            bool SourceAuthorized()
            {
                lock (_gate)
                {
                    var settings = AppSettings.Current;
                    if (!IsRunning || generation != _replayGeneration ||
                        _replaySession != sessionId || _discordActive != discordCapture ||
                        CaptureEngine.GetReplayEpochPosition(out _) is not { } current ||
                        current.Session != position.Session || current.Source != position.Source)
                        return false;
                    return discordCapture ? MaySaveDiscord(settings, discordGrant) :
                        MaySaveFromDisplay(settings, _lifecycle.Mode, _captureDisplayIdentity,
                            ManualDesktopRequested) && !CaptureEngine.VideoSourceLost();
                }
            }

            if (AppProfile.IsPersonal && (sessionId == Guid.Empty || position.Source <= 0 || fromUs >= toUs))
                throw new IOException("No decodable replay interval is available for the current recording source yet.");

            // Preserve the original encoded Personal replay as Matroska; MP4 is
            // a deliberate export/share format, not a capture-time transcode.
            string extension = ReplayOriginalFormat.Extension(AppProfile.IsPersonal);
            string stagingPath = staged = ClipNaming.ReserveStagingPath(dir, extension);
            CaptureEngine.ReplaySpan span = default;
            CaptureEngine.ReplayVideo video = default;
            cancellationToken.ThrowIfCancellationRequested();
            if (AppProfile.IsPersonal && !SourceAuthorized())
                throw new IOException("The recording session has ended.");
            long nativeStarted = requestedAtTick.HasValue ? Stopwatch.GetTimestamp() : 0;
            string? error = AppProfile.IsPersonal
                ? CaptureEngine.SaveReplayRange(stagingPath, fromUs, toUs, mediaTitle, position,
                    out span, out video, out _, anchors, SharedReplayStore.ProofPath(stagingPath),
                    roundStartForward: false)
                : CaptureEngine.SaveReplay(stagingPath, seconds, mediaTitle, position,
                    requestedSeconds.HasValue, anchors, out span, out video);
            if (requestedAtTick is long start)
            {
                double nativeMs = Stopwatch.GetElapsedTime(nativeStarted).TotalMilliseconds;
                lock (_gate)
                {
                    if (s.RecordingDiagnostics && generation == _replayGeneration && IsRunning)
                    {
                        double dispatchMs = Stopwatch.GetElapsedTime(start, positionAtTick).TotalMilliseconds;
                        double prepareMs = Stopwatch.GetElapsedTime(positionAtTick, nativeStarted).TotalMilliseconds;
                        Volatile.Write(ref _lastSaveTiming, FormattableString.Invariant(
                            $"Replay save: request to position {dispatchMs:F0} ms, preparation {prepareMs:F0} ms, native snapshot and mux {nativeMs:F0} ms."));
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (error != null)
            {
                Log.Essential(DiagnosticCategory.Capture, "Native replay save failed");
                SaveFailed?.Invoke(error);
                return null;
            }
            // The native save receipt already contains the encoded timing.
            // Do not launch FFprobe for every Personal MKV save during gameplay.
            // The original request clock (not completion time) anchors capture.
            DateTimeOffset capture = AppProfile.IsPersonal
                ? requestedAt - ReplayMarkers.Time(Math.Max(0, position.EventUs - span.FirstUs))
                : requestedAt;
            DateTimeOffset? capturedAt = AppProfile.IsPersonal
                ? capture : Mp4Info.Read(stagingPath).CaptureTime?.ToLocalTime();
            capture = capturedAt ?? capture;
            // Name by the save request, not the first kept frame: partially
            // filled buffers saved seconds apart share a start and would
            // otherwise collide into (2)..(n). Capture time stays in details.
            string stem = AppProfile.IsPersonal ? SaveStem(s.ClipFilenameTemplate, folder, requestedAt)
                : $"{folder} {requestedAt:yyyy-MM-dd HH-mm-ss}";
            cancellationToken.ThrowIfCancellationRequested();
            bool MayPublish()
            {
                bool authorized = !AppProfile.IsPersonal || SourceAuthorized() &&
                    span.FirstSource == position.Source && span.LastSource == position.Source;
                cancellationToken.ThrowIfCancellationRequested();
                return authorized;
            }

            TimeSpan? actual = span.DurationUs > 0 ? ReplayMarkers.Time(span.DurationUs) : null;
            var receipt = new ReplaySaveReceipt(stagingPath, folder, sessionId, seconds, actual, ReplayMarkers.Time(span.AvailableUs),
                ReplayMarkers.Time(span.FirstUs), ReplayMarkers.Time(span.LastUs), span.FirstSource, span.LastSource,
                capturedAt, ReplayMarkers.Match(candidates, anchors, actual))
            {
                DesktopSource = desktopSource,
                GameWindowSource = gameWindowSource,
                GameContext = gameContext,
                GameContextId = gameId,
                VideoOutput = video.Width > 0 && video.Height > 0
                    ? new(video.Width, video.Height, video.FpsNumerator > 0 && video.FpsDenominator > 0
                        ? (double)video.FpsNumerator / video.FpsDenominator : null)
                    : null,
            };
            string path = AppProfile.IsPersonal
                ? StandardReplayPublication.Publish(receipt, dir, stem, MayPublish, _gate, ReplaySegmentCatalog.Current, trackNew: true)
                : ClipNaming.Publish(stagingPath, dir, stem, extension, MayPublish, _gate);
            complete = true;
            receipt = receipt with { Path = path };
            if (AppProfile.IsPersonal)
            {
                ClipDetailsStore.TryWrite(path, new ClipDetails(capture, folder)
                {
                    GameId = gameId,
                    RecordedCollectionId = collectionId,
                    RecordingSessionId = sessionId == Guid.Empty ? null : sessionId,
                    RecordedDurationSeconds = actual?.TotalSeconds,
                    InitialAudioMix = initialAudioMix,
                    Bookmarks = receipt.Markers.Select(mark => new ClipBookmark(mark.Offset.TotalSeconds, mark.Marker.Label ?? "Marker")
                    { SessionId = mark.Marker.SessionId }).ToArray(),
                });
                // The successful save is a marker for later clips, not this clip's own timeline.
                // Anchor it to the original request frame so slow muxing cannot move the marker.
                lock (_gate)
                {
                    if (IsRunning && _replaySession == sessionId && CaptureEngine.GetReplayPosition() is { } active)
                        _replayMarkers.AddSavedClip(position, active, sessionId, folder, mediaTitle);
                }
            }
            int displaySeconds = requestedSeconds.HasValue ? (int)(actual?.TotalSeconds ?? 0) : seconds;
            var clip = new SavedClip(path, folder, displaySeconds);
            Log.Event(DiagnosticCategory.Capture, "Replay saved");
            try { ClipSaved?.Invoke(clip); }
            catch (Exception ex) { Log.Failure(DiagnosticCategory.Capture, "Clip saved notification failed", ex); }
            try { ReplaySaved?.Invoke(receipt); }
            catch (Exception ex) { Log.Failure(DiagnosticCategory.Capture, "Replay receipt notification failed", ex); }
            return (clip, receipt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            complete = false;
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            Microsoft.Data.Sqlite.SqliteException or InvalidDataException or
            System.Text.Json.JsonException or ExportException)
        {
            Log.Essential(DiagnosticCategory.Capture, "Saving a clip failed", ex);
            SaveFailed?.Invoke(complete && File.Exists(staged) ? $"{ex.Message} The recording is still at {staged}." : ex.Message);
            return null;
        }
        finally
        {
            if (!complete && staged != null)
            {
                try { File.Delete(staged); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                try { File.Delete(SharedReplayStore.ProofPath(staged)); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    // A saved replay is named by its wall-clock save request; the first-frame
    // capture time remains the clip's CapturedAt metadata.
    internal static string SaveStem(string? template, string folder, DateTimeOffset requestedAt) =>
        ClipNaming.Stem(template, folder, requestedAt, null);

    internal static bool MaySaveFromDisplay(AppSettings settings, RecordingMode mode, string? identity, bool manualGranted) =>
        settings.RecordingEnabled && identity != null && CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity) && (mode switch
        {
            RecordingMode.GameTriggered => CaptureSourcePolicy.AllowsGameDisplay(settings, identity, CaptureSourcePolicy.GameWindowOptionsAvailable),
            RecordingMode.ManualDesktop => manualGranted,
            _ => false,
        });
}
