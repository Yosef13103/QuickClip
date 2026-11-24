using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Views;

namespace QuickClip;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryOpening;
    private Task? _galleryOpenTask;
    private EditorView? _galleryStagedEditor;
    private GalleryOpenVisual? _galleryOpenVisual;
    private EditorView? _galleryReturningEditor;
    private string? _galleryOriginPath;

    private void CancelGalleryOpen()
    {
        _galleryOpenVisual?.Dispose();
        _galleryOpenVisual = null;
        FinishGalleryReturn();
        if (_galleryStagedEditor is { } staged && staged.RenderTransform == Transform.Identity)
            GalleryOpenVisual.SetOpacity(staged, 0);
        Gallery.SuppressHoverPreview = false;
        _galleryOpening?.Cancel();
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
        Gallery.SuppressHoverPreview = true;
        Gallery.StopHoverPreview();
        var source = card?.DataContext is ClipItem item && EditorSource.MatchesLoadedPreview(item.Path, path)
            ? card : null;
        var visual = _galleryOpenVisual = new GalleryOpenVisual(Pages, AnimateGalleryTransition ? source : null, CancelGalleryOpen);
        return _galleryOpenTask = OpenGalleryCardCoreAsync(path, previous, opening, ++_pageRequest, visual);
    }

    private bool AnimateGalleryTransition => SystemParameters.ClientAreaAnimation
#if DEBUG
        && !_galleryPresentationReduceMotion
#endif
        ;

    private async Task OpenGalleryCardCoreAsync(string path, Task? previous, CancellationTokenSource opening,
        long request, GalleryOpenVisual visual)
    {
        using (opening)
        {
            var token = opening.Token;
            EditorView? editor = null;
            Task? chrome = null;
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
                if (!await editor.PreparePreviewAsync(path, token, () =>
                    {
                        if (visual.HasCard && editor.NativePreviewHidden)
                            chrome = RevealGalleryEditorAsync(editor, visual, request, token);
                    }))
                {
                    failure = "Could not open the preview.";
                    return;
                }
                if (chrome == null && visual.HasCard && editor.HidePreviewForGalleryTransition())
                    chrome = RevealGalleryEditorAsync(editor, visual, request, token);
#if DEBUG
                if (_galleryPresentationGate is { } gate) await gate(path, token);
#endif
                if (chrome != null) await chrome;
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
                bool focusEditor = IsActive && (Keyboard.FocusedElement == null ||
                    Gallery.IsKeyboardFocusWithin || visual.IsKeyboardFocusWithin ||
                    ReferenceEquals(Keyboard.FocusedElement, this));
                _galleryOriginPath = visual.HasCard ? path : null;
                visual.Dispose();
                editor.RenderTransform = Transform.Identity;
                GalleryOpenVisual.SetOpacity(editor, 1);
                editor.IsEnabled = true;
                // Show the WPF page and remove the adorner before exposing the native child.
                ShowPage(editor, queueEditorFocus: false);
                editor.EndGalleryPreview(present: true);
                if (focusEditor) editor.FocusEditor();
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
                if (!committed)
                {
                    opening.Cancel();
                    try { if (chrome != null) await chrome; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception ex) { Log.Failure(DiagnosticCategory.Editor, "Could not reveal Gallery Editor", ex); }
                }
                if (editor != null)
                {
                    if (!committed)
                    {
                        editor.EndGalleryPreview(present: false);
                        editor.Visibility = Visibility.Collapsed;
                    }
                    editor.RenderTransform = Transform.Identity;
                    GalleryOpenVisual.SetOpacity(editor, 1);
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
                    Gallery.SuppressHoverPreview = false;
                }
            }
        }
    }

    private bool CanPresentGalleryOpen(long request) => request == _pageRequest && !_closing &&
        IsVisible && WindowState != WindowState.Minimized && Gallery.IsVisible;

    private async Task RevealGalleryEditorAsync(EditorView editor, GalleryOpenVisual visual, long request, CancellationToken token)
    {
        await visual.WaitForMovementAsync(token);
        token.ThrowIfCancellationRequested();
        if (!CanPresentGalleryOpen(request) || !editor.NativePreviewHidden) return;
        // Keep the offscreen page opaque until the first HwndHost has initialized.
        GalleryOpenVisual.SetOpacity(editor, 0);
        editor.RenderTransform = Transform.Identity;
        await visual.RevealEditorAsync(editor, token);
    }

    private async Task ReturnToGalleryAsync(EditorView editor, string path)
    {
        bool restoreFocus = IsActive && editor.IsKeyboardFocusWithin;
        ShowPage(Gallery, keepEditorVisual: true);
        _galleryReturningEditor = editor;
        editor.IsHitTestVisible = false;
        editor.IsEnabled = false;
        Pages.UpdateLayout();
        var from = GalleryOpenVisual.BoundsIn(Pages, editor);
        var preview = GalleryOpenVisual.BoundsIn(Pages, editor.PreviewWell);
        var card = Gallery.FindRealizedCard(path);
        if (card == null || from.IsEmpty || !IsVisible || WindowState == WindowState.Minimized ||
            !editor.HidePreviewForGalleryTransition())
        {
            FinishGalleryReturn();
            if (restoreFocus && IsActive) GalleryNav.Focus();
            return;
        }

        using var visual = new GalleryOpenVisual(Pages, card, CancelGalleryOpen, returning: true);
        if (!visual.HasCard)
        {
            FinishGalleryReturn();
            if (restoreFocus && IsActive) GalleryNav.Focus();
            return;
        }

        _galleryOpenVisual = visual;
        Gallery.SuppressHoverPreview = true;
        if (restoreFocus && IsActive) card.Focus();
        var destination = GalleryOpenVisual.BoundsIn(Pages, card);
        void CheckDestination(object? sender, EventArgs e)
        {
            if (!card.IsVisible || card.DataContext is not ClipItem clip ||
                !EditorSource.MatchesLoadedPreview(clip.Path, path) || GalleryOpenVisual.BoundsIn(Pages, card) != destination ||
                GalleryOpenVisual.BoundsIn(Pages, editor) != from)
                CancelGalleryOpen();
        }
        card.LayoutUpdated += CheckDestination;
        try { await visual.ReturnAsync(editor, from, preview); }
        finally
        {
            card.LayoutUpdated -= CheckDestination;
            if (ReferenceEquals(_galleryOpenVisual, visual))
            {
                _galleryOpenVisual = null;
                FinishGalleryReturn();
                Gallery.SuppressHoverPreview = false;
            }
        }
    }

    private void FinishGalleryReturn()
    {
        if (_galleryReturningEditor is not { } editor) return;
        _galleryReturningEditor = null;
        editor.Visibility = Visibility.Collapsed;
        GalleryOpenVisual.SetOpacity(editor, 1);
        editor.IsHitTestVisible = true;
        editor.IsEnabled = true;
    }

    private sealed class GalleryOpenVisual : Adorner, IDisposable
    {
        private static readonly TimeSpan Movement = TimeSpan.FromMilliseconds(240);
        private static readonly TimeSpan Reveal = TimeSpan.FromMilliseconds(160);
        private const double MaximumSnapshotEdge = 768;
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
        private Image? _card;
        private Image? _snapshot;
        private FrameworkElement? _sourceCard;
        private Border? _scrim;
        private readonly ScaleTransform _cardScale = new();
        private readonly TranslateTransform _cardTranslation = new();
        private readonly ScaleTransform _scale = new();
        private readonly TranslateTransform _translation = new();
        private readonly RectangleGeometry _cardClip = new();
        private EditorView? _destination;
        private double _stageOffset;
        private Rect _cardOrigin = Rect.Empty;
        private Rect _visibleCard = Rect.Empty;
        private Rect _cardTarget = Rect.Empty;
        private Rect _posterOrigin = Rect.Empty;
        private Rect _target = Rect.Empty;
        private long _movementStart;
        private bool _revealing;
        internal bool IsDisposed { get; private set; }
        internal bool HasCard => _card != null;
#if DEBUG
        internal Rect TargetForRender => _target;
        internal Rect PosterForRender => _snapshot == null ? CardForRender : new(_translation.X, _translation.Y,
            _snapshot.Width * _scale.ScaleX, _snapshot.Height * _scale.ScaleY);
        internal Rect CardForRender => _card == null ? Rect.Empty : new(_cardTranslation.X, _cardTranslation.Y,
            _card.Width * _cardScale.ScaleX, _card.Height * _cardScale.ScaleY);
        internal long CardPixelBytesForRender => _card?.Source is BitmapSource bitmap
            ? (long)bitmap.PixelWidth * bitmap.PixelHeight * 4 : 0;
        internal Rect CardTargetForRender => _cardTarget;
        internal bool FeedbackForRender => _feedback.IsVisible;
        internal Button ActionForRender => _cancel;
        internal Button RetryForRender => _retry;
        internal string MessageForRender => _message.Text;
#endif

        internal GalleryOpenVisual(FrameworkElement host, FrameworkElement? card, Action cancel, bool returning = false) : base(host)
        {
            _layer = AdornerLayer.GetAdornerLayer(host);
            AddVisualChild(_layout);
            if (_layer != null && card != null) AddSnapshot(host, card);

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
            _progress = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _progress.Tick += (_, _) => { _progress.Stop(); _feedback.Visibility = Visibility.Visible; };
            if (!returning) _progress.Start();
            _layer?.Add(this);
        }

        internal static Rect BoundsIn(Visual host, FrameworkElement element) =>
            host.IsAncestorOf(element) && element.ActualWidth >= 1 && element.ActualHeight >= 1
                ? element.TransformToAncestor(host).TransformBounds(new Rect(element.RenderSize))
                : Rect.Empty;

        private void AddSnapshot(FrameworkElement host, FrameworkElement card)
        {
            if (!card.IsVisible) return;
            try
            {
                var bounds = BoundsIn(host, card);
                if (bounds.IsEmpty) return;
                var visible = Rect.Intersect(bounds, new Rect(host.RenderSize));
                for (var parent = VisualTreeHelper.GetParent(card); parent != host && parent != null;
                     parent = VisualTreeHelper.GetParent(parent))
                    if (parent is ScrollContentPresenter viewport) visible.Intersect(BoundsIn(host, viewport));
                if (visible.IsEmpty || visible.Width < 1 || visible.Height < 1) return;
                visible.Offset(-bounds.X, -bounds.Y);

                var dpi = VisualTreeHelper.GetDpi(card);
                double scale = Math.Min(dpi.DpiScaleX, MaximumSnapshotEdge / Math.Max(card.ActualWidth, card.ActualHeight));
                var bitmap = new RenderTargetBitmap(
                    Math.Clamp((int)Math.Ceiling(card.ActualWidth * scale), 1, (int)MaximumSnapshotEdge),
                    Math.Clamp((int)Math.Ceiling(card.ActualHeight * scale), 1, (int)MaximumSnapshotEdge),
                    96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(card);
                bitmap.Freeze();
                _scrim = new Border { IsHitTestVisible = false, Opacity = 0 };
                _scrim.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
                _layout.Children.Add(_scrim);

                _cardOrigin = bounds;
                _visibleCard = visible;
                _card = CreateImage(bitmap, bounds, _cardScale, _cardTranslation, 1);
                _cardClip.Rect = visible;
                _card.Clip = _cardClip;
                _layout.Children.Add(_card);
                if (card.DataContext is ClipItem { Thumbnail: ImageSource thumbnail } &&
                    card.FindName("PosterImage") is FrameworkElement poster &&
                    BoundsIn(host, poster) is { IsEmpty: false } posterBounds)
                {
                    _posterOrigin = posterBounds;
                    _snapshot = CreateImage(thumbnail, posterBounds, _scale, _translation, 0);
                    _layout.Children.Insert(1, _snapshot);
                }
                _sourceCard = card;
                card.DataContextChanged += OnCardRecycled;
                card.Unloaded += OnCardUnloaded;
                card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.Zero));
            }
            catch (InvalidOperationException)
            {
                // Virtualized cards can detach during layout. The preview still opens.
            }
        }

        private static Image CreateImage(ImageSource source, Rect bounds, ScaleTransform scale,
            TranslateTransform translation, double opacity)
        {
            translation.X = bounds.X;
            translation.Y = bounds.Y;
            return new Image
            {
                Source = source, Width = bounds.Width, Height = bounds.Height, Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false, Opacity = opacity,
                RenderTransform = new TransformGroup { Children = { scale, translation } },
            };
        }

        private void OnCardRecycled(object sender, DependencyPropertyChangedEventArgs e) => RestoreCard();
        private void OnCardUnloaded(object sender, RoutedEventArgs e) => RestoreCard();

        private void RestoreCard()
        {
            if (_sourceCard is not { } card) return;
            _sourceCard = null;
            card.DataContextChanged -= OnCardRecycled;
            card.Unloaded -= OnCardUnloaded;
            card.BeginAnimation(OpacityProperty, null);
        }

        internal void TrackDestination(EditorView editor, double offset)
        {
            if (_card == null) return;
            _destination = editor;
            _stageOffset = offset;
            editor.LayoutUpdated += UpdateDestination;
            UpdateDestination(null, EventArgs.Empty);
        }

        private void UpdateDestination(object? sender, EventArgs e)
        {
            if (_card == null || _destination is not { } editor) return;
            var bounds = BoundsIn(AdornedElement, editor);
            if (bounds.IsEmpty) return;
            bounds.Offset(_stageOffset, 0);
            var preview = editor.PreviewWell;
            var well = BoundsIn(AdornedElement, preview);
            if (!well.IsEmpty) well.Offset(_stageOffset, 0);
            var target = FitPoster(well);
            if (bounds == _cardTarget && target == _target) return;
            _cardTarget = bounds;
            _target = target;
            if (_movementStart == 0) _movementStart = Stopwatch.GetTimestamp();
            var remaining = RemainingMovement;
            Move(_cardScale, _cardTranslation, _cardOrigin.Size, bounds, remaining);
            if (!target.IsEmpty) Move(_scale, _translation, _posterOrigin.Size, target, remaining);
            if (!_revealing)
            {
                Animate(_card, OpacityProperty, .56, remaining);
                AnimateCardClip(new Rect(_cardOrigin.Size), remaining);
                if (_scrim != null) Animate(_scrim, OpacityProperty, .65, remaining);
            }
        }

        private Rect FitPoster(Rect well)
        {
            if (_snapshot?.Source is not ImageSource source || well.IsEmpty || source.Width <= 0 || source.Height <= 0)
                return Rect.Empty;
            double factor = Math.Min(well.Width / source.Width, well.Height / source.Height);
            double width = source.Width * factor, height = source.Height * factor;
            return new Rect(well.X + (well.Width - width) / 2, well.Y + (well.Height - height) / 2, width, height);
        }

        private TimeSpan RemainingMovement => _movementStart == 0 ? TimeSpan.Zero : Movement - Stopwatch.GetElapsedTime(_movementStart);

        internal Task WaitForMovementAsync(CancellationToken token) =>
            RemainingMovement is { Ticks: > 0 } remaining ? Task.Delay(remaining, token) : Task.CompletedTask;

        internal Task RevealEditorAsync(EditorView editor, CancellationToken token)
        {
            // Layout now uses the final position. Keep tracking its preview well if the window is resized.
            _stageOffset = 0;
            _revealing = true;
            Animate(editor, OpacityProperty, 1, Reveal);
            if (_card != null) Animate(_card, OpacityProperty, 0, Reveal);
            if (_snapshot != null && !_target.IsEmpty) Animate(_snapshot, OpacityProperty, 1, Reveal);
            if (_scrim != null) Animate(_scrim, OpacityProperty, 0, Reveal);
            return Task.Delay(Reveal, token);
        }

        internal Task ReturnAsync(EditorView editor, Rect from, Rect preview)
        {
            if (_card == null) return Task.CompletedTask;
            Move(_cardScale, _cardTranslation, _cardOrigin.Size, from, TimeSpan.Zero);
            Move(_cardScale, _cardTranslation, _cardOrigin.Size, _cardOrigin, Movement);
            _cardClip.Rect = new Rect(_cardOrigin.Size);
            AnimateCardClip(_visibleCard, Movement);
            SetOpacity(_card, 0);
            Animate(_card, OpacityProperty, 1, Movement);
            Animate(editor, OpacityProperty, 0, Movement);
            if (_snapshot != null && FitPoster(preview) is { IsEmpty: false } poster)
            {
                Move(_scale, _translation, _posterOrigin.Size, poster, TimeSpan.Zero);
                Move(_scale, _translation, _posterOrigin.Size, _posterOrigin, Movement);
                SetOpacity(_snapshot, 1);
                Animate(_snapshot, OpacityProperty, 0, Movement);
            }
            return Task.Delay(Movement);
        }

        private void AnimateCardClip(Rect to, TimeSpan duration)
        {
            var from = _cardClip.Rect;
            _cardClip.Rect = to;
            _cardClip.BeginAnimation(RectangleGeometry.RectProperty, duration > TimeSpan.Zero
                ? new RectAnimation(from, to, duration)
                {
                    FillBehavior = FillBehavior.Stop,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                }
                : null);
        }

        private static void Move(ScaleTransform scale, TranslateTransform translation, Size source, Rect to, TimeSpan duration)
        {
            Animate(translation, TranslateTransform.XProperty, to.X, duration);
            Animate(translation, TranslateTransform.YProperty, to.Y, duration);
            Animate(scale, ScaleTransform.ScaleXProperty, to.Width / source.Width, duration);
            Animate(scale, ScaleTransform.ScaleYProperty, to.Height / source.Height, duration);
        }

        internal static void SetOpacity(UIElement element, double opacity)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = opacity;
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
            RestoreCard();
            if (_destination != null) _destination.LayoutUpdated -= UpdateDestination;
            _destination = null;
            if (_scrim != null) _layout.Children.Remove(_scrim);
            _scrim = null;
            if (_card != null)
            {
                _layout.Children.Remove(_card);
                _card.Source = null;
                _card = null;
            }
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
