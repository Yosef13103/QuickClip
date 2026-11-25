using QuickClip.Recording;
using QuickClip.Recording.Companion;

namespace QuickClip.Tests;

public sealed class DiscordGroupPolicyTests
{
    private static WindowOwner Window(int n) => new((IntPtr)n, (uint)n, 10, 42);
    private static ProbeResult Probe(params WindowOwner[] targets) =>
        new(true, 1, 1, 1, 1, targets.Length, "", 30) { Targets = targets };

    [Fact]
    public void Verified_main_and_four_popouts_keep_roles_and_order_when_main_is_hidden()
    {
        var policy = new DiscordGroupPolicy();
        var main = Window(9);
        var popouts = Enumerable.Range(1, 4).Select(Window).ToArray();
        var sample = Probe([.. popouts.Reverse(), main]) with { MainCandidates = [main] };
        DiscordGroupDecision Select(ProbeResult probe) =>
            policy.Decide(true, DiscordCaptureMode.WhileOpen, true, false, false, ActivityState.Unknown, probe, true, _ => true);
        var initial = Select(Probe(popouts));
        Assert.Null(initial.Main);
        Assert.Equal(popouts, initial.Targets);
        var group = Select(sample);
        Assert.Equal(main, group.Main);
        Assert.Equal(new[] { main }.Concat(popouts), group.Targets);
        var hidden = Select(sample with { Visible = [.. popouts] });
        Assert.Equal(group.Targets, hidden.Targets);
        Assert.Equal(main, hidden.Main);
        var restored = Select(Probe([main, .. popouts.Reverse()]) with { MainCandidates = [main] });
        Assert.Equal(group.Targets, restored.Targets);
        Assert.Equal(main, restored.Main);
        var closed = Select(Probe(popouts));
        Assert.Null(closed.Main);
        Assert.Equal(popouts, closed.Targets);
    }

    [Fact]
    public void Hidden_unseen_or_ambiguously_classified_windows_do_not_choose_a_main()
    {
        var policy = new DiscordGroupPolicy();
        var main = Window(1);
        var popout = Window(2);
        DiscordGroupDecision Select(ProbeResult probe) =>
            policy.Decide(true, DiscordCaptureMode.WhileOpen, true, false, false, ActivityState.Unknown, probe, true, _ => true);
        var sample = Probe(main, popout) with { MainCandidates = [main], Visible = [popout] };
        var group = Select(sample);
        Assert.Null(group.Main);
        Assert.Equal(new[] { popout }, group.Targets);
        Assert.Equal(DiscordGroupStatus.Unknown, Select(sample with { MainCandidates = [main, popout], Visible = [main, popout] }).Status);
    }

    [Fact]
    public void Inclusion_preferences_and_initial_canvas_use_actual_drawable_roles()
    {
        var main = Window(5);
        var popout = Window(1);
        var group = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [main, popout], main);
        var options = DiscordCompositionOptions.Default;
        Assert.Equal((2560, 1080), options.InitialCanvas(group, 0, _ => true, _ => (2280, 1080)));
        Assert.Equal((1920, 1080), options.InitialCanvas(group, 0, owner => owner != main, _ => (2280, 1080)));
        Assert.Equal((2280, 1080), options.InitialCanvas(group, 0, owner => owner == main, _ => (2280, 1080)));
        Assert.Equal((1920, 1080), options.InitialCanvas(group, 0, _ => false, _ => (2280, 1080)));
        Assert.Equal((1920, 1080), (options with { DiscordMaxLayoutAspectRatio = "16:9" })
            .InitialCanvas(group, 0, _ => true, _ => (2280, 1080)));
        Assert.Equal(60, (options with { DiscordMainWindowWidthPercent = 3 }).MainWidth);
        Assert.Equal(85, (options with { DiscordMainWindowWidthPercent = 100 }).MainWidth);
        Assert.Equal("Discord is Minimized", DiscordCompositionOptions.PlaceholderTitle);
        Assert.Null(options.ImagePath);
        var image = options with { DiscordPlaceholderMode = "CustomImage", DiscordPlaceholderImagePath = @"C:\fixture.png" };
        Assert.Equal(@"C:\fixture.png", image.ImagePath);

        var sample = Probe(main, popout) with { MainCandidates = [main] };
        DiscordGroupDecision Select(DiscordCompositionOptions preference) =>
            new DiscordGroupPolicy().Decide(true, DiscordCaptureMode.WhileOpen, true, false, false, ActivityState.Unknown,
                sample, true, _ => true, preference);
        Assert.Equal(new[] { popout }, Select(options with { DiscordIncludeMainWindow = false }).Targets);
        Assert.Null(Select(options with { DiscordIncludeMainWindow = false }).Main);
        Assert.Equal(new[] { main }, Select(options with { DiscordIncludePopouts = false }).Targets);
        Assert.Equal(DiscordGroupStatus.Waiting, Select(options with { DiscordIncludeMainWindow = false, DiscordIncludePopouts = false }).Status);
    }

    [Theory]
    [InlineData(1920, 1080, 0, 1920, 1080)]
    [InlineData(2160, 1080, 0, 2160, 1080)]
    [InlineData(2280, 1080, 0, 2280, 1080)]
    [InlineData(2400, 1080, 0, 2400, 1080)]
    [InlineData(2560, 1080, 0, 2560, 1080)]
    [InlineData(3840, 1080, 0, 2560, 1080)]
    [InlineData(1280, 1080, 0, 1920, 1080)]
    [InlineData(2287, 1081, 0, 2288, 1080)]
    [InlineData(2401, 1081, 720, 1600, 720)]
    [InlineData(3840, 1080, 900, 2128, 900)]
    public void Main_only_canvas_preserves_source_ratio_within_aligned_bounds(
        int sourceWidth, int sourceHeight, int resolution, int width, int height)
    {
        var main = Window(1);
        var group = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [main], main);
        Assert.Equal((width, height), DiscordCompositionOptions.Default.InitialCanvas(group, resolution, _ => true,
            _ => (sourceWidth, sourceHeight)));
    }

    [Theory]
    [InlineData("Chrome_WidgetWin_1", 0x00CF0000, 0, false, true, true, false)]
    [InlineData("Chrome_WidgetWin_1", 0x00CF0000, 0, true, true, false, false)]
    [InlineData("Chrome_WidgetWin_1", 0x00CC0000, 0, false, true, false, false)]
    [InlineData("Chrome_WidgetWin_1", 0x00CF0000, 0x80, false, false, false, false)]
    [InlineData("Chrome_WidgetWin_1", 0x40CF0000, 0, false, false, false, false)]
    [InlineData("Chrome_WidgetWin_1", 0, 0, false, false, false, true)]
    // HTML fullscreen: WS_POPUP | WS_VISIBLE, frame and buttons stripped.
    [InlineData("Chrome_WidgetWin_1", 0x90000000, 0, false, false, false, true)]
    [InlineData("Chrome_WidgetWin_1", 0x90000000, 0x80, false, false, false, false)]
    [InlineData("Chrome_WidgetWin_1", 0x90000000, 0x08000000, false, false, false, false)]
    [InlineData("Other", 0x00CF0000, 0, false, false, false, false)]
    [InlineData("Other", 0x90000000, 0, false, false, false, false)]
    public void Window_classification_uses_chrome_without_titles(string name, long style, long extended,
        bool owned, bool eligible, bool main, bool retainOnly) =>
        Assert.Equal((eligible, main, retainOnly), ActivityProbe.ClassifyWindow(name, style, extended, owned));

    [Fact]
    public void A_known_window_entering_fullscreen_stays_in_the_group_but_a_new_frameless_window_cannot_join()
    {
        var policy = new DiscordGroupPolicy();
        var main = Window(1);
        var popout = Window(2);
        var stranger = Window(3);
        DiscordGroupDecision Select(ProbeResult probe) =>
            policy.Decide(true, DiscordCaptureMode.WhileOpen, true, false, false, ActivityState.Unknown, probe, true, _ => true);

        // Frameless windows never start a group on their own.
        Assert.Equal(DiscordGroupStatus.Waiting, Select(Probe(main) with { RetainOnly = [main] }).Status);
        var group = Select(Probe(main, popout) with { MainCandidates = [main] });
        Assert.Equal(new[] { main, popout }, group.Targets);
        Assert.Equal(main, group.Main);

        // Main enters fullscreen: no longer a main candidate, still the same identity and role.
        var fullscreen = Select(Probe(main, popout, stranger) with { RetainOnly = [main, stranger] });
        Assert.Equal(DiscordGroupStatus.Eligible, fullscreen.Status);
        Assert.Equal(new[] { main, popout }, fullscreen.Targets);
        Assert.Equal(main, fullscreen.Main);

        // Pop-out fullscreen keeps its slot too.
        var popoutFullscreen = Select(Probe(main, popout) with { MainCandidates = [main], RetainOnly = [popout] });
        Assert.Equal(group.Targets, popoutFullscreen.Targets);
        var restored = Select(Probe(main, popout) with { MainCandidates = [main] });
        Assert.Equal(group.Targets, restored.Targets);
        Assert.Equal(main, restored.Main);
    }

    [Fact]
    public void Group_tracks_dynamic_windows_without_reordering_or_requiring_foreground()
    {
        var policy = new DiscordGroupPolicy();
        var a = Window(1); var b = Window(2); var c = Window(3);
        DiscordGroupDecision Decide(ProbeResult p, ActivityState state = ActivityState.LikelyConnected) =>
            policy.Decide(true, DiscordCaptureMode.DuringCalls, true, false, false, state, p, true, _ => true);
        Assert.Equal(new[] { a }, Decide(Probe(a)).Targets);
        Assert.Equal(new[] { a,b }, Decide(Probe(b,a)).Targets);
        Assert.Equal(new[] { a,b,c }, Decide(Probe(c,b,a)).Targets);
        Assert.Equal(new[] { a,c }, Decide(Probe(c,a)).Targets);
        Assert.Equal(new[] { a,c }, Decide(Probe(c,a), ActivityState.Leaving).Targets);
        Assert.Empty(Decide(Probe(a), ActivityState.Idle).Targets);
        Assert.Empty(Decide(Probe(a), ActivityState.Leaving).Targets);
    }

    [Fact]
    public void Deny_by_default_and_fail_closed_for_bad_identity_stale_probe_or_overflow()
    {
        var policy = new DiscordGroupPolicy();
        var a = Window(1);
        DiscordGroupDecision Decide(bool master = true, bool authorized = true, bool game = false,
            bool fresh = true, ProbeResult? probe = null, Func<WindowOwner,bool>? current = null) =>
            policy.Decide(master, DiscordCaptureMode.DuringCalls, authorized, game, false,
                ActivityState.LikelyConnected, probe ?? Probe(a), fresh, current ?? (_ => true));
        Assert.Equal(DiscordGroupStatus.Disabled, Decide(master:false).Status);
        Assert.Equal(DiscordGroupStatus.Disabled, Decide(authorized:false).Status);
        Assert.Equal(DiscordGroupStatus.GamePriority, Decide(game:true).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(fresh:false).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(probe: Probe(a) with { Complete = false }).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(probe: Probe(a) with { Windows = null }).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(current: _ => false).Status);
        Assert.Equal(DiscordGroupStatus.TooManyWindows, Decide(probe: Probe(Enumerable.Range(1, 5).Select(Window).ToArray())).Status);
        Assert.Equal(DiscordGroupStatus.Eligible, Decide().Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(probe: Probe(a with { Started = 43 })).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(probe: Probe(a,a)).Status);
    }

    [Fact]
    public void Popup_close_unknown_probe_keeps_verified_remaining_windows_without_new_permission()
    {
        var policy = new DiscordGroupPolicy();
        var main = Window(1); var closedPopup = Window(2); var survivingPopup = Window(3);
        DiscordGroupDecision Decision(ProbeResult sample) =>
            policy.Decide(true, DiscordCaptureMode.DuringCalls, true, false, false,
                ActivityState.LikelyConnected, sample, true, _ => true);
        var first = Decision(Probe(main,closedPopup,survivingPopup));
        Assert.Equal(DiscordGroupStatus.Eligible, first.Status);
        var transient = Decision(Probe(main,survivingPopup) with { Windows = 3 });
        Assert.Equal(DiscordGroupStatus.Unknown, transient.Status);
        var hold = DiscordGroupPolicy.HoldVerifiedSurvivors(first, transient.Status,
            TimeSpan.FromSeconds(1), owner => owner != closedPopup);
        Assert.Equal(DiscordGroupStatus.Eligible, hold?.Status);
        Assert.Equal(new[] { main,survivingPopup }, hold?.Targets);
        Assert.Equal(new[] { main,survivingPopup },
            Decision(Probe(survivingPopup,main)).Targets); // stable primary across mismatch

        Assert.Null(DiscordGroupPolicy.HoldVerifiedSurvivors(first, transient.Status,
            TimeSpan.FromSeconds(4), _ => true));
        Assert.Null(DiscordGroupPolicy.HoldVerifiedSurvivors(first, DiscordGroupStatus.Disabled,
            TimeSpan.FromSeconds(1), _ => true));
        Assert.Null(DiscordGroupPolicy.HoldVerifiedSurvivors(first, DiscordGroupStatus.GamePriority,
            TimeSpan.FromSeconds(1), _ => true));
        Assert.Null(DiscordGroupPolicy.HoldVerifiedSurvivors(first, DiscordGroupStatus.Waiting,
            TimeSpan.FromSeconds(1), _ => true));
        Assert.Null(DiscordGroupPolicy.HoldVerifiedSurvivors(first, transient.Status,
            TimeSpan.FromSeconds(1), _ => false)); // every previous owner revoked
    }

    [Fact]
    public void Game_priority_relinquishes_to_verified_discord_call_without_a_foreground_requirement()
    {
        var policy = new DiscordGroupPolicy();
        var main = Window(17);
        var observed = Probe(main);
        Assert.Equal(DiscordGroupStatus.GamePriority,
            policy.Decide(true, DiscordCaptureMode.DuringCalls, true, true, false,
                ActivityState.LikelyConnected, observed, true, _ => true).Status);

        // Returning from a game uses fresh Discord call evidence. The policy
        // never asks whether Discord owns the foreground window.
        var resumed = policy.Decide(true, DiscordCaptureMode.DuringCalls, true, false, false,
            ActivityState.LikelyConnected, observed, true, _ => true);
        Assert.Equal(DiscordGroupStatus.Eligible, resumed.Status);
        Assert.Equal(new[] { main }, resumed.Targets);
    }

    [Fact]
    public void Multiple_incomplete_samples_do_not_extend_the_call_without_verified_evidence()
    {
        var activity = new ActivityClassifier();
        ActivityState At(int second,bool complete=true) =>
            activity.Update(new(complete, true, true, TimeSpan.FromSeconds(second)));
        Assert.Equal(ActivityState.Joining, At(0));
        Assert.Equal(ActivityState.LikelyConnected, At(2));
        Assert.Equal(ActivityState.LikelyConnected, At(3,false));
        Assert.Equal(ActivityState.LikelyConnected, At(4,false));
        Assert.Equal(ActivityState.Unknown, At(6,false));
    }

    [Fact]
    public void Explicit_open_and_manual_modes_do_not_depend_on_call_evidence()
    {
        var policy = new DiscordGroupPolicy();
        var a = Window(1);
        DiscordGroupDecision Decide(DiscordCaptureMode mode, bool requested) =>
            policy.Decide(true, mode, true, false, requested, ActivityState.Unknown, Probe(a), true, _ => true);
        Assert.Equal(DiscordGroupStatus.Eligible, Decide(DiscordCaptureMode.WhileOpen, false).Status);
        Assert.Equal(DiscordGroupStatus.Waiting, Decide(DiscordCaptureMode.Manual, false).Status);
        Assert.Equal(DiscordGroupStatus.Eligible, Decide(DiscordCaptureMode.Manual, true).Status);
        Assert.Equal(DiscordGroupStatus.Unknown, Decide(DiscordCaptureMode.DuringCalls, true).Status);
    }

    [Fact]
    public void Classifier_debounces_and_invalidates_stale_observations()
    {
        var c = new ActivityClassifier();
        ActivityState Step(int t, bool same, bool complete = true, bool present = true) =>
            c.Update(new(complete, present, same, TimeSpan.FromSeconds(t)));
        Assert.Equal(ActivityState.Idle, Step(0,false));
        Assert.Equal(ActivityState.Joining, Step(1,true));
        Assert.Equal(ActivityState.Joining, Step(2,true));
        Assert.Equal(ActivityState.LikelyConnected, Step(3,true));
        Assert.Equal(ActivityState.Leaving, Step(4,false));
        Assert.Equal(ActivityState.LikelyConnected, Step(5,true));
        Assert.Equal(ActivityState.Leaving, Step(6,false));
        Assert.Equal(ActivityState.Leaving, Step(8,false));
        Assert.Equal(ActivityState.Idle, Step(10,false));
        Assert.Equal(ActivityState.Joining, Step(11,true));
        Assert.Equal(ActivityState.Joining, Step(15,true));
        Assert.Equal(ActivityState.Joining, Step(16,true,false)); // one incomplete probe retains prior state
        Assert.Equal(ActivityState.Idle, Step(17,false,true,false));
    }

    [Fact]
    public void Delayed_consumption_and_duplicate_reads_cannot_extend_the_probe_lease()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var first = (Probe(Window(1)), clock.GetTimestamp());
        clock.Advance(2);
        evidence.Reconcile(first, DiscordCaptureMode.WhileOpen, false, false, _ => true);
        Assert.Equal(TimeSpan.FromSeconds(1), evidence.Remaining);

        evidence.Reconcile(first, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
        clock.Advance(1);
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
        evidence.Reconcile(first, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Equal(DiscordGroupStatus.Unknown, evidence.Decision.Status);

        var delayed = (Probe(Window(2)), clock.GetTimestamp());
        clock.Advance(4);
        evidence.Reconcile(delayed, DiscordCaptureMode.WhileOpen, false, false, _ => true);
        Assert.Empty(evidence.Decision.Targets);

        var fresh = (Probe(Window(2)), clock.GetTimestamp());
        evidence.Reconcile(fresh, DiscordCaptureMode.WhileOpen, false, false, _ => true);
        Assert.Equal(new[] { Window(2) }, evidence.Decision.Targets);
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
    }

    [Fact]
    public void Stalled_and_incomplete_probes_can_only_keep_survivors_until_the_original_deadline()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var survivor = Window(1);
        var closed = Window(2);
        var newWindow = Window(3);
        evidence.Reconcile((Probe(survivor, closed), clock.GetTimestamp()),
            DiscordCaptureMode.WhileOpen, false, false, _ => true);
        long? original = evidence.VerifiedAt;

        clock.Advance(1);
        var incomplete = (Probe(survivor, newWindow) with { Windows = null }, clock.GetTimestamp());
        evidence.Reconcile(incomplete, DiscordCaptureMode.WhileOpen, false, true, owner => owner != closed);
        Assert.Equal(new[] { survivor }, evidence.Decision.Targets);
        Assert.Equal(original, evidence.VerifiedAt);

        clock.Advance(1);
        evidence.Reconcile(null, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Equal(new[] { survivor }, evidence.Decision.Targets);
        Assert.Equal(original, evidence.VerifiedAt);
        clock.Advance(1);
        evidence.Reconcile(null, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Empty(evidence.Decision.Targets);
        Assert.Null(evidence.VerifiedAt);
    }

    [Fact]
    public void Closed_last_window_during_verified_session_keeps_placeholder_until_expiry()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var initial = Probe(Window(1));
        evidence.Reconcile((initial, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen,
            false, false, _ => true);
        Assert.Single(evidence.Decision.Targets);

        clock.Advance(1);
        var closed = Probe();
        evidence.Reconcile((closed, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen,
            false, true, _ => false);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.True(evidence.Decision.PlaceholderOnly);
        Assert.Empty(evidence.Decision.Targets);
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));

        clock.Advance(1);
        evidence.Reconcile((closed, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen,
            false, true, _ => false);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.True(evidence.Decision.PlaceholderOnly);

        // An unrelated frameless window neither joins nor ends the placeholder.
        clock.Advance(1);
        var stranger = Window(9);
        evidence.Reconcile((Probe(stranger) with { RetainOnly = [stranger] }, clock.GetTimestamp()),
            DiscordCaptureMode.WhileOpen, false, true, owner => owner == stranger);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.True(evidence.Decision.PlaceholderOnly);
        Assert.Empty(evidence.Decision.Targets);

        clock.Advance(4);
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));
        evidence.Reconcile(null, DiscordCaptureMode.WhileOpen, false, true, _ => false);
        Assert.NotEqual(DiscordGroupStatus.Eligible, evidence.Decision.Status);
    }

    [Fact]
    public void Closed_last_window_keeps_verified_call_only_while_call_evidence_remains()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var current = Probe(Window(1));
        evidence.Reconcile((current, clock.GetTimestamp()), DiscordCaptureMode.DuringCalls,
            false, false, _ => true);
        clock.Advance(2);
        evidence.Reconcile((current, clock.GetTimestamp()), DiscordCaptureMode.DuringCalls,
            false, false, _ => true);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);

        clock.Advance(1);
        var closed = Probe();
        evidence.Reconcile((closed, clock.GetTimestamp()), DiscordCaptureMode.DuringCalls,
            false, true, _ => false);
        Assert.True(evidence.Decision.PlaceholderOnly);
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));

        clock.Advance(1);
        evidence.Reconcile((closed with { MatchingOwners = 0 }, clock.GetTimestamp()),
            DiscordCaptureMode.DuringCalls, false, true, _ => false);
        Assert.True(evidence.Decision.PlaceholderOnly); // Leaving debounce.
        clock.Advance(4);
        evidence.Reconcile((closed with { MatchingOwners = 0 }, clock.GetTimestamp()),
            DiscordCaptureMode.DuringCalls, false, true, _ => false);
        Assert.NotEqual(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));
    }

    [Fact]
    public void Closed_window_never_starts_a_new_placeholder_capture()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        evidence.Reconcile((Probe(), clock.GetTimestamp()), DiscordCaptureMode.WhileOpen,
            false, false, _ => false);
        Assert.NotEqual(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));
    }

    [Fact]
    public void Changed_selection_revokes_before_a_fresh_probe_and_cannot_add_back_sources()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var main = Window(1);
        var popout = Window(2);
        var sample = Probe(main, popout) with { MainCandidates = [main] };
        evidence.Reconcile((sample, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen, false, false, _ => true);
        var settings = new AppSettings { DiscordIncludeMainWindow = false };
        var options = DiscordCompositionOptions.FromSettings(settings);
        evidence.Reconcile(null, DiscordCaptureMode.WhileOpen, false, true, _ => true, options);
        Assert.Equal(new[] { popout }, evidence.Decision.Targets);
        Assert.Null(evidence.Decision.Main);

        evidence.Reconcile(null, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Equal(new[] { popout }, evidence.Decision.Targets);
        clock.Advance(1);
        evidence.Reconcile((sample, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Equal(new[] { main, popout }, evidence.Decision.Targets);

        clock.Advance(1);
        var incomplete = sample with { Windows = null };
        evidence.Reconcile((incomplete, clock.GetTimestamp()), DiscordCaptureMode.WhileOpen, false, true, _ => true, options);
        Assert.Equal(new[] { popout }, evidence.Decision.Targets);
        Assert.Null(evidence.Decision.Main);
    }

    [Fact]
    public void Failed_window_enumeration_cannot_advance_call_join_or_leave()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var sample = Probe(Window(1));
        void Observe(ProbeResult result, bool capturing = false) =>
            evidence.Reconcile((result, clock.GetTimestamp()), DiscordCaptureMode.DuringCalls,
                false, capturing, _ => true);

        Observe(sample);
        Assert.Equal(ActivityState.Joining, evidence.Activity);
        clock.Advance(2);
        Observe(sample with { Windows = null });
        Assert.Equal(ActivityState.Joining, evidence.Activity);
        Assert.Empty(evidence.Decision.Targets);
        clock.Advance(1);
        Observe(sample);
        Assert.Equal(ActivityState.LikelyConnected, evidence.Activity);
        Assert.Equal(new[] { Window(1) }, evidence.Decision.Targets);

        var quiet = sample with { MatchingOwners = 0 };
        clock.Advance(1);
        Observe(quiet with { Windows = null }, true);
        Assert.Equal(ActivityState.LikelyConnected, evidence.Activity);
        clock.Advance(1);
        Observe(quiet, true);
        Assert.Equal(ActivityState.Leaving, evidence.Activity);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        clock.Advance(2);
        Observe(quiet, true);
        clock.Advance(2);
        Observe(quiet with { Windows = null }, true);
        Assert.Equal(ActivityState.Leaving, evidence.Activity);
        clock.Advance(1);
        Observe(quiet, true);
        Assert.Equal(ActivityState.Idle, evidence.Activity);
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Restart_or_priority_preemption_discards_in_flight_evidence(bool manual)
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var mode = manual ? DiscordCaptureMode.Manual : DiscordCaptureMode.WhileOpen;
        var sample = Probe(Window(1)) with { MatchingOwners = 0 };
        evidence.Reconcile((sample, clock.GetTimestamp()), mode, manual, false, _ => true);
        var previous = evidence.SaveGrant;
        Assert.True(evidence.MaySave(previous, _ => true, () => false));
        clock.Advance(1);
        var pending = (sample, clock.GetTimestamp());
        evidence.Reset(pending.Item2);

        evidence.Reconcile(pending, mode, manual, false, _ => true);
        Assert.Equal(DiscordGroupStatus.Unknown, evidence.Decision.Status);
        Assert.False(evidence.MaySave(previous, _ => true, () => false));

        clock.Advance(1);
        evidence.Reconcile((sample, clock.GetTimestamp()), mode, manual, false, _ => true);
        Assert.Equal(DiscordGroupStatus.Eligible, evidence.Decision.Status);
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
    }

    [Fact]
    public void Continuous_probe_renewals_keep_a_save_grant_until_revocation()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var sample = Probe(Window(1));
        void Observe() => evidence.Reconcile((sample, clock.GetTimestamp()),
            DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Observe();
        long? grant = evidence.SaveGrant;
        clock.Advance(2);
        Observe();
        clock.Advance(2);
        Observe();
        Assert.True(evidence.MaySave(grant, _ => true, () => false));
        Assert.False(evidence.MaySave(grant, _ => true, () => true));

        evidence.Revoke();
        clock.Advance(1);
        Observe();
        Assert.False(evidence.MaySave(grant, _ => true, () => false));
        Assert.True(evidence.MaySave(evidence.SaveGrant, _ => true, () => false));
    }

    [Fact]
    public void Expiry_during_save_blocks_each_publication_attempt_even_after_renewal()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var sample = Probe(Window(1));
        void Observe() => evidence.Reconcile((sample, clock.GetTimestamp()),
            DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Observe();
        long? saveEvidence = evidence.SaveGrant;
        bool MayPublish() => evidence.MaySave(saveEvidence, _ => true, () => false);
        Assert.True(MayPublish());

        using var fixture = new PublicationFiles();
        var directory = fixture.Directory;
        string existing = Path.Combine(directory, "Clip.mkv");
        string staged = QuickClip.Gallery.ClipNaming.ReserveStagingPath(directory, ".mkv");
        File.WriteAllText(staged, "new");
        clock.Advance(2);
        int attempts = 0;
        Assert.Throws<IOException>(() => QuickClip.Gallery.ClipNaming.Publish(staged, directory, "Clip", ".mkv", () =>
        {
            if (++attempts == 1) File.WriteAllText(existing, "existing");
            else if (attempts == 2)
            {
                clock.Advance(1);
                Observe();
            }
            return MayPublish();
        }));
        Assert.Equal(2, attempts);
        Assert.Equal("new", File.ReadAllText(staged));
        Assert.Equal("existing", File.ReadAllText(existing));
        Assert.False(File.Exists(Path.Combine(directory, "Clip (2).mkv")));

        saveEvidence = evidence.SaveGrant;
        string path = QuickClip.Gallery.ClipNaming.Publish(staged, directory, "Clip", ".mkv", MayPublish);
        Assert.Equal("Clip (2).mkv", Path.GetFileName(path));
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public void A_popout_closing_between_probes_keeps_the_save_while_one_exact_window_remains()
    {
        var clock = new ProbeClock();
        var evidence = new DiscordEvidence(clock);
        var sample = (Probe(Window(1), Window(2)), clock.GetTimestamp());
        evidence.Reconcile(sample, DiscordCaptureMode.WhileOpen, false, false, _ => true);
        evidence.Reconcile(sample, DiscordCaptureMode.WhileOpen, false, true, _ => true);
        Assert.Equal(2, evidence.Decision.Targets.Count);
        Assert.True(evidence.MaySave(evidence.SaveGrant, owner => owner == Window(1), () => false));
        Assert.False(evidence.MaySave(evidence.SaveGrant, _ => false, () => false));
        Assert.False(evidence.MaySave(evidence.SaveGrant, owner => owner == Window(1), () => true));
        clock.Advance(3);
        Assert.False(evidence.MaySave(evidence.SaveGrant, owner => owner == Window(1), () => false));
    }

    [Theory]
    [InlineData(false, 2000)]
    [InlineData(true, 1000)]
    public void Discord_sessions_poll_faster_than_idle_watch(bool discordActive, int expected) =>
        Assert.Equal(expected, Recorder.PollPeriodMs(discordActive));

    private sealed class ProbeClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(int seconds) => _timestamp += seconds * TimestampFrequency;
    }

    private sealed class PublicationFiles : IDisposable
    {
        internal string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("qc-discord-save-").FullName;
        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
