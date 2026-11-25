using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;
using QuickClip.Controls;
using QuickClip.Gallery;
using QuickClip.Library;
using ClipBookmark = QuickClip.Gallery.ClipBookmark;
using QuickClip.Media;
using QuickClip.Mpv;
using QuickClip.Recording;
using QuickClip.Shell;
using Container = QuickClip.Media.Container;

namespace QuickClip.Views;

public partial class EditorView : UserControl
{
    private sealed record Choice(string Label, object Value)
    {
        public override string ToString() => Label;
    }

    private const string PlayGlyph = "\uE768";
    private const string PauseGlyph = "\uE769";
    private const int CropOverlayId = 1;
    private const int MessageOverlayId = 2;

    private string? _pendingFile;
    private CancellationTokenSource? _openingSource;
    private readonly AppSettings _settings = AppSettings.Current;
    private readonly TimelineState _timeline = new();
    private readonly CropController _crop = new();
    private readonly ObservableCollection<AudioTrack> _tracks = [];
    private readonly DispatcherTimer _childWindowTimer;
    private readonly DispatcherTimer _audioSyncTimer;
    private readonly DispatcherTimer _soundPreviewTimer;
    private List<AudioTrack> _previewTracks = [];   // the tracks mpv is playing, in its track order
    private readonly List<string> _stalePreviews = [];
    private CancellationTokenSource? _soundCts;

    // Added sounds are previewed from copies already placed on the clip's timeline.
    private static readonly string SoundPreviewDir = Path.Combine(AppProfile.TempDirectory, "sound previews");
    private static readonly HashSet<string> AudioExtensions = new(
        [".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".wma", ".aif", ".aiff", ".ac3", ".eac3", ".dts",
         ".mka", ".amr", ".ape", ".wv", ".caf", ".alac", ".mp2", ".m4b"], StringComparer.OrdinalIgnoreCase);

    private MpvPlayer? _player;
    private readonly VideoPreviewZoomController _previewViewport;
    private PreviewAudio? _previewAudio;
    private MediaInfo? _media;
    private HashSet<string> _encoders = ["libx264", "libx265", "libsvtav1", "libvpx-vp9", "libopus", "libmp3lame"];
    private CancellationTokenSource? _waveCts;
    private CancellationTokenSource? _exportCts;
    private string? _lastExport;
    private List<double>? _keyframes;               // when the open video's keyframes are; null until known
    private CancellationTokenSource? _keyframeCts;

    private bool _paused = true;
    private bool _eof;
    private bool _idle = true;
    private bool _scrubbing;
    private bool _loading;
    private bool _uiReady;
    internal Func<IntPtr, IReadOnlyDictionary<string, string>?, MpvPlayer>? PreviewPlayerFactory { get; set; }
    private bool _refreshingEncoders;
    private string? _pickedEncoder;                  // the encoder chosen in the list, or null to keep the original's codec
    private bool _closed;
    /// <summary>The frame rate choice "Smooth 60 fps": 60 fps with the extra frames blended into motion blur.</summary>
    private const double SmoothFps = -60;
    private sealed record OverwriteUndo(string Clip, DateTime RecycledUtc, ClipDetails OriginalDetails);
    private OverwriteUndo? _undo;
    private int _timePosQueued;
    private double _mpvTimePos;

    /// <summary>File name of the open clip (for the window title), or null.</summary>
    public string? FileTitle { get; private set; }
    public event Action? TitleChanged;
    public event Action? BackRequested;
    // Called when returning from Appearance settings; libmpv's native letterbox is outside WPF resources.
    internal void RefreshTheme() => QueueNativePreviewRepaint();
    internal event Action<string, ClipDetails>? ClipDetailsSaved;
    internal Func<IReadOnlyList<string>>? KnownTags { get; set; }
    internal Func<string?, IReadOnlyList<string>>? AvailableTagsForGame { get; set; }
    internal IClipAnnotationActions AnnotationActions
    {
        get => MetadataEditor.AnnotationActions;
        set => MetadataEditor.AnnotationActions = value;
    }
    public string? CurrentFile => _media?.Path;
    private string[] _navigationClips = [];

    internal void SetNavigationClips(string[] paths)
    {
        _navigationClips = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        UpdateClipNavigation();
    }

    internal static string? AdjacentClip(IReadOnlyList<string> paths, string? current, int direction)
    {
        if (current == null || direction is not (-1 or 1)) return null;
        for (int index = 0; index < paths.Count; index++)
        {
            if (!string.Equals(paths[index], current, StringComparison.OrdinalIgnoreCase)) continue;
            int next = index + direction;
            return next >= 0 && next < paths.Count ? paths[next] : null;
        }
        return null;
    }

    private bool CanNavigateClips => !_loading && !_deletingMedia && !_exportPreparing &&
        !_resettingDraft && !_leavingClip && _exportCts == null && !_closed;

    private void UpdateClipNavigation()
    {
        if (PreviousClipButton == null || NextClipButton == null) return;
        PreviousClipButton.IsEnabled = CanNavigateClips && AdjacentClip(_navigationClips, CurrentFile, -1) != null;
        NextClipButton.IsEnabled = CanNavigateClips && AdjacentClip(_navigationClips, CurrentFile, 1) != null;
    }

    private async Task NavigateClipAsync(int direction)
    {
        if (CanNavigateClips && AdjacentClip(_navigationClips, CurrentFile, direction) is { } target)
            await OpenAsync(target);
    }

    private async void PreviousClip_Click(object sender, RoutedEventArgs e) => await NavigateClipAsync(-1);
    private async void NextClip_Click(object sender, RoutedEventArgs e) => await NavigateClipAsync(1);

    private bool _viewMode, _fullscreen, _updatingViewSeek;
    private double _inspectorWidth = 330;
    private const double DefaultTimelineHeight = 260;
    private double? _timelineHeight;
    public static readonly DependencyProperty ExpandedTracksProperty =
        DependencyProperty.Register(nameof(ExpandedTracks), typeof(bool), typeof(EditorView));
    public bool ExpandedTracks
    {
        get => (bool)GetValue(ExpandedTracksProperty);
        set => SetValue(ExpandedTracksProperty, value);
    }
    private readonly DispatcherTimer _fullscreenControlsTimer;
    private (double Start, double End)? _appliedLoop;
    private readonly EditorTrimPlayback _trimPlayback = new();
    private bool _trimSeekPending;
    internal event Action<bool>? FullscreenRequested;
    private bool _deletingMedia;
    private string? _openedDraft;

    private Window OwnerWindow => Window.GetWindow(this) ?? Application.Current.MainWindow;

    /// <summary>Opens a file now, or as soon as the player is ready.</summary>
    public Task OpenAsync(string path) => OpenAsync(path, default);

    private async Task OpenAsync(string path, CancellationToken cancellationToken)
    {
        if (_closed || cancellationToken.IsCancellationRequested) return;
        path = Path.GetFullPath(path);
        // Gallery may request a different clip while the previous probe or a confirmed
        // Recycle Bin deletion is still running. Never silently drop the newer request.
        if (_loading || _deletingMedia || _exportPreparing || _resettingDraft)
        {
            if (!_galleryPreviewStaged) QueueSource(path);
            return;
        }
        if (string.Equals(CurrentFile, path, StringComparison.OrdinalIgnoreCase))
        {
            var stamp = _sourceStamp;
            var source = await Task.Run(() => EditorSource.Check(path, stamp, out _), cancellationToken)
                .WaitAsync(cancellationToken);
            if (_closed || _loading || !string.Equals(CurrentFile, path, StringComparison.OrdinalIgnoreCase) ||
                _sourceStamp != stamp) return;
            if (source == EditorSourceState.Replaced && CanOpenAnother())
            {
                await OpenFileAsync(path, flushCurrent: true, cancellationToken);
                return;
            }
            await RefreshSourceAsync().WaitAsync(cancellationToken);
            if (!SourceReady) return;
            await RefreshMetadataAsync().WaitAsync(cancellationToken);
            return;
        }
        if (!_uiReady)
        {
            _pendingFile = path;
            return;
        }
        if (CanOpenAnother()) await OpenFileAsync(path, cancellationToken: cancellationToken);
    }

    private void QueueSource(string path)
    {
        _pendingFile = path;
        if (!_replacingSource) _openingSource?.Cancel();
    }

    private async Task OpenPendingFileAsync()
    {
        if (_loading || _deletingMedia || _exportPreparing || _resettingDraft || _exportCts != null || !_uiReady || _closed || _pendingFile is not { } next) return;
        _pendingFile = null;
        await OpenAsync(next);
    }

    /// <summary>Gives keyboard focus to the editor so its shortcuts work.</summary>
    public void FocusEditor()
    {
        if (!IsVisible || !IsEnabled) return;
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(Root), Root);
        Keyboard.Focus(Root);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private async void DeleteMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_deletingMedia || _loading || _exportPreparing || _resettingDraft || _exportCts != null || _media is not { } media) return;
        if (!SharedReplaySourceProtection.CanMutate(media.Path)) return;
        _deletingMedia = true;
        try
        {
            if (!await TryLeaveClipAsync()) return;
            var result = await ClipDeletion.Current.DeleteAsync([media.Path],
                paths => ClipDeleteDialog.Confirm(OwnerWindow, paths), () => _player?.StopPlayback());
            if (result.Cancelled) return;
            if (result.Deleted == 0)
            {
                ReloadPreview();
                ModalDialog.Show(OwnerWindow, "This clip could not be moved to the Recycle Bin.", "Delete clip",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _waveCts?.Cancel();
            _keyframeCts?.Cancel();
            _soundCts?.Cancel();
            _soundPreviewTimer.Stop();
            _stalePreviews.AddRange(_tracks.Select(t => t.PreviewFile).OfType<string>());
            DeleteStalePreviews();
            _tracks.Clear();
            ClearNativePreview();
            MetadataEditor.Clear();
            _media = null;
            _sourceStamp = null;
            SetSourceState(EditorSourceState.Ready);
            _openedDraft = null;
            ClearEditDraft();
            _undo = null;
            _lastExport = null;
            RevealButton.Visibility = UndoButton.Visibility = Visibility.Collapsed;
            StatusText.Text = "";
            FileTitle = null;
            FileNameText.Text = "No file open";
            FileInfoText.Text = "";
            FavoriteButton.Tag = false;
            MetadataGroup.Visibility = Visibility.Collapsed;
            Timeline.HasMedia = false;
            Timeline.SetBookmarks([]);
            _timeline.Reset(0);
            UpdateViewSeek();
            TitleChanged?.Invoke();
            UpdateUiState();
            BackRequested?.Invoke();
        }
        finally
        {
            _deletingMedia = false;
            DeleteMediaButton.IsEnabled = _media != null && _exportCts == null;
            await OpenPendingFileAsync();
        }
    }

    private void ToggleMode_Click(object sender, RoutedEventArgs e)
    {
        if (MissingSourceOverlay.Visibility == Visibility.Visible) return;
        if (_fullscreen) ExitFullscreen();
        _viewMode = !_viewMode;
        ApplyMode();
    }

    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_media?.Video == null || !SourceReady && !_fullscreen) return;
        SetFullscreen(!_fullscreen);
    }

    internal void ExitFullscreen() => SetFullscreen(false);

    private void SetFullscreen(bool on)
    {
        if (_fullscreen == on) return;
        _fullscreen = on;
        FullscreenRequested?.Invoke(on);
        ApplyMode();
        if (on)
        {
            Root.Focus();
            _player?.CommandAsync("show-text", "Esc or F11 to exit fullscreen", "1600");
            RevealFullscreenControls();
        }
        else
        {
            _fullscreenControlsTimer.Stop();
            ReleaseFullscreenOverlay();
            ShowMessage(null);
        }
    }

    private void RevealFullscreenControls()
    {
        if (!_fullscreen || !IsVisible) return;
        if (_fullscreenOverlay?.IsOpen != true) OpenFullscreenOverlay();
        _fullscreenControlsTimer.Stop();
        _fullscreenControlsTimer.Start();
    }

    private void InspectorDivider_DragCompleted(object sender, DragCompletedEventArgs e) =>
        _inspectorWidth = InspectorColumn.ActualWidth;

    private void TimelineDivider_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeTimeline(-e.VerticalChange);
    }

    private void TimelineDivider_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        ResizeTimeline(e.Key == Key.Up ? 16 : -16);
        e.Handled = true;
    }

    private void ResizeTimeline(double change)
    {
        _timelineHeight = TimelineState.ClampEditorHeight(TimelineSpace, TimelineRow.ActualHeight + change);
        UpdateTimelineHeight();
    }

    private double TimelineSpace => Math.Max(0, Root.ActualHeight - EditorHeader.ActualHeight -
        Transport.ActualHeight - TimelineDivider.ActualHeight);

    private void UpdateTimelineHeight()
    {
        if (TimelineRow == null || TimelineDivider == null || EditorHeader == null || Transport == null) return;
        TimelineRow.Height = _viewMode || _fullscreen ? GridLength.Auto :
            new GridLength(Root.ActualHeight > 0
                ? TimelineState.ClampEditorHeight(TimelineSpace, _timelineHeight ?? DefaultTimelineHeight)
                : DefaultTimelineHeight);
    }

    private void EditorLayout_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTimelineHeight();

    private void Tracks_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var lane = e.OriginalSource is DependencyObject source ? FindParent<WaveformLane>(source) : null;
        TimelineBar.HandleWheel(lane ?? (FrameworkElement)Timeline, _timeline, e);
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        if (OwnerWindow is not { Content: Panel } owner) return;
        var panel = new StackPanel();
        Section("\uE768", "Playback");
        Row("Play / pause", "Space");
        Row("Previous / next frame", "←", "→");
        Row("Seek 1 second", "Shift", "← / →");
        Row("Seek 5 seconds", "Ctrl", "← / →");
        Row("Start / end of clip", "Home", "End");
        Row("Mute / unmute", "M");
        Section("\uE8C6", "Editing");
        Row("Set start / end", "I", "O");
        Row("Jump to start / end of selection", "Shift", "I / O");
        Row("Loop selection", "L");
        Row("Toggle crop", "C");
        Row("Bookmark playhead", "Ctrl", "B");
        Row("Zoom timeline in / out / fit", "+", "−", "0");
        Row("Scroll tracks", "Wheel");
        Row("Zoom timeline", "Ctrl", "Wheel over timeline");
        Row("Zoom preview at pointer / pan / reset", "Ctrl", "Wheel over video / drag / 0");
        Row("Pan timeline", "Shift", "Wheel");
        Section("\uE8E5", "Files & view");
        Row("Open a clip", "Ctrl", "O");
        Row("Export as new file", "Ctrl", "E");
        Row("Save over original", "Ctrl", "S");
        Row("Undo replacement", "Ctrl", "Z");
        Row("Fullscreen", "F11");
        if (!AppProfile.IsPersonal) Row("Switch view mode", "Shift", "F11");
        Row("Exit fullscreen / view mode", "Esc");
        ModalDialog.Run(owner, "Keyboard shortcuts", panel, "Done", null, accent: true, wide: true);

        void Section(string glyph, string title)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 6) };
            var icon = new TextBlock { Text = glyph, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            header.Children.Add(icon);
            header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(header);
        }

        void Row(string description, params string[] keys)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            var caps = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(caps, 1);
            row.Children.Add(caps);
            foreach (string key in keys)
            {
                var cap = new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
                    Margin = new Thickness(3, 0, 0, 0), Padding = new Thickness(6, 3, 6, 3),
                    Child = new TextBlock { Text = key, FontWeight = FontWeights.Medium } };
                cap.SetResourceReference(Border.BackgroundProperty, "ElevatedSurfaceBrush");
                cap.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                caps.Children.Add(cap);
            }
            panel.Children.Add(row);
        }
    }

    private void ApplyMode()
    {
        bool editing = !_viewMode && !_fullscreen;
        Inspector.Visibility = TracksArea.Visibility = EditControls.Visibility =
            InspectorDivider.Visibility = TimelineDivider.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        EditorHeader.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        FullscreenButton.Content = _fullscreen ? "\uE73F" : "\uE740";
        FullscreenButton.ToolTip = _fullscreen ? "Exit fullscreen (Esc / F11)" : "Fullscreen (F11)";
        System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, _fullscreen ? "Exit fullscreen" : "Fullscreen");
        Root.Margin = _fullscreen ? new Thickness(0) : new Thickness(12);
        Transport.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        ViewSeek.Visibility = _viewMode && !_fullscreen ? Visibility.Visible : Visibility.Collapsed;
        InspectorGap.Width = new GridLength(editing ? 8 : 0);
        InspectorColumn.MinWidth = editing ? 250 : 0;
        InspectorColumn.Width = new GridLength(editing ? Math.Min(_inspectorWidth, Math.Max(250, Root.ActualWidth - 350)) : 0);
        UpdateTimelineHeight();
        Root.Margin = new Thickness(_fullscreen ? 0 : 12);
        Root.Background = _fullscreen ? Brushes.Black : null;
        ModeButton.Content = _viewMode ? "Edit mode" : "View mode";
        UpdateViewSeek();
        Root.Focus();
    }

    private void UpdateViewSeek()
    {
        if (!_viewMode && !_fullscreen) return;
        _updatingViewSeek = true;
        ViewSeek.IsEnabled = _media != null && SourceReady;
        ViewSeek.Maximum = Math.Max(0, _timeline.Duration);
        ViewSeek.Value = _timeline.Position;
        if (_fullscreen && _fullscreenSeek != null && _fullscreenPlay != null)
        {
            _fullscreenSeek.IsEnabled = _media != null && SourceReady;
            _fullscreenSeek.Maximum = Math.Max(0, _timeline.Duration);
            if (!_fullscreenSeek.IsMouseCaptureWithin) _fullscreenSeek.Value = _timeline.Position;
            _fullscreenPlay.Content = _paused ? PlayGlyph : PauseGlyph;
            _fullscreenPlay.IsEnabled = _previewReady && SourceReady;
            if (_fullscreenTime != null) _fullscreenTime.Text = Fmt.Time(_timeline.Position, millis: false);
            if (_fullscreenDuration != null) _fullscreenDuration.Text = " / " + Fmt.Time(_timeline.Duration, millis: false);
        }
        _updatingViewSeek = false;
    }

    private void ViewSeek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if ((_viewMode || _fullscreen) && !_updatingViewSeek && _media != null) Seek(e.NewValue);
    }

    public EditorView()
    {
        InitializeComponent();
        MetadataEditor.AutoSaveEnabled = AppProfile.IsPersonal;
        MetadataEditor.CloseButtonVisible = false;
        if (AppProfile.IsPersonal)
        {
            MetadataEditor.FavoriteBox.Visibility = Visibility.Collapsed;
            ModeButton.Visibility = Visibility.Collapsed;
        }
        MetadataEditor.AutoSaved += OnDetailsSaved;
        MetadataEditor.Saved += OnDetailsSaved;
        _draftTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background,
            async (_, _) =>
            {
                _draftTimer!.Stop();
                if (_exportCts == null) await FlushEditDraftAsync();
            }, Dispatcher) { IsEnabled = false };
        MetadataEditor.KnownTags = () => KnownTags?.Invoke() ?? [];
        MetadataEditor.AvailableTagsForGame = gameId => AvailableTagsForGame?.Invoke(gameId) ?? KnownTags?.Invoke() ?? [];
        MetadataEditor.SeekBookmark = seconds => OnSeekRequested(seconds, true);
        MetadataEditor.BookmarksChanged += Timeline.SetBookmarks;
        Timeline.BookmarkActivated += mark =>
        {
            OnSeekRequested(mark.Seconds, true);
            MetadataGroup.IsExpanded = true;
            MetadataEditor.QueueBookmarkFocus(mark.Seconds);
        };
        FavoriteButton.Visibility = AppProfile.IsPersonal ? Visibility.Visible : Visibility.Collapsed;

        TrackList.ItemsSource = _tracks;
        Timeline.State = _timeline;
        Timeline.SeekRequested += OnSeekRequested;
        // Routed from lanes inside THIS Editor's visual tree, instead of a
        // process-wide static event retaining every closed EditorView forever.
        AddHandler(WaveformLane.SeekRequestedEvent, new RoutedEventHandler((_, e) =>
        {
            if (e is not WaveformSeekEventArgs seek) return;
            OnSeekRequested(seek.Seconds, seek.Final);
            e.Handled = true;
        }));
        _timeline.SelectionChanged += OnSelectionChanged;
        _timeline.PositionChanged += () => { if (_paused) QueueEditDraft(); };
        _crop.Changed += OnCropChanged;

        Video.CursorQuery = (x, y) => _fullscreen ? (_fullscreenControlsHidden ? -1 : VideoHost.IDC_ARROW)
            : _media?.Video == null ? VideoHost.IDC_ARROW : _crop.CursorAt(x, y);
        Video.VideoMouseDown += OnVideoMouseDown;
        _previewViewport = new VideoPreviewZoomController(Video, () => _player,
            () => _media?.Video != null && !_crop.Enabled,
            () => _media?.Video == null ? 0 : _media.Video.Width / (double)Math.Max(1, _media.Video.Height));
        Root.PreviewMouseWheel += (_, e) => _previewViewport.HandleWpfWheel(e);
        Video.VideoContextRequested += () => Dispatcher.BeginInvoke(new Action(OpenVideoContext));
        _fullscreenControlsTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.5), DispatcherPriority.Background, (_, _) =>
        {
            if (_videoContext?.IsOpen == true) return;
            if (_fullscreenOverlay?.Child is UIElement controls &&
                (controls.IsMouseOver || controls.IsKeyboardFocusWithin || controls.IsMouseCaptureWithin)) return;
            _fullscreenControlsTimer!.Stop();
            HideFullscreenOverlay();
            if (_fullscreen)
            {
                _fullscreenControlsHidden = true;
                Video.RefreshCursor();
                ShowMessage(null);
            }
        }, Dispatcher) { IsEnabled = false };
        Root.MouseMove += (_, _) => RevealFullscreenControls();
        Root.SizeChanged += (_, _) =>
        {
            if (_fullscreenOverlay?.IsOpen == true && _fullscreenOverlay.Child is FrameworkElement surface)
                Controls.FullscreenPopup.UpdateWidth(_fullscreenOverlay, surface, Root.ActualWidth);
        };
        Video.VideoMouseMove += (x, y) =>
        {
            if ((x, y) != _fullscreenLastMouse)
            {
                _fullscreenLastMouse = (x, y);
                RevealFullscreenControls();
            }
            if (!_fullscreen && _crop.Enabled) _crop.MouseMove(x, y);
        };
        Video.VideoMouseUp += (_, _) => { if (_crop.Enabled) _crop.MouseUp(); };

        // mpv creates (and may recreate) its child window asynchronously; keep it disabled so clicks reach us.
        _childWindowTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
            (_, _) => Video.DisableChildWindows(), Dispatcher) { IsEnabled = false };
        _audioSyncTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background,
            (_, _) => SyncPreviewAudio(), Dispatcher) { IsEnabled = false };
        // A moved sound is placed again for the preview once it has stayed put for a moment.
        _soundPreviewTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background,
            (_, _) => RenderSoundPreviews(), Dispatcher) { IsEnabled = false };

        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += OnPreviewMouseDown;
        Drop += OnDrop;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Loaded += OnLoaded;
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible && AppProfile.IsPersonal && _settings.BasicSettings) EncodingExpander.Visibility = Visibility.Collapsed;
            else if (IsVisible && _media != null) UpdateUiState();
            if (!IsVisible)
            {
                if (_videoContext is { } menu) menu.IsOpen = false;
                HideFullscreenOverlay();
                _player?.SetProperty("pause", true);
            }
            else
            {
                if (!_pagePreviewSuspended) await RefreshSourceAsync();
                QueueNativePreviewRepaint();
            }
        };

        foreach (var combo in new[] { AspectCombo, FormatCombo, EncoderCombo, QualityCombo, ResolutionCombo, FpsCombo, AudioBitrateCombo })
            combo.DropDownClosed += ComboBox_DropDownClosed;

        InitOptionLists();
        UpdateUiState();
    }

    // ------------------------------------------------------------------------------------------
    // Startup / shutdown
    // ------------------------------------------------------------------------------------------

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Loaded is also raised when WPF invalidates a theme/template. It is
        // not a lifetime boundary for the decoder or the editing session.
        if (_player != null)
        {
            QueueNativePreviewRepaint();
            return;
        }
        if (!_galleryPreviewStaged && _previewInitialization?.Task.IsCompleted != false)
            await EnsurePreviewInitializedAsync();
    }

    private Task<bool> EnsurePreviewInitializedAsync()
    {
        if (_closed) return Task.FromResult(false);
        if (_previewInitialization is { Task.IsCompleted: false } current)
            return current.Task;
        if (_player != null) return Task.FromResult(true);

        var attempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _previewInitialization = attempt;
        _ = InitializePreviewAsync(attempt);
        return attempt.Task;
    }

    private async Task InitializePreviewAsync(TaskCompletionSource<bool> attempt)
    {
        try
        {
            await Video.Created;
            if (_closed)
            {
                attempt.TrySetResult(false);
                return;
            }
            IReadOnlyDictionary<string, string>? options = _pagePreviewSuspended
                ? new Dictionary<string, string> { ["force-window"] = "no" } : null;
            _player = PreviewPlayerFactory is { } create
                ? create(Video.Hwnd, options) : new MpvPlayer(Video.Hwnd, options);
            _previewAudio = new PreviewAudio(_player);
            _player.PropertyChanged += OnMpvProperty;
            _player.EventReceived += OnMpvEvent;
            _player.PreviewReadyOrFailed += OnMpvPreviewReadyOrFailed;
        }
        catch (Exception ex)
        {
            attempt.TrySetResult(false);
            Log.Failure(DiagnosticCategory.Editor, "mpv init failed", ex);
            if (!_closed && !_galleryPreviewStaged)
                ModalDialog.Show(OwnerWindow, "The video preview could not be started:\n\n" + ex.Message, "QuickClip", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        AttachSourceEvents();
        // VideoHost.Created only completes when the host is first presented.
        // Once libmpv is initialized with that real HWND, hide the idle native
        // surface and show the WPF-owned placeholder until verified playback restart.
        Video.Visibility = Visibility.Hidden;
        EmptySourceHint.Visibility = Visibility.Visible;
        _ = Task.Run(() => DeletePreviews(olderThan: TimeSpan.FromDays(1)));

        // Personal clips start with looping off; looping is an explicit per-editor choice.
        LoopToggle.IsChecked = AppProfile.IsPersonal ? false : _settings.Loop;
        _uiReady = true;
        attempt.TrySetResult(true);

        if (_pendingFile != null)
        {
            var file = _pendingFile;
            _pendingFile = null;
            await OpenFileAsync(file);
        }

        _encoders = await VideoEncoders.GetAvailableAsync();
        RefreshEncoderList();
    }

    /// <summary>Stops playback and any export. Returns false if the user chose to keep an export running.</summary>
    public async Task<bool> CloseAsync()
    {
        if (_closed) return true;
        if (_deletingMedia || _loading || _exportPreparing || _resettingDraft || _replacingSource) return false;
        if (_exportCts != null)
        {
            var answer = ModalDialog.Show(OwnerWindow, "An export is still running. Cancel it and close?", "QuickClip",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return false;
            _exportCts.Cancel();
        }

        if (!await TryLeaveClipAsync(closing: true)) return false;
        _draftTimer.Stop();
        _closed = true;
        _previewInitialization?.TrySetResult(false);
        ReleaseFullscreenOverlay();
        _fullscreenControlsTimer.Stop();
        Loaded -= OnLoaded;
        DetachSourceEvents();
        SaveSettings();
        _waveCts?.Cancel();
        _keyframeCts?.Cancel();
        _soundCts?.Cancel();
        _childWindowTimer.Stop();
        _audioSyncTimer.Stop();
        _soundPreviewTimer.Stop();
        HidePreviewProgress();

        // mpv tears down its child window during shutdown, which needs this thread to keep pumping.
        var player = _player;
        _player = null;
        _previewAudio = null;
        if (player != null)
        {
            player.PropertyChanged -= OnMpvProperty;
            player.EventReceived -= OnMpvEvent;
            player.PreviewReadyOrFailed -= OnMpvPreviewReadyOrFailed;
            await Task.Run(player.Dispose);
        }
        ReleaseSharedPreview();
        foreach (var file in _stalePreviews.Concat(_tracks.Select(t => t.PreviewFile).OfType<string>())) TryDelete(file);
        return true;
    }

    private void SaveSettings()
    {
        if (!AppProfile.IsPersonal) _settings.Loop = LoopToggle.IsChecked == true;
        if (FormatCombo.SelectedItem is Choice f) _settings.Format = (string)f.Value;
        if (AudioBitrateCombo.SelectedItem is Choice ab) _settings.AudioBitrate = (int)ab.Value;
        if (double.TryParse(TargetSizeBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var mb) && mb > 0)
            _settings.TargetSizeMB = mb;
        _settings.Save();
    }

    private void ShowClipTitle(ClipDetails details)
    {
        FileTitle = details.Title ?? Path.GetFileName(CurrentFile);
        FileNameText.Text = FileTitle;
        FavoriteButton.Tag = details.IsFavorite;
        TitleChanged?.Invoke();
    }

    // ------------------------------------------------------------------------------------------
    // Opening files
    // ------------------------------------------------------------------------------------------

    private async void Open_Click(object sender, RoutedEventArgs e) => await PromptOpenAsync();

    private bool CanOpenAnother()
    {
        if (_deletingMedia) return false;
        if (_exportCts == null) return true;
        if (!_galleryPreviewStaged)
            ModalDialog.Show(OwnerWindow, "Please wait for the export to finish first.", "QuickClip", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private async Task PromptOpenAsync()
    {
        if (!CanOpenAnother()) return;
        var exts = string.Join(";", ShellIntegration.Extensions.Select(x => "*" + x));
        var dlg = new OpenFileDialog
        {
            Title = "Open a video or audio file",
            Filter = $"Media files|{exts}|All files|*.*",
            InitialDirectory = _media != null ? Path.GetDirectoryName(_media.Path) : _settings.LastFolder,
        };
        if (dlg.ShowDialog(OwnerWindow) == true)
            await OpenAsync(dlg.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        bool sounds = files && DropAddsSounds(e);
        SoundDropHint.Visibility = sounds ? Visibility.Visible : Visibility.Collapsed;
        if (sounds) SoundDropText.Text = DropOverLanes(e, out double t) ? $"Drop to add as a sound starting at {Fmt.Time(t)}" : "Drop to add as a sound at the playhead";
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var p = e.GetPosition(this);
        if (p.X <= 0 || p.Y <= 0 || p.X >= ActualWidth || p.Y >= ActualHeight) SoundDropHint.Visibility = Visibility.Collapsed;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        SoundDropHint.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (DropAddsSounds(e))
        {
            await AddSoundsAsync(files, DropOverLanes(e, out double t) ? t : SoundStart());
            return;
        }
        if (CanOpenAnother()) await OpenFileAsync(files[0]);
    }

    /// <summary>With a clip open, audio files dropped anywhere, and any file dropped on the tracks, become added sounds.</summary>
    private bool DropAddsSounds(DragEventArgs e) =>
        _media != null && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files
        && (IsOver(TracksArea, e) || files.All(f => AudioExtensions.Contains(Path.GetExtension(f))));

    /// <summary>Whether the drop is over the timeline or the waveforms, and the time there.</summary>
    private bool DropOverLanes(DragEventArgs e, out double time)
    {
        double x = e.GetPosition(Timeline).X;
        time = _timeline.XToTime(x, Timeline.ActualWidth);
        return IsOver(TracksArea, e) && x >= 0 && x <= Timeline.ActualWidth;
    }

    private static bool IsOver(FrameworkElement element, DragEventArgs e)
    {
        var p = e.GetPosition(element);
        return p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
    }

    private async Task OpenFileAsync(string path, bool flushCurrent = false, CancellationToken cancellationToken = default)
    {
        if (_loading || _deletingMedia || _exportPreparing || _resettingDraft)
        {
            QueueSource(path);
            return;
        }
        _loading = true;
        bool enabled = IsEnabled;
        IsEnabled = false;
        try
        {
            if ((flushCurrent || !string.Equals(CurrentFile, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) &&
                !await TryLeaveClipAsync()) return;
            if (_pendingFile != null && !_replacingSource) return;
            path = Path.GetFullPath(path);
            using var operation = Log.Begin(DiagnosticCategory.Editor, "Editor source probe");
            if (cancellationToken.IsCancellationRequested) return;
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _openingSource = opening;
            var token = opening.Token;
            _probingSource = true;
            if (ShouldLoadNativePreview) ShowPreviewLoading();
            var previousTitle = FileNameText.Text;
            var previousWindowTitle = FileTitle;
            FileTitle = null;
            FileNameText.Text = "Opening recording…";
            TitleChanged?.Invoke();
            MediaInfo info;
            FileStamp stamp;
            ClipDetails details;
            StoredClipDraft? storedDraft;
            EditorRecovery? recovery = null;
            bool opened = false;
            try
            {
                var checkedSource = await Task.Run(() =>
                {
                    var state = EditorSource.Check(path, null, out var opened);
                    return (state, opened);
                }, token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                var source = checkedSource.state;
                stamp = checkedSource.opened;
                if (source != EditorSourceState.Ready) throw new IOException(EditorSource.Message(source));
                if (!_galleryPreviewStaged) Mouse.OverrideCursor = Cursors.AppStarting;
                info = await MediaInfo.ProbeAsync(path, token);
                token.ThrowIfCancellationRequested();
                details = await ReadMetadataAsync(path, stamp, token, info.EmbeddedCreationTime)
                    ?? throw new IOException("The recording changed while opening it.");
                token.ThrowIfCancellationRequested();
                storedDraft = await ReadEditDraftAsync(path, stamp);
                token.ThrowIfCancellationRequested();
                if (AppProfile.IsPersonal)
                {
                    try { recovery = await Task.Run(() => EditorRecovery.Read(stamp)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    {
                        Log.Failure(DiagnosticCategory.Editor, "Could not read editor recovery", ex);
                    }
                }
                source = await Task.Run(() => EditorSource.Check(path, stamp, out _), token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (source != EditorSourceState.Ready) throw new IOException(EditorSource.Message(source));
                if (_pendingFile != null && !_replacingSource)
                {
                    operation?.Cancel();
                    return;
                }
                opened = true;
                ResetVideoZoom();
                operation?.Complete();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                operation?.Cancel();
                return;
            }
            catch (Exception ex)
            {
                if (_pendingFile != null && !_replacingSource) return;
                if (_galleryPreviewStaged)
                    Log.Failure(DiagnosticCategory.Editor, "Could not open the staged source", ex);
                else
                    ModalDialog.Show(OwnerWindow, $"Couldn't open \"{Path.GetFileName(path)}\":\n\n{ex.Message}", "QuickClip", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            finally
            {
                if (!_galleryPreviewStaged) Mouse.OverrideCursor = null;
                _openingSource = null;
                _probingSource = false;
                if (!opened)
                {
                    HidePreviewProgress();
                    FileNameText.Text = previousTitle;
                    FileTitle = previousWindowTitle;
                    TitleChanged?.Invoke();
                    if (_previewReady)
                    {
                        if (!_galleryPreviewStaged) RevealNativePreview();
                    }
                    else if (_media == null)
                        EmptySourceHint.Text = "Open a video or drop it here";
                    else if (_previewEntry != 0 && _pendingFile == null)
                        ReloadPreview();
                }
            }

            StopSourcePreview(keepLoading: true);
            bool differentClip = !string.Equals(_media?.Path, path, StringComparison.OrdinalIgnoreCase);
            _media = info;
            _sourceStamp = stamp;
            _sourceState = EditorSourceState.Ready;
            _sourceSuspended = false;
            Video.Visibility = Visibility.Hidden;
            UnavailableSource.Visibility = MissingSourceOverlay.Visibility = Visibility.Collapsed;
            SetRecoveryInteraction(false);
            if (differentClip && (_viewMode || _fullscreen))
            {
                _viewMode = false;
                ExitFullscreen();
                ApplyMode();
            }
            _settings.LastFolder = Path.GetDirectoryName(path);
            _lastExport = null;
            _undo = null;
            RevealButton.Visibility = Visibility.Collapsed;
            UndoButton.Visibility = Visibility.Collapsed;
            if (!_galleryPreviewStaged) RestoreGalleryUndo();
            StatusText.Text = "";

            ShowClipTitle(details);
            FileNameText.ToolTip = path;
            FileInfoText.Text = info.Summary;
            MetadataGroup.Visibility = AppProfile.IsPersonal ? Visibility.Visible : Visibility.Collapsed;
            if (AppProfile.IsPersonal)
            {
                MetadataEditor.Open(path, details, duration: info.Duration, source: stamp);
                if (differentClip) MetadataGroup.IsExpanded = true;
            }

            _soundCts?.Cancel();
            _soundPreviewTimer.Stop();
            foreach (var t in _tracks)
            {
                t.Changed -= OnTrackChanged;
                t.Moved -= OnSoundMoved;
                t.RemoveRequested -= RemoveSound;
                if (t.PreviewFile != null) _stalePreviews.Add(t.PreviewFile);
            }
            _tracks.Clear();
            int editableAudioOrdinal = 0;
            foreach (var a in info.EditableAudio)
            {
                var track = new AudioTrack(a, _timeline, info.Duration);
                if (QuickClip.Recording.RecordingAudioMix.ForStream(details, a, editableAudioOrdinal++) is int mixPercent)
                    track.Volume = mixPercent / 100.0;
                track.Changed += OnTrackChanged;
                _tracks.Add(track);
            }
            UpdateTrackHeader();

            _eof = false;
            _timeline.Reset(info.Duration);
            Timeline.HasMedia = true;
            if (AppProfile.IsPersonal) LoopToggle.IsChecked = false;

            _crop.Reset(info.Video?.Width ?? 0, info.Video?.Height ?? 0);
            CropCheck.IsChecked = false;
            AspectCombo.SelectedIndex = 0;
            SetUpEditDraft(storedDraft);
            OfferRecovery(recovery);
            _trimPlayback.Reset(_timeline.Position, _timeline.Out);

            if (_player != null && ShouldLoadNativePreview)
            {
                ReactivateNativePreview();
                _player.StopPlayback();
                _player.SetList("audio-files", []);
                SetPreviewStart();
                ConfigurePreviewAudio();
                _player.SetProperty("pause", true);
                LoadNativePreview(path);
            }
            ShowMessage(info.Video == null ? "♪  Audio only" : null);

            StartWaveforms();
            _ = LoadKeyframesAsync(info);
            // Every clip starts out copied as it is, whatever the last one was exported as.
            Select(QualityCombo, "original");
            Select(ResolutionCombo, 0);
            FpsCombo.SelectedItem = null;
            EncoderCombo.SelectedItem = null;
            _pickedEncoder = null;
            RefreshFormatList();
            RefreshFpsList();
            RefreshEncoderList();
            UpdateUiState();
            _openedDraft = AppProfile.IsPersonal ? null : DraftSignature();
            UpdateViewSeek();
        }
        finally
        {
            _loading = false;
            IsEnabled = enabled;
            UpdateClipNavigation();
            if (IsVisible) Root.Focus();
            if (_sourceSuspended && !ClipDeletion.Current.Busy) await RefreshSourceAsync();
            await OpenPendingFileAsync();
        }
    }

    /// <summary>Finds the video's keyframes: a trimmed clip can be copied rather than re-encoded when it starts on one.</summary>
    private async Task LoadKeyframesAsync(MediaInfo media)
    {
        _keyframeCts?.Cancel();
        _keyframes = null;
        if (media.Video == null) return;
        var cts = _keyframeCts = new CancellationTokenSource();
        try
        {
            var times = await MediaInfo.KeyframesAsync(media, cts.Token);
            if (cts.IsCancellationRequested || _media != media) return;
            _keyframes = times;
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Editor, "Listing the keyframes failed", ex);
        }
    }

    private void StartWaveforms()
    {
        if (_media == null) return;
        _waveCts = new CancellationTokenSource();
        foreach (var track in _tracks) StartWaveform(track, _media.Path);
    }

    private void StartWaveform(AudioTrack t, string file)
    {
        var token = _waveCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await Waveform.ExtractAsync(file, t.Info.Index, t.Waveform,
                    () => Dispatcher.BeginInvoke(t.NotifyWaveformUpdated, DispatcherPriority.Background), token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Failure(DiagnosticCategory.Editor, "Loading an audio waveform failed", ex);
            }
        });
    }

    private void UpdateTrackHeader() => AudioHeader.Text = _tracks.Count switch
    {
        0 => "NO AUDIO TRACKS",
        1 => "AUDIO TRACK",
        _ => $"AUDIO TRACKS ({_tracks.Count})",
    };

    // ------------------------------------------------------------------------------------------
    // Added sounds: other files' audio as more tracks, each starting anywhere on the clip's timeline
    // ------------------------------------------------------------------------------------------

    /// <summary>Where a sound added without a drop position starts: the playhead, or the beginning when that's at the end.</summary>
    private double SoundStart() => _timeline.Position >= _timeline.Duration - 0.05 ? 0 : _timeline.Position;

    private async void AddSound_Click(object sender, RoutedEventArgs e)
    {
        if (_media == null) return;
        var audio = string.Join(";", AudioExtensions.Select(x => "*" + x));
        var video = string.Join(";", ShellIntegration.Extensions.Where(x => !AudioExtensions.Contains(x)).Select(x => "*" + x));
        var dlg = new OpenFileDialog
        {
            Title = "Add a sound",
            Filter = $"Sounds and music|{audio}|Videos (adds their sound)|{video}|All files|*.*",
            Multiselect = true,
            InitialDirectory = _settings.SoundFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;
        _settings.SoundFolder = Path.GetDirectoryName(dlg.FileNames[0]);
        await AddSoundsAsync(dlg.FileNames, SoundStart());
    }

    private async Task AddSoundsAsync(IReadOnlyList<string> paths, double start)
    {
        var media = _media;
        if (media == null) return;
        foreach (var path in paths)
        {
            MediaInfo info;
            try
            {
                Mouse.OverrideCursor = Cursors.AppStarting;
                info = await MediaInfo.ProbeAsync(Path.GetFullPath(path));
            }
            catch (Exception ex)
            {
                ModalDialog.Show(OwnerWindow, $"Couldn't add \"{Path.GetFileName(path)}\":\n\n{ex.Message}", "QuickClip", MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (_media != media) return; // another file was opened meanwhile
            if (info.Audio.Count == 0 || info.Duration <= 0)
            {
                ModalDialog.Show(OwnerWindow, $"\"{Path.GetFileName(path)}\" has no sound to add.", "QuickClip", MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }

            var a = info.Audio[0];
            var stream = new AudioStreamInfo
            {
                Index = a.Index, Ordinal = _tracks.Count, Codec = a.Codec, Channels = a.Channels, ChannelLayout = a.ChannelLayout,
                SampleRate = a.SampleRate, BitRate = a.BitRate, Language = a.Language, Title = Path.GetFileNameWithoutExtension(path),
            };
            var track = AudioTrack.ForSound(info.Path, stream, info.Duration, _timeline, start);
            track.Changed += OnTrackChanged;
            track.Moved += OnSoundMoved;
            track.RemoveRequested += RemoveSound;
            _tracks.Add(track);
            StartWaveform(track, info.Path);
            Log.Event(DiagnosticCategory.Editor, "Sound added to the editor");
        }
        UpdateTrackHeader();
        UpdateUiState();
        RenderSoundPreviews();
    }

    private void RemoveSound_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrack t }) RemoveSound(t);
    }

    private void RemoveSound(AudioTrack track)
    {
        if (!track.IsSound || !_tracks.Remove(track)) return;
        track.Changed -= OnTrackChanged;
        track.Moved -= OnSoundMoved;
        track.RemoveRequested -= RemoveSound;
        if (track.PreviewFile != null) _stalePreviews.Add(track.PreviewFile);
        UpdateTrackHeader();
        UpdateUiState();
        if (_previewTracks.Contains(track)) ReloadPreview();
    }

    private void OnSoundMoved(AudioTrack track)
    {
        UpdateSummary();
        if (_pagePreviewSuspended) return;
        _soundPreviewTimer.Stop();
        _soundPreviewTimer.Start();
    }

    /// <summary>Places every new or moved sound for the preview, then plays them along with the clip.</summary>
    private async void RenderSoundPreviews()
    {
        _soundPreviewTimer.Stop();
        if (_media == null || _pagePreviewSuspended) return;
        var pending = _tracks.Where(t => t.IsSound && (t.PreviewFile == null || t.PreviewOffset != t.Offset)).ToList();
        if (pending.Count == 0) return;
        _soundCts?.Cancel();
        var cts = new CancellationTokenSource();
        _soundCts = cts;
        double duration = _media.Duration;
        try
        {
            Directory.CreateDirectory(SoundPreviewDir);
            var placed = await Task.WhenAll(pending.Select(async t =>
            {
                double offset = t.Offset;
                string file = Path.Combine(SoundPreviewDir, $"{Guid.NewGuid():N}.flac");
                await AddedSound.RenderPreviewAsync(t.SoundPath!, t.Info.Index, offset, duration, file, cts.Token);
                return (Track: t, File: file, Offset: offset);
            }));
            if (cts.IsCancellationRequested)
            {
                _stalePreviews.AddRange(placed.Select(p => p.File));
                return;
            }
            foreach (var (t, file, offset) in placed)
            {
                if (!_tracks.Contains(t))
                {
                    _stalePreviews.Add(file); // removed meanwhile
                    continue;
                }
                if (t.PreviewFile != null) _stalePreviews.Add(t.PreviewFile);
                t.PreviewFile = file;
                t.PreviewOffset = offset;
            }
            if (!_pagePreviewSuspended) ReloadPreview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Editor, "Placing a sound for the preview failed", ex);
            StatusText.Text = "A sound couldn't be prepared for the preview. Exporting may still work.";
        }
        finally
        {
            if (_soundCts == cts) _soundCts = null;
            cts.Dispose();
        }
    }

    /// <summary>Loads the clip again, where it was, with the added sounds' placed copies as extra tracks.</summary>
    private void ReloadPreview()
    {
        if (_player == null || _media == null || !SourceReady || !ShouldLoadNativePreview) return;
        ReactivateNativePreview();
        _previewReady = false;
        PlayButton.IsEnabled = false;
        ShowPreviewLoading();
        var sounds = _tracks.Where(t => t.IsSound && t.PreviewFile != null).Select(t => t.PreviewFile!);
        _player.StopPlayback(); // the new track setup only fits the reloaded file
        _player.SetList("audio-files", sounds);
        ConfigurePreviewAudio();
        SetPreviewStart();
        _player.SetProperty("pause", _paused);
        _eof = false;
        LoadNativePreview(_media.Path);
    }

    /// <summary>Deletes placed sound copies the preview no longer plays (or, at startup, any left over from before).</summary>
    private void DeleteStalePreviews()
    {
        _stalePreviews.RemoveAll(file =>
        {
            try { File.Delete(file); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch { return false; } // still open; try again next time
        });
    }

    private static void DeletePreviews(TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(SoundPreviewDir)) return;
            foreach (var file in Directory.GetFiles(SoundPreviewDir, "*.flac"))
                if (DateTime.Now - File.GetLastWriteTime(file) > olderThan)
                    try { File.Delete(file); } catch { }
        }
        catch { }
    }

    // ------------------------------------------------------------------------------------------
    // Preview audio: every track is decoded and mixed live with its own volume.
    // ------------------------------------------------------------------------------------------

    private void ConfigurePreviewAudio()
    {
        if (_media == null) return;
        _audioSyncTimer.Stop();
        // The clip's own tracks, then the added sounds that are ready (mpv numbers external tracks after the file's).
        _previewTracks = [.. _tracks.Where(t => !t.IsSound || t.PreviewFile != null)];
        // A hybrid file's aid1 is a composite, intentionally hidden from the
        // editable tracks. Added sounds start AFTER every embedded audio stream.
        var aids = new List<int>(_previewTracks.Count);
        int external = 0;
        foreach (var track in _previewTracks)
            aids.Add(track.IsSound ? _media.Audio.Count + ++external : track.Info.Ordinal + 1);
        _previewAudio?.Configure(aids, i => PreviewVolume(_previewTracks[i]));
    }

    /// <summary>Makes the current volumes stick across mpv rebuilding its filters (it does on every seek).</summary>
    private void SyncPreviewAudio()
    {
        _audioSyncTimer.Stop();
        if (_media != null) _previewAudio?.Sync(_previewTracks.Count, i => PreviewVolume(_previewTracks[i]));
    }

    private double PreviewVolume(AudioTrack t)
    {
        bool anySolo = _tracks.Any(x => x.Solo);
        if (anySolo) return t.Solo ? t.Volume : 0;
        return t.Include ? t.Volume : 0;
    }

    private void ApplyPreviewVolumes()
    {
        if (_previewAudio == null || _pagePreviewSuspended) return;
        _previewAudio.SetLive(_previewTracks.Count, i => PreviewVolume(_previewTracks[i]));
        _audioSyncTimer.Stop();
        _audioSyncTimer.Start();
    }

    private void OnTrackChanged(AudioTrack track)
    {
        ApplyPreviewVolumes();
        UpdateSummary();
        QueueEditDraft();
    }

    private void VolumeSlider_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrack t }) t.Volume = 1;
    }

    private void Transport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Natural widths (a measure against the column width would be clipped to it).
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        PlaybackControls.Measure(unbounded);
        EditControls.Measure(unbounded);
        bool oneLine = PlaybackControls.DesiredSize.Width + EditControls.DesiredSize.Width + 16 <= Transport.ActualWidth;
        Grid.SetRow(EditControls, oneLine ? 0 : 1);
        Grid.SetColumn(EditControls, oneLine ? 1 : 0);
        Grid.SetColumnSpan(EditControls, oneLine ? 1 : 2);
        EditControls.Margin = new Thickness(0, oneLine ? 0 : 8, 0, 0);
        UpdateTimelineHeight();
    }

    // ------------------------------------------------------------------------------------------
    // mpv events (arrive on mpv's thread)
    // ------------------------------------------------------------------------------------------

    private void OnMpvProperty(string name, object? value)
    {
        if (name == "time-pos")
        {
            // Coalesce: at most one pending UI update for the (frequent) position changes.
            if (value is not double position) return;
            _mpvTimePos = position;
            if (Interlocked.Exchange(ref _timePosQueued, 1) == 0)
                Dispatcher.BeginInvoke(FlushTimePos, DispatcherPriority.Input);
            return;
        }
        Dispatcher.BeginInvoke(() => HandleMpvProperty(name, value));
    }

    private void FlushTimePos()
    {
        _timePosQueued = 0;
        if (_closed || _media == null || _scrubbing || !SourceReady || !_previewReady) return;
        double t = _mpvTimePos;
        // The UI coalesces time-pos notifications. Confirm a candidate boundary
        // against the live player before pausing; do not stop on a scrub/seek.
        if (_trimPlayback.ShouldPause(t, _timeline.Out, _timeline.Duration,
                !_paused, LoopToggle.IsChecked == true, _trimSeekPending) &&
            _player is { } player && player.GetString("seeking") != "yes" &&
            player.GetDouble("time-pos") is double current &&
            current >= _timeline.Out && player.SetProperty("pause", true))
        {
            _trimPlayback.MarkPaused();
            _paused = true;
            PlayButton.Content = PlayGlyph;
            if (_fullscreenPlay != null) _fullscreenPlay.Content = PlayGlyph;
            // Snap back to the requested boundary if a coalesced update overshot.
            // This internal seek must not rearm the one-shot stop.
            Seek(_timeline.Out, resetTrimStop: false);
            return;
        }
        _timeline.SetPosition(t);
        ApplyLoop();
        if (!_paused) _timeline.Follow(t);
        UpdateTimeText();
    }

    private void HandleMpvProperty(string name, object? value)
    {
        if (_closed || _pagePreviewSuspended && name != "idle-active") return;
        switch (name)
        {
            case "pause":
                _paused = value is true;
                if (_paused) QueueEditDraft();
                PlayButton.Content = _paused ? PlayGlyph : PauseGlyph;
                if (_fullscreenPlay != null) _fullscreenPlay.Content = PlayButton.Content;
                break;
            case "eof-reached":
                bool wasEof = _eof;
                _eof = value is true;
                // Loop a selection that runs to the end of the file (mpv's A-B loop can't cross EOF).
                if (_previewReady && _eof && !wasEof && _appliedLoop.HasValue && _media != null && _timeline.Out >= _timeline.Duration - 0.05)
                {
                    Seek(_timeline.In);
                    _player?.SetProperty("pause", false);
                }
                break;
            case "idle-active":
                _idle = value is true;
                break;
            case "duration":
                if (value is double d && _media != null && _media.Duration <= 0)
                {
                    _media.Duration = d;
                    _timeline.UpdateDuration(d);
                }
                break;
            case "osd-dimensions":
            case "video-out-params":
                UpdateOsdGeometry();
                break;
        }
    }

    private void OnMpvEvent(MpvEventId id, int error)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            switch (id)
            {
                case MpvEventId.PlaybackRestart:
                    _trimSeekPending = false;
                    break;
                case MpvEventId.VideoReconfig:
                    Video.DisableChildWindows();
                    UpdateOsdGeometry();
                    break;
            }
        });
    }

    private void UpdateOsdGeometry()
    {
        if (_player == null) return;
        double w = _player.GetDouble("osd-dimensions/w") ?? 0, h = _player.GetDouble("osd-dimensions/h") ?? 0;
        if (w <= 0 || h <= 0) return;
        _crop.SetOsd(w, h,
            _player.GetDouble("osd-dimensions/ml") ?? 0, _player.GetDouble("osd-dimensions/mt") ?? 0,
            _player.GetDouble("osd-dimensions/mr") ?? 0, _player.GetDouble("osd-dimensions/mb") ?? 0);
    }

    /// <summary>Centered text drawn by mpv over the video area (null clears it).</summary>
    private void ShowMessage(string? text)
    {
        if (_player == null) return;
        if (string.IsNullOrEmpty(text))
            _player.Command("osd-overlay", MessageOverlayId.ToString(), "none", "");
        else
            _player.Command("osd-overlay", MessageOverlayId.ToString(), "ass-events",
                @"{\an5\fnSegoe UI\fs28\bord0\shad0\1c&H909090&}" + text.Replace("\n", @"\N"), "0", "720");
    }

    // ------------------------------------------------------------------------------------------
    // Transport
    // ------------------------------------------------------------------------------------------

    private void Seek(double t, bool exact = true, bool resetTrimStop = true)
    {
        if (_player == null || _media == null || !SourceReady) return;
        if (_audioSyncTimer.IsEnabled) SyncPreviewAudio();
        t = Math.Clamp(t, 0, _timeline.Duration);
        if (resetTrimStop) _trimPlayback.Reset(t, _timeline.Out);
        _timeline.SetPosition(t);
        if (exact) QueueEditDraft();
        ApplyLoop();
        UpdateTimeText();
        _trimSeekPending = _player.CommandAsync("seek", Fmt.Num(t, "0.######"), exact ? "absolute+exact" : "absolute+keyframes");
    }

    private void OnSeekRequested(double t, bool final)
    {
        _scrubbing = !final;
        Seek(t);
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (!_loading && !_deletingMedia && !_exportPreparing && !_leavingClip && _exportCts == null &&
            MetadataEditor.AnnotationTarget != null && SourceReady)
            FavoriteButton.Tag = MetadataEditor.ToggleFavorite();
    }

    private void TogglePlay()
    {
        if (_player == null || _media == null || !SourceReady || !_previewReady) return;
        if (_paused)
        {
            double pos = _timeline.Position;
            if (_eof || (pos >= _timeline.Duration - 0.05 && !_trimPlayback.PausedAtOut)) Seek(0);
            ApplyLoop();
            _player.SetProperty("pause", false);
        }
        else
        {
            _player.SetProperty("pause", true);
        }
    }

    private void StepFrame(bool forward)
    {
        if (_player == null || _media == null) return;
        if (_audioSyncTimer.IsEnabled) SyncPreviewAudio();
        _player.CommandAsync(forward ? "frame-step" : "frame-back-step");
    }

    private void SeekRelative(double seconds) => Seek(_timeline.Position + seconds);

    private void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void FrameBack_Click(object sender, RoutedEventArgs e) => StepFrame(false);
    private void FrameForward_Click(object sender, RoutedEventArgs e) => StepFrame(true);
    private void GoStart_Click(object sender, RoutedEventArgs e) => Seek(0);
    private void GoEnd_Click(object sender, RoutedEventArgs e) => Seek(_timeline.Duration);
    private void SetIn_Click(object sender, RoutedEventArgs e) => _timeline.SetIn(_timeline.Position);
    private void SetOut_Click(object sender, RoutedEventArgs e) => _timeline.SetOut(_timeline.Position);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => _timeline.ZoomAt(_timeline.Position, 0.5);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => _timeline.ZoomAt(_timeline.Position, 2);
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => _timeline.Fit();
    private void Loop_Changed(object sender, RoutedEventArgs e)
    {
        _trimPlayback.Reset(_timeline.Position, _timeline.Out);
        ApplyLoop();
        QueueEditDraft();
    }

    private void ApplyLoop()
    {
        if (_player == null) return;
        var loop = LoopForPosition(LoopToggle.IsChecked == true && _media != null, _timeline.Position, _timeline.In, _timeline.Out);
        if (loop == _appliedLoop) return;
        _appliedLoop = loop;
        _player.SetProperty("ab-loop-a", loop is { } range ? Fmt.Num(range.Start, "0.######") : "no");
        _player.SetProperty("ab-loop-b", loop is { } bounds ? Fmt.Num(bounds.End, "0.######") : "no");
    }

    internal static (double Start, double End)? LoopForPosition(bool enabled, double position, double start, double end) =>
        enabled && position >= start && position < end ? (start, end) : null;

    private void OnSelectionChanged()
    {
        _trimPlayback.Reset(_timeline.Position, _timeline.Out);
        if (!InBox.IsKeyboardFocused) InBox.Text = Fmt.Time(_timeline.In);
        if (!OutBox.IsKeyboardFocused) OutBox.Text = Fmt.Time(_timeline.Out);
        SelectionText.Text = $"Clip length {Fmt.Time(_timeline.Out - _timeline.In)}";
        QueueEditDraft();
        ApplyLoop();
        UpdateSummary();
    }

    private void UpdateTimeText()
    {
        TimeText.Text = Fmt.Time(_timeline.Position);
        UpdateViewSeek();
        DurationText.Text = " / " + Fmt.Time(_timeline.Duration);
    }

    private void TimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            if (e.Key == Key.Escape)
            {
                // Revert before focus moves, since losing focus commits.
                InBox.Text = Fmt.Time(_timeline.In);
                OutBox.Text = Fmt.Time(_timeline.Out);
            }
            Root.Focus();
            e.Handled = true;
        }
    }

    private void InBox_Commit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_media != null && Fmt.TryParseTime(InBox.Text, out var t)) _timeline.SetIn(t);
        else OnSelectionChanged();
    }

    private void OutBox_Commit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_media != null && Fmt.TryParseTime(OutBox.Text, out var t)) _timeline.SetOut(t);
        else OnSelectionChanged();
    }

    // ------------------------------------------------------------------------------------------
    // Keyboard / mouse
    // ------------------------------------------------------------------------------------------

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking anywhere but a text box returns keyboard focus to the window so shortcuts work.
        if (e.OriginalSource is DependencyObject d && FindParent<TextBox>(d) == null && Keyboard.FocusedElement is TextBox)
            Root.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TimelineDivider.IsKeyboardFocused && e.Key is Key.Up or Key.Down) return;
        if (Keyboard.FocusedElement is Slider &&
            e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) return;
        if (MetadataEditor.IsKeyboardFocusWithin || FavoriteButton.IsKeyboardFocused && e.Key == Key.Space) return;
        if (Keyboard.FocusedElement is TextBox)
        {
            // Enter finishes editing (the boxes commit when they lose focus); Escape is left to each box.
            if (e.Key == Key.Enter)
            {
                Root.Focus();
                e.Handled = true;
            }
            return;
        }
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);
        if (MissingSourceOverlay.Visibility == Visibility.Visible)
        {
            if (ctrl && e.Key == Key.O) { _ = PromptOpenAsync(); e.Handled = true; }
            else if (e.Key == Key.Escape && _fullscreen) { ExitFullscreen(); e.Handled = true; }
            return;
        }
        if (!SourceReady && e.Key is not (Key.F11 or Key.Escape) && !(ctrl && e.Key == Key.O)) return;
        bool handled = true;
        switch (e.Key)
        {
            case Key.F11 when shift && !e.IsRepeat && !AppProfile.IsPersonal: ToggleMode_Click(this, e); break;
            case Key.F11 when shift: handled = false; break;
            case Key.F11 when !e.IsRepeat: ToggleFullscreen_Click(this, e); break;
            case Key.Escape when _fullscreen: ExitFullscreen(); break;
            case Key.Escape when _viewMode: ToggleMode_Click(this, e); break;
            case Key.Delete when mods == ModifierKeys.None && ReferenceEquals(Keyboard.FocusedElement, Root):
                if (!e.IsRepeat) DeleteMedia_Click(this, e);
                break;
            case Key.O when ctrl: _ = PromptOpenAsync(); break;
            case Key.E when ctrl: ExportNew_Click(this, e); break;
            case Key.S when ctrl: SaveOver_Click(this, e); break;
            case Key.Z when ctrl && _undo != null: Undo_Click(this, e); break;
            case Key.Space: TogglePlay(); break;
            case Key.Left when ctrl: SeekRelative(-5); break;
            case Key.Right when ctrl: SeekRelative(5); break;
            case Key.Left when shift: SeekRelative(-1); break;
            case Key.Right when shift: SeekRelative(1); break;
            case Key.Left: StepFrame(false); break;
            case Key.Right: StepFrame(true); break;
            case Key.I when shift: Seek(_timeline.In); break;
            case Key.O when shift: Seek(_timeline.Out); break;
            case Key.I when _media != null: _timeline.SetIn(_timeline.Position); break;
            case Key.O when _media != null: _timeline.SetOut(_timeline.Position); break;
            case Key.Home: Seek(0); break;
            case Key.End: Seek(_timeline.Duration); break;
            case Key.L: LoopToggle.IsChecked = LoopToggle.IsChecked != true; break;
            case Key.C when CropCheck.IsEnabled: CropCheck.IsChecked = CropCheck.IsChecked != true; break;
            case Key.M: Volume.ToggleMute(); break;
            case Key.OemPlus or Key.Add: _timeline.ZoomAt(_timeline.Position, 0.5); break;
            case Key.OemMinus or Key.Subtract: _timeline.ZoomAt(_timeline.Position, 2); break;
            case Key.D0 or Key.NumPad0 when ctrl: ResetVideoZoom(); break;
            case Key.D0 or Key.NumPad0: _timeline.Fit(); break;
            default: handled = false; break;
        }
        e.Handled = handled;
    }

    private void ResetVideoZoom() => _previewViewport.Reset();

    private void OnVideoMouseDown(int x, int y)
    {
        Root.Focus();
        if (!_fullscreen && _crop.Enabled) _crop.MouseDown(x, y);
        else TogglePlay();
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------
    // Crop
    // ------------------------------------------------------------------------------------------

    private void Crop_Changed(object sender, RoutedEventArgs e)
    {
        if (CropCheck.IsChecked == true) ResetVideoZoom(); // Crop hit testing uses unzoomed video coordinates.
        _crop.SetEnabled(CropCheck.IsChecked == true);
        CropPanel.IsEnabled = _crop.Enabled;
        if (_crop.Enabled) CropExpander.IsExpanded = true; // turned on with C: show its settings
        UpdateUiState();
    }

    private void Aspect_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AspectCombo.SelectedItem is not Choice c || _media?.Video == null) return;
        double? ratio = c.Value switch
        {
            "free" => null,
            "source" => _crop.SourceWidth / Math.Max(1, _crop.SourceHeight),
            double r => r,
            _ => null,
        };
        _crop.SetAspect(ratio);
    }

    private void CropReset_Click(object sender, RoutedEventArgs e)
    {
        if (_media?.Video == null) return;
        AspectCombo.SelectedIndex = 0;
        _crop.SetRect(0, 0, _crop.SourceWidth, _crop.SourceHeight);
    }

    private void CropBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            if (e.Key == Key.Escape) UpdateCropFields(force: true);
            Root.Focus();
            e.Handled = true;
        }
    }

    private void CropBox_Commit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!int.TryParse(CropX.Text, out var x) || !int.TryParse(CropY.Text, out var y) ||
            !int.TryParse(CropW.Text, out var w) || !int.TryParse(CropH.Text, out var h))
        {
            UpdateCropFields(force: true);
            return;
        }
        var r = _crop.Rect;
        if (x == (int)Math.Round(r.X) && y == (int)Math.Round(r.Y) && w == (int)Math.Round(r.Width) && h == (int)Math.Round(r.Height))
            return;
        AspectCombo.SelectedIndex = 0; // typed sizes override the aspect lock
        _crop.SetRect(x, y, w, h);
    }

    private void OnCropChanged()
    {
        if (_player != null)
        {
            var overlay = _crop.BuildOverlay();
            if (overlay is { } o)
                _player.Command("osd-overlay", CropOverlayId.ToString(), "ass-events", o.Ass, o.ResX.ToString(), o.ResY.ToString());
            else
                _player.Command("osd-overlay", CropOverlayId.ToString(), "none", "");
        }
        UpdateCropFields(force: false);
        UpdateSummary();
        QueueEditDraft();
    }

    private void UpdateCropFields(bool force)
    {
        var r = _crop.Rect;
        void Set(TextBox box, double v)
        {
            if (force || !box.IsKeyboardFocused) box.Text = ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
        }
        Set(CropX, r.X);
        Set(CropY, r.Y);
        Set(CropW, r.Width);
        Set(CropH, r.Height);
    }

    // ------------------------------------------------------------------------------------------
    // Export options
    // ------------------------------------------------------------------------------------------

    private void InitOptionLists()
    {
        AspectCombo.ItemsSource = new[]
        {
            new Choice("Free", "free"), new Choice("Same as video", "source"),
            new Choice("16:9 (landscape)", 16 / 9.0), new Choice("9:16 (vertical / Shorts / TikTok)", 9 / 16.0),
            new Choice("1:1 (square)", 1.0), new Choice("4:3", 4 / 3.0), new Choice("4:5 (portrait)", 4 / 5.0),
            new Choice("21:9 (ultrawide)", 21 / 9.0),
        };
        AspectCombo.SelectedIndex = 0;

        QualityCombo.ItemsSource = new[]
        {
            new Choice("Same as original", "original"), new Choice("Best (large file)", "best"), new Choice("High", "high"),
            new Choice("Good", "good"), new Choice("Small", "small"), new Choice("Target file size…", "size"),
        };
        Select(QualityCombo, "original");
        TargetSizeBox.Text = _settings.TargetSizeMB.ToString("0.##", CultureInfo.CurrentCulture);

        ResolutionCombo.ItemsSource = new[] { 0, 2160, 1440, 1080, 720, 480, 360 }
            .Select(r => new Choice(r == 0 ? "Original" : $"{r}p", r)).ToArray();
        Select(ResolutionCombo, 0);

        RefreshFpsList();

        AudioBitrateCombo.ItemsSource = new[] { 96, 128, 160, 192, 256, 320 }
            .Select(b => new Choice($"{b} kbps", b)).ToArray();
        Select(AudioBitrateCombo, _settings.AudioBitrate);

        RefreshFormatList();
        RefreshEncoderList();
    }

    private static void Select(ComboBox combo, object value)
    {
        foreach (var item in combo.Items)
            if (item is Choice c && c.Value.Equals(value)) { combo.SelectedItem = item; return; }
        if (combo.SelectedItem == null && combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void RefreshFormatList()
    {
        string srcExt = _media != null ? Path.GetExtension(_media.Path).ToLowerInvariant() : "";
        if (srcExt == Recording.SharedReplayManifest.Extension) srcExt = ".mp4";
        object? current = (FormatCombo.SelectedItem as Choice)?.Value ?? _settings.Format;
        // Fresh MKV originals export as an MP4 by default. An explicit
        // subsequent "Same as source" choice still allows MKV export.
        if (AppProfile.IsPersonal && srcExt == ".mkv" &&
            Equals(current, "source") && _settings.Format == "source")
            current = "mp4";
        var items = new List<Choice> { new(srcExt.Length > 0 ? $"Same as source ({srcExt})" : "Same as source", "source") };
        items.AddRange(Containers.Choices.Select(c => new Choice(c.Label, c.Key)));
        FormatCombo.ItemsSource = items;
        Select(FormatCombo, current);
    }

    /// <summary>
    /// Frame rates to export at. Clips well over 60 fps (120, 144…) also get "Smooth 60 fps", which blends their extra
    /// frames into motion blur; a clip at 60 or below has none to blend, so it can't be blurred twice.
    /// </summary>
    private void RefreshFpsList()
    {
        object current = (FpsCombo.SelectedItem as Choice)?.Value ?? 0.0;
        var items = new List<Choice> { new("Original", 0.0) };
        if (_media?.Video is { } v && v.IsBt709 && MotionBlur.Helps(v.Fps, 60))
            items.Add(new Choice("Smooth 60 fps", SmoothFps));
        items.AddRange(new[] { 60.0, 30, 24, 15 }.Select(f => new Choice($"{f:0} fps", f)));
        FpsCombo.ItemsSource = items;
        Select(FpsCombo, current);
    }

    /// <summary>
    /// Encoders for the chosen format. "Same as original" (when the format can hold the original's codec) copies the
    /// video when nothing else needs it re-encoded, and otherwise re-encodes it to the same codec.
    /// </summary>
    private void RefreshEncoderList()
    {
        var container = CurrentContainer(forOverwrite: false);
        var list = new List<Choice>();
        if (_media?.Video is { } v && container.CanCopyVideo(v.Codec))
            list.Add(new Choice($"Same as original ({ExportBuilder.CodecName(v.Codec)})", ""));
        list.AddRange(EncodersFor(container).Select(e => new Choice(e.Label, e.Id)));
        if (list.Count == 0)
            list.Add(new Choice(container.FallbackVideoEncoder != null ? $"Automatic ({container.FallbackVideoEncoder})" : "Automatic", ""));

        _refreshingEncoders = true;
        try
        {
            EncoderCombo.ItemsSource = list;
            // What was picked if this format allows it, else the original's codec, else a fast GPU H.264 encoder. One this
            // put in place for another format isn't a pick: going back to a format that holds the original's codec
            // goes back to it (and to copying the video).
            var preferred = new[] { _pickedEncoder, "", _settings.Encoder, "h264_nvenc", "h264_amf", "h264_qsv", "libx264" }
                .FirstOrDefault(id => id != null && list.Any(c => c.Value.Equals(id)));
            if (preferred != null) Select(EncoderCombo, preferred);
            else EncoderCombo.SelectedIndex = 0;
        }
        finally
        {
            _refreshingEncoders = false;
        }
    }

    private IEnumerable<VideoEncoder> EncodersFor(Container container) =>
        VideoEncoders.All.Where(e => e.Export && _encoders.Contains(e.Id) && container.VideoFamilies.Contains(e.Family));

    /// <summary>
    /// The encoder for re-encoding to the original's codec: the one last picked if it makes that codec, else the
    /// first available (GPU first). When the format can't take that codec, the usual fast H.264 choice.
    /// </summary>
    private string SameCodecEncoder(Container container)
    {
        var usable = EncodersFor(container).ToList();
        string family = _media?.Video?.Codec ?? "";
        var same = usable.Where(e => e.Family == family).ToList();
        var pick = same.FirstOrDefault(e => e.Id == _settings.Encoder) ?? same.FirstOrDefault();
        if (pick != null) return pick.Id;
        return new[] { _settings.Encoder, "h264_nvenc", "h264_amf", "h264_qsv", "libx264" }
                   .FirstOrDefault(id => usable.Any(e => e.Id == id))
               ?? usable.FirstOrDefault()?.Id ?? "";
    }

    private Container CurrentContainer(bool forOverwrite)
    {
        bool hasVideo = _media?.Video != null;
        string srcExt = _media != null ? Path.GetExtension(_media.Path) : ".mp4";
        if (Recording.SharedReplayManifest.IsManifest(_media?.Path ?? ""))
            srcExt = ".mp4";
        string key = forOverwrite ? "source" : (FormatCombo.SelectedItem as Choice)?.Value as string ?? "source";
        if (key == "source") return Containers.ForExtension(srcExt, hasVideo);
        return Containers.Choices.FirstOrDefault(c => c.Key == key) ?? Containers.Mp4;
    }

    private void ExportOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        if (sender == FormatCombo) RefreshEncoderList();
        if (sender == EncoderCombo && !_refreshingEncoders && EncoderCombo.SelectedItem is Choice { Value: string id })
        {
            _pickedEncoder = id;
            if (id.Length > 0) _settings.Encoder = id;
        }
        UpdateUiState();
    }

    /// <summary>
    /// Every option back to the original, so the export is the trim alone, copied as it is (or, when the start isn't on
    /// a keyframe, re-encoded at the original's codec and quality).
    /// </summary>
    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        _pickedEncoder = null;
        CropCheck.IsChecked = false;
        AspectCombo.SelectedIndex = 0;
        Select(FpsCombo, 0.0);
        Select(QualityCombo, "original");
        Select(ResolutionCombo, 0);
        Select(FormatCombo, "source");
        RefreshEncoderList();
        UpdateUiState();
        Root.Focus();
    }

    /// <summary>Whether any option differs from the original (what <see cref="Revert_Click"/> undoes).</summary>
    private bool OptionsChanged() =>
        _crop.Enabled || (FpsCombo.SelectedItem as Choice)?.Value is not 0.0 || (QualityCombo.SelectedItem as Choice)?.Value as string != "original"
        || (ResolutionCombo.SelectedItem as Choice)?.Value is not 0 || (FormatCombo.SelectedItem as Choice)?.Value as string != "source"
        || EncoderCombo.SelectedItem is Choice { Value: string { Length: > 0 } };

    private void TargetSize_Changed(object sender, TextChangedEventArgs e) => UpdateSummary();

    // Hand keyboard focus back so Space/arrows control playback rather than the dropdown.
    private void ComboBox_DropDownClosed(object? sender, EventArgs e) => Root.Focus();

    private void UpdateUiState()
    {
        if (!IsInitialized) return;
        UpdateClipNavigation();
        var container = CurrentContainer(forOverwrite: false);
        bool hasVideo = _media?.Video != null;
        bool busy = _exportCts != null || _exportPreparing || _resettingDraft || !SourceReady;
        ResetEditsButton.IsEnabled = _media != null && !busy && !_resettingDraft;
        Transport.IsEnabled = TracksArea.IsEnabled = Inspector.IsEnabled = SourceReady;
        PlayButton.IsEnabled = SourceReady && _previewReady;
        ExternalPlayerButton.IsEnabled = _media != null && !busy;
        bool videoOut = (container.HasVideo || container.IsGif) && (hasVideo || _media == null);

        static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        bool videoEncoding = videoOut && !container.IsGif;
        CropExpander.Visibility = Show(videoOut);
        FpsExpander.Visibility = Show(videoOut);
        SmoothFpsHint.Visibility = Show(FpsCombo.Items.OfType<Choice>().Any(c => c.Value is SmoothFps));
        EncodingExpander.Visibility = Show(!container.IsGif && (!AppProfile.IsPersonal || !_settings.BasicSettings));
        VideoEncodingOptions.Visibility = Show(videoEncoding);
        EncoderCombo.IsEnabled = EncoderCombo.Items.Count > 1;
        TargetSizePanel.Visibility = Show(videoEncoding && (QualityCombo.SelectedItem as Choice)?.Value as string == "size");
        AudioOptions.Visibility = Show(!container.IsGif);
        ResolutionOptions.Visibility = Show(videoOut);

        CropCheck.IsEnabled = hasVideo && !busy;
        CropPanel.IsEnabled = _crop.Enabled && !busy;
        ExportButton.IsEnabled = _media != null && !busy;
        bool isMkvOriginal = AppProfile.IsPersonal && _media != null &&
            Path.GetExtension(_media.Path).Equals(".mkv", StringComparison.OrdinalIgnoreCase);
        RemuxMp4Button.Visibility = Show(isMkvOriginal);
        RemuxMp4Button.IsEnabled = isMkvOriginal && !busy;
        ShareSelectionButton.IsEnabled = ShareSelectionOptionsButton.IsEnabled = hasVideo && !busy;
        // A virtual shared source must never be overwritten with encoded bytes
        // under the .qclip extension. Use Export As New to get an independent MP4.
        bool mutable = !busy && _media != null && SharedReplaySourceProtection.CanMutate(_media.Path);
        SaveOverButton.IsEnabled = mutable && _media != null &&
            !Recording.SharedReplayManifest.IsManifest(_media.Path);
        DeleteMediaButton.IsEnabled = mutable && !_deletingMedia;
        UndoButton.IsEnabled = mutable && !_replacingSource;
        FavoriteButton.IsEnabled = _media != null && !busy && !_deletingMedia;
        MetadataEditor.IsEnabled = !busy;
        AddSoundButton.IsEnabled = _media != null;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (!IsInitialized || _media == null)
        {
            if (IsInitialized) SummaryText.Text = "";
            return;
        }
        var c = CurrentContainer(forOverwrite: false);
        var request = BuildRequest("", c);
        bool copy = request.VideoMode == VideoMode.Copy;
        var parts = new List<string> { $"Clip: {Fmt.Time(_timeline.Out - _timeline.In)}" };
        string size = "";
        if ((c.HasVideo || c.IsGif) && _media.Video != null)
        {
            var crop = _crop.ExportRect();
            int w = crop?.W ?? _media.Video.Width, h = crop?.H ?? _media.Video.Height;
            int maxShort = request.MaxShortSide;
            if (c.IsGif && maxShort == 0) maxShort = 480;
            if (!copy && maxShort > 0 && Math.Min(w, h) > maxShort)
            {
                double s = maxShort / (double)Math.Min(w, h);
                (w, h) = ((int)Math.Round(w * s / 2) * 2, (int)Math.Round(h * s / 2) * 2);
            }
            size = $"{w}×{h}";
            parts.Add(size + (crop != null ? " (cropped)" : ""));
            if (copy) parts.Add("video copied");
            else if ((FpsCombo.SelectedItem as Choice)?.Value is SmoothFps) parts.Add("smooth 60 fps");
        }
        int audio = c.IsGif ? 0 : _tracks.Count(t => t.Include);
        int sounds = c.IsGif ? 0 : _tracks.Count(t => t.Include && t.IsSound);
        string withSounds = sounds switch { 0 => "", 1 => " (1 added sound)", _ => $" ({sounds} added sounds)" };
        string tracks = audio switch
        {
            0 => "no audio",
            1 => "1 audio track" + withSounds,
            _ => $"{audio} tracks mixed into 1 for sharing" + withSounds,
        };
        parts.Add(tracks);
        SummaryText.Text = string.Join("  ·  ", parts);
        UpdateOptionHeadings(c, request, size, tracks);
    }

    /// <summary>What each group of options is set to, under its heading, so it can be seen while it's closed.</summary>
    private void UpdateOptionHeadings(Container c, ExportRequest request, string size, string tracks)
    {
        var v = _media?.Video;
        var crop = _crop.ExportRect();
        string aspect = AspectCombo.SelectedItem is Choice { Value: not "free" } a ? " · " + a.Label.Split(' ')[0] : "";
        CropHeaderText.Text = crop is { } r ? $"{r.W}×{r.H}{aspect}" : "Off";

        var fps = FpsCombo.SelectedItem as Choice;
        FpsHeaderText.Text = fps == null || fps.Value is 0.0
            ? v is { Fps: > 0 } ? $"Original ({v.Fps:0.##} fps)" : "Original"
            : fps.Label;

        string quality = request.Quality switch
        {
            "original" => "same quality as the original",
            "size" => $"aiming for {request.TargetSizeMB:0.#} MB",
            _ => ((QualityCombo.SelectedItem as Choice)?.Label ?? "").Split(' ')[0].ToLowerInvariant() + " quality",
        };
        bool videoOut = v != null && (c.HasVideo || c.IsGif);
        string encoder = VideoEncoders.Find(request.EncoderId)?.Label ?? "the format's own encoder";
        if (!videoOut || c.IsGif)
        {
            EncodingHeaderText.Text = $"Audio at {request.AudioBitrateK} kbps when it's changed";
            EncodingHint.Text = "";
        }
        else if (request.VideoMode == VideoMode.Copy)
        {
            EncodingHeaderText.Text = "Video copied as it is";
            EncodingHint.Text = "The video is copied as it is: quick, with nothing lost. Anything that needs it re-encoded " +
                                "(a crop, a new size, frame rate, encoder or quality, or trimming the start between keyframes) does that by itself.";
        }
        else
        {
            EncodingHeaderText.Text = $"Re-encoded: {encoder}, {quality}";
            EncodingHint.Text = $"The video is re-encoded because {ExportBuilder.ReencodeReason(request, EncoderCombo.SelectedItem is Choice { Value: string { Length: > 0 } }, _keyframes)}.";
        }
        EncodingHint.Visibility = EncodingHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        string resolution = !videoOut ? "" : request.MaxShortSide > 0 && v != null && Math.Min(v.Width, v.Height) > request.MaxShortSide
            ? $" · {size}" : " · original size";
        OutputHeaderText.Text = $"{c.Extension.TrimStart('.').ToUpperInvariant()}{resolution}{(videoOut ? " · " + FpsHeaderText.Text : "")}";
        RevertPanel.Visibility = OptionsChanged() ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------------------------------
    // Export
    // ------------------------------------------------------------------------------------------

    private string DraftSignature() => System.Text.Json.JsonSerializer.Serialize(CreateDraft("", CurrentContainer(forOverwrite: false)));

    private bool ConfirmDiscardDraft() => _media == null || _openedDraft == null ||
        (!MetadataEditor.HasDraft && _openedDraft == DraftSignature()) ||
        ModalDialog.ConfirmAction(OwnerWindow, "Discard the current clip’s unsaved edit settings?", "Unsaved edits",
            "Discard changes", "Keep editing", destructive: true);

    private ExportRequest CreateDraft(string outputPath, Container container)
    {
        double.TryParse(TargetSizeBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var mb);
        double fps = (FpsCombo.SelectedItem as Choice)?.Value is double f ? f : 0;
        string chosenEncoder = (EncoderCombo.SelectedItem as Choice)?.Value as string ?? "";
        return new ExportRequest
        {
            Media = _media!,
            OutputPath = outputPath,
            Container = container,
            Start = _timeline.In,
            End = _timeline.Out,
            Crop = _crop.ExportRect(),
            Tracks = _tracks.Where(t => t.Include)
                .Select(t => new TrackExport(t.Info.Index, t.Info.Codec, t.Info.Channels, t.Info.BitRate, t.Name.Trim(), t.Volume)
                {
                    SoundPath = t.SoundPath,
                    Offset = t.Offset,
                })
                .ToList(),
            // The UI chooses the output layout at export time: compatible share
            // or lossless-workflow overwrite, never a confusing checkbox.
            VideoMode = VideoMode.Encode,
            EncoderId = chosenEncoder,
            Quality = (QualityCombo.SelectedItem as Choice)?.Value as string ?? "original",
            TargetSizeMB = mb > 0 ? mb : 25,
            MaxShortSide = (ResolutionCombo.SelectedItem as Choice)?.Value is int r ? r : 0,
            Fps = Math.Abs(fps),
            MotionBlur = fps == SmoothFps,
            AudioBitrateK = (AudioBitrateCombo.SelectedItem as Choice)?.Value is int b ? b : 192,
        };
    }

    private ExportRequest BuildRequest(string outputPath, Container container, string? quality = null)
    {
        var request = CreateDraft(outputPath, container);
        if (quality != null) request = request with { Quality = quality };
        string chosenEncoder = request.EncoderId;

        // Copied as it is whenever that gives what's asked for; re-encoded (to the original's codec unless another
        // encoder was picked) when something needs it.
        bool videoOut = _media!.Video != null && (container.HasVideo || container.IsGif);
        if (videoOut && ExportBuilder.ReencodeReason(request, chosenEncoder.Length > 0, _keyframes) == null)
        {
            // A copy begins exactly on the keyframe the start was matched to.
            double start = _keyframes != null && ExportBuilder.KeyframeAt(_keyframes, request.Start, _media.Video!.Fps) is { } k ? k : request.Start;
            return request with { VideoMode = VideoMode.Copy, Start = start };
        }
        return request with { EncoderId = chosenEncoder.Length > 0 ? chosenEncoder : SameCodecEncoder(container) };
    }

    private async void RemuxMp4_Click(object sender, RoutedEventArgs e)
    {
        if (_media == null || _exportCts != null || _deletingMedia || !SourceReady) return;
        string source = _media.Path;
        if (!Path.GetExtension(source).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
            !VerifySource(source) || !EditorSource.MatchesLoadedPreview(CurrentFile, source)) return;
        string directory = Path.GetDirectoryName(source)!;
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "Remux original MKV to MP4 (no edits or re-encoding)",
                InitialDirectory = directory,
                FileName = Path.GetFileName(ClipNaming.AvailablePath(directory,
                    Path.GetFileNameWithoutExtension(source), ".mp4")),
                Filter = "MP4 video|*.mp4", DefaultExt = ".mp4",
                AddExtension = true, OverwritePrompt = false,
            };
            if (dialog.ShowDialog(OwnerWindow) != true) return;
            if (File.Exists(dialog.FileName))
                throw new ExportException("The MP4 destination already exists. Choose a new filename; remux never overwrites files.");
            if (!VerifySource(source)) throw new ExportException("The original clip changed.");
            var (_, completion) = MediaRemux.Submit(source, dialog.FileName, CurrentClipDetails());
            StatusText.Text = "Remuxing original MKV without re-encoding. Follow progress in Media jobs.";
            var result = await completion;
            if (result.State == MediaJobState.Completed)
            {
                _lastExport = result.Output;
                RevealButton.Visibility = Visibility.Visible;
                StatusText.Text = "Remuxed " + Path.GetFileName(result.Output) + " to MP4 without re-encoding.";
            }
            else if (result.State == MediaJobState.Cancelled) StatusText.Text = "Remux cancelled.";
            else throw new ExportException(result.Message ?? "Remux failed; the original MKV was preserved.");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Remux cancelled; the original MKV is unchanged.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            StatusText.Text = "MP4 remux failed; the source was preserved.";
            Log.Failure(DiagnosticCategory.Editor, "MP4 remux failed", ex);
            ModalDialog.Show(OwnerWindow, ex.Message, "Remux MKV to MP4", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ExportNew_Click(object sender, RoutedEventArgs e)
    {
        if (_media == null || _exportCts != null || _deletingMedia) return;
        string original = _media.Path;
        if (!VerifySource(original) || !SourceReady) return;
        var container = CurrentContainer(forOverwrite: false);
        if (PickExportLimit(container) is not { } limit) return;
        if (!EditorSource.MatchesLoadedPreview(CurrentFile, original) || !VerifySource(original) || !SourceReady) return;
        string dir = Path.GetDirectoryName(_media.Path)!;
        var details = CurrentClipDetails();
        string suggested;
        try
        {
            string stem = AppProfile.IsPersonal ? ClipNaming.Stem(_settings.ClipFilenameTemplate, details.Game, details.CapturedAt, details.Title)
                : Path.GetFileNameWithoutExtension(_media.Path) + " (clip)";
            suggested = ClipNaming.AvailablePath(dir, stem, container.Extension);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            ModalDialog.Show(OwnerWindow, ex.Message, "Can't name the clip", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export clip",
            InitialDirectory = dir,
            FileName = Path.GetFileName(suggested),
            Filter = $"{container.Label}|*{container.Extension}",
            DefaultExt = container.Extension,
            AddExtension = true,
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(OwnerWindow) != true) return;

        if (string.Equals(Path.GetFullPath(dlg.FileName), _media.Path, StringComparison.OrdinalIgnoreCase))
        {
            ModalDialog.Show(OwnerWindow, "That's the file you're editing. Use \"Save over original\" to replace it.", "QuickClip",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunExportAsync(dlg.FileName, container, overwrite: false, limit);
    }

    private ClipDetails CurrentClipDetails()
    {
        if (MetadataEditor.AnnotationTarget is { } target &&
            string.Equals(target.Path, _media!.Path, StringComparison.OrdinalIgnoreCase))
            return target.Details;
        var file = new FileInfo(_media!.Path);
        return ClipDetailsStore.Read(file, ClipLibrary.InitialGame(_settings.ClipsFolder, file.FullName), _media.EmbeddedCreationTime);
    }



    private async void SaveOver_Click(object sender, RoutedEventArgs e)
    {
        if (_media == null || _exportCts != null || _deletingMedia ||
            SharedReplayManifest.IsManifest(_media.Path) ||
            !SharedReplaySourceProtection.CanMutate(_media.Path)) return;
        if (!VerifySource(_media.Path) || !SourceReady) return;
        string original = _media.Path;
        var container = CurrentContainer(forOverwrite: true);
        if (PickExportLimit(container, overwrite: true) is not { } limit) return;
        if (!EditorSource.MatchesLoadedPreview(CurrentFile, original) || !VerifySource(original) || !SourceReady) return;
        string fileName = Path.GetFileName(_media.Path);
        int tracks = _tracks.Count(t => t.Include);
        string layout = tracks > 1 && container.HasVideo && !container.SingleAudioTrack
            ? "The saved file will play a complete mixed soundtrack by default AND retain separate audio tracks for future editing."
            : "The saved file will retain the selected audio.";
        string warning = $"Replace \"{fileName}\" with the edited clip?\n\n{layout}\n\nThe original will be moved to the Recycle Bin.";
        if (_settings.ConfirmSaveOverOriginal)
        {
            if (OwnerWindow is { IsVisible: true, Content: Panel } owner)
            {
                var content = new StackPanel();
                content.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap });
                var remember = new CheckBox { Content = "Don't ask again", Margin = new Thickness(0, 14, 0, 0) };
                content.Children.Add(remember);
                if (!ModalDialog.Run(owner, "Save over original", content, "Replace original", "Keep original",
                    safeDefault: true, destructive: true)) return;
                if (remember.IsChecked == true)
                {
                    _settings.ConfirmSaveOverOriginal = false;
                    if (!_settings.TrySave()) _settings.ConfirmSaveOverOriginal = true;
                }
            }
            else if (!ModalDialog.ConfirmAction(OwnerWindow, warning, "Save over original",
                "Replace original", "Keep original", destructive: true)) return;
        }
        if (!EditorSource.MatchesLoadedPreview(CurrentFile, original) || !VerifySource(original) || !SourceReady) return;

        string dir = Path.GetDirectoryName(_media.Path)!;
        string temp = UniquePath(dir, Path.GetFileNameWithoutExtension(_media.Path) + ".quickclip-tmp", Path.GetExtension(_media.Path));
        await RunExportAsync(temp, container, overwrite: true, limit);
    }

    internal bool HasActiveExport => _exportCts != null;

    private async Task RunExportAsync(string outputPath, Container container, bool overwrite, ExportLimit? limit = null, bool wait = false)
    {
        if (App.IsQuittingForUpdate || _exportPreparing || _exportCts != null || _loading || _resettingDraft) return;
        if (CurrentFile is not { } source || !VerifySource(source) || !SourceReady) return;
        _exportPreparing = true;
        MetadataEditor.IsEnabled = false;
        try
        {
            if (!await FlushMetadataForExportAsync()) return;
            if (!await FlushEditDraftAsync() && overwrite &&
                !ModalDialog.ConfirmAction(OwnerWindow, "The edit draft could not be saved for Undo. Replace the video anyway?",
                    "Unsaved edit draft", "Replace video", "Keep editing", destructive: true)) return;
        }
        finally
        {
            _exportPreparing = false;
            MetadataEditor.IsEnabled = SourceReady;
            if (_pendingFile != null) _ = Dispatcher.BeginInvoke(() => _ = OpenPendingFileAsync());
        }
        if (!VerifySource(source) || !SourceReady) return;
        limit ??= ExportLimit.Existing;
        if (!overwrite)
        {
            try
            {
                var plan = BuildExportPlan(outputPath, container, limit, false);
                var detailsSnapshot = CurrentClipDetails();
                if (AppProfile.IsPersonal)
                    plan = plan with { CaptureTime = detailsSnapshot.CapturedAt, ClipTitle = detailsSnapshot.Title };
                SaveSettings();
                await QueueExportAsync(outputPath, plan, detailsSnapshot, wait);
            }
            catch (Exception ex) when (ex is ExportException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                ModalDialog.Show(OwnerWindow, ex.Message, "Can't export", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }
        MediaStaging? staging = null;
        var details = CurrentClipDetails();
        ExportRequest request;
        try
        {
            if (ClipLibrary.IsMomentsPath(outputPath) || ClipLibrary.IsMomentsPath(source))
                throw new ExportException("Choose an export location outside the Moments archive.");
            request = BuildExportPlan(outputPath, container, limit, true);
            if (AppProfile.IsPersonal) request = request with { CaptureTime = details.CapturedAt, ClipTitle = details.Title };
            _ = ExportBuilder.BuildArgs(request);
        }
        catch (Exception ex) when (ex is ExportException or IOException or UnauthorizedAccessException)
        {
            ModalDialog.Show(OwnerWindow, ex.Message, "Can't export", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveSettings();
        var cts = new CancellationTokenSource();
        _exportCts = cts;
        RevealButton.Visibility = Visibility.Collapsed;
        UndoButton.Visibility = Visibility.Collapsed;
        _undo = null;
        ProgressPanel.Visibility = Visibility.Visible;
        ExportProgress.Value = 0;
        ExportProgress.IsIndeterminate = !SystemParameters.HighContrast && SystemParameters.ClientAreaAnimation;
        StatusText.Text = "Preparing replacement. Follow it in Media jobs.";
        UpdateUiState();

        var sw = Stopwatch.StartNew();
        try
        {
            var sources = MediaProcessing.Sources(source, request.Tracks);
            if (_sourceStamp != sources[0].Stamp) throw new ExportException("The selected clip changed before export.");
            long ceiling = request.SizeCeilingBytes ?? request.Media.Size;
            var exportedDetails = details.ForExport(request.Start, request.End);
            var submission = MediaJobs.Current.Submit(new MediaJobRequest(Path.GetFileName(source), false, sources,
                source, async (job, ct) =>
                {
                    string directory = Path.GetDirectoryName(outputPath)!;
                    MediaProcessing.CheckFreeSpace(directory, ceiling);
                    staging = MediaStaging.Reserve(directory, container.Extension);
                    await EncodeExportAsync(request with { OutputPath = staging.Path }, ceiling, null, job, ct);
                    return staging.Path;
                })
            {
                Replace = async (staged, ct) => await Dispatcher.InvokeAsync(async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!VerifySource(source) || _sourceSuspended)
                        throw new ExportException("The original changed before publication.");
                    StatusText.Text = "Replacing the original…";
                    _replacingSource = true;
                    var (final, recycled) = await ReplaceOriginalAsync(staged, exportedDetails);
                    if (recycled is { } when) _undo = new(final, when, details);
                    return final;
                }).Task.Unwrap(),
            });
            using var cancel = cts.Token.Register(() => MediaJobs.Current.Cancel(submission.Id));
            var result = await submission.Completion;
            if (result.State == MediaJobState.Cancelled) throw new OperationCanceledException();
            if (result.State != MediaJobState.Completed) throw new ExportException(result.Message ?? "The export failed.");
            string final = result.Output!;
            _lastExport = final;
            RevealButton.Visibility = Visibility.Visible;
            UndoButton.Visibility = _undo != null ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = $"Saved {Path.GetFileName(final)} ({Fmt.Size(new FileInfo(final).Length)}) in {sw.Elapsed.TotalSeconds:0.#} s";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = SourceReady ? "Export cancelled." : "Export stopped because the source is unavailable.";
        }
        catch (Exception ex)
        {
            if (!VerifySource(source)) return;
            Log.Failure(DiagnosticCategory.Editor, "Export failed", ex);
            StatusText.Text = "Export failed.";
            ModalDialog.Show(OwnerWindow, "The export failed:\n\n" + ex.Message, "QuickClip", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (staging != null) await Task.Run(staging.Dispose);
            _exportCts = null;
            _replacingSource = false;
            cts.Dispose();
            ProgressPanel.Visibility = Visibility.Collapsed;
            ExportProgress.IsIndeterminate = false;
            if (MissingSourceOverlay.Visibility == Visibility.Visible) ClearMissingSourceButton.IsEnabled = true;
            UpdateUiState();
            await OpenPendingFileAsync();
            if (Visibility == Visibility.Visible) await ResumePagePreviewAsync();
        }
    }

    /// <summary>
    /// Swaps the exported temp file in for the original (which goes to the Recycle Bin), then reloads it. Returns the
    /// edited file and, if the original went to the Recycle Bin, when (so it can be put back).
    /// </summary>
    private async Task<(string Final, DateTime? RecycledUtc)> ReplaceOriginalAsync(string tempPath, ClipDetails details)
    {
        string original = _media!.Path;
        SharedReplaySourceProtection.RequireStableDestructivePath(original);
        DateTime created = File.GetCreationTime(original);
        await ReleaseFileAsync();
        if (!VerifySource(original)) throw new IOException(EditorSource.Message(_sourceState));

        DateTime before = DateTime.UtcNow.AddSeconds(-2);
        bool recycled = await RetryAsync(() => VerifySource(original) && RecycleBin.TrySend(original));
        if (!recycled && !VerifySource(original)) throw new IOException(EditorSource.Message(_sourceState));
        if (!recycled && File.Exists(original))
        {
            bool replace = ModalDialog.ConfirmAction(OwnerWindow,
                "The original couldn’t be moved to the Recycle Bin. You can keep both files or permanently delete the original and replace it with the edited clip.",
                "Recycle Bin unavailable", "Delete and replace", "Keep both files", destructive: true);
            if (!replace)
            {
                string dir = Path.GetDirectoryName(original)!;
                string keep = UniquePath(dir, Path.GetFileNameWithoutExtension(original) + " (edited)", Path.GetExtension(original));
                SharedReplaySourceProtection.RequireStableDestructivePath(keep);
                File.Move(tempPath, keep);
                if (AppProfile.IsPersonal) ClipDetailsStore.TryWrite(keep, details);
                await OpenFileAsync(original);
                return (keep, null);
            }
            if (!VerifySource(original)) throw new IOException(EditorSource.Message(_sourceState));
            await RetryAsync(() =>
            {
                if (!VerifySource(original)) return false;
                SharedReplaySourceProtection.RequireStableDestructivePath(original);
                File.Delete(original);
                return true;
            });
            if (!SourceReady) throw new IOException(EditorSource.Message(_sourceState));
        }

        await RetryAsync(() =>
        {
            SharedReplaySourceProtection.RequireStableDestructivePath(original);
            SharedReplaySourceProtection.RequireStableDestructivePath(tempPath);
            File.Move(tempPath, original);
            return true;
        });
        if (SharedReplaySourceProtection.CanMutate(original))
            try { File.SetCreationTime(original, created); } catch { }
        if (AppProfile.IsPersonal) ClipDetailsStore.TryWrite(original, details);
        await OpenFileAsync(original);
        return (original, recycled ? before : null);
    }

    /// <summary>Lets go of the open file: stops playback and the waveform and sound readers.</summary>
    private async Task ReleaseFileAsync()
    {
        _waveCts?.Cancel();
        _soundCts?.Cancel();
        if (_player != null)
        {
            _player.StopPlayback();
            for (int i = 0; i < 100 && !_idle; i++) await Task.Delay(30);
        }
        await Task.Delay(150);
    }

    /// <summary>
    /// Puts the clip back as it was before it was saved over: the original comes out of the Recycle Bin and the edited
    /// version goes in, so this can be undone the same way.
    /// </summary>
    private async void Undo_Click(object sender, RoutedEventArgs e) => await UndoAsync();

    private async Task UndoAsync()
    {
        if (_undo is not { } undo || _exportCts != null || _loading || _replacingSource) return;
        string clip = undo.Clip, dir = Path.GetDirectoryName(clip)!;
        if (!SharedReplaySourceProtection.CanMutate(clip)) return;
        string name = Path.GetFileNameWithoutExtension(clip), ext = Path.GetExtension(clip);
        string? parked = null;
        UndoButton.IsEnabled = false;
        RevealButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Putting the original back…";
        _replacingSource = true;
        try
        {
            using var ownership = MediaOwnership.Current.TryMutate(clip) ??
                throw new ExportException("Another media job is using this clip. Try again after it finishes.");
            var original = RecycleBin.FindLatest(clip, undo.RecycledUtc)
                ?? throw new IOException("The original isn't in the Recycle Bin any more.");
            if (!await MetadataEditor.FlushAsync() || !await FlushEditDraftAsync() || !VerifySource(clip)) return;
            await ReleaseFileAsync();
            // Out of the Recycle Bin beside the clip first, so nothing is lost if the edited version can't be moved.
            parked = UniquePath(dir, name + ".quickclip-restore", ext);
            await RetryAsync(() => { RecycleBin.Restore(original, parked); return true; });
            if (!await RetryAsync(() => VerifySource(clip) && RecycleBin.TrySend(clip)))
                throw new IOException("The edited clip couldn't be moved to the Recycle Bin.");
            await RetryAsync(() =>
            {
                SharedReplaySourceProtection.RequireStableDestructivePath(clip);
                SharedReplaySourceProtection.RequireStableDestructivePath(parked);
                File.Move(parked, clip);
                return true;
            });
            parked = null;
            if (AppProfile.IsPersonal) ClipDetailsStore.TryWrite(clip, undo.OriginalDetails);
            Log.Event(DiagnosticCategory.Editor, "Saved clip edit undone");
            await OpenFileAsync(clip);
            StatusText.Text = "The clip is back as it was before the edit. The edited version is in the Recycle Bin.";
        }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Editor, "Undoing the edit failed", ex);
            string message = "The edit couldn't be undone:\n\n" + ex.Message;
            if (parked != null && File.Exists(parked))
            {
                // Keep the original where it can be found rather than back in the bin.
                string keep = UniquePath(dir, name + " (before edit)", ext);
                try { SharedReplaySourceProtection.RequireStableDestructivePath(parked); SharedReplaySourceProtection.RequireStableDestructivePath(keep); File.Move(parked, keep); parked = keep; } catch { }
                if (AppProfile.IsPersonal) ClipDetailsStore.TryWrite(parked, undo.OriginalDetails);
                message += $"\n\nThe original is saved as \"{Path.GetFileName(parked)}\" next to the clip.";
            }
            StatusText.Text = "Undo failed.";
            ModalDialog.Show(OwnerWindow, message, "QuickClip", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (File.Exists(clip)) await OpenFileAsync(clip);
        }
        finally
        {
            _replacingSource = false;
            UndoButton.IsEnabled = SharedReplaySourceProtection.CanMutate(clip);
            UndoButton.Visibility = _undo != null ? Visibility.Visible : Visibility.Collapsed;
            if (Visibility == Visibility.Visible) await ResumePagePreviewAsync();
        }
    }

    private static async Task<bool> RetryAsync(Func<bool> action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (action()) return true;
                if (attempt >= 5) return false;
            }
            catch (IOException) when (attempt < 10) { }
            catch (UnauthorizedAccessException) when (attempt < 10) { }
            await Task.Delay(200);
        }
    }

    private void CancelExport_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExport != null && File.Exists(_lastExport))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport}\"") { UseShellExecute = true });
    }

    private static string UniquePath(string dir, string baseName, string ext)
    {
        string path = Path.Combine(dir, baseName + ext);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(dir, $"{baseName} {i}{ext}");
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

#if DEBUG
    internal void ToggleModeForRender() => ToggleMode_Click(this, new RoutedEventArgs());
    internal void ToggleFullscreenForRender() => ToggleFullscreen_Click(this, new RoutedEventArgs());
    internal double PositionForRender => _timeline.Position;
    internal bool PreviewReadyForRender => _previewReady && _player != null && !_idle;
    internal object? PreviewPlayerForRender => _player;
    internal IntPtr PreviewHwndForRender => Video.Hwnd;
    internal bool PreviewVisibleForRender => Video.NativeVisible;
    internal double PreviewDurationForRender => _timeline.Duration;
    internal bool SavePreviewForRender(string path) => _player?.Command("screenshot-to-file", path, "window") == true;
    internal double TrimEndForRender => _timeline.Out;
    internal void SetTrimForRender(double end) => _timeline.SetOut(end);
    internal bool ViewingForRender => _viewMode;
    internal bool VerifyFullscreenLayoutForRender() =>
        _fullscreen && _fullscreenOverlay?.IsOpen == true && _fullscreenTime != null && _fullscreenDuration != null &&
        _fullscreenMarkers != null && _fullscreenSeek != null && _fullscreenPlay != null && Transport.Visibility == Visibility.Collapsed &&
        ViewSeek.Visibility == Visibility.Collapsed && Math.Abs(Video.ActualWidth - Root.ActualWidth) < 1 &&
        Math.Abs(Video.ActualHeight - Root.ActualHeight) < 1 && Root.Margin == new Thickness(0);

    internal bool VerifyRestoredLayoutForRender() =>
        !_fullscreen && _fullscreenOverlay == null && !_fullscreenControlsHidden && Transport.IsVisible && Root.Margin == new Thickness(12);

    internal bool FullscreenForRender => _fullscreen && EditorHeader.Visibility == Visibility.Collapsed;

    internal async Task<string> MeasureAccordionForRenderAsync()
    {
        double OutputY() => CropExpander.TranslatePoint(new Point(), Inspector).Y;
        UpdateLayout();
        double closed = OutputY();
        OutputExpander.IsExpanded = true;
        var samples = new List<double>();
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(20);
            UpdateLayout();
            samples.Add(OutputY());
        }
        double opened = samples[^1];
        OutputExpander.IsExpanded = false;
        await Task.Delay(220);
        UpdateLayout();
        int intermediate = samples.Count(y => y > closed + 1 && y < opened - 1);
        if (opened <= closed || Math.Abs(OutputY() - closed) > 1)
            throw new InvalidOperationException("The accordion did not move Crop and restore its layout.");
        return $"accordion Crop Y {closed:0.0} -> {opened:0.0} -> {OutputY():0.0}, intermediate samples={intermediate}, system motion={SystemParameters.ClientAreaAnimation}";
    }

    internal string DebugState
    {
        get
        {
            int mpvAudio = 0;
            if (_player?.GetDouble("track-list/count") is double n)
                for (int i = 0; i < (int)n; i++)
                    if (_player.GetString($"track-list/{i}/type") == "audio") mpvAudio++;
            var tracks = _tracks.Select(t => t.IsSound ? $"{t.Name}@{t.Offset:0.00}{(t.PreviewOffset == t.Offset ? "" : " (not placed)")}" : t.Name);
            return $"tracks=[{string.Join(", ", tracks)}] previewing={_previewTracks.Count} mpv audio tracks={mpvAudio} " +
                   $"pos={_timeline.Position:0.00} paused={_paused} summary={SummaryText.Text}";
        }
    }
    internal Task AddSoundForRender(string file, double at) => AddSoundsAsync([file], at);
    internal void MoveSoundForRender(double to) => _tracks.Last(t => t.IsSound).MoveTo(to);
    internal void PlayForRender() => TogglePlay();
    internal void SeekForRender(double t) => Seek(t);
    internal bool CanUndo => _undo != null;
    internal void SetUndoReceiptForRender() =>
        _undo = new(CurrentFile!, DateTime.UtcNow, CurrentClipDetails());
    internal void SelectQualityForRender(string quality) => Select(QualityCombo, quality);
    internal void SelectFormatForRender(string format) => Select(FormatCombo, format);
    internal void RevertForRender() => Revert_Click(this, new RoutedEventArgs());
    internal string EncodingForRender => $"{EncodingHeaderText.Text} | revert shown: {RevertPanel.Visibility == Visibility.Visible}";
    internal void ExpandOptionsForRender()
    {
        foreach (var group in new[] { CropExpander, EncodingExpander, OutputExpander }) group.IsExpanded = true;
    }
    internal string FpsChoicesForRender => string.Join(", ", FpsCombo.Items.OfType<Choice>().Select(c => c.Label));
    internal string StatusForRender => StatusText.Text;
    internal bool ProbingSourceForRender => _probingSource;
    internal void SetTitleForRender(string title) => MetadataEditor.TitleBox.Text = title;
    internal void EditDraftForRender()
    {
        _timeline.SetIn(1);
        _timeline.SetOut(4.5);
        Seek(2.25);
        _tracks[0].Include = false;
        _tracks[1].Volume = 0.46;
        MetadataEditor.TitleBox.Text = "Persisted fixture";
        MetadataEditor.GameBox.Text = "Synthetic game";
        MetadataEditor.ToggleFavorite();
        MetadataEditor.TagBox.Text = "Fixture tag";
    }

    internal void VerifyDraftForRender()
    {
        if (_timeline.In != 1 || _timeline.Out != 4.5 || Math.Abs(_timeline.Position - 2.25) > 0.25 ||
            _tracks[0].Include || _tracks[1].Volume != 0.46 || MetadataEditor.AnnotationTarget?.Details is not
            { Title: "Persisted fixture", Game: "Synthetic game", IsFavorite: true, Tags: ["Fixture tag"] })
            throw new InvalidOperationException("Editor did not restore the trim, playhead, track settings and metadata.");
    }

    internal Task ExportDraftForRender(string path) => RunExportAsync(path, CurrentContainer(forOverwrite: false), overwrite: false, wait: true);

    internal Task UndoForRender() => UndoAsync();
    internal Task SaveOverForRender(double newIn)
    {
        _timeline.SetIn(newIn);
        string dir = Path.GetDirectoryName(_media!.Path)!;
        return RunExportAsync(UniquePath(dir, Path.GetFileNameWithoutExtension(_media.Path) + ".quickclip-tmp", Path.GetExtension(_media.Path)),
            CurrentContainer(forOverwrite: true), overwrite: true);
    }
#endif
}
