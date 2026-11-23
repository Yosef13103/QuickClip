using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Media;
using QuickClip.Mpv;
using QuickClip.Recording;
using QuickClip.Shell;

namespace QuickClip.Views;

/// <summary>
/// Watches clips from the gallery: the whole file with its soundtrack, previous/next through the folder,
/// full screen with controls that get out of the way while playing.
/// </summary>
public partial class PlayerView : UserControl
{
    private const string PlayGlyph = "\uE768", PauseGlyph = "\uE769", FullScreenGlyph = "\uE740", ExitFullScreenGlyph = "\uE73F";

    private readonly DispatcherTimer _childWindowTimer;
    private readonly DispatcherTimer _hideTimer;
    private MpvPlayer? _player;
    private readonly VideoPreviewZoomController _previewViewport;
    private Popup? _fullscreenPopup;
    private PreviewAudio? _audio;
    private List<ClipItem> _clips = [];
    private int _index = -1;
    private int _openToken;
    private bool _closed;
    private long _timePosEntry;
    private double _queuedTimePos;
    private bool _openWhenLoaded;
    private double _duration, _mpvTimePos;
    private int _timePosQueued;
    private bool _paused = true, _eof, _dragging, _showingPosition, _fullScreen, _controlsHidden;
    private long _openedAt, _lastClickAt;
    private (int X, int Y) _lastMouse = (-1, -1);

    public event Action? BackRequested;
    public event Action<string>? EditRequested;
    /// <summary>The window should enter (true) or leave full screen.</summary>
    public event Action<bool>? FullScreenRequested;
    public event Action? TitleChanged;

    public string? ClipTitle => Current?.Title;
    internal string? CurrentClipPath => Current?.Path;
    internal string[] EditorNavigationPaths() => _clips.Select(clip => clip.Path).ToArray();
    internal bool HasPlaylist => _clips.Count > 0;
    internal Func<IntPtr, MpvPlayer> PlayerFactory { get; init; } = hwnd => new MpvPlayer(hwnd);

    private ClipItem? Current => _index >= 0 && _index < _clips.Count ? _clips[_index] : null;

    public PlayerView()
    {
        InitializeComponent();
        // mpv creates (and may recreate) its child window asynchronously; keep it disabled so clicks reach us.
        _childWindowTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
            (_, _) => Video.DisableChildWindows(), Dispatcher) { IsEnabled = false };
        _hideTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.5), DispatcherPriority.Background, (_, _) => HideControls(), Dispatcher)
            { IsEnabled = false };

        Video.VideoMouseDown += OnVideoMouseDown;
        _previewViewport = new VideoPreviewZoomController(Video, () => _player, () => Current != null);
        Root.PreviewMouseWheel += (_, e) => _previewViewport.HandleWpfWheel(e);
        Video.VideoMouseMove += OnVideoMouseMove;
        Video.CursorQuery = (_, _) => _controlsHidden ? -1 : 0;
        SeekBar.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _dragging = true));
        SeekBar.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _dragging = false;
            Seek(SeekBar.Value);
        }));
        PreviewKeyDown += OnPreviewKeyDown;
        ControlBar.PreviewKeyDown += (_, e) =>
        {
            if (_fullScreen && e.Key is Key.Escape or Key.F11)
            {
                e.Handled = true;
                if (!e.IsRepeat) FullScreenRequested?.Invoke(false);
            }
        };
        Root.SizeChanged += (_, _) =>
        {
            if (_fullscreenPopup?.IsOpen == true) Controls.FullscreenPopup.UpdateWidth(_fullscreenPopup, ControlBar, Root.ActualWidth);
        };
        // Hidden with the window (minimized to the tray, say): don't keep playing unseen.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not false) return;
            DismissFullscreenControls();
            _player?.SetProperty("pause", true);
        };
        Loaded += OnLoaded;
    }

    private bool _readOnlyPreview;

    internal void SetReadOnlyPreview()
    {
        _readOnlyPreview = true;
        HeaderActions.Visibility = FullScreenButton.Visibility = Visibility.Collapsed;
    }

    internal void PlayLibrary(IReadOnlyList<ClipItem> clips)
    {
        string? previous = Current?.Path;
        int index = 0;
        for (int i = 0; i < clips.Count; i++)
            if (string.Equals(clips[i].Path, previous, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
        Play(clips, index);
    }

    /// <summary>Plays <paramref name="clips"/>[<paramref name="index"/>]; previous and next move through the list.</summary>
    public void Play(IReadOnlyList<ClipItem> clips, int index)
    {
        if (clips.Count == 0)
        {
            Unload();
            _clips.Clear();
            _index = -1;
            TitleText.Text = "No clips to play";
            InfoText.Text = "Record a clip or add a recording folder in Settings.";
            PreviousButton.IsEnabled = NextButton.IsEnabled = false;
            DeleteButton.IsEnabled = false;
            FloatingPrevious.IsEnabled = FloatingNext.IsEnabled = false;
            FullScreenButton.IsEnabled = PlayButton.IsEnabled = SeekBar.IsEnabled = false;
            _duration = 0;
            SeekMarkers.Show([], 0);
            ShowPosition(0);
            TitleChanged?.Invoke();
            return;
        }
        if (index < 0 || index >= clips.Count) return;
        PlayButton.IsEnabled = SeekBar.IsEnabled = FullScreenButton.IsEnabled = true;
        _clips = [.. clips];
        _index = index;
        PreviousButton.IsEnabled = FloatingPrevious.IsEnabled = index > 0;
        NextButton.IsEnabled = FloatingNext.IsEnabled = index < _clips.Count - 1;
        _openedAt = Environment.TickCount64;
        if (_player == null) _openWhenLoaded = true;
        else _ = OpenAsync(index);
    }

    /// <summary>Stops playback and lets go of the file (when leaving the player).</summary>
    public void Unload()
    {
        _openToken++;
        _openWhenLoaded = false;
        _player?.StopPlayback();
        Video.Visibility = Visibility.Hidden;
        ShowMessage(null);
    }

    /// <summary>Gives keyboard focus to the player so its shortcuts work.</summary>
    public void FocusPlayer() => Root.Focus();

    /// <summary>Set by the window as it enters or leaves full screen.</summary>
    public bool IsFullScreen
    {
        get => _fullScreen;
        set
        {
            if (_fullScreen == value) return;
            _fullScreen = value;
            SetFloatingControls(value);
            Header.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            FullScreenButton.Content = value ? ExitFullScreenGlyph : FullScreenGlyph;
            FullScreenButton.ToolTip = value ? "Exit full screen (F11 or Esc)" : "Full screen (F11)";
            ShowControls();
        }
    }

#if DEBUG
    internal bool TrySaveFrameForRender(string path) =>
        _player?.Command("screenshot-to-file", path, "window") == true;

    internal bool VerifyFullscreenLayoutForRender() =>
        _fullScreen && _fullscreenPopup?.IsOpen == true && !Root.Children.Contains(ControlBar) &&
        FloatingPrevious.Visibility == Visibility.Visible && FloatingNext.Visibility == Visibility.Visible &&
        Math.Abs(Video.ActualWidth - Root.ActualWidth) < 1 && Math.Abs(Video.ActualHeight - Root.ActualHeight) < 1;

    internal bool VerifyRestoredLayoutForRender() =>
        !_fullScreen && _fullscreenPopup == null && Root.Children.Contains(ControlBar) && Header.IsVisible &&
        FloatingPrevious.Visibility == Visibility.Collapsed && FloatingNext.Visibility == Visibility.Collapsed;
#endif

    public async Task CloseAsync()
    {
        _closed = true;
        _openToken++;
        _childWindowTimer.Stop();
        DismissFullscreenControls();
        // mpv tears down its child window during shutdown, which needs this thread to keep pumping.
        var player = _player;
        _player = null;
        _audio = null;
        if (player != null) await Task.Run(player.Dispose);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_player != null || _closed) return;
        await Video.Created;
        if (_player != null || _closed) return;
        try
        {
            _player = PlayerFactory(Video.Hwnd);
            _audio = new PreviewAudio(_player);
            _player.PlaybackPropertyChanged += OnMpvProperty;
            _player.PreviewReadyOrFailed += OnMpvReadyOrFailed;
        }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Editor, "mpv init failed", ex);
            InfoText.Text = "The video player could not be started: " + ex.Message;
            return;
        }
        _childWindowTimer.Start();
        if (_openWhenLoaded)
        {
            _openWhenLoaded = false;
            _ = OpenAsync(_index);
        }
    }

    // ------------------------------------------------------------------------------------------
    // Opening clips
    // ------------------------------------------------------------------------------------------

    private async Task OpenAsync(int index)
    {
        if (_player == null || index < 0 || index >= _clips.Count) return;
        int token = ++_openToken;
        _index = index;
        var clip = _clips[index];
        DeleteButton.IsEnabled = !_readOnlyPreview && SharedReplaySourceProtection.CanMutate(clip.Path);
        TitleText.Text = clip.Title;
        InfoText.Text = string.Join("  ·  ", new[] { clip.Folder, clip.Ago, clip.SizeText, $"{index + 1} of {_clips.Count}" }.Where(s => s.Length > 0));
        PreviousButton.IsEnabled = FloatingPrevious.IsEnabled = index > 0;
        NextButton.IsEnabled = FloatingNext.IsEnabled = index < _clips.Count - 1;
        TitleChanged?.Invoke();
        _player.StopPlayback();
        Video.Visibility = Visibility.Hidden;
        ResetVideoZoom();
        _duration = clip.Duration ?? 0;
        _mpvTimePos = 0;
        SeekMarkers.Show([], 0); // switching clips must never show the previous clip's markers
        ShowPosition(0);
        ShowMessage(null);

        // Probe before loading to distinguish hybrid soundtracks from stem-only clips.
        MediaInfo? info = null;
        try
        {
            info = await MediaInfo.ProbeAsync(clip.Path);
            if (token != _openToken || _player == null) return;
            if (info.Duration > 0) _duration = info.Duration;
        }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Editor, "Probing clip media failed", ex); // mpv may still manage
        }
        if (token != _openToken || _player == null) return;
        ClipBookmark[] markers = [];
        if (AppProfile.IsPersonal)
        {
            try
            {
                markers = clip.Details.IndexId.HasValue ? clip.Details.Bookmarks :
                    (await Task.Run(() => ClipDetailsStore.Read(new FileInfo(clip.Path), clip.Folder, null))).Bookmarks;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Failure(DiagnosticCategory.Editor, "Reading clip timeline markers failed", ex);
            }
        }
        if (token != _openToken || _player == null || _audio == null) return;
        SeekMarkers.Show(markers, _duration);
        if (!File.Exists(clip.Path))
        {
            ShowMessage("This clip is missing or unavailable");
            return;
        }

        _eof = false;
        _audio.ConfigurePlayback(info);
        _player.SetProperty("pause", false);
        try
        {
            if (Recording.SharedReplayPlayback.Load(_player, clip.Path, AppSettings.Current) == 0)
                throw new ExportException("mpv could not open this clip.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                   ExportException or System.Text.Json.JsonException)
        {
            Log.Failure(DiagnosticCategory.Editor, "Cannot read shared clip sources", ex);
            ShowMessage(ex is Recording.SharedReplayManifest.SourcePoolUnavailableException
                ? ex.Message : "A shared clip source is missing, changed or unavailable.");
        }
        ShowPosition(0);
    }

    private void Step(int delta)
    {
        int index = _index + delta;
        if (index < 0 || index >= _clips.Count) return;
        _openedAt = 0;
        _ = OpenAsync(index);
    }

    // ------------------------------------------------------------------------------------------
    // mpv events (arrive on mpv's thread)
    // ------------------------------------------------------------------------------------------

    private void OnMpvProperty(long entry, string name, object? value)
    {
        if (name == "time-pos")
        {
            // Coalesce: at most one pending UI update for the (frequent) position changes.
            _queuedTimePos = value is double d ? d : 0;
            Interlocked.Exchange(ref _timePosEntry, entry);
            if (Interlocked.Exchange(ref _timePosQueued, 1) == 0)
                Dispatcher.BeginInvoke(FlushTimePos, DispatcherPriority.Input);
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (_player?.RequestedEntry == entry) HandleMpvProperty(name, value);
        });
    }

    private void FlushTimePos()
    {
        _timePosQueued = 0;
        if (_player?.RequestedEntry != Interlocked.Read(ref _timePosEntry)) return;
        _mpvTimePos = _queuedTimePos;
        if (!_dragging) ShowPosition(_mpvTimePos);
    }

    private void HandleMpvProperty(string name, object? value)
    {
        switch (name)
        {
            case "pause":
                _paused = value is true;
                PlayButton.Content = _paused ? PlayGlyph : PauseGlyph;
                ShowControls();
                break;
            case "eof-reached":
                _eof = value is true;
                break;
            case "duration":
                if (value is double d && d > 0)
                {
                    _duration = d;
                    SeekMarkers.UpdateDuration(d);
                    ShowPosition(_mpvTimePos);
                }
                break;
        }
    }

    private void OnMpvReadyOrFailed(long entry, int error) => Dispatcher.BeginInvoke(() =>
    {
        if (_player?.RequestedEntry != entry) return;
        if (error < 0)
        {
            Video.Visibility = Visibility.Hidden;
            ShowMessage("This clip can't be played");
            Log.Event(DiagnosticCategory.Editor, "mpv playback ended with an error", DiagnosticSeverity.Error, error);
            return;
        }
        Video.Visibility = Visibility.Visible;
        Video.DisableChildWindows();
    });

    private void ShowMessage(string? text)
    {
        PlaybackMessage.Text = text ?? "";
        PlaybackMessage.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------------------------------
    // Transport
    // ------------------------------------------------------------------------------------------

    private void ShowPosition(double t)
    {
        _showingPosition = true;
        SeekBar.Maximum = Math.Max(_duration, 0.001);
        SeekBar.Value = Math.Clamp(t, 0, SeekBar.Maximum);
        _showingPosition = false;
        TimeText.Text = Fmt.Time(t, millis: false);
        DurationText.Text = " / " + Fmt.Time(_duration, millis: false);
    }

    private void SeekBar_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var tip = SeekMarkers.TooltipAt(e.GetPosition(SeekMarkers));
        if (!Equals(SeekBar.ToolTip, tip)) SeekBar.ToolTip = tip;
    }

    private void SeekBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_showingPosition) return;
        TimeText.Text = Fmt.Time(e.NewValue, millis: false);
        // Keyframes only while dragging, so the picture keeps up; exact once let go (and for clicks).
        Seek(e.NewValue, exact: !_dragging);
    }

    private void Seek(double t, bool exact = true)
    {
        if (_player == null || Current == null) return;
        t = Math.Clamp(t, 0, Math.Max(_duration, 0));
        _player.CommandAsync("seek", Fmt.Num(t, "0.######"), exact ? "absolute+exact" : "absolute+keyframes");
    }

    private void SeekRelative(double seconds)
    {
        if (_player != null && Current != null) _player.CommandAsync("seek", Fmt.Num(seconds), "relative+exact");
    }

    private void TogglePlay()
    {
        if (_player == null || Current == null) return;
        if (_paused && (_eof || _mpvTimePos >= _duration - 0.05)) Seek(0);
        _player.SetProperty("pause", !_paused);
    }

    private void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (_fullScreen || Current != null) FullScreenRequested?.Invoke(!_fullScreen);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void Previous_Click(object sender, RoutedEventArgs e) => Step(-1);

    private void Next_Click(object sender, RoutedEventArgs e) => Step(1);

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } clip) _ = ClipSharing.ShareAsync(clip.Path);
    }

    private void ShareOptions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor && Current is { } clip)
            SharingDialogs.OpenMenu(anchor, profile => _ = ClipSharing.ShareAsync(clip.Path, profile));
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } clip) EditRequested?.Invoke(clip.Path);
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } clip) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{clip.Path}\"") { UseShellExecute = true });
    }

    private bool _deleting;
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_deleting || Current is not { } clip || _player == null) return;
        if (!SharedReplaySourceProtection.CanMutate(clip.Path)) return;
        _deleting = true;
        try
        {
            var result = await ClipDeletion.Current.DeleteAsync([clip.Path],
                batch => ClipDeleteDialog.Confirm(Window.GetWindow(this), batch), Unload);
            if (result.Cancelled) return;
            if (result.Deleted == 0)
            {
                ModalDialog.Show(Window.GetWindow(this), "Couldn't send this clip to the Recycle Bin. It was left in place.", "QuickClip",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                _ = OpenAsync(_index);
                return;
            }
            _clips.Clear();
            BackRequested?.Invoke();
        }
        finally { _deleting = false; }
    }

    // ------------------------------------------------------------------------------------------
    // Mouse, keyboard and the controls hiding in full screen
    // ------------------------------------------------------------------------------------------

    private void OnVideoMouseDown(int x, int y)
    {
        Root.Focus();
        if (Current == null) return;
        long now = Environment.TickCount64;
        uint doubleClick = GetDoubleClickTime();
        // The second click of a double-click on a gallery card lands here; it shouldn't pause the new clip.
        if (now - _openedAt < doubleClick) return;
        if (now - _lastClickAt < doubleClick)
        {
            // Double-click: full screen, and undo the pause/play of its first click.
            _lastClickAt = 0;
            TogglePlay();
            FullScreenRequested?.Invoke(!_fullScreen);
            return;
        }
        _lastClickAt = now;
        TogglePlay();
    }

    private void OnVideoMouseMove(int x, int y)
    {
        // Layout changes (like the controls hiding) send a move without the mouse moving.
        if ((x, y) == _lastMouse) return;
        _lastMouse = (x, y);
        ShowControls();
    }

    private void ControlBar_MouseMove(object sender, MouseEventArgs e) => ShowControls();

    private void SetFloatingControls(bool enabled)
    {
        if (enabled)
        {
            FloatingPrevious.Visibility = FloatingNext.Visibility = Visibility.Visible;
            Root.Children.Remove(ControlBar);
            _fullscreenPopup = new Popup
            {
                PlacementTarget = Root, Placement = PlacementMode.Custom, AllowsTransparency = true,
                StaysOpen = true, Child = ControlBar, CustomPopupPlacementCallback = Controls.FullscreenPopup.Place,
            };
            Controls.FullscreenPopup.UpdateWidth(_fullscreenPopup, ControlBar, Root.ActualWidth);
            _player?.CommandAsync("show-text", "Esc or F11 to exit fullscreen", "1600");
        }
        else if (_fullscreenPopup is { } popup)
        {
            popup.IsOpen = false;
            popup.Child = null;
            _fullscreenPopup = null;
            ControlBar.ClearValue(WidthProperty);
            FloatingPrevious.Visibility = FloatingNext.Visibility = Visibility.Collapsed;
            Root.Children.Add(ControlBar);
            _dragging = false;
            Root.Focus();
        }
    }

    internal void DismissFullscreenControls()
    {
        _hideTimer.Stop();
        if (_fullscreenPopup != null) _fullscreenPopup.IsOpen = false;
    }

    private void ShowControls()
    {
        if (_fullScreen && IsVisible && _fullscreenPopup?.IsOpen == false) _fullscreenPopup.IsOpen = true;
        if (_controlsHidden)
        {
            _controlsHidden = false;
            ControlBar.Visibility = Visibility.Visible;
            Video.RefreshCursor();
        }
        _hideTimer.Stop();
        if (_fullScreen && IsVisible) _hideTimer.Start();
    }

    private void HideControls()
    {
        if (!_fullScreen || ControlBar.IsMouseOver || ControlBar.IsKeyboardFocusWithin || ControlBar.IsMouseCaptureWithin) return;
        DismissFullscreenControls();
        _controlsHidden = true;
        Video.RefreshCursor();
    }

    private void ResetVideoZoom() => _previewViewport.Reset();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.D0 or Key.NumPad0)
        {
            ResetVideoZoom();
            e.Handled = true;
            return;
        }
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool handled = true;
        switch (e.Key)
        {
            case Key.Space or Key.K: TogglePlay(); break;
            case Key.Left: SeekRelative(shift ? -1 : -5); break;
            case Key.Right: SeekRelative(shift ? 1 : 5); break;
            case Key.J: SeekRelative(-10); break;
            case Key.L: SeekRelative(10); break;
            case Key.OemComma: _player?.CommandAsync("frame-back-step"); break;
            case Key.OemPeriod: _player?.CommandAsync("frame-step"); break;
            case Key.Home: Seek(0); break;
            case Key.Up: Volume.Nudge(5); break;
            case Key.Down: Volume.Nudge(-5); break;
            case Key.M: Volume.ToggleMute(); break;
            case Key.F or Key.F11 when !_readOnlyPreview: FullScreen_Click(this, e); break;
            case Key.Escape when _fullScreen: FullScreenRequested?.Invoke(false); break;
            case Key.Escape or Key.Back: BackRequested?.Invoke(); break;
            case Key.PageUp: Step(-1); break;
            case Key.PageDown: Step(1); break;
            case Key.E when !_readOnlyPreview: Edit_Click(this, e); break;
            case Key.S when !_readOnlyPreview: Share_Click(this, e); break;
            case Key.Delete when !_readOnlyPreview && !e.IsRepeat: Delete_Click(this, e); break;
            default: handled = false; break;
        }
        e.Handled = handled;
        if (handled) ShowControls();
    }

    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();

#if DEBUG
    internal string DebugState => $"clip={Current?.Title} pos={_mpvTimePos:0.00} duration={_duration:0.00} paused={_paused} fullscreen={_fullScreen}";

    /// <summary>What mpv is showing (page renders can't capture the video window).</summary>
    internal void SaveVideoForRender(string path) => _player?.Command("screenshot-to-file", path, "window");
#endif
}
