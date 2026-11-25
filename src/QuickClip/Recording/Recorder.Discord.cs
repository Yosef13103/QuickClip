using System.Diagnostics;
using QuickClip.Gallery;
using QuickClip.Recording.Companion;

namespace QuickClip.Recording;

internal sealed partial class Recorder
{
    private readonly DiscordEvidence _discordEvidence = new(TimeProvider.System);
    private readonly DiscordDisplayAuthorization _discordDisplays = new();
    private IReadOnlyList<MonitorInfo> _discordTopology = [];
    private int _displayTopologyRevision;
    private int _discordTopologyRevision = -1;
    private Task<(ProbeResult Sample, long CompletedAt)>? _discordTask;
    private long _discordSubmittedAt;
    private DiscordCaptureMode _discordMode;
    private Timer? _discordLeaseTimer;
    private bool _discordActive;
    private bool _discordManualRequested;
    private long _discordRetryAfter;
    private int _discordRetryDelaySeconds;
    private int _discordGate = -1;

    // Transition-only diagnostic codes (never window titles, PIDs or call data):
    // 1 = game/desktop priority, 2 = awaiting fresh probe,
    // 3 = awaiting call evidence, 4 = window/policy ineligible,
    // 5 = retry backoff, 6 = eligible starting, 7 = capturing, 8 = display denied.
    private void TraceDiscordGate(int gate)
    {
        if (_discordGate == gate) return;
        _discordGate = gate;
        Log.Event(DiagnosticCategory.Capture, "Discord capture eligibility changed", code: gate);
        if (gate == 3 && _discordEvidence.Observation is { Complete: true } probe)
        {
            // Counts only. Cross-process Discord call activity can otherwise
            // look identical to an inactive call; never log endpoint IDs/PIDs.
            Log.Event(DiagnosticCategory.Capture, "Discord voice input owners", code: probe.MicrophoneOwners);
            Log.Event(DiagnosticCategory.Capture, "Discord UDP owners", code: probe.UdpOwners);
            Log.Event(DiagnosticCategory.Capture, "Discord matched voice network owners", code: probe.MatchingOwners);
        }
    }

    private void ScheduleDiscordRetry()
    {
        _discordRetryDelaySeconds = Math.Min(
            _discordRetryDelaySeconds == 0 ? 2 : _discordRetryDelaySeconds * 2, 30);
        _discordRetryAfter = Stopwatch.GetTimestamp() +
            (long)(_discordRetryDelaySeconds * (double)Stopwatch.Frequency);
    }

    private void ClearDiscordRetry()
    {
        _discordRetryAfter = 0;
        _discordRetryDelaySeconds = 0;
    }


    internal bool ManualDiscordRequested { get { lock (_gate) return _discordManualRequested; } }

    internal string DiscordStatus
    {
        get
        {
            lock (_gate)
            {
                if (!AppSettings.Current.DiscordCaptureEnabled) return "Off";
                if (!AppSettings.Current.RecordingEnabled) return "Recording master switch is off";
                if (_observedGame != null || ManualDesktopRequested) return "Waiting for game or desktop recording";
                if (_discordGate == 8) return "Discord capture blocked by recording display permissions";
                if (_discordActive && CaptureEngine.GetDiscordLayout() is { } layout)
                    return layout.DrawableCount == 0 ? (layout.Placeholder != 0 ? "Recording Discord placeholder" :
                        "Waiting for a Discord window frame") :
                        $"Recording {layout.DrawableCount} Discord window(s)" +
                        (AppSettings.Current.DiscordCloakedMirror && Environment.OSVersion.Version.Build < 20348
                            ? " (experimental cloaked mirror)" : "");
                if (AppSettings.Current.DiscordCaptureMode is DiscordCaptureMode.Disabled ||
                    (AppSettings.Current.DiscordCaptureMode == DiscordCaptureMode.Manual && !_discordManualRequested))
                    return "Waiting for Discord";
                return _discordEvidence.Decision.Status switch
                {
                    DiscordGroupStatus.Unknown => "Checking Discord...",
                    DiscordGroupStatus.TooManyWindows => "Too many Discord pop-outs (limit 4)",
                    DiscordGroupStatus.Waiting when _discordEvidence.Activity == ActivityState.Joining => "Joining a call...",
                    DiscordGroupStatus.Waiting when _discordEvidence.Activity == ActivityState.Leaving => "Checking disconnection...",
                    DiscordGroupStatus.Waiting when AppSettings.Current.DiscordCaptureMode == DiscordCaptureMode.DuringCalls =>
                        "Waiting for verified Discord call activity",
                    _ => "Waiting for Discord"
                };
            }
        }
    }

    internal Task SetManualDiscordAsync(bool requested) => Task.Run(() =>
    {
        RecorderState previous, next;
        lock (_gate)
        {
            previous = State;
            _discordManualRequested = requested && AppSettings.Current.DiscordCaptureEnabled &&
                AppSettings.Current.DiscordCaptureMode == DiscordCaptureMode.Manual;
            ReconcilePersonal();
            next = State;
        }
        if (previous != next) StateChanged?.Invoke(next);
    });

    private void ResetDiscordObservation(bool stop)
    {
        if (stop && _discordActive) StopGraph();
        _discordEvidence.Reset(_discordTask == null ? null : _discordSubmittedAt);
    }

    private void ScheduleDiscordExpiry()
    {
        // The regular poll may arrive after the active evidence deadline.
        _discordLeaseTimer ??= new Timer(_ => CheckDiscordExpiry());
        var remaining = _discordEvidence.Remaining;
        _discordLeaseTimer.Change(remaining > TimeSpan.FromMilliseconds(1) ? remaining :
            TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
    }

    private void CheckDiscordExpiry()
    {
        RecorderState before, after;
        lock (_gate)
        {
            if (!_discordActive) return;
            if (_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt))
            {
                ScheduleDiscordExpiry();
                return;
            }

            before = State;
            try { ReconcilePersonal(); }
            catch (Exception ex)
            {
                if (_discordActive) StopGraph();
                Log.Essential(DiagnosticCategory.Capture, "Discord evidence expiry check failed", ex);
            }
            after = State;
        }
        if (before != after) StateChanged?.Invoke(after);
    }

    private void ReconcileDiscord(AppSettings settings, bool higherPriority, bool submitProbe)
    {
        var mode = settings.DiscordCaptureMode;
        if (!settings.RecordingEnabled || !settings.DiscordCaptureEnabled ||
            mode == DiscordCaptureMode.Disabled || higherPriority ||
            (mode == DiscordCaptureMode.Manual && !_discordManualRequested))
        {
            TraceDiscordGate(higherPriority ? 1 : 4);
            ResetDiscordObservation(stop: true);
            return;
        }
        if (mode != _discordMode)
        {
            ResetDiscordObservation(stop: true);
            _discordMode = mode;
        }

        bool Permits(string identity) => CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity);
        int topologyRevision = Volatile.Read(ref _displayTopologyRevision);
        if (_discordActive && (_discordTopologyRevision != topologyRevision || !_discordDisplays.RetainsDisplays(Permits) ||
            !_discordDisplays.RetainsWindows(_discordTopology, GameDetector.IsCurrent, LocateDiscordDisplay, Permits)))
        {
            TraceDiscordGate(8);
            ResetDiscordObservation(stop: true);
            return;
        }

        // Only one probe runs at a time. A transition can discard its result,
        // and only the consumer under _gate can turn a result into eligibility.
        (ProbeResult Sample, long SubmittedAt)? completion = null;
        long? completedAt = null;
        if (_discordTask is { IsCompleted: true } pending)
        {
            _discordTask = null;
            try
            {
                var result = pending.GetAwaiter().GetResult();
                completion = (result.Sample, _discordSubmittedAt);
                completedAt = result.CompletedAt;
            }
            catch (Exception)
            {
                completion = (new(false, 0, 0, 0, 0, null, "Probe unavailable", 0), _discordSubmittedAt);
            }
        }

        // A late renewal cannot carry an expired capture session forward.
        if (_discordActive && !_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt) &&
            !_discordEvidence.Covers(_discordEvidence.VerifiedAt, completedAt))
            StopGraph();

        if (_discordTask == null && submitProbe)
        {
            _discordSubmittedAt = Stopwatch.GetTimestamp();
            bool callEvidence = mode == DiscordCaptureMode.DuringCalls;
            _discordTask = Task.Run(() =>
            {
                var sample = ActivityProbe.Read("Discord", callEvidence);
                return (sample, Stopwatch.GetTimestamp());
            });
            // Start with a recently completed observation and spend the grant on
            // the real first frame, rather than waiting for the next recorder poll.
            if (!_discordActive)
                _ = _discordTask.ContinueWith(OnDiscordStartupProbeCompleted, TaskScheduler.Default);
        }

        // Source selection can revoke windows in an active session. Layout
        // geometry and placeholder settings are snapshotted by the compositor.
        var composition = DiscordCompositionOptions.FromSettings(settings);
        _discordEvidence.Reconcile(completion, mode, _discordManualRequested, _discordActive,
            GameDetector.IsCurrent, composition);
        var decision = _discordEvidence.Decision;
        if (decision.Status != DiscordGroupStatus.Eligible)
        {
            TraceDiscordGate(decision.Status switch
            {
                DiscordGroupStatus.Unknown => 2,
                DiscordGroupStatus.Waiting when mode == DiscordCaptureMode.DuringCalls => 3,
                _ => 4
            });
            if (_discordActive) StopGraph();
            return;
        }

        if (_discordTopologyRevision != topologyRevision)
        {
            _discordTopology = Monitors.List();
            _discordTopologyRevision = topologyRevision;
        }
        if (!_discordActive) _discordDisplays.Clear();
        if (!_discordDisplays.TryBind(decision, _discordTopology, LocateDiscordDisplay, Permits) ||
            topologyRevision != Volatile.Read(ref _displayTopologyRevision))
        {
            TraceDiscordGate(8);
            if (_discordActive) ResetDiscordObservation(stop: true);
            else _discordDisplays.Clear();
            return;
        }
        if (_discordActive)
        {
            TraceDiscordGate(7);
            if (!_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt))
            {
                StopGraph();
                return;
            }
            if (!CaptureEngine.UpdateCompanionWindows(decision, _discordDisplays.Monitor))
            {
                ScheduleDiscordRetry();
                StopGraph();
            }
            else
            {
                ScheduleDiscordExpiry();
                if (CaptureEngine.HasVideoOutput() && Environment.TickCount64 - _captureStartedAt >= 15_000)
                    ClearDiscordRetry();
            }
            return;
        }
        if (IsRunning || _lifecycle.Mode is not RecordingMode.Armed)
        {
            TraceDiscordGate(4);
            return;
        }
        if (_discordRetryAfter != 0 && Stopwatch.GetTimestamp() < _discordRetryAfter)
        {
            TraceDiscordGate(5);
            return;
        }
        if (!decision.Targets.All(GameDetector.IsCurrent) || !_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt))
        {
            TraceDiscordGate(4);
            return;
        }
        TraceDiscordGate(6);
        StartCore(companion: decision, discordComposition: composition);
        _discordActive = IsRunning;
        if (!_discordActive)
        {
            _discordDisplays.Clear();
            ScheduleDiscordRetry();
            TraceDiscordGate(5);
            return;
        }
        if (!_discordEvidence.IsCurrent(_discordEvidence.VerifiedAt))
        {
            StopGraph();
            return;
        }
        ScheduleDiscordExpiry();
        TraceDiscordGate(7);
        _sessionGame = "Discord";
        _sessionGameId = null;
        _sessionGameExecutable = null;
        _sessionDisplay = "Discord windows";
    }

    private bool MaySaveDiscord(AppSettings settings, long? saveGrant)
    {
        bool Permits(string identity) => CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity);
        var topology = _discordTopology;
        return settings.RecordingEnabled && settings.DiscordCaptureEnabled && _discordActive &&
            settings.DiscordCaptureMode == _discordMode &&
            (_discordMode != DiscordCaptureMode.Manual || _discordManualRequested) &&
            DiscordGroupPolicy.ApplySelection(_discordEvidence.Decision, DiscordCompositionOptions.FromSettings(settings)) ==
                _discordEvidence.Decision &&
            _discordTopologyRevision == Volatile.Read(ref _displayTopologyRevision) &&
            _discordDisplays.MaySave(_discordEvidence.Decision, topology, LocateDiscordDisplay, Permits, GameDetector.IsCurrent) &&
            _discordDisplays.RetainsWindows(topology, GameDetector.IsCurrent, LocateDiscordDisplay, Permits) &&
            _discordEvidence.MaySave(saveGrant, GameDetector.IsCurrent, CaptureEngine.VideoSourceLost);
    }

    private void OnDiscordStartupProbeCompleted(Task<(ProbeResult Sample, long CompletedAt)> completed)
    {
        RecorderState before, after;
        lock (_gate)
        {
            if (!ReferenceEquals(_discordTask, completed) || _poll == null) return;
            before = State;
            try { ReconcilePersonal(submitDiscordProbe: false); }
            catch (Exception ex)
            {
                if (_discordActive) StopGraph();
                Log.Essential(DiagnosticCategory.Capture, "Discord startup authorization check failed", ex);
            }
            after = State;
        }
        if (before != after) StateChanged?.Invoke(after);
    }

    private static DiscordDisplayAuthorization.WindowDisplay? LocateDiscordDisplay(WindowOwner owner) =>
        Monitors.ForWindow(owner, out var monitor, includeHidden: true) is { } device ? new(device, monitor) : null;

    // Discord evidence lasts three seconds (DiscordEvidence.Lifetime). While a
    // Discord session records, observe at ~1 s so a single late poll (the gate
    // briefly held by a save) or one incomplete probe cannot end the session and
    // clear its replay. Idle and game paths keep the lighter 2 s cadence.
    internal const int IdlePollMs = 2000;
    internal const int DiscordActivePollMs = 1000;
    internal const int PollGateWaitMs = 250;
    internal static int PollPeriodMs(bool discordActive) => discordActive ? DiscordActivePollMs : IdlePollMs;

    private void UpdatePollCadence()
    {
        int period = PollPeriodMs(_discordActive);
        if (_poll == null || period == _pollPeriod) return;
        _pollPeriod = period;
        _poll.Change(period, period);
    }
}
