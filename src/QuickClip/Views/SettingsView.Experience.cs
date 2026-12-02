using System.IO;
using System.Windows;
using System.Windows.Controls;
using QuickClip.Gallery;
using QuickClip.Recording;
using QuickClip.Shell;

namespace QuickClip.Views;

public partial class SettingsView
{
    private bool _guideActive, _finishingGuide;
    private bool? _qualityChoicesBasic;
    private bool? _basicRecordingDetailsOpen;
    private int _guideAttempt;
    private bool IsBasicExperience => AppProfile.IsPersonal && (_guideActive || AppSettings.Current.BasicSettings);
    private int GuideStep => Math.Clamp(AppSettings.Current.GuidedSetupStep ?? 0, 0, 8);

    private static readonly (string Title, string Hint)[] GuideSteps =
    [
        ("Welcome to QuickClip", "Play. Press Save Clip. Keep the last few minutes."),
        ("Save location", "Choose where new clips go."),
        ("Save shortcut", "Pick a shortcut. You can also save from the app."),
        ("Audio", "Choose what to hear. Test your microphone."),
        ("Recording picture & smoothness", "Choose how smooth and detailed your clips look. Bigger files do not automatically mean smoother footage."),
        ("Sources", "Set up optional apps like Discord, and review the games QuickClip can detect."),
        ("Display permissions", "Allowed displays can capture everything visible, including messages. Only allow displays you want recorded."),
        ("Clip feedback", "Pick a sound and notification. Try the preview."),
        ("You're ready", "Review your choices, then you're good to go.")
    ];

    internal void BeginGuidedSetup()
    {
        if (!AppProfile.IsPersonal || _guideActive) return;
        var settings = AppSettings.Current;
        var previous = settings.GuidedSetupStep;
        settings.GuidedSetupStep ??= 0;
        if (!settings.TrySave())
        {
            settings.GuidedSetupStep = previous;
            ModalDialog.Show(Window.GetWindow(this), "Could not save the setup starting point. Check that QuickClip can save settings and try again.", "Guided setup");
            return;
        }
        _guideActive = true;
        GuideError.Text = "";
        ShowGuideStep();
    }

    private void SettingsMode_Click(object sender, RoutedEventArgs e)
    {
        if (_guideActive || _loading || !AppProfile.IsPersonal) return;
        var settings = AppSettings.Current;
        bool before = settings.BasicSettings;
        settings.BasicSettings = !before;
        if (!settings.TrySave())
        {
            settings.BasicSettings = before;
            ModalDialog.Show(Window.GetWindow(this), "Could not save the settings view preference.", "Settings");
            return;
        }
        UpdateSettingsExperience();
    }

    private void SetupGuide_Click(object sender, RoutedEventArgs e) => BeginGuidedSetup();

    private void UpdateSettingsExperience()
    {
        if (!AppProfile.IsPersonal || ExperienceHeader == null) return;
        ExperienceHeader.Visibility = Visibility.Visible;
        bool basic = IsBasicExperience;
        ModeLabel.Text = _guideActive ? "Guided setup" : basic ? "Basic settings" : "Advanced settings";
        ModeButton.Content = basic ? "Advanced settings" : "Basic settings";
        ModeButton.IsEnabled = !_guideActive && !_loading;
        ModeButton.Visibility = _guideActive ? Visibility.Collapsed : Visibility.Visible;
        SetupGuideButton.Visibility = _guideActive ? Visibility.Collapsed : Visibility.Visible;
        SetupGuideButton.Content = AppSettings.Current.GuidedSetupStep.HasValue ? "Resume setup" : "Guided setup";
        SettingsSidebar.IsEnabled = !_guideActive;
        SectionsColumn.Width = _guideActive ? new GridLength(0) : new GridLength(176);
        GuideBanner.Visibility = _guideActive ? Visibility.Visible : Visibility.Collapsed;
        SharingSection.Visibility = Visibility.Visible;
        DiagnosticsSection.Visibility = basic ? Visibility.Collapsed : Visibility.Visible;
        if (basic && DiagnosticsSection.IsChecked == true)
            RecordingSection.IsChecked = true;
        ApplyExperienceContent();
        if (_guideActive) UpdateGuideHeader();
    }

    private void ApplyExperienceContent()
    {
        if (!AppProfile.IsPersonal || CaptureAreaAdvanced == null) return;
        bool basic = IsBasicExperience;
        RecordingIntro.Text = basic
            ? "Keep recent footage from permitted sources. Use Save Clip or your shortcut to save it."
            : "QuickClip keeps the last few minutes of your screen in memory; press the hotkey to save them as a clip. Nothing is written to disk until you do.";
        RefreshQualityPresentation(basic);
        var advanced = basic ? Visibility.Collapsed : Visibility.Visible;
        foreach (FrameworkElement element in new FrameworkElement[] { CustomSizeAdvanced,
            CropPreviewAdvanced, EncoderTuningAdvanced,
            BitrateText, RamText })
            element.Visibility = advanced;
        SplitMusicCheck.Visibility = MusicText.Visibility = !basic && AudioRouting.SeparateTracks ? Visibility.Visible : Visibility.Collapsed;
        GamesPage.UseBasicPresentation(basic);
        CaptureAreaAdvanced.Visibility = Visibility.Visible;
        CaptureAreaColumn.Width = new GridLength(1, GridUnitType.Star);
        CaptureAreaGap.Width = new GridLength(12);
        BasicQualityHint.Visibility = BasicAudioHint.Visibility = BasicNotificationPreview.Visibility =
            basic ? Visibility.Visible : Visibility.Collapsed;
        QualityTradeoffHint.Visibility = basic ? Visibility.Visible : Visibility.Collapsed;
        QualityRateColumn.Width = basic ? new GridLength(0) : new GridLength(150);
        SoundOutputPanel.Visibility = basic ? Visibility.Collapsed : Visibility.Visible;
        FeedbackVisualGuide.Visibility = _guideActive && GuideStep == 7 ? Visibility.Visible : Visibility.Collapsed;
        var settings = AppSettings.Current;
        var preferred = settings.RecordEncoder.Length == 0 ? RecordingPresets.DefaultEncoder(_encoders)?.Id : settings.RecordEncoder;
        BasicQualityHint.Text = _loading ? "Checking recording hardware…" :
            preferred != null && _encoders.Contains(preferred)
                ? "Recording hardware is ready."
                : "Recording hardware not confirmed. Check encoder settings.";
        UpdateBasicAudio();
        UpdateEstimates();
        for (int i = 0; i < HotkeyRows.Children.Count && i < _hotkeyRows.Count; i++)
            HotkeyRows.Children[i].Visibility = Visibility.Visible;
        if (basic) MicTracksRow.Visibility = Visibility.Collapsed;
        else UpdateMicControls();
        // Honor existing notification channel/appearance state without writing a setting or restarting capture.
        bool image = ClipNotificationsCheck.IsChecked == true && ImageOnlyCheck.IsChecked == true;
        bool banners = ClipNotificationsCheck.IsChecked == true && ClipNotificationModeCombo.SelectedItem is Choice
            { Value: ClipNotificationMode.Overlay or ClipNotificationMode.Both };
        ImageAppearancePanel.Visibility = !basic && image ? Visibility.Visible : Visibility.Collapsed;
        BannerAppearancePanel.Visibility = !basic && banners ? Visibility.Visible : Visibility.Collapsed;
        OverlayDetailsPanel.Visibility = !basic && banners && ClipSavedNotice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        int step = GuideStep;
        var visible = Visibility.Visible;
        var hidden = Visibility.Collapsed;
        RecordingCheck.Visibility = _guideActive ? hidden : visible;
        RecordingSourceLabel.Visibility = SourceCombo.Visibility = hidden;
        ManualDisplayHint.Visibility = _guideActive ? hidden : visible;
        GuideManualCaptureHint.Visibility = _guideActive && step == 6 ? visible : hidden;
        CapturePermissionCard.Visibility = !_guideActive || step == 6 ? visible : hidden;
        VisualDisplayPanel.Visibility = visible;
        LegacyDisplayControls.Visibility = hidden;
        if (!_guideActive || step == 6) RenderDisplayCards();
        ReplayOverlapPanel.Visibility = _guideActive ? hidden : visible;
        RecordingQualityControls.Visibility = !_guideActive || step == 4 ? visible : hidden;
        SetupQualityPresets.Visibility = !_guideActive || step == 4 ? visible : hidden;
        RefreshGameProfiles((GameProfileCombo.SelectedItem as QuickClip.Discovery.RecordingProfileRow)?.GameId);
        RefreshQualityPresentation(basic); // Profile refresh may restore Advanced field labels.
        UpdateSetupPresetStatus();
        GeneralPreferences.Visibility = _guideActive ? hidden : visible;
        ManualDesktopButton.Visibility = _guideActive ? hidden : visible;
        if (_guideActive)
        {
            UpdatesCard.Visibility = hidden;
            if (step is 0 or 8) GeneralPage.Visibility = GamesPage.Visibility = hidden;
        }
    }

    private void RefreshQualityPresentation(bool basic)
    {
        QualityLabel.Text = basic ? "Picture detail & file size" : "Quality";
        FpsLabel.Text = basic ? "Recording smoothness" : "Frame rate";
        ResolutionLabel.Text = basic ? "Picture size" : "Output resolution";
        FpsTradeoffHint.Visibility = basic ? Visibility.Visible : Visibility.Collapsed;
        if (_qualityChoicesBasic == basic) return;

        // Switching Basic/Advanced only changes presentation. Preserve any per-game
        // override and avoid a SelectionChanged recorder restart or settings write.
        var selected = basic ? AppSettings.Current.RecordQuality :
            (QualityCombo.SelectedItem as Choice)?.Value is RecordingQuality current ? current : EditingVideo().Quality;
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            IEnumerable<RecordingQuality> values = Enum.GetValues<RecordingQuality>();
            if (!basic) values = values.Reverse(); // Preserve existing Advanced order.
            QualityCombo.ItemsSource = values
                .Select(q => new Choice(basic ? RecordingPresets.BasicDetailLabel(q) : RecordingPresets.Label(q), q))
                .ToList();
            Select(QualityCombo, selected);
            _qualityChoicesBasic = basic;
        }
        finally { _loading = wasLoading; }
    }

    private void UpdateBasicAudio()
    {
        if (!AppProfile.IsPersonal || BasicAudioHint == null || LegacyAudioPanel == null) return;
        bool basic = IsBasicExperience;
        AudioHint.Visibility = Visibility.Collapsed;
        EndpointDetailHint.Visibility = basic ? Visibility.Collapsed : Visibility.Visible;
        EndpointModeCheck.Content = "Choose individual audio sources";
        var settings = AppSettings.Current;
        BasicAudioHint.Text = "";
        if (!settings.UseAudioEndpoints && !_loading && settings.RecordMic && settings.MicDeviceIds.Any(id => id.Length == 0
                ? !_mics.Any(mic => mic.IsDefault != 0)
                : !_mics.Any(mic => string.Equals(mic.Id, id, StringComparison.OrdinalIgnoreCase))))
            BasicAudioHint.Text = "A selected microphone is missing. Connect it or choose another microphone below.";
        BasicAudioHint.Visibility = BasicAudioHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowGuideStep()
    {
        if (!_guideActive) return;
        // Guided game discovery uses the Games section beneath Apps in Sources.
        RadioButton section = GuideStep switch
        {
            1 => LibrarySection, 2 => HotkeysSection, 3 => AudioSection,
            5 => GamesSection, 7 => NotificationsSection, _ => RecordingSection,
        };
        section.IsChecked = true;
        ApplySettingsSection(section);
        UpdateSettingsExperience();
        if (IsVisible && !_loading) GuideNext.Focus();
    }

    private void UpdateGuideHeader()
    {
        int step = GuideStep;
        GuideProgressLabel.Text = $"Step {step + 1} of {GuideSteps.Length}";
        GuideProgress.Value = step + 1;
        GuideTitle.Text = GuideSteps[step].Title;
        GuideHint.Text = GuideSteps[step].Hint;
        GuideIntroFlow.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        GuideSummaryViewport.Visibility = step == 8 ? Visibility.Visible : Visibility.Collapsed;
        GuideSummaryViewport.ItemsSource = step == 8 ? SetupSummary() : null;
        GuideBack.IsEnabled = step > 0 && !_loading && !_finishingGuide;
        GuideNext.IsEnabled = !_loading && !_finishingGuide;
        GuideCancel.IsEnabled = !_finishingGuide;
        GuideNext.Content = step == 8 ? "Let's go!" : step == 0 ? "Get started" : "Continue";
        GuideCompletionNotice.Visibility = step == 8 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static bool HasAuthorizedDisplay(AppSettings settings, IEnumerable<MonitorInfo> monitors) =>
        monitors.Any(monitor => monitor.CaptureIdentity is { } id && CaptureSourcePolicy.AllowsRecordingDisplay(settings, id));

    private sealed record GuideReviewItem(string Label, string Value);

    private GuideReviewItem[] SetupSummary()
    {
        var settings = AppSettings.Current;
        var shortcut = RecordingHotkeys.Read(settings, RecordingCommand.SaveClip);
        var micCount = settings.UseAudioEndpoints
            ? EndpointAudio.Plan(settings)?.Count(track => track.Flow == EndpointFlow.Microphone) ?? 0
            : settings.RecordMic ? settings.MicDeviceIds.Count : 0;
        string resolution = settings.RecordResolution == 0 ? "Match display" : $"{settings.RecordResolution}p";
        string hotkey = shortcut.IsEmpty ? "Not assigned (save from the app)" :
            $"{shortcut} · {(App.Host?.HotkeyActive == true ? "registered" : "registration not confirmed")}";
        string display = HasAuthorizedDisplay(settings, _monitors) ? "At least one display allowed at the last check" :
            "No permitted connected display. Go back to display permissions to enable recording.";
        string encoder = (settings.RecordEncoder.Length == 0 ? RecordingPresets.DefaultEncoder(_encoders)?.Id :
            settings.RecordEncoder) is { } id && _encoders.Contains(id) ? "Recording hardware ready" : "Recording hardware needs checking";
        return
        [
            new("Save location", settings.ClipsFolder),
            new("Clip length", RecordingPresets.DurationLabel(settings.BufferSeconds)),
            new("Video", $"{resolution} · {settings.RecordFps} FPS · {RecordingPresets.Label(settings.RecordQuality)}"),
            new("Save shortcut", hotkey),
            new("Audio", $"{micCount} microphone(s) selected"),
            new("Games", GamesPage.BasicReadiness),
            new("Displays", display),
            new("Hardware", encoder),
            new("Recording", settings.RecordingEnabled ? "On" : "Off"),
            new("Your first clip", "Play a game that QuickClip can record, then press your save shortcut or use Save Clip in the app."),
        ];
    }

    private sealed record SetupVideoPreset(string Name, int Resolution, int Fps, RecordingQuality Quality, CaptureEngine.NvencSpeed Speed);
    private static readonly SetupVideoPreset[] SetupPresets =
    [
        // Smaller capture still targets smooth footage on hardware encoders.
        new("Performance", 720, 60, RecordingQuality.Medium, CaptureEngine.NvencSpeed.FastestP2),
        new("Balanced", 1080, 60, RecordingQuality.High, CaptureEngine.NvencSpeed.FastestP2),
        // Native pixel dimensions preserve detail; not an excessive bitrate tier.
        new("Quality", 0, 60, RecordingQuality.High, CaptureEngine.NvencSpeed.FastestP2),
    ];

    internal static string SuggestedPresetName(string? encoderId, IReadOnlySet<string> available) =>
        !string.IsNullOrWhiteSpace(encoderId) && available.Contains(encoderId) &&
        !encoderId.EndsWith("_mf", StringComparison.Ordinal) ? "Balanced" : "Performance";

    private SetupVideoPreset ResolveSetupPreset(string name, string? preferred) =>
        name == "Performance" && SuggestedPresetName(preferred, _encoders) == "Performance"
            ? new("Performance", 720, 30, RecordingQuality.Medium, CaptureEngine.NvencSpeed.FastestP2)
            : SetupPresets.First(p => p.Name == name);

    private void BasicRecordingDetails_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBasicExperience || (_guideActive && GuideStep != 4)) return;
        _basicRecordingDetailsOpen = RecordingDetailsPanel.Visibility != Visibility.Visible;
        UpdateBasicRecordingDetails(custom: false);
    }

    private void UpdateBasicRecordingDetails(bool custom)
    {
        bool basic = IsBasicExperience;
        bool open = !basic || (_basicRecordingDetailsOpen ?? custom);
        BasicRecordingDetailsButton.Visibility = basic ? Visibility.Visible : Visibility.Collapsed;
        BasicRecordingDetailsButton.Content = open ? "Hide custom settings" : "Show custom settings";
        RecordingDetailsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static int RecordingPresetColumns(double width) => width >= 540 ? 3 : 1;

    private void RecordingPresetTiles_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.UniformGrid grid && e.WidthChanged)
        {
            int columns = RecordingPresetColumns(e.NewSize.Width);
            if (grid.Columns != columns) grid.Columns = columns;
        }
    }

    private static string PresetDetail(SetupVideoPreset preset) =>
        $"{(preset.Resolution == 0 ? "Source size" : $"Up to {preset.Resolution}p short side")} · {preset.Fps} FPS target · {RecordingPresets.BasicDetailLabel(preset.Quality)}";

    private void UpdateSetupPresetStatus()
    {
        if (SetupPresetStatus == null || SetupPresetRecommendation == null || (_guideActive && GuideStep != 4)) return;
        var settings = AppSettings.Current;
        string? preferred = settings.RecordEncoder.Length == 0 ? RecordingPresets.DefaultEncoder(_encoders)?.Id : settings.RecordEncoder;
        bool ready = preferred != null && _encoders.Contains(preferred);
        string suggested = SuggestedPresetName(preferred, _encoders);
        SetupPresetRecommendation.Text = _loading ? "Checking recording hardware…" : !ready
            ? "Recording hardware not confirmed. Check encoder settings before recording."
            : $"Suggested for your PC: {suggested}. Based on available recording hardware, not game FPS testing.";
        var active = SetupPresets.FirstOrDefault(p =>
        {
            var resolved = ResolveSetupPreset(p.Name, preferred);
            return resolved.Resolution == settings.RecordResolution && resolved.Fps == settings.RecordFps &&
                resolved.Quality == settings.RecordQuality && (preferred?.EndsWith("_nvenc", StringComparison.Ordinal) == true
                    ? resolved.Speed == settings.NvencPreset : true);
        });
        SetupPresetStatus.Text = active == null ? "Selected: Custom" : "Selected: " + active.Name;
        AutoRecordingPresetButton.IsEnabled = ready && !_loading && !_finishingGuide;
        foreach (var (button, detail, name) in new[]
        {
            (PresetPerformanceButton, PerformancePresetDetail, "Performance"),
            (PresetBalancedButton, BalancedPresetDetail, "Balanced"),
            (PresetQualityButton, QualityPresetDetail, "Quality")
        })
        {
            bool selected = active?.Name == name;
            detail.Text = PresetDetail(ResolveSetupPreset(name, preferred));
            System.Windows.Automation.AutomationProperties.SetName(button,
                $"{name}: {detail.Text}{(selected ? ". Selected" : "")}");
            button.BorderThickness = selected ? new Thickness(2) : new Thickness(1);
            if (selected) button.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            else button.ClearValue(Control.BorderBrushProperty);
        }
        UpdateBasicRecordingDetails(active == null);
    }

    private void SetupPreset_Click(object sender, RoutedEventArgs e)
    {
        if ((_guideActive && GuideStep != 4) || _loading || _finishingGuide ||
            sender is not Button { Tag: string name } || (name != "Auto" && SetupPresets.All(p => p.Name != name))) return;
        string? preferred = AppSettings.Current.RecordEncoder.Length == 0
            ? RecordingPresets.DefaultEncoder(_encoders)?.Id : AppSettings.Current.RecordEncoder;
        if (name == "Auto")
        {
            if (preferred == null || !_encoders.Contains(preferred))
            {
                GuideError.Text = "Recording hardware is not ready. Check your encoder before choosing a preset.";
                return;
            }
            name = SuggestedPresetName(preferred, _encoders);
        }
        var preset = ResolveSetupPreset(name, preferred);
        var settings = AppSettings.Current;
        var previous = (settings.RecordResolution, settings.RecordFps, settings.RecordQuality, settings.NvencPreset);
        (settings.RecordResolution, settings.RecordFps, settings.RecordQuality, settings.NvencPreset) =
            (preset.Resolution, preset.Fps, preset.Quality, preset.Speed);
        if (!settings.TrySave())
        {
            (settings.RecordResolution, settings.RecordFps, settings.RecordQuality, settings.NvencPreset) = previous;
            GuideError.Text = SetupPresetStatus.Text = "Could not save recording preset.";
            return;
        }
        GuideError.Text = "";
        if (IsBasicExperience) _basicRecordingDetailsOpen = false;
        Refresh();
        ScheduleRecorderRestart();
    }

    private void MoveGuide(int next)
    {
        if (_loading || _finishingGuide) return;
        var settings = AppSettings.Current;
        int? previous = settings.GuidedSetupStep;
        settings.GuidedSetupStep = Math.Clamp(next, 0, 8);
        if (!settings.TrySave())
        {
            settings.GuidedSetupStep = previous;
            GuideError.Text = "Could not save setup progress.";
            return;
        }
        GuideError.Text = "";
        ShowGuideStep();
    }

    private void GuideBack_Click(object sender, RoutedEventArgs e) => MoveGuide(GuideStep - 1);
    private void GuideNext_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _finishingGuide) return;
        if (GuideStep == 8) GuideEnable_Click(sender, e);
        else MoveGuide(GuideStep + 1);
    }

    private void GuideCancel_Click(object sender, RoutedEventArgs e)
    {
        // Closing setup is not completion: preserve the saved step and do not touch the master.
        if (!_finishingGuide) ExitGuide();
    }

    private async void GuideEnable_Click(object sender, RoutedEventArgs e)
    {
        if (!_guideActive || _loading || _finishingGuide || GuideStep != 8) return;
        var settings = AppSettings.Current;
        string folder = settings.ClipsFolder;
        bool wasEnabled = settings.RecordingEnabled;
        bool completed = false;
        _finishingGuide = true;
        int attempt = ++_guideAttempt;
        GuideError.Text = "";
        UpdateGuideHeader();
        try
        {
            var (error, connected) = await Task.Run(() => (CheckDestination(folder), Monitors.List()));
            if (!CanFinishGuide(_guideActive && IsVisible, _guideAttempt, attempt)) return;
            if (error != null || !string.Equals(folder, settings.ClipsFolder, StringComparison.OrdinalIgnoreCase))
            {
                GuideError.Text = error ?? "The clips folder changed; review setup and try again.";
                return;
            }
            if (ValidateDisplaySetup(settings, connected) is { } displayError)
            {
                GuideError.Text = displayError;
                return;
            }
            string? encoder = settings.RecordEncoder.Length == 0
                ? RecordingPresets.DefaultEncoder(_encoders)?.Id : settings.RecordEncoder;
            if (!CaptureEngine.IsAvailable || encoder == null || !_encoders.Contains(encoder))
            {
                GuideError.Text = "No recording encoder is ready. Check the video quality step before continuing.";
                return;
            }

            // Apply master state first. Mark the wizard complete only after recording
            // accepted the configuration; never persist a successful guide on failure.
            if (!wasEnabled && !await Recorder.Instance.ChangeRecordingEnabledAsync(true))
            {
                GuideError.Text = "Could not save the recording setting. Check that QuickClip can save settings.";
                return;
            }
            if (wasEnabled) await Recorder.Instance.ApplySettingsAsync();
            if (!CanFinishGuide(_guideActive && IsVisible, _guideAttempt, attempt)) return;
            if (Recorder.Instance.State.Error is { Length: > 0 } captureError)
            {
                GuideError.Text = "Recording could not start: " + captureError;
                return;
            }
            if (!SaveGuideCompletion(settings, s => s.TrySave()))
            {
                GuideError.Text = "Could not save completion. Recording will remain at its previous setting.";
                return;
            }
            completed = true;
            ExitGuide();
            OnRecorderState(Recorder.Instance.State);
        }
        catch (Exception ex)
        {
            Log.Essential(DiagnosticCategory.Settings, "Completing guided setup failed", ex);
            if (_guideActive) GuideError.Text = "Could not apply recording settings. Review setup and try again.";
        }
        finally
        {
            if (!completed && !wasEnabled && settings.RecordingEnabled)
            {
                try
                {
                    if (!await Recorder.Instance.ChangeRecordingEnabledAsync(false))
                    {
                        // Save failure must not leave an active recorder on after a failed wizard.
                        settings.RecordingEnabled = false;
                        await Recorder.Instance.StopAsync();
                        if (_guideActive)
                            GuideError.Text = "Recording was stopped, but QuickClip could not save the off state. Check settings file access.";
                    }
                }
                catch (Exception ex)
                {
                    Log.Essential(DiagnosticCategory.Settings, "Rolling back guided setup recording failed", ex);
                    if (_guideActive) GuideError.Text = "Could not restore recording to off. Turn it off in Recording settings.";
                }
            }
            if (attempt == _guideAttempt)
            {
                _finishingGuide = false;
                if (_guideActive) UpdateGuideHeader();
            }
        }
    }

    internal static string? ValidateDisplaySetup(AppSettings settings, IReadOnlyList<MonitorInfo> monitors)
    {
        if (!HasAuthorizedDisplay(settings, monitors))
            return "No permitted display is connected. Go back and allow your gaming display.";
        var selected = CaptureSourcePolicy.StoredManualTarget(settings, monitors);
        if (!string.IsNullOrWhiteSpace(settings.RecordMonitor) && selected == null)
            return "The manual capture target changed or disconnected. Refresh displays and choose it again.";
        if (selected?.CaptureIdentity is { } identity &&
            !CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity))
            return "The manual target is blocked. Go back and allow it or choose an allowed display.";
        return null;
    }

    internal static bool CanFinishGuide(bool activeAndVisible, int currentAttempt, int completedAttempt) =>
        activeAndVisible && currentAttempt == completedAttempt;

    internal static string? CheckDestination(string folder)
    {
        try
        {
            if (QuickClip.Discovery.CatalogPaths.LocalPath(folder) is not { Length: > 3 } local ||
                new DriveInfo(Path.GetPathRoot(local)!).DriveType != DriveType.Fixed || ClipLibrary.IsMomentsPath(local))
                return "Choose a local recordings folder outside the Moments archive.";
            for (string? parent = local; parent != null; parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent) && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                    return "Choose a clips folder that is not redirected to another location.";
            }
            if (!Directory.Exists(folder) && !string.Equals(folder, AppProfile.ClipsDirectory, StringComparison.OrdinalIgnoreCase))
                return "The recordings folder is unavailable. Choose another folder.";
            Directory.CreateDirectory(folder);
            using var probe = new FileStream(Path.Combine(folder, $".quickclip-write-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return "QuickClip could not write to the clips folder. Choose a writable folder and try again.";
        }
    }

    internal static bool SaveGuideCompletion(AppSettings settings, Func<AppSettings, bool> persist)
    {
        if (!settings.RecordingEnabled) return false;
        var previous = (settings.GuidedSetupStep, settings.ReplayOnboardingCompleted);
        settings.GuidedSetupStep = null;
        settings.ReplayOnboardingCompleted = true;
        if (persist(settings)) return true;
        (settings.GuidedSetupStep, settings.ReplayOnboardingCompleted) = previous;
        return false;
    }

    private void ExitGuide()
    {
        ++_guideAttempt;
        _finishingGuide = false;
        _guideActive = false;
        SettingsSidebar.IsEnabled = true;
        RecordingSection.IsChecked = true;
        ApplySettingsSection(RecordingSection);
        UpdateSettingsExperience();
    }
}
