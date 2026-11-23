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
        var poster = card?.DataContext is ClipItem { Thumbnail: not null } item && EditorSource.MatchesLoadedPreview(item.Path, path)
            ? card.FindName("PosterImage") as FrameworkElement : null;
        bool animate = SystemParameters.ClientAreaAnimation;
#if DEBUG
        animate &= !_galleryPresentationReduceMotion;
#endif
        var visual = _galleryOpenVisual = new GalleryOpenVisual(Pages, animate ? poster : null, CancelGalleryOpen);
        return _galleryOpenTask = OpenGalleryCardCoreAsync(path, previous, opening, ++_pageRequest, visual);
    }

    private async Task OpenGalleryCardCoreAsync(string path, Task? previous, CancellationTokenSource opening,
        long request, GalleryOpenVisual visual)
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
                await Dispatcher.Yield(DispatcherPriority.Background);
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
                editor.BeginGalleryPreview();
                editor.RenderTransform = new TranslateTransform(-offset, 0);
                editor.IsEnabled = false;
                editor.Visibility = Visibility.Visible;
                visual.TrackDestination(editor, offset);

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
                editor.EndGalleryPreview(present: true);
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
        private static readonly TimeSpan Movement = TimeSpan.FromMilliseconds(240);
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
        private readonly ScaleTransform _scale = new();
        private readonly TranslateTransform _translation = new();
        private EditorView? _destination;
        private double _stageOffset;
        private Rect _target = Rect.Empty;
        private long _movementStart;
        internal bool IsDisposed { get; private set; }
#if DEBUG
        internal Rect TargetForRender => _target;
        internal Rect PosterForRender => _snapshot == null ? Rect.Empty : new(_translation.X, _translation.Y,
            _snapshot.Width * _scale.ScaleX, _snapshot.Height * _scale.ScaleY);
        internal bool FeedbackForRender => _feedback.IsVisible;
        internal Button ActionForRender => _cancel;
        internal Button RetryForRender => _retry;
        internal string MessageForRender => _message.Text;
#endif

        internal GalleryOpenVisual(FrameworkElement host, FrameworkElement? poster, Action cancel) : base(host)
        {
            _layer = AdornerLayer.GetAdornerLayer(host);
            AddVisualChild(_layout);
            if (poster != null) AddSnapshot(host, poster);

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

        private void AddSnapshot(FrameworkElement host, FrameworkElement poster)
        {
            if (!poster.IsVisible || poster.ActualWidth < 1 || poster.ActualHeight < 1 ||
                !host.IsAncestorOf(poster)) return;
            try
            {
                var bounds = poster.TransformToAncestor(host).TransformBounds(new Rect(poster.RenderSize));
                if (!new Rect(host.RenderSize).IntersectsWith(bounds)) return;
                var dpi = VisualTreeHelper.GetDpi(poster);
                double scale = Math.Min(dpi.DpiScaleX, 768 / Math.Max(poster.ActualWidth, poster.ActualHeight));
                var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(poster.ActualWidth * scale)),
                    Math.Max(1, (int)Math.Ceiling(poster.ActualHeight * scale)), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(poster);
                bitmap.Freeze();
                _scrim = new Border { IsHitTestVisible = false, Opacity = 0 };
                _scrim.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
                _layout.Children.Add(_scrim);
                _translation.X = bounds.X;
                _translation.Y = bounds.Y;
                _snapshot = new Image
                {
                    Source = bitmap, Width = bounds.Width, Height = bounds.Height, Stretch = Stretch.Fill,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false, Opacity = .85,
                    RenderTransform = new TransformGroup { Children = { _scale, _translation } },
                };
                _layout.Children.Add(_snapshot);
            }
            catch (InvalidOperationException)
            {
                // Virtualized cards can detach during layout. The preview still opens.
            }
        }

        internal void TrackDestination(EditorView editor, double offset)
        {
            if (_snapshot == null) return;
            _destination = editor;
            _stageOffset = offset;
            editor.LayoutUpdated += UpdateDestination;
            UpdateDestination(null, EventArgs.Empty);
        }

        private void UpdateDestination(object? sender, EventArgs e)
        {
            if (_snapshot == null || _destination is not { } editor || !AdornedElement.IsAncestorOf(editor)) return;
            var preview = editor.PreviewWell;
            if (!preview.IsArrangeValid || preview.ActualWidth < 1 || preview.ActualHeight < 1) return;
            var bounds = preview.TransformToAncestor(AdornedElement).TransformBounds(new Rect(preview.RenderSize));
            bounds.Offset(_stageOffset, 0);
            bounds.Intersect(new Rect(AdornedElement.RenderSize));
            if (bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1) return;

            // Match mpv's letterbox geometry instead of stretching the poster.
            double factor = Math.Min(bounds.Width / _snapshot.Width, bounds.Height / _snapshot.Height);
            var target = new Rect(bounds.X + (bounds.Width - _snapshot.Width * factor) / 2,
                bounds.Y + (bounds.Height - _snapshot.Height * factor) / 2, _snapshot.Width * factor, _snapshot.Height * factor);
            if (target == _target) return;
            _target = target;
            if (_movementStart == 0) _movementStart = Stopwatch.GetTimestamp();
            var remaining = Movement - Stopwatch.GetElapsedTime(_movementStart);

            Animate(_translation, TranslateTransform.XProperty, target.X, remaining);
            Animate(_translation, TranslateTransform.YProperty, target.Y, remaining);
            Animate(_scale, ScaleTransform.ScaleXProperty, factor, remaining);
            Animate(_scale, ScaleTransform.ScaleYProperty, factor, remaining);
            Animate(_snapshot, OpacityProperty, 1, remaining);
            if (_scrim != null) Animate(_scrim, OpacityProperty, .55, remaining);
        }

        private static void Animate(DependencyObject target, DependencyProperty property, double value, TimeSpan remaining)
        {
            var current = (double)target.GetValue(property);
            target.SetValue(property, value);
            ((IAnimatable)target).BeginAnimation(property,
                remaining > TimeSpan.Zero ? MovementAnimation(current, value, remaining) : null);
        }

        private static DoubleAnimation MovementAnimation(double from, double to, TimeSpan duration) =>
            new(from, to, duration)
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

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
            if (_destination != null) _destination.LayoutUpdated -= UpdateDestination;
            _destination = null;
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
