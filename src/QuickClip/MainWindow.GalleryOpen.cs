using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;
using QuickClip.Views;

namespace QuickClip;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryOpening;
    private Task? _galleryOpenTask;
    private string? _galleryOpeningPath;
    private EditorView? _galleryStagedEditor;
    private GalleryOpenVisual? _galleryOpenVisual;

    private async Task<bool> PrepareReplayCombinationAsync(IReadOnlyList<string> paths)
    {
        CancelGalleryOpen();
        if (_galleryOpenTask is { } opening) await opening;
        if (_closing) return false;
        if (!Gallery.IsVisible && !await ShowPageAsync(Gallery)) return false;
        if (_editor is { CurrentFile: { } path } editor && EditorSource.Matches(path, paths))
        {
            if (!await editor.FlushForNavigationAsync()) return false;
            editor.SuspendPagePreview();
        }
        _player?.Unload();
        return await Gallery.FlushAnnotationsAsync();
    }

    internal async Task<bool> ReleaseAutomaticReplayViewersAsync(IReadOnlyList<MediaSource> clips, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closing || System.Windows.Interop.ComponentDispatcher.IsThreadModal) return false;
        var affectedPaths = clips.Select(clip => clip.Path).ToHashSet(SavedRecordingFolders.Paths);
        string? projectPath = Gallery.ProjectPreviewPath;
        string?[] openPaths = [_galleryOpeningPath, _editor?.CurrentFile, _player?.CurrentClipPath];
        var possibleAliases = openPaths.OfType<string>().Where(path =>
            !affectedPaths.Contains(path) && Recording.SharedReplayManifest.IsManifest(path)).Distinct(SavedRecordingFolders.Paths).ToArray();
        if (possibleAliases.Length != 0)
        {
            var confirmed = await Task.Run(() => possibleAliases.Where(HasSameIdentity).ToArray(), token).WaitAsync(token);
            affectedPaths.UnionWith(confirmed);
            if (_closing || System.Windows.Interop.ComponentDispatcher.IsThreadModal) return false;
        }
        if (projectPath != null && Recording.SharedReplayManifest.IsManifest(projectPath) && !Matches(projectPath))
        {
            bool? affected = await Task.Run(() => IsAffectedProjectReplay(projectPath), token).WaitAsync(token);
            if (affected == null) return false;
            if (affected.Value) affectedPaths.Add(projectPath);
            if (_closing || System.Windows.Interop.ComponentDispatcher.IsThreadModal) return false;
        }
        if (Matches(_galleryOpeningPath))
        {
            CancelGalleryOpen();
            if (_galleryOpenTask is { } opening) await opening.WaitAsync(token);
        }
        long request = _pageRequest;
        var editor = _editor;
        string? editorPath = editor?.CurrentFile;
        bool editorAffected = Matches(editorPath);
        if (editorAffected && !await editor!.FlushForReplayCombinationAsync().WaitAsync(token)) return false;
        if (!await Gallery.FlushAutomaticReplayAnnotationsAsync(Matches).WaitAsync(token)) return false;
        token.ThrowIfCancellationRequested();
        string? currentProjectPath = Gallery.ProjectPreviewPath;
        if (_closing || request != _pageRequest || editorAffected && editor!.CurrentFile != editorPath ||
            currentProjectPath != null && Recording.SharedReplayManifest.IsManifest(currentProjectPath) &&
                !SavedRecordingFolders.Paths.Equals(projectPath, currentProjectPath) && !Matches(currentProjectPath) ||
            !Gallery.ReleaseAutomaticReplayPreviews(Matches)) return false;

        bool playerAffected = _player?.Visibility == Visibility.Visible && Matches(_player.CurrentClipPath);
        if (editorAffected || playerAffected)
        {
            bool navigate = editorAffected && editor!.Visibility == Visibility.Visible || playerAffected;
            if (navigate) Gallery.ShowReplayCombinationNotice("Closed the clip preview to combine overlapping saves.");
            if (editorAffected) editor!.SuspendPagePreview();
            if (navigate) ShowPage(Gallery);
        }
        return true;

        bool Matches(string? path) => path != null && affectedPaths.Contains(path);

        bool HasSameIdentity(string path)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var stamp = MediaSource.Capture(path).Stamp;
                return stamp.Identity != null && clips.Any(clip => clip.Stamp == stamp);
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { return false; }
        }

        bool? IsAffectedProjectReplay(string path)
        {
            try { return Recording.ReplayOverlapService.IsReplayAlias(MediaSource.Capture(path), clips, token); }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) ||
                ex is ExportException or InvalidDataException or System.Text.Json.JsonException) { return null; }
        }
    }

    private void CancelGalleryOpen()
    {
        _galleryOpenVisual?.Dispose();
        _galleryOpenVisual = null;
        Gallery.SuppressHoverPreview = false;
        _galleryOpening?.Cancel();
        _galleryOpeningPath = null;
    }

    private Task OpenGalleryCardAsync(string path, FrameworkElement? card)
    {
        if (_closing || !IsVisible || WindowState == WindowState.Minimized || !Gallery.IsVisible)
            return Task.CompletedTask;

        CancelGalleryOpen();
        var previous = _galleryOpenTask;
        var timeout = TimeSpan.FromSeconds(25);
#if DEBUG
        timeout = _galleryPresentationTimeout ?? timeout;
#endif
        var opening = new CancellationTokenSource(timeout);
        _galleryOpening = opening;
        _galleryOpeningPath = path;
        Gallery.SuppressHoverPreview = true;
        Gallery.StopHoverPreview();
        // Owner-accepted Development feedback: a brief in-place card emphasis, not a
        // poster flight into the Editor. The Editor still commits only after a verified frame.
        var pressed = card?.DataContext is ClipItem item && EditorSource.MatchesLoadedPreview(item.Path, path) ? card : null;
        bool animate = SystemParameters.ClientAreaAnimation;
#if DEBUG
        animate &= !_galleryPresentationReduceMotion;
#endif
        var visual = _galleryOpenVisual = new GalleryOpenVisual(Pages, animate ? pressed : null, CancelGalleryOpen);
        bool autoplay = AppProfile.IsPersonal && AppSettings.Current.GalleryEditorAutoplay;
        return _galleryOpenTask = OpenGalleryCardCoreAsync(path, previous, opening, ++_pageRequest, visual, autoplay);
    }

    private async Task OpenGalleryCardCoreAsync(string path, Task? previous, CancellationTokenSource opening,
        long request, GalleryOpenVisual visual, bool autoplay)
    {
        using (opening)
        {
            var token = opening.Token;
            EditorView? editor = null;
            bool committed = false;
            bool revoked = false;
            string? failure = null;
            void OnReleasing(IReadOnlyList<string> paths)
            {
                if (!EditorSource.Matches(path, paths)) return;
                revoked = true;
                opening.Cancel();
            }

            ClipDeletion.Current.Releasing += OnReleasing;
            try
            {
                // The previous request owns the shared Editor until its cleanup finishes.
                if (previous != null) await previous;
                token.ThrowIfCancellationRequested();
                if (!CanPresentGalleryOpen(request)) return;
                if (!SavedRecordingFolders.ContainsMedia(AppSettings.Current, path))
                {
                    failure = "This clip is no longer in a Gallery source.";
                    return;
                }

                // The first HwndHost must be created with a real parent. Stage it outside
                // the client before laying out the destination, and keep it hidden on readiness.
                editor = _galleryStagedEditor = EditorPage;
                double offset = Math.Max(SystemParameters.VirtualScreenWidth, Pages.ActualWidth) + 512;
                editor.BeginGalleryPreview(startAtTrim: autoplay);
                editor.RenderTransform = new TranslateTransform(-offset, 0);
                editor.IsEnabled = false;
                editor.Visibility = Visibility.Visible;

                var flush = _navigationFlush is { IsCompleted: false } pending ? pending : Gallery.FlushAnnotationsAsync();
                _navigationFlush = flush;
                if (!await flush.WaitAsync(token))
                {
                    failure = "Gallery changes could not be saved.";
                    return;
                }
                if (!CanPresentGalleryOpen(request)) return;
                if (!await editor.PreparePreviewAsync(path, token))
                {
                    failure = "Could not open the preview.";
                    return;
                }
#if DEBUG
                if (_galleryPresentationGate is { } gate) await gate(path, token);
#endif
                if (!await editor.VerifyPreparedPreviewAsync(path, token))
                {
                    failure = "This clip changed or is no longer available.";
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (!CanPresentGalleryOpen(request)) return;
                if (!SavedRecordingFolders.ContainsMedia(AppSettings.Current, path))
                {
                    failure = "This clip is no longer in a Gallery source.";
                    return;
                }

                editor.SetNavigationClips(Gallery.EditorNavigationPaths());
                visual.Dispose();
                editor.RenderTransform = Transform.Identity;
                editor.IsEnabled = true;
                // Show the WPF page and remove the adorner before exposing the native child.
                ShowPage(editor);
                editor.EndGalleryPreview(present: true, autoplay: autoplay);
                committed = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                failure = revoked ? "This clip is no longer available." : "The preview took too long.";
            }
            catch (Exception ex)
            {
                Log.Failure(DiagnosticCategory.Editor, "Could not prepare Gallery preview", ex);
                failure = "Could not open the preview.";
            }
            finally
            {
                ClipDeletion.Current.Releasing -= OnReleasing;
                if (editor != null)
                {
                    if (!committed)
                    {
                        editor.EndGalleryPreview(present: false);
                        editor.Visibility = Visibility.Collapsed;
                    }
                    editor.RenderTransform = Transform.Identity;
                    editor.IsEnabled = true;
                    _galleryStagedEditor = null;
                }

                if (failure != null && CanPresentGalleryOpen(request) && !visual.IsDisposed)
                    visual.ShowFailure(failure, () => _ = OpenGalleryCardAsync(path, null));
                else
                {
                    visual.Dispose();
                    if (ReferenceEquals(_galleryOpenVisual, visual)) _galleryOpenVisual = null;
                }
                if (ReferenceEquals(_galleryOpening, opening))
                {
                    _galleryOpening = null;
                    _galleryOpeningPath = null;
                    Gallery.SuppressHoverPreview = false;
                }
            }
        }
    }

    private bool CanPresentGalleryOpen(long request) => request == _pageRequest && !_closing &&
        IsVisible && WindowState != WindowState.Minimized && Gallery.IsVisible;

    private sealed class GalleryOpenVisual : Adorner, IDisposable
    {
        private readonly AdornerLayer? _layer;
        private readonly Grid _layout = new() { ClipToBounds = true };
        private readonly Border _feedback = new()
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 12, 12, 24), Padding = new Thickness(12, 8, 8, 8),
            CornerRadius = new CornerRadius(8), Visibility = Visibility.Collapsed,
        };
        private readonly TextBlock _message = new()
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0),
        };
        private readonly Button _retry = new() { Content = "Retry", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
        private readonly Button _cancel = new() { Content = "Cancel" };
        private readonly DispatcherTimer _progress;
        private Image? _snapshot;
        private Border? _scrim;
        private Rect _snapshotBounds = Rect.Empty;
        internal bool IsDisposed { get; private set; }
#if DEBUG
        internal Rect PosterForRender => _snapshot == null ? Rect.Empty : _snapshotBounds;
        internal bool FeedbackForRender => _feedback.IsVisible;
        internal Button ActionForRender => _cancel;
        internal Button RetryForRender => _retry;
        internal string MessageForRender => _message.Text;
#endif

        internal GalleryOpenVisual(FrameworkElement host, FrameworkElement? card, Action cancel) : base(host)
        {
            _layer = AdornerLayer.GetAdornerLayer(host);
            _feedback.MaxWidth = 720;
            AddVisualChild(_layout);
            if (card != null) AddSnapshot(host, card);

            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(_retry);
            actions.Children.Add(_cancel);
            DockPanel.SetDock(actions, Dock.Right);
            var content = new DockPanel();
            content.Children.Add(actions);
            content.Children.Add(_message);
            _message.Text = "Preparing preview…";
            AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
            _message.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            _cancel.Click += (_, _) => cancel();
            _feedback.Child = content;
            _feedback.SetResourceReference(Border.BackgroundProperty, "ElevatedSurfaceBrush");
            _layout.Children.Add(_feedback);
            _progress = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
                (_, _) => { _progress!.Stop(); _feedback.Visibility = Visibility.Visible; }, Dispatcher);
            _layer?.Add(this);
        }

        // A bounded in-place emphasis that continues through the usual preparation interval.
        // It never tracks or animates toward the staged Editor layout.
        private void AddSnapshot(FrameworkElement host, FrameworkElement card)
        {
            if (!card.IsVisible || card.ActualWidth < 1 || card.ActualHeight < 1 ||
                !host.IsAncestorOf(card)) return;
            try
            {
                var bounds = card.TransformToAncestor(host).TransformBounds(new Rect(card.RenderSize));
                if (!new Rect(host.RenderSize).IntersectsWith(bounds)) return;
                var dpi = VisualTreeHelper.GetDpi(card);
                double scale = Math.Min(dpi.DpiScaleX, 768 / Math.Max(card.ActualWidth, card.ActualHeight));
                var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(card.ActualWidth * scale)),
                    Math.Max(1, (int)Math.Ceiling(card.ActualHeight * scale)), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(card);
                bitmap.Freeze();
                _scrim = new Border { IsHitTestVisible = false, Background = new SolidColorBrush(Color.FromArgb(16, 0, 0, 0)) };
                _layout.Children.Add(_scrim);
                var emphasis = new ScaleTransform();
                _snapshot = new Image
                {
                    Source = bitmap, Width = bounds.Width, Height = bounds.Height, Stretch = Stretch.Fill,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false, RenderTransform = emphasis, RenderTransformOrigin = new Point(.5, .5),
                    Margin = new Thickness(bounds.X, bounds.Y, 0, 0),
                };
                _snapshotBounds = bounds;
                _layout.Children.Add(_snapshot);
                var expand = new DoubleAnimation(1, 1.065, TimeSpan.FromMilliseconds(420))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                };
                emphasis.BeginAnimation(ScaleTransform.ScaleXProperty, expand);
                emphasis.BeginAnimation(ScaleTransform.ScaleYProperty, expand);
            }
            catch (InvalidOperationException)
            {
                // Virtualized cards can detach during layout. The preview still opens.
            }
        }

        internal void ShowFailure(string message, Action retry)
        {
            ClearSnapshot();
            _progress.Stop();
            _message.Text = message;
            _retry.Visibility = Visibility.Visible;
            _retry.Click += (_, _) => retry();
            _cancel.Content = "Dismiss";
            _feedback.Visibility = Visibility.Visible;
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _layout;

        protected override Size MeasureOverride(Size size)
        {
            _layout.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size size)
        {
            _layout.Arrange(new Rect(AdornedElement.RenderSize));
            return size;
        }

        private void ClearSnapshot()
        {
            if (_scrim != null) _layout.Children.Remove(_scrim);
            _scrim = null;
            if (_snapshot == null) return;
            _layout.Children.Remove(_snapshot);
            _snapshot.Source = null;
            _snapshot = null;
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            _progress.Stop();
            ClearSnapshot();
            _layer?.Remove(this);
        }
    }
}
