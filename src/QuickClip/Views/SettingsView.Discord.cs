using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using QuickClip.Recording;
using QuickClip.Recording.Companion;

namespace QuickClip.Views;

public partial class SettingsView
{
    private DispatcherTimer? _discordUiTimer;
    private DispatcherTimer? _discordLayoutSaveTimer;
    private bool _discordLoading;
    private bool _discordLayoutOpen;

    private void InitializeDiscord()
    {
        if (!AppProfile.IsPersonal) return;
        _discordLoading = true;
        try
        {
            var s = AppSettings.Current;
            DiscordMirrorCheck.Visibility = Environment.OSVersion.Version.Build < 20348
                ? Visibility.Visible : Visibility.Collapsed;
            // This is a preference, not an action that starts recording.
            // Keep it editable even while the master or Discord capture is off.
            DiscordMirrorCheck.IsEnabled = Environment.OSVersion.Version.Build < 20348;
            DiscordMirrorCheck.IsChecked = s.DiscordCloakedMirror;
            DiscordBorderNotice.Visibility = Environment.OSVersion.Version.Build < 20348 &&
                !s.DiscordCloakedMirror ? Visibility.Visible : Visibility.Collapsed;
            DiscordMirrorHint.Visibility = Environment.OSVersion.Version.Build < 20348 &&
                s.DiscordCloakedMirror ? Visibility.Visible : Visibility.Collapsed;
            DiscordEnableCheck.IsChecked = s.DiscordCaptureEnabled;
            DiscordModeCombo.SelectedItem = DiscordModeCombo.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag?.ToString(), s.DiscordCaptureMode.ToString()))
                ?? DiscordModeCombo.Items[0];
            LoadDiscordLayoutControls(s);
            UpdateDiscordLayoutAvailability();
            ShowDiscordPlaceholderPreview(null);
        }
        finally { _discordLoading = false; }
        _discordLayoutSaveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _discordLayoutSaveTimer.Tick += (_, _) => SaveDiscordLayoutOptions();
        _discordUiTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _discordUiTimer.Tick += (_, _) => RefreshDiscordUi();
        Loaded += (_, _) => RefreshDiscordUi();
        Unloaded += (_, _) => _discordUiTimer.Stop();
        IsVisibleChanged += (_, _) => RefreshDiscordUi();
        RefreshDiscordUi();
    }

    private void RefreshDiscordUi()
    {
        if (!AppProfile.IsPersonal || _discordUiTimer == null) return;
        // Configuration is always editable on supported Windows builds,
        // irrespective of whether Discord recording or the master is enabled.
        DiscordMirrorCheck.IsEnabled = Environment.OSVersion.Version.Build < 20348;
        bool show = IsVisible && GamesSection.IsChecked == true && _discordDialogOpen;
        if (show != _discordLayoutOpen)
        {
            _discordLayoutOpen = show;
            if (show)
            {
                DiscordLayoutError.Visibility = Visibility.Collapsed;
                ReloadDiscordPlaceholderPreview();
            }
            else
            {
                if (_discordLayoutSaveTimer?.IsEnabled == true) SaveDiscordLayoutOptions();
                ShowDiscordPlaceholderPreview(null);
            }
        }
        if (!show) { _discordUiTimer.Stop(); return; }
        _discordUiTimer.Start();
        var s = AppSettings.Current;
        DiscordStatusText.Text = Recorder.Instance.DiscordStatus;
        bool windows10 = Environment.OSVersion.Version.Build < 20348;
        DiscordBorderNotice.Visibility = windows10 && !s.DiscordCloakedMirror
            ? Visibility.Visible : Visibility.Collapsed;
        DiscordMirrorHint.Visibility = windows10 && s.DiscordCloakedMirror
            ? Visibility.Visible : Visibility.Collapsed;
        bool manual = s.DiscordCaptureMode == DiscordCaptureMode.Manual;
        DiscordManualButton.Visibility = manual && s.DiscordCaptureEnabled ? Visibility.Visible : Visibility.Collapsed;
        DiscordManualButton.Content = Recorder.Instance.ManualDiscordRequested ? "Stop Discord capture" : "Start Discord capture";
        DiscordManualButton.IsEnabled = s.RecordingEnabled;
    }

    private void DiscordEnable_Changed(object sender, RoutedEventArgs e) => UpdateDiscordLayoutAvailability();

    private void UpdateDiscordLayoutAvailability()
    {
        if (DiscordLayoutPanel == null) return;
        bool enabled = DiscordEnableCheck.IsChecked == true;
        if (!enabled && _discordLayoutSaveTimer?.IsEnabled == true) SaveDiscordLayoutOptions();
        DiscordModeCombo.IsEnabled = enabled;
        DiscordLayoutPanel.IsEnabled = enabled;
    }

    private void LoadDiscordLayoutControls(AppSettings settings)
    {
        DiscordMainWindowCheck.IsChecked = settings.DiscordIncludeMainWindow;
        DiscordPopoutsCheck.IsChecked = settings.DiscordIncludePopouts;
        DiscordMainWidthSlider.Value = settings.DiscordMainWindowWidthPercent;
        DiscordLayoutAspectCombo.SelectedValue = settings.DiscordMaxLayoutAspectRatio;
        DiscordPlaceholderModeCombo.SelectedValue = settings.DiscordPlaceholderMode;
        DiscordPlaceholderMessageBox.Text = settings.DiscordPlaceholderText;
    }

    private void DiscordLayoutEdited(object sender, RoutedEventArgs e)
    {
        if (sender is Slider slider && DiscordMainWidthValue != null)
            DiscordMainWidthValue.Text = $"{slider.Value:0}%";
        if (_discordLoading || _discordLayoutSaveTimer == null || !DiscordLayoutPanel.IsEnabled) return;
        _discordLayoutSaveTimer.Stop();
        _discordLayoutSaveTimer.Start();
    }

    private void DiscordLayout_Changed(object sender, RoutedEventArgs e)
    {
        if (_discordLoading || _discordLayoutSaveTimer == null || !DiscordLayoutPanel.IsEnabled) return;
        SaveDiscordLayoutOptions();
    }

    private void SaveDiscordLayoutOptions()
    {
        _discordLayoutSaveTimer!.Stop();
        if (DiscordLayoutAspectCombo.SelectedValue is not string aspect ||
            DiscordPlaceholderModeCombo.SelectedValue is not string mode) return;

        var settings = AppSettings.Current;
        var previous = CurrentOptions();
        (settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
            settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText) =
            (DiscordMainWindowCheck.IsChecked == true, DiscordPopoutsCheck.IsChecked == true, (int)DiscordMainWidthSlider.Value,
                aspect, mode, DiscordPlaceholderMessageBox.Text);
        if (previous == CurrentOptions()) return;

        if (TrySaveDiscordLayout(settings))
        {
            if (previous.Mode != mode) ReloadDiscordPlaceholderPreview();
            else DiscordPlaceholderPreviewMessage.Text = settings.DiscordPlaceholderText;
            return;
        }

        (settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
            settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText) = previous;
        _discordLoading = true;
        try { LoadDiscordLayoutControls(settings); }
        finally { _discordLoading = false; }

        (bool Main, bool Popouts, int Width, string Aspect, string Mode, string Text) CurrentOptions() =>
            (settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
                settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText);
    }

    private void DiscordChooseImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a Discord placeholder image",
            Filter = "Placeholder images|*.png;*.jpg;*.jpeg;*.webp",
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(Window.GetWindow(CompanionsCard)) != true) return;
        SelectDiscordPlaceholderImage(dialog.FileName);
    }

    internal void SelectDiscordPlaceholderImage(string path)
    {
        if (!DiscordLayoutPanel.IsEnabled ||
            AppSettings.Current.DiscordPlaceholderMode != AppSettings.DiscordImagePlaceholder) return;
        var image = DiscordPlaceholderImage.TryLoad(path);
        if (image == null)
        {
            DiscordPlaceholderImageStatus.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            DiscordPlaceholderImageStatus.Text = "Could not open this image. Your current placeholder is still selected.";
            return;
        }
        SaveDiscordPlaceholderImage(path, image);
    }

    private void DiscordRemoveImage_Click(object sender, RoutedEventArgs e) =>
        SaveDiscordPlaceholderImage("", null);

    private void SaveDiscordPlaceholderImage(string path, BitmapSource? image)
    {
        var settings = AppSettings.Current;
        string previous = settings.DiscordPlaceholderImagePath;
        settings.DiscordPlaceholderImagePath = path;
        if (previous != settings.DiscordPlaceholderImagePath && !TrySaveDiscordLayout(settings))
        {
            settings.DiscordPlaceholderImagePath = previous;
            return;
        }
        ShowDiscordPlaceholderPreview(image);
    }

    private bool TrySaveDiscordLayout(AppSettings settings)
    {
        // Persist layout preferences independently of recorder controls.
        bool saved = settings.TrySave();
        DiscordLayoutError.Text = saved ? "" : "Could not save Discord layout settings.";
        DiscordLayoutError.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        return saved;
    }

    private void ReloadDiscordPlaceholderPreview()
    {
        var settings = AppSettings.Current;
        ShowDiscordPlaceholderPreview(settings.DiscordCaptureEnabled &&
            settings.DiscordPlaceholderMode == AppSettings.DiscordImagePlaceholder
            ? DiscordPlaceholderImage.TryLoad(settings.DiscordPlaceholderImagePath) : null);
    }

    private void ShowDiscordPlaceholderPreview(BitmapSource? image)
    {
        var settings = AppSettings.Current;
        bool customImage = settings.DiscordPlaceholderMode == AppSettings.DiscordImagePlaceholder;
        string path = settings.DiscordPlaceholderImagePath;
        DiscordPlaceholderImageOptions.Visibility = customImage ? Visibility.Visible : Visibility.Collapsed;
        DiscordRemoveImageButton.IsEnabled = path.Length != 0;
        DiscordPlaceholderImageStatus.SetResourceReference(TextBlock.ForegroundProperty,
            path.Length != 0 && settings.DiscordCaptureEnabled && image == null ? "DangerBrush" : "SecondaryTextBrush");
        DiscordPlaceholderImageStatus.Text = path.Length == 0 ? "No image selected."
            : !settings.DiscordCaptureEnabled ? "Enable Discord capture to preview this image."
            : image == null ? "Image unavailable. The status message will be used."
            : System.IO.Path.GetFileName(path);
        DiscordPlaceholderPreviewImage.Source = image;
        DiscordPlaceholderPreviewImage.Visibility = image == null ? Visibility.Collapsed : Visibility.Visible;
        DiscordPlaceholderPreviewMessage.Text = settings.DiscordPlaceholderText;
        DiscordPlaceholderPreviewMessage.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void DiscordOption_Click(object sender, RoutedEventArgs e) =>
        await SaveDiscordOptionsAsync();

    private async void DiscordMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _discordLoading) return;
        await SaveDiscordOptionsAsync();
    }

    private async Task SaveDiscordOptionsAsync()
    {
        if (_discordLoading || !AppProfile.IsPersonal) return;
        if (DiscordModeCombo.SelectedItem is not ComboBoxItem option ||
            !Enum.TryParse<DiscordCaptureMode>(option.Tag?.ToString(), out var mode)) return;
        var s = AppSettings.Current;
        bool previousEnabled = s.DiscordCaptureEnabled;
        var previousMode = s.DiscordCaptureMode;
        bool previousMirror = s.DiscordCloakedMirror;
        bool nextEnabled = DiscordEnableCheck.IsChecked == true;
        bool nextMirror = DiscordMirrorCheck.IsChecked == true;
        if (nextEnabled == previousEnabled && mode == previousMode &&
            nextMirror == previousMirror) return;
        s.DiscordCaptureEnabled = nextEnabled;
        s.DiscordCaptureMode = mode;
        s.DiscordCloakedMirror = nextMirror;
        if (!s.TrySave())
        {
            s.DiscordCaptureEnabled = previousEnabled;
            s.DiscordCaptureMode = previousMode;
            s.DiscordCloakedMirror = previousMirror;
            _discordLoading = true;
            try
            {
                DiscordEnableCheck.IsChecked = previousEnabled;
                DiscordMirrorCheck.IsChecked = previousMirror;
                DiscordModeCombo.SelectedItem = DiscordModeCombo.Items.Cast<ComboBoxItem>()
                    .First(item => Equals(item.Tag?.ToString(), previousMode.ToString()));
            }
            finally { _discordLoading = false; }
            ModalDialog.Show(Window.GetWindow(this), "Could not save Discord recording settings.", "Discord");
            return;
        }
        if (previousEnabled != nextEnabled && _discordLayoutOpen) ReloadDiscordPlaceholderPreview();
        // Save the mirror preference while stopped, without starting or
        // restarting the recorder. Apply it when active Discord capture could
        // actually be affected; the master switch still gates all capture.
        if (s.RecordingEnabled && (previousEnabled || nextEnabled))
            await Recorder.Instance.ApplySettingsAsync();
        RefreshDiscordUi();
    }

    private async void DiscordManual_Click(object sender, RoutedEventArgs e)
    {
        if (!AppProfile.IsPersonal || !AppSettings.Current.DiscordCaptureEnabled ||
            AppSettings.Current.DiscordCaptureMode != DiscordCaptureMode.Manual) return;
        DiscordManualButton.IsEnabled = false;
        try
        {
            await Recorder.Instance.SetManualDiscordAsync(!Recorder.Instance.ManualDiscordRequested);
        }
        finally { RefreshDiscordUi(); }
    }
}
