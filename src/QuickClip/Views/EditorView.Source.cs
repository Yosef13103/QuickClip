using System.Windows;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Views;

public partial class EditorView
{
    private FileStamp? _sourceStamp;
    private EditorSourceState _sourceState;
    private bool _sourceSuspended, _replacingSource;
    private int _sourceReleaseVersion;
    private Task? _sourceRefresh;
    private bool _pagePreviewSuspended;
    private bool _previewReady, _probingSource;
    private long _previewEntry;
    // Native MpvPlayer owns shared read handles per playlist entry until retirement.
    private string? _sharedPreviewInput;
    private DispatcherTimer? _previewProgressTimer;

    private TaskCompletionSource<bool>? _previewInitialization;
    private TaskCompletionSource<bool>? _preparedPreview;
    private bool _galleryPreviewStaged, _galleryStartPlayback;
    private (OverwriteUndo Undo, FileStamp Stamp)? _galleryUndo;

    internal void BeginGalleryPreview(bool startAtTrim = false)
    {
        _galleryPreviewStaged = true;
        _galleryStartPlayback = startAtTrim;
        // A staged (off-screen) preview never plays; only a committed open may start.
        if (!_paused) _player?.SetProperty("pause", true);
        if (Video.Hwnd != IntPtr.Zero) Video.Visibility = Visibility.Hidden;
        if (_undo is { } undo && _sourceStamp is { } stamp) _galleryUndo = (undo, stamp);
    }

    internal void EndGalleryPreview(bool present, bool autoplay = false)
    {
        bool start = _galleryStartPlayback && autoplay;
        _galleryPreviewStaged = _galleryStartPlayback = false;
        if (present)
        {
            RestoreGalleryUndo();
            RevealNativePreview();
            FocusEditor();
            if (start) StartVerifiedAutoplay();
        }
        else SuspendPagePreview();
    }

    // Autoplay preference: only the committed, verified and visible source may start,
    // from the saved trim start when the restored playhead is outside the selection.
    private void StartVerifiedAutoplay()
    {
        if (!EditorSource.CanAutoplay(_closed, IsVisible, _pagePreviewSuspended, SourceReady, _previewReady,
            _media != null) || _player == null) return;
        if (EditorSource.AutoplayNeedsTrimSeek(_timeline.Position, _timeline.In, _timeline.Out)) Seek(_timeline.In);
        if (_player.SetProperty("pause", false))
        {
            _paused = false;
            PlayButton.Content = PauseGlyph;
        }
    }

    // A superseded open may have prepared another clip's editor state. Retain the
    // original Undo receipt until an open commits, and only restore it to the same file.
    private void RestoreGalleryUndo()
    {
        if (_galleryUndo is { } saved && saved.Stamp == _sourceStamp &&
            EditorSource.MatchesLoadedPreview(saved.Undo.Clip, CurrentFile) &&
            SharedReplaySourceProtection.CanMutate(saved.Undo.Clip))
        {
            _undo = saved.Undo;
            UndoButton.Visibility = Visibility.Visible;
        }
        _galleryUndo = null;
    }

    internal async Task<bool> PreparePreviewAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!await EnsurePreviewInitializedAsync().WaitAsync(token)) return false;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _preparedPreview = ready;
        try
        {
            await OpenAsync(path, token);
            token.ThrowIfCancellationRequested();
            if (!SourceReady || !EditorSource.MatchesLoadedPreview(CurrentFile, path)) return false;
            return _previewReady || _previewEntry != 0 && await ready.Task.WaitAsync(token);
        }
        finally { _preparedPreview = null; }
    }

    internal async Task<bool> VerifyPreparedPreviewAsync(string path, CancellationToken token)
    {
        bool Ready() => !_closed && _galleryPreviewStaged && SourceReady && _previewReady &&
            EditorSource.MatchesLoadedPreview(CurrentFile, path);
        if (!Ready() || _sourceStamp is not { } stamp) return false;
        long entry = _previewEntry;
        int release = _sourceReleaseVersion;
        var source = await Task.Run(() => EditorSource.Check(path, stamp, out _), token).WaitAsync(token);
        return source == EditorSourceState.Ready && !token.IsCancellationRequested && Ready() &&
            release == _sourceReleaseVersion && stamp == _sourceStamp &&
            entry == _previewEntry && MatchesNativePreview(entry, path);
    }

    private bool MatchesNativePreview(long entry, string path)
    {
        if (_player is not { } player || !long.TryParse(player.GetString("playlist/0/id"), out long actualEntry))
            return false;
        // The playlist retains the verified EDL input even if the demuxer's path differs.
        return EditorSource.MatchesPreparedFrame(entry, actualEntry,
            player.GetString(_sharedPreviewInput == null ? "path" : "playlist/0/filename"), path, _sharedPreviewInput);
    }

    private void ShowPreviewLoading()
    {
        Video.Visibility = Visibility.Hidden;
        EmptySourceHint.Text = "Loading preview…";
        EmptySourceHint.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation) return;
        _previewProgressTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) =>
            {
                _previewProgressTimer!.Stop();
                PreviewProgress.IsIndeterminate = true;
                PreviewProgress.Visibility = Visibility.Visible;
            }, Dispatcher);
        _previewProgressTimer.Start();
    }

    private void HidePreviewProgress()
    {
        _previewProgressTimer?.Stop();
        PreviewProgress.IsIndeterminate = false;
        PreviewProgress.Visibility = Visibility.Collapsed;
    }

    private void LoadNativePreview(string path)
    {
        _trimSeekPending = false;
        // Retire even queued entries that never reached mpv StartFile before A/B/A.
        _player?.StopPlayback();
        ReleaseSharedPreview();
        _previewEntry = 0;
        string unavailable = "Preview not available for this file";
        // loadfile enqueues opening the media. The playlist entry is available even while
        // demuxing; its ID distinguishes successive loads of the same filename.
        try
        {
            // LoadPlayback assumes ownership even if native load fails; do not dispose
            // its verified sources while mpv might still be opening the retired entry.
            (string Input, IDisposable Sources)? opened = null;
            if (SharedReplayManifest.IsManifest(path))
                opened = SharedReplayManifest.Read(path).OpenMpvEdl(path, AppSettings.Current);
            string playable = opened?.Input ?? path;
            _sharedPreviewInput = opened?.Input;
            _previewEntry = _player?.LoadPlayback(playable, opened?.Sources) ?? 0;
            if (_previewEntry > 0)
            {
                _childWindowTimer.Start();
                return;
            }
            // If mpv wasn't initialized yet, it could not take ownership.
            if (_player == null) opened?.Sources.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                   System.Text.Json.JsonException or ExportException)
        {
            Log.Failure(DiagnosticCategory.Editor, "Shared replay preview unavailable", ex);
            if (ex is SharedReplayManifest.SourcePoolUnavailableException) unavailable = ex.Message;
        }
        StopNativePreview();
        EmptySourceHint.Text = unavailable;
        _preparedPreview?.TrySetResult(false);
    }

    private void OnMpvPreviewReadyOrFailed(long entryId, int error)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _probingSource || _pendingFile != null || !SourceReady || _media == null ||
                entryId == 0 || entryId != _previewEntry) return;
            HidePreviewProgress();
            // The wrapper emits success on the first PLAYBACK_RESTART after FILE_LOADED
            // for this entry. For video, also require an active output configuration.
            bool hasVideoOutput = _media.Video == null || _player?.GetDouble("video-out-params/w") is > 0;
            if (error < 0 || !hasVideoOutput || !MatchesNativePreview(entryId, _media.Path))
            {
                StopNativePreview();
                EmptySourceHint.Visibility = Visibility.Visible;
                EmptySourceHint.Text = "Preview not available for this file";
                _preparedPreview?.TrySetResult(false);
                if (error < 0)
                    Log.Event(DiagnosticCategory.Editor, "mpv playback ended with an error", DiagnosticSeverity.Error, error);
                else if (!hasVideoOutput)
                    Log.Event(DiagnosticCategory.Editor, "mpv preview has no active video output", DiagnosticSeverity.Error);
                else
                    Log.Event(DiagnosticCategory.Editor, "mpv preview does not match the requested clip", DiagnosticSeverity.Error);
                return;
            }

            _previewReady = true;
            _preparedPreview?.TrySetResult(true);
            _idle = false;
            PlayButton.IsEnabled = true;
            Video.DisableChildWindows();
            DeleteStalePreviews();
            ApplyPreviewVolumes();
            ApplyLoop();
            UpdateOsdGeometry();
            if (!_galleryPreviewStaged) RevealNativePreview();
        });
    }

    private void RevealNativePreview()
    {
        if (!_previewReady || !SourceReady) return;
        if (_media?.Video == null)
        {
            EmptySourceHint.Text = "♪  Audio only";
            EmptySourceHint.Visibility = Visibility.Visible;
            return;
        }
        Video.Visibility = Visibility.Visible;
        EmptySourceHint.Visibility = Visibility.Collapsed;
        QueueNativePreviewRepaint();
    }
    private bool _restoreRepaintQueued;
    private bool _sourceEventsAttached;
    private Window? _sourceWindow;
    private bool SourceReady => _sourceState == EditorSourceState.Ready && !_sourceSuspended;
    private bool ShouldLoadNativePreview => Visibility == Visibility.Visible;

    internal void SuspendPagePreview()
    {
        if (_closed || _pagePreviewSuspended) return;
        _pagePreviewSuspended = true;
        // Stop releases the demuxer and decoder. Turning off the forced window also
        // releases gpu-next's idle surface while keeping the context and HWND reusable.
        _soundPreviewTimer.Stop();
        _player?.SetProperty("force-window", false);
        StopNativePreview();
        PlayButton.Content = PlayGlyph;
    }

    internal Task ResumePagePreviewAsync() => _pagePreviewSuspended ? RefreshSourceAsync() : Task.CompletedTask;

    private void ReactivateNativePreview()
    {
        if (!_pagePreviewSuspended) return;
        _pagePreviewSuspended = false;
        _player?.SetProperty("force-window", true);
    }

    private void AttachSourceEvents()
    {
        // Subscribe exactly once even if the host's visual tree is reattached.
        if (_sourceEventsAttached) return;
        _sourceEventsAttached = true;
        ClipDeletion.Current.Releasing += OnSourceReleasing;
        ClipDeletion.Current.Changed += OnSourceDeletionChanged;
        _sourceWindow = Window.GetWindow(this);
        if (_sourceWindow != null)
        {
            _sourceWindow.Activated += OnSourceWindowActivated;
            _sourceWindow.StateChanged += OnSourceWindowStateChanged;
            _sourceWindow.IsVisibleChanged += OnSourceWindowVisibilityChanged;
        }
    }

    private void DetachSourceEvents()
    {
        if (!_sourceEventsAttached) return;
        _sourceEventsAttached = false;
        ClipDeletion.Current.Releasing -= OnSourceReleasing;
        ClipDeletion.Current.Changed -= OnSourceDeletionChanged;
        if (_sourceWindow != null)
        {
            _sourceWindow.Activated -= OnSourceWindowActivated;
            _sourceWindow.StateChanged -= OnSourceWindowStateChanged;
            _sourceWindow.IsVisibleChanged -= OnSourceWindowVisibilityChanged;
        }
        _sourceWindow = null;
    }

    private void OnSourceReleasing(IReadOnlyList<string> paths)
    {
        if (_closed || _deletingMedia || _replacingSource || CurrentFile is not { } path ||
            !EditorSource.Matches(path, paths)) return;
        _sourceSuspended = true;
        ++_sourceReleaseVersion;
        StopSourcePreview();
        UpdateUiState();
    }

    private void OnSourceDeletionChanged() => Dispatcher.BeginInvoke(async () =>
    {
        if (_sourceRefresh is { IsCompleted: false } pending) await pending;
        await RefreshSourceAsync();
    });
    private async void OnSourceWindowActivated(object? sender, EventArgs e)
    {
        if (IsVisible) await RefreshSourceAsync();
        QueueNativePreviewRepaint();
    }

    private void OnSourceWindowStateChanged(object? sender, EventArgs e)
    {
        if (_sourceWindow?.WindowState != WindowState.Minimized)
            QueueNativePreviewRepaint();
    }

    private void OnSourceWindowVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) QueueNativePreviewRepaint();
    }

    /// <summary>
    /// WPF restores the chrome before the HwndHost child is positioned/composited.
    /// Coalesce tray, taskbar and activation events and repaint only after layout has settled.
    /// Never unload/reopen media or change the paused state or playhead.
    /// </summary>
    private void QueueNativePreviewRepaint()
    {
        if (_restoreRepaintQueued || _closed || !IsVisible || _sourceWindow is not { IsVisible: true } window ||
            window.WindowState == WindowState.Minimized) return;
        _restoreRepaintQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _restoreRepaintQueued = false;
                if (EditorSource.ShouldRepaintNativePreview(
                    _sourceWindow?.IsVisible == true,
                    _sourceWindow?.WindowState == WindowState.Minimized,
                    IsVisible && !_galleryPreviewStaged, SourceReady, _previewReady, _media != null))
                {
                    // Only update mpv's letterbox after its HWND has been laid out.
                    Video.RefreshAfterRestore();
                    _player?.RefreshTheme();
                    Video.RefreshAfterRestore();
                }
            }), DispatcherPriority.ContextIdle)), DispatcherPriority.Loaded);
    }

    private void StopSourcePreview(bool keepLoading = false)
    {
        _waveCts?.Cancel();
        _keyframeCts?.Cancel();
        _soundCts?.Cancel();
        _soundPreviewTimer.Stop();
        StopNativePreview(keepLoading);
    }

    private void StopNativePreview(bool keepLoading = false)
    {
        _childWindowTimer.Stop();
        _audioSyncTimer.Stop();
        _paused = true;
        _trimSeekPending = false;
        _previewReady = false;
        _previewEntry = 0;
        if (!keepLoading) HidePreviewProgress();
        PlayButton.IsEnabled = false;
        // libmpv can retain the last rendered frame while idle. Hide its HWND until
        // playback restart verifies that the requested current clip is ready.
        Video.Visibility = Visibility.Hidden;
        _player?.StopPlayback();
        ReleaseSharedPreview();
    }

    private void ReleaseSharedPreview()
    {
        // Native MpvPlayer retains source handles until the corresponding entry retires.
        _sharedPreviewInput = null;
    }

    private void ClearNativePreview()
    {
        StopSourcePreview();
        _player?.Command("playlist-clear");
        _player?.SetList("audio-files", []);
        EmptySourceHint.Text = "Open a video or drop it here";
        EmptySourceHint.Visibility = Visibility.Visible;
    }

    private void SetSourceState(EditorSourceState state)
    {
        _sourceState = state;
        _sourceSuspended = false;
        bool ready = state == EditorSourceState.Ready;
        if (!ready)
        {
            StopSourcePreview();
            _exportCts?.Cancel();
            UnavailableSourceText.Text = EditorSource.Message(state) +
                "\n\nYour edits are kept in this editor. Restore the original source to export them.";
        }
        bool showBlockingPrompt = AppProfile.IsPersonal && !ready && _media != null;
        MissingSourceOverlay.Visibility = showBlockingPrompt ? Visibility.Visible : Visibility.Collapsed;
        SetRecoveryInteraction(showBlockingPrompt);
        if (showBlockingPrompt)
        {
            if (IsVisible && !MissingSourceOverlay.IsKeyboardFocusWithin) RetryMissingSourceButton.Focus();
            MissingSourceOverlayTitle.Text = state == EditorSourceState.Missing ? "Recording is missing" : "Recording unavailable";
            MissingSourceOverlayMessage.Text = EditorSource.Message(state) +
                "\n\nClear editor closes this clip without deleting any recording.";
        }
        Video.Visibility = ready && _media != null && _previewReady && !_probingSource
            ? Visibility.Visible : Visibility.Hidden;
        EmptySourceHint.Visibility = ready
            ? _previewReady && _media != null ? Visibility.Collapsed : Visibility.Visible
            : Visibility.Collapsed;
        if (ready && _media == null)
            EmptySourceHint.Text = "Open a video or drop it here";
        UnavailableSource.Visibility = ready || showBlockingPrompt ? Visibility.Collapsed : Visibility.Visible;
        Timeline.HasMedia = ready && _media != null;
        UpdateUiState();
        if (AppProfile.IsPersonal) ClearMissingSourceButton.IsEnabled = _media != null && _exportCts == null;
        UpdateViewSeek();
    }

    private void SetRecoveryInteraction(bool blocked)
    {
        EditorHeader.IsEnabled = TimelineDivider.IsEnabled = InspectorDivider.IsEnabled = !blocked;
        AllowDrop = !blocked;
        if (blocked) SoundDropHint.Visibility = Visibility.Collapsed;
    }

    private bool VerifySource(string path)
    {
        var state = EditorSource.Check(path, _sourceStamp, out _);
        if (state == EditorSourceState.Ready) return true;
        SetSourceState(state);
        return false;
    }

    private async void RetrySource_Click(object sender, RoutedEventArgs e) => await RefreshSourceAsync();

    private async void ClearUnavailableSource_Click(object sender, RoutedEventArgs e)
    {
        if (!AppProfile.IsPersonal || SourceReady || _media == null || _closed || _loading ||
            _deletingMedia || _exportCts != null || _sourceRefresh is { IsCompleted: false } || MetadataEditor.IsSaving)
            return;
        if (!await TryLeaveClipAsync()) return;

        // Forget the unavailable source in this editor only. Never delete media or Gallery entries.
        ClearNativePreview();
        _keyframeCts?.Cancel();
        _stalePreviews.AddRange(_tracks.Select(t => t.PreviewFile).OfType<string>());
        foreach (var track in _tracks)
        {
            track.Changed -= OnTrackChanged;
            track.Moved -= OnSoundMoved;
            track.RemoveRequested -= RemoveSound;
        }
        _tracks.Clear();
        DeleteStalePreviews();
        MetadataEditor.Clear();
        _media = null;
        _sourceStamp = null;
        _openedDraft = null;
        ClearEditDraft();
        _undo = null;
        _lastExport = null;
        _sourceState = EditorSourceState.Ready;
        _sourceSuspended = false;

        MissingSourceOverlay.Visibility = UnavailableSource.Visibility = Visibility.Collapsed;
        SetRecoveryInteraction(false);
        Video.Visibility = Visibility.Hidden;
        EmptySourceHint.Visibility = Visibility.Visible;
        RevealButton.Visibility = UndoButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "";
        FileTitle = null;
        FileNameText.Text = "No file open";
        FileInfoText.Text = "Open a video or audio file, or drop one onto this window.";
        FileNameText.ToolTip = null;
        FavoriteButton.Tag = false;
        MetadataGroup.Visibility = Visibility.Collapsed;
        _timeline.Reset(0);
        Timeline.HasMedia = false;
        Timeline.SetBookmarks([]);
        _crop.Reset(0, 0);
        LoopToggle.IsChecked = false;
        UpdateTrackHeader();
        UpdateUiState();
        UpdateViewSeek();
        TitleChanged?.Invoke();
        Root.Focus();
    }

    internal async Task RefreshDisplayedClipAsync()
    {
        if (_leavingClip || _loading || _resettingDraft || _closed || MetadataEditor.IsSaving ||
            _editWrite is { IsCompleted: false }) return;
        await RefreshSourceAsync();
        await RefreshMetadataAsync();
    }

    internal Task RefreshMetadataOnReturnAsync() => RefreshMetadataAsync();

    private async Task RefreshMetadataAsync()
    {
        if (!AppProfile.IsPersonal || !SourceReady || _closed || _loading || CurrentFile is not { } path ||
            _sourceStamp is not { } stamp || MetadataEditor.HasDraft || MetadataEditor.IsSaving) return;
        var initial = MetadataEditor.AnnotationTarget?.Details;
        using var timeout = new CancellationTokenSource(SaveDeadline.Duration);
        try
        {
            var read = ReadMetadataAsync(path, stamp, timeout.Token);
            var details = await read.WaitAsync(timeout.Token);
            if (details != null && !_closed && _sourceStamp == stamp &&
                ReferenceEquals(initial, MetadataEditor.AnnotationTarget?.Details) &&
                MetadataEditor.ApplyCommittedDetails(details))
                ShowClipTitle(details);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Failure(DiagnosticCategory.Editor, "Could not refresh clip details", ex);
        }
    }

    private async Task<ClipDetails?> ReadMetadataAsync(string path, FileStamp stamp, CancellationToken token = default,
        DateTimeOffset? embeddedCreationTime = null)
    {
        var details = await PersonalLibrary.Current.ReadAsync(path, token);
        var folder = _settings.ClipsFolder;
        var embedded = embeddedCreationTime ?? (SavedRecordingFolders.Paths.Equals(CurrentFile, path) ? _media?.EmbeddedCreationTime : null);
        return await Task.Run(() =>
        {
            if (EditorSource.Check(path, stamp, out _) != EditorSourceState.Ready) return null;
            var sidecar = ClipDetailsStore.Read(new FileInfo(path), ClipLibrary.InitialGame(folder, path), embedded);
            return details == null ? sidecar : QuickClip.Recording.RecordingAudioMix.WithSavedDefaults(details, sidecar);
        }, token);
    }

    private Task RefreshSourceAsync() => _sourceRefresh is { IsCompleted: false } pending
        ? pending : _sourceRefresh = CheckSourceAsync();

    private async Task CheckSourceAsync()
    {
        if (_closed || _loading || _deletingMedia || _replacingSource || _sourceSuspended && ClipDeletion.Current.Busy ||
            CurrentFile is not { } path) return;
        var stamp = _sourceStamp;
        bool wasUnavailable = _sourceState != EditorSourceState.Ready;
        var media = _media;
        int releaseVersion = _sourceReleaseVersion;
        bool CheckStillApplies() => !_closed && !_loading && !_deletingMedia && !_replacingSource &&
            ReferenceEquals(media, _media) && _sourceStamp == stamp && _sourceReleaseVersion == releaseVersion;
        RetryMissingSourceButton.IsEnabled = false;
        try
        {
            var state = await Task.Run(() => EditorSource.Check(path, stamp, out _));
            if (!CheckStillApplies()) return;
            if (state != EditorSourceState.Ready)
            {
                SetSourceState(state);
                return;
            }
            bool sourceRecovery = wasUnavailable || _sourceSuspended;
            if (!sourceRecovery && !_pagePreviewSuspended) return;
            if (wasUnavailable)
            {
                await MediaInfo.ProbeAsync(path);
                state = await Task.Run(() => EditorSource.Check(path, stamp, out _));
            }
            if (!CheckStillApplies()) return;
            if (sourceRecovery) SetSourceState(state);
            if (state != EditorSourceState.Ready) return;
            if (ShouldLoadNativePreview)
            {
                bool resuming = _pagePreviewSuspended;
                ReloadPreview();
                if (resuming) RenderSoundPreviews();
            }
            if (sourceRecovery)
            {
                StartWaveforms();
                if (media != null) _ = LoadKeyframesAsync(media);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (CheckStillApplies())
            {
                var state = await Task.Run(() => EditorSource.Check(path, stamp, out _));
                if (CheckStillApplies())
                    SetSourceState(state == EditorSourceState.Ready ? EditorSourceState.Unreadable : state);
            }
        }
        finally
        {
            RetryMissingSourceButton.IsEnabled = true;
        }
    }
}
