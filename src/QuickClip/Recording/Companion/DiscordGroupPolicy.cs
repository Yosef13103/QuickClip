namespace QuickClip.Recording.Companion;

internal enum DiscordCaptureMode { Disabled, DuringCalls, WhileOpen, Manual }
internal enum DiscordGroupStatus { Disabled, GamePriority, Waiting, Unknown, TooManyWindows, Eligible }
internal sealed record DiscordGroupDecision(DiscordGroupStatus Status, IReadOnlyList<WindowOwner> Targets,
    WindowOwner? Main = null, bool PlaceholderOnly = false);

// Pure policy; authorization and observation are separate, and this never starts capture.
// Preserve a stable primary window and existing pop-out order across observations.
internal sealed class DiscordGroupPolicy
{
    internal const int MaxPopouts = 4;
    internal const int MaxWindows = MaxPopouts + 1;

    // For a short, incomplete window-probe transition, keep only previously
    // authorized, currently valid HWNDs. Never grant new sources here.
    internal static DiscordGroupDecision? HoldVerifiedSurvivors(
        DiscordGroupDecision? previous, DiscordGroupStatus currentStatus,
        TimeSpan sinceVerified, Func<WindowOwner, bool> stillCurrent)
    {
        if (previous is not { Status: DiscordGroupStatus.Eligible } ||
            currentStatus != DiscordGroupStatus.Unknown ||
            sinceVerified < TimeSpan.Zero || sinceVerified >= DiscordEvidence.Lifetime)
            return null;
        var verified = previous.Targets.Where(stillCurrent).Distinct().ToArray();
        return verified.Length is >= 1 and <= MaxWindows
            ? new(DiscordGroupStatus.Eligible, verified,
                previous.Main is { } main && verified.Contains(main) ? main : null) : null;
    }

    internal static DiscordGroupDecision ApplySelection(DiscordGroupDecision group, DiscordCompositionOptions options)
    {
        if (group.Status != DiscordGroupStatus.Eligible ||
            options is { DiscordIncludeMainWindow: true, DiscordIncludePopouts: true }) return group;
        var selected = group.Targets.Where(owner => owner == group.Main
            ? options.DiscordIncludeMainWindow : options.DiscordIncludePopouts).ToArray();
        if (selected.Length == group.Targets.Count) return group;
        return selected.Length == 0 ? new(DiscordGroupStatus.Waiting, []) :
            new(DiscordGroupStatus.Eligible, selected, options.DiscordIncludeMainWindow ? group.Main : null);
    }
    private readonly List<WindowOwner> _order = [];
    private WindowOwner? _main;
    private bool _activeCall;

    internal void Reset()
    {
        _order.Clear();
        _main = null;
        _activeCall = false;
    }

    public DiscordGroupDecision Decide(bool master, DiscordCaptureMode mode, bool appAuthorized,
        bool gameOrManualDesktop, bool manualRequested, ActivityState activity,
        ProbeResult observation, bool fresh, Func<WindowOwner, bool> stillCurrent,
        DiscordCompositionOptions? options = null)
    {
        DiscordGroupDecision Clear(DiscordGroupStatus status)
        {
            Reset();
            return new(status, []);
        }
        if (!master || !appAuthorized || mode == DiscordCaptureMode.Disabled)
            return Clear(DiscordGroupStatus.Disabled);
        if (gameOrManualDesktop) return Clear(DiscordGroupStatus.GamePriority);
        if (!fresh || !observation.HasCompleteWindows)
            return new(DiscordGroupStatus.Unknown, []); // retain previously verified order
        if (mode == DiscordCaptureMode.DuringCalls)
        {
            if (activity == ActivityState.Unknown) return Clear(DiscordGroupStatus.Unknown);
            // Leaving retains only an already eligible call through its debounce.
            if (activity != ActivityState.LikelyConnected && !(activity == ActivityState.Leaving && _activeCall))
                return Clear(DiscordGroupStatus.Waiting);
        }
        else if (mode == DiscordCaptureMode.Manual && !manualRequested)
            return Clear(DiscordGroupStatus.Waiting);
        else if (mode is not (DiscordCaptureMode.WhileOpen or DiscordCaptureMode.Manual))
            return Clear(DiscordGroupStatus.Disabled);

        var targets = observation.Targets.Distinct().ToArray();
        if (targets.Length != observation.Targets.Length || targets.Select(t => t.Handle).Distinct().Count() != targets.Length ||
            targets.Any(t => t.Handle == IntPtr.Zero || t.Started == 0 || t.ProcessId == 0 ||
                t.ThreadId == 0 || !stillCurrent(t)))
            return Clear(DiscordGroupStatus.Unknown);
        // Do not silently reuse a slot if the same HWND has a changed owner.
        if (_order.Any(old => targets.Any(t => t.Handle == old.Handle && t != old)))
            return Clear(DiscordGroupStatus.Unknown);
        options ??= DiscordCompositionOptions.Default;
        // Keep already observed hidden windows authorized. An unseen hidden widget
        // cannot start capture or enter an existing session.
        if (observation.Visible is { } visible)
            targets = targets.Where(t => visible.Contains(t) || _order.Contains(t)).ToArray();
        // A frameless (fullscreen) window keeps only an exact identity already in the group.
        if (observation.RetainOnly is { Count: > 0 } retainOnly)
            targets = targets.Where(t => !retainOnly.Contains(t) || _order.Contains(t)).ToArray();
        if (_main is not { } oldMain || !targets.Contains(oldMain))
        {
            var candidates = observation.MainCandidates.Where(targets.Contains).Take(2).ToArray();
            if (candidates.Length > 1) return Clear(DiscordGroupStatus.Unknown);
            _main = candidates.Length == 1 ? candidates[0] : null;
        }
        _order.RemoveAll(t => !targets.Contains(t));
        foreach (var target in targets.OrderBy(t => t.Started).ThenBy(t => t.Handle.ToInt64()))
            if (!_order.Contains(target)) _order.Add(target);
        var selected = _order.Where(t => t == _main ? options.DiscordIncludeMainWindow : options.DiscordIncludePopouts).ToArray();
        if (selected.Length == 0) return Clear(DiscordGroupStatus.Waiting);
        if (selected.Count(t => t != _main) > MaxPopouts) return Clear(DiscordGroupStatus.TooManyWindows);
        var main = options.DiscordIncludeMainWindow ? _main : null;
        if (main is { } currentMain)
            selected = [currentMain, .. selected.Where(t => t != currentMain)];
        _activeCall = mode == DiscordCaptureMode.DuringCalls;
        return new(DiscordGroupStatus.Eligible, selected, main);
    }
}

internal sealed class DiscordEvidence(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);

    private readonly DiscordGroupPolicy _group = new();
    private readonly ActivityClassifier _activity = new();
    private long? _lastSampleAt;
    private long? _verifiedAt;
    private long _grantVersion;

    internal ActivityState Activity => _activity.State;
    internal ProbeResult? Observation { get; private set; }
    internal DiscordGroupDecision Decision { get; private set; } = new(DiscordGroupStatus.Unknown, []);
    internal long? VerifiedAt => _verifiedAt;
    internal long? SaveGrant => _verifiedAt.HasValue ? _grantVersion : null;
    internal long GrantUntil => _verifiedAt is long at
        ? at + (long)(Lifetime.TotalSeconds * clock.TimestampFrequency) : 0;
    internal TimeSpan Remaining => _verifiedAt is long at ? Lifetime - clock.GetElapsedTime(at) : TimeSpan.Zero;

    internal bool IsCurrent(long? submittedAt) => Covers(submittedAt, clock.GetTimestamp());

    internal bool Covers(long? submittedAt, long? timestamp)
    {
        if (submittedAt is not long at || timestamp is not long now) return false;
        var elapsed = clock.GetElapsedTime(at, now);
        return elapsed >= TimeSpan.Zero && elapsed < Lifetime;
    }

    internal bool MaySave(long? saveGrant, Func<WindowOwner, bool> stillCurrent, Func<bool> sourceLost) =>
        saveGrant == _grantVersion && IsCurrent(_verifiedAt) &&
        Decision is { Status: DiscordGroupStatus.Eligible } decision &&
        // A pop-out that closed after the last probe does not revoke frames already
        // composed while it was authorized; at least one exact window must remain.
        (decision.Targets.Count == 0 ? decision.PlaceholderOnly : decision.Targets.Any(stillCurrent)) &&
        !sourceLost() && IsCurrent(_verifiedAt);

    internal void Reset(long? discardThrough = null)
    {
        if (discardThrough is long discarded && (_lastSampleAt is not long last || discarded > last))
            _lastSampleAt = discarded;
        Observation = null;
        _activity.Reset();
        Revoke();
        Decision = new(DiscordGroupStatus.Unknown, []);
    }

    internal void Revoke()
    {
        _grantVersion++;
        _verifiedAt = null;
        _group.Reset();
        if (Decision.Status == DiscordGroupStatus.Eligible)
            Decision = new(DiscordGroupStatus.Unknown, []);
    }

    internal void Reconcile((ProbeResult Sample, long SubmittedAt)? completion, DiscordCaptureMode mode,
        bool manualRequested, bool capturing, Func<WindowOwner, bool> stillCurrent,
        DiscordCompositionOptions? options = null)
    {
        var previous = Decision;
        options ??= DiscordCompositionOptions.Default;
        var next = previous;
        if (completion is { } probe && (_lastSampleAt is not long last || probe.SubmittedAt > last))
        {
            _lastSampleAt = probe.SubmittedAt;
            var sample = probe.Sample;
            bool fresh = IsCurrent(probe.SubmittedAt);
            Observation = fresh ? sample : null;
            bool complete = fresh && sample.HasCompleteWindows;
            if (mode == DiscordCaptureMode.DuringCalls)
            {
                // Only a complete probe can advance join or leave debounce.
                long at = complete ? probe.SubmittedAt : clock.GetTimestamp();
                _activity.Update(new(complete, sample.Processes != 0, sample.MatchingOwners != 0,
                    clock.GetElapsedTime(0, at)));
            }

            next = _group.Decide(true, mode, true, false, manualRequested,
                Activity, sample, complete, stillCurrent, options);
            // A previously authorized Discord session can outlive its last HWND.
            // Only a fresh complete probe confirming Discord still running may
            // renew a placeholder-only state. Never start capture from no windows.
            if (capturing && previous.Status == DiscordGroupStatus.Eligible &&
                (previous.Targets.Count > 0 || previous.PlaceholderOnly) &&
                IsCurrent(_verifiedAt) && complete && sample.Processes > 0 &&
                // Frameless windows outside the group are not group windows here either.
                sample.Targets.All(t => sample.RetainOnly?.Contains(t) == true) &&
                next.Status == DiscordGroupStatus.Waiting &&
                (options.DiscordIncludeMainWindow || options.DiscordIncludePopouts) &&
                (mode is DiscordCaptureMode.WhileOpen ||
                 mode == DiscordCaptureMode.Manual && manualRequested ||
                 mode == DiscordCaptureMode.DuringCalls && Activity is ActivityState.LikelyConnected or ActivityState.Leaving))
                next = new(DiscordGroupStatus.Eligible, [], PlaceholderOnly: true);
            if (next.Status == DiscordGroupStatus.Eligible && IsCurrent(probe.SubmittedAt))
            {
                if (!Covers(_verifiedAt, probe.SubmittedAt)) _grantVersion++;
                _verifiedAt = probe.SubmittedAt;
                Decision = next;
                return;
            }
            if (next.Status == DiscordGroupStatus.Eligible)
                next = new(DiscordGroupStatus.Unknown, []);
        }
        else if (previous.Status == DiscordGroupStatus.Eligible)
        {
            if (IsCurrent(_verifiedAt) && previous.Targets.All(stillCurrent) && IsCurrent(_verifiedAt))
            {
                Decision = DiscordGroupPolicy.ApplySelection(previous, options);
                return;
            }
            next = new(DiscordGroupStatus.Unknown, []);
        }

        // A failed probe can only shrink the current group. Its deadline stays
        // tied to the last eligible sample, even when the same result is read again.
        if (capturing && _verifiedAt is long verifiedAt && IsCurrent(verifiedAt) &&
            DiscordGroupPolicy.HoldVerifiedSurvivors(DiscordGroupPolicy.ApplySelection(previous, options), next.Status,
                clock.GetElapsedTime(verifiedAt), stillCurrent) is { } held && IsCurrent(verifiedAt))
        {
            Decision = held;
            return;
        }

        if (_verifiedAt.HasValue) Revoke();
        Decision = next;
    }
}
