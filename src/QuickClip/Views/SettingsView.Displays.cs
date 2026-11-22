using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using QuickClip.Recording;
using QuickClip.Shell;

namespace QuickClip.Views;

public partial class SettingsView
{
    private bool _refreshingDisplays;

    private void InitializeFeedbackIndicatorExample()
    {
        // Same glyph builder and geometry as the actual on-screen HUD; no overlay window,
        // microphone probe, screen read, or recording is started.
        FeedbackIndicatorIcons.Children.Add(ClipNotificationOverlay.StatusGlyph(
            ClipNotificationOverlay.CameraGlyphGeometry, out _));
        var mic = ClipNotificationOverlay.StatusGlyph(ClipNotificationOverlay.MicrophoneGlyphGeometry, out var stroke);
        stroke.Stroke = Brushes.Red; // Before the selected microphone is verified.
        FeedbackIndicatorIcons.Children.Add(mic);
    }

    // Shared by Settings and onboarding; each card has independent capture permission
    // and a separate manual target. Only existing, verified physical identities are grantable.
    private void RenderDisplayCards()
    {
        if (!AppProfile.IsPersonal || DisplayCardsPanel == null) return;
        var settings = AppSettings.Current;
        DisplayCardsPanel.Children.Clear();
        RequireDisplayApprovalButton.Visibility = settings.AllowRecordingDisplaysByDefault
            ? Visibility.Visible : Visibility.Collapsed;

        var selected = CaptureSourcePolicy.StoredManualTarget(settings, _monitors);
        for (int index = 0; index < _monitors.Count; index++)
        {
            var monitor = _monitors[index];
            string number = DisplayNumber(monitor.DeviceName, index + 1);
            bool identifiable = !string.IsNullOrWhiteSpace(monitor.CaptureIdentity);
            bool allowed = identifiable && CaptureSourcePolicy.AllowsRecordingDisplay(settings, monitor.CaptureIdentity!);
            bool isTarget = selected != null && string.Equals(selected.DeviceName, monitor.DeviceName,
                StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                Width = 270, Padding = new Thickness(12), Margin = new Thickness(0, 0, 10, 10),
                CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(isTarget ? 2 : 1),
            };
            card.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
            card.SetResourceReference(Border.BorderBrushProperty, isTarget ? "AccentBrush" : "DividerBrush");
            var content = new StackPanel();
            card.Child = content;

            var header = new TextBlock
            {
                Text = $"Display {number} · {(string.IsNullOrWhiteSpace(monitor.FriendlyName) ? "Monitor" : monitor.FriendlyName)}",
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            content.Children.Add(header);
            content.Children.Add(new TextBlock
            {
                Text = $"{monitor.Width} × {monitor.Height}{(monitor.IsPrimary ? "  ·  Main display" : "")}",
                Margin = new Thickness(0, 3, 0, 8), TextWrapping = TextWrapping.Wrap,
                Style = (Style)FindResource("Hint")
            });
            content.Children.Add(BuildScreenIllustration(monitor));

            var permission = new CheckBox
            {
                Content = "Allow recording here", IsChecked = allowed,
                Tag = monitor.CaptureIdentity, IsEnabled = identifiable && !_refreshingDisplays,
                Margin = new Thickness(0, 9, 0, 4), Style = (Style)FindResource("SwitchCheckBox"),
                ToolTip = identifiable
                    ? "Allows game-triggered or deliberate desktop capture on this physical display."
                    : "Windows could not verify this physical display. Recording remains blocked."
            };
            AutomationProperties.SetName(permission, $"Allow recording on display {number}");
            permission.Click += DisplayCardPermission_Click;
            content.Children.Add(permission);

            if (_monitors.Count > 1)
            {
                var target = new RadioButton
                {
                    Content = "Use for manual desktop capture", GroupName = "QuickClipManualDisplay",
                    Tag = monitor.CaptureIdentity, IsChecked = isTarget,
                    IsEnabled = identifiable && !_refreshingDisplays,
                    Margin = new Thickness(0, 5, 0, 0),
                    ToolTip = "Choose which single screen a manual desktop session will use. Does not grant permission."
                };
                AutomationProperties.SetName(target, $"Manual capture target display {number}");
                target.Click += DisplayCardTarget_Click;
                content.Children.Add(target);
            }
            else if (identifiable)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "Manual capture uses this display.",
                    Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap,
                    Style = (Style)FindResource("Hint")
                });
            }
            else
            {
                content.Children.Add(new TextBlock
                {
                    Text = "Identity unavailable — reconnect this display.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)(TryFindResource("WarningBrush") ?? Brushes.Goldenrod)
                });
            }
            DisplayCardsPanel.Children.Add(card);
        }
        ResizeDisplayCards();

        if (_monitors.Count == 0)
        {
            DisplayCardsPanel.Children.Add(new TextBlock
            {
                Text = "No recording-capable displays found. Reconnect a monitor, then refresh.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)(TryFindResource("WarningBrush") ?? Brushes.Goldenrod)
            });
        }

        DisplayPrivacyHint.Text = _monitors.Count > 1
            ? "Only gaming display? Leave other screens off to avoid capturing chats or unrelated windows. Allow both if games move between screens."
            : "An allowed screen may include messages and other windows. Choose what you are comfortable recording.";
        ManualTargetTitle.Visibility = ManualTargetHint.Visibility =
            _monitors.Count <= 1 ? Visibility.Collapsed : Visibility.Visible;
        ManualTargetHint.Text = "Choose one screen for manual desktop capture. This does not start capture or change its permission.";
        bool stale = !string.IsNullOrWhiteSpace(settings.RecordMonitor) && selected == null;
        bool missing = _monitors.Count > 1 && selected == null && !stale;
        bool conflict = selected?.CaptureIdentity is { } id && !CaptureSourcePolicy.AllowsRecordingDisplay(settings, id);
        DisplayTargetConflict.Text = stale
            ? "Saved manual target needs confirmation or is disconnected. Select its card again to reconnect safely."
            : missing
                ? "Select a manual desktop target above."
                : conflict
                    ? "Manual target is blocked. Choose an allowed display or explicitly allow this one before starting manual capture."
                    : "";
        AllowTargetButton.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        SelectSingleDisplayButton.Visibility = _monitors.Count == 1 && stale &&
            _monitors[0].CaptureIdentity != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResizeDisplayCards()
    {
        double available = VisualDisplayPanel.ActualWidth;
        if (available <= 0) return;
        foreach (Border card in DisplayCardsPanel.Children.OfType<Border>())
            card.Width = Math.Min(270, Math.Max(155, available - 14));
    }

    private static string DisplayNumber(string device, int fallback)
    {
        var match = System.Text.RegularExpressions.Regex.Match(device, @"DISPLAY(\d+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : fallback.ToString();
    }

    private FrameworkElement BuildScreenIllustration(MonitorInfo monitor)
    {
        // Deliberate privacy-first illustrative fallback: no screen reads, persisted screenshots,
        // background polling, or misleading real-content thumbnails.
        var content = new StackPanel();
        double ratio = Math.Clamp((double)monitor.Width / Math.Max(1, monitor.Height), 1.15, 3.5);
        var screen = new Border
        {
            Width = Math.Min(246, ratio * 95), Height = 95, CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 9, 10, 8)
        };
        screen.SetResourceReference(Border.BackgroundProperty, "ElevatedSurfaceBrush");
        screen.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        var scene = new Grid();
        scene.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        scene.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        var windows = new Grid { Margin = new Thickness(7, 4, 7, 8) };
        windows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        windows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        var main = new Border { CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 4, 0), Opacity = .8 };
        main.SetResourceReference(Border.BackgroundProperty, "SelectionBrush");
        var side = new Border { CornerRadius = new CornerRadius(4), Margin = new Thickness(4, 5, 0, 0), Opacity = .65 };
        side.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        Grid.SetColumn(side, 1);
        windows.Children.Add(main);
        windows.Children.Add(side);
        scene.Children.Add(windows);
        var bar = new Border { CornerRadius = new CornerRadius(3), Opacity = .65 };
        bar.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(bar, 1);
        scene.Children.Add(bar);
        screen.Child = scene;
        content.Children.Add(screen);
        content.Children.Add(new TextBlock
        {
            Text = "Illustration · screen not captured", FontSize = 10, Margin = new Thickness(0, 4, 0, 0),
            Style = (Style)FindResource("Hint")
        });
        return content;
    }

    private async void DisplayCardPermission_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string identity } check || _refreshingDisplays) return;
        await ApplyDisplayPermissionAsync(s => CaptureSourcePolicy.SetDisplayPermission(s, identity, check.IsChecked == true));
    }

    private void DisplayCardTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string identity } || _refreshingDisplays) return;
        var display = _monitors.FirstOrDefault(m => string.Equals(m.CaptureIdentity, identity,
            StringComparison.OrdinalIgnoreCase));
        if (display == null) return;
        var settings = AppSettings.Current;
        if (!CaptureSourcePolicy.TrySelectManualTarget(settings, display, s => s.TrySave()))
        {
            GuideError.Text = "Could not save manual display selection.";
            RenderDisplayCards();
            return;
        }
        GuideError.Text = "";
        bool previousLoading = _loading;
        _loading = true;
        try { Select(MonitorCombo, display.DeviceName); }
        finally { _loading = previousLoading; }
        if (!_guideActive && Recorder.Instance.ManualDesktopRequested &&
            CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity))
            App.Host?.SelectManualDisplay(Recorder.Instance, display, onlyIfActive: true);
        ShowGameWindowState();
        UpdateCropPreview();
    }

    private void SelectSingleDisplay_Click(object sender, RoutedEventArgs e)
    {
        if (_monitors.Count == 1 && _monitors[0].CaptureIdentity is { } id)
            DisplayCardTarget_Click(new RadioButton { Tag = id }, e);
    }

    private async void AllowSelectedDisplay_Click(object sender, RoutedEventArgs e)
    {
        var selected = CaptureSourcePolicy.StoredManualTarget(AppSettings.Current, _monitors);
        if (selected?.CaptureIdentity is { } identity)
            await ApplyDisplayPermissionAsync(s => CaptureSourcePolicy.SetDisplayPermission(s, identity, true));
    }

    private async void RequireDisplayApproval_Click(object sender, RoutedEventArgs e)
    {
        var connected = _monitors.Where(m => m.CaptureIdentity != null &&
            CaptureSourcePolicy.AllowsRecordingDisplay(AppSettings.Current, m.CaptureIdentity)).Select(m => m.CaptureIdentity!).ToArray();
        await ApplyDisplayPermissionAsync(s =>
        {
            s.AllowedRecordingDisplays = [.. connected.Distinct(StringComparer.OrdinalIgnoreCase)];
            s.AllowRecordingDisplaysByDefault = false;
        });
    }

    private async void RefreshDisplays_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshingDisplays || _loading) return;
        _refreshingDisplays = true;
        RefreshDisplaysButton.IsEnabled = false;
        try
        {
            _monitors = await Task.Run(Monitors.List);
            var selected = CaptureSourcePolicy.StoredManualTarget(AppSettings.Current, _monitors);
            bool old = _loading;
            _loading = true;
            try
            {
                MonitorCombo.ItemsSource = _monitors.Select(m => new Choice(m.Label, m.DeviceName)).ToList();
                if (selected != null) Select(MonitorCombo, selected.DeviceName);
                else MonitorCombo.SelectedIndex = -1;
            }
            finally { _loading = old; }
            RefreshAreas(AppSettings.Current.RecordAspect);
            ShowGameWindowState();
            UpdateCropPreview();
            if (_guideActive) UpdateGuideHeader();
        }
        finally
        {
            _refreshingDisplays = false;
            RefreshDisplaysButton.IsEnabled = true;
            RenderDisplayCards();
        }
    }
}
