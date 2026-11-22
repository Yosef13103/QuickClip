using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Views;

namespace QuickClip;

public partial class MainWindow
{
    private CancellationTokenSource? _galleryOpening;
    private Task? _galleryOpenTask;
    private EditorView? _galleryStagedEditor;
    private GalleryOpenVisual? _galleryOpenVisual;

    private void CancelGalleryOpen()
    {
        _galleryOpenVisual?.Dispose();
        _galleryOpening?.Cancel();
    }

    private Task OpenGalleryCardAsync(string path, FrameworkElement? card)
    {
        if (_closing || !Gallery.IsVisible) return Task.CompletedTask;
        var timing = Log.Enabled ? new GalleryOpenTiming() : null;
        timing?.Mark(GalleryOpenStage.Click);
        CancelGalleryOpen();
        var previous = _galleryOpenTask;
        var opening = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _galleryOpening = opening;
        return _galleryOpenTask = OpenGalleryCardCoreAsync(path, card, previous, opening, ++_pageRequest, timing);
    }

    private async Task OpenGalleryCardCoreAsync(string path, FrameworkElement? card, Task? previous,
        CancellationTokenSource opening, long request, GalleryOpenTiming? timing)
    {
        using (opening)
        {
            var token = opening.Token;
            EditorView? editor = null;
            GalleryOpenVisual? visual = null;
            bool committed = false;
            bool fading = false;
            try
            {
                if (previous != null) await previous;
                if (_closing || !Gallery.IsVisible || request != _pageRequest || token.IsCancellationRequested) return;
                Gallery.StopHoverPreview();
                visual = _galleryOpenVisual = new GalleryOpenVisual(Pages, path, card, CancelGalleryOpen);
                var flush = _navigationFlush is { IsCompleted: false } pending ? pending : Gallery.FlushAnnotationsAsync();
                _navigationFlush = flush;
                if (!await flush.WaitAsync(token) || token.IsCancellationRequested || request != _pageRequest) return;

                // HwndHost needs a presented HWND. Put the full-size editor outside
                // the client area while Gallery remains the visible page.
                editor = _galleryStagedEditor = EditorPage;
                editor.StageForGalleryOpen();
                editor.RenderTransform = new TranslateTransform(-Math.Max(2048, Pages.ActualWidth + 512), 0);
                editor.IsHitTestVisible = false;
                var order = Gallery.EditorNavigationPaths();
                var preparing = editor.PreparePreviewAsync(path, token, timing);
                editor.Visibility = Visibility.Visible;
                if (!await preparing)
                {
                    if (!token.IsCancellationRequested) Gallery.ShowEditorOpenStatus("Could not open the preview. Select the clip to retry.");
                    return;
                }
                if (token.IsCancellationRequested || _closing || request != _pageRequest || !Gallery.IsVisible) return;
                timing?.Mark(GalleryOpenStage.Ready);
                editor.SetNavigationClips(order);
                if (visual.CanAnimate && editor.GalleryPreviewBounds is { } bounds)
                {
                    // HWNDs ignore WPF opacity and z-order. Use the already loaded thumbnail for
                    // the fade; expose the verified native frame after the WPF handoff.
                    if (visual.Thumbnail is { } thumbnail) editor.ShowGalleryTransitionThumbnail(thumbnail);
                    editor.Opacity = 0;
                    editor.RenderTransform = Transform.Identity;
                    fading = true;
                    await visual.RevealAsync(Gallery, editor, bounds, token);
                    if (token.IsCancellationRequested || _closing || request != _pageRequest || !Gallery.IsVisible) return;
                    if (!editor.IsGalleryPreviewReady(path))
                    {
                        Gallery.ShowEditorOpenStatus("Could not open the preview. Select the clip to retry.");
                        return;
                    }
                }
                visual.Dispose();
                editor.RenderTransform = Transform.Identity;
                editor.IsHitTestVisible = true;
                editor.EndGalleryOpen();
                ShowPage(editor, refreshEditorMetadata: false);
                committed = true;
                timing?.Mark(GalleryOpenStage.Presented);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (request == _pageRequest && !_closing && Gallery.IsVisible && visual?.IsDisposed == false)
                    Gallery.ShowEditorOpenStatus("The preview took too long. Select the clip to retry.");
            }
            catch (Exception ex)
            {
                Log.Failure(DiagnosticCategory.Editor, "Could not prepare Gallery preview", ex);
                if (request == _pageRequest && !token.IsCancellationRequested && Gallery.IsVisible)
                    Gallery.ShowEditorOpenStatus(ex is FileNotFoundException or DirectoryNotFoundException
                        ? "This recording is missing. Restore it or select another clip."
                        : "Could not open the preview. Select the clip to retry.");
            }
            finally
            {
                if (!committed) timing?.Mark(token.IsCancellationRequested ? GalleryOpenStage.Cancelled : GalleryOpenStage.Failed);
                visual?.Dispose();
                if (ReferenceEquals(_galleryOpenVisual, visual)) _galleryOpenVisual = null;
                if (fading) Gallery.BeginAnimation(OpacityProperty, null);
                if (editor != null)
                {
                    if (!committed)
                    {
                        editor.Visibility = Visibility.Collapsed;
                        editor.EndGalleryOpen();
                    }
                    editor.BeginAnimation(OpacityProperty, null);
                    editor.Opacity = 1;
                    editor.RenderTransform = Transform.Identity;
                    editor.IsHitTestVisible = true;
                    _galleryStagedEditor = null;
                }
                if (ReferenceEquals(_galleryOpening, opening)) _galleryOpening = null;
            }
        }
    }

    private sealed class GalleryOpenVisual : Adorner, IDisposable
    {
        private readonly AdornerLayer? _layer;
        private readonly Grid _layout = new();
        private readonly DispatcherTimer _progress;
        private Image? _snapshot;
        private Rect _origin;
        private ScaleTransform? _scale;
        private TranslateTransform? _translate;
        private readonly StackPanel _status = new()
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 24),
            Visibility = Visibility.Collapsed,
        };
        internal bool IsDisposed { get; private set; }
        internal ImageSource? Thumbnail { get; private set; }
        internal bool CanAnimate => _snapshot != null && AllowsMotion;
        internal static bool AllowsMotion => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

#if DEBUG
        internal bool IsShowingProgressForRender => _status.IsVisible;
        internal double SnapshotScaleForRender => _scale?.ScaleX ?? 0;
        internal double SnapshotOpacityForRender => _snapshot?.Opacity ?? 0;
#endif

        internal GalleryOpenVisual(FrameworkElement surface, string path, FrameworkElement? card, Action cancel) : base(surface)
        {
            _layer = AdornerLayer.GetAdornerLayer(surface);
            _layout.ClipToBounds = true;
            AddVisualChild(_layout);
            if (_layer != null && AllowsMotion && card != null) AddSnapshot(surface, path, card);

            var text = new TextBlock { Text = "Preparing preview…", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
            System.Windows.Automation.AutomationProperties.SetLiveSetting(text, System.Windows.Automation.AutomationLiveSetting.Polite);
            text.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            var button = new Button { Content = "Cancel" };
            button.Click += (_, _) => cancel();
            _status.Children.Add(text);
            _status.Children.Add(button);
            _status.SetResourceReference(Panel.BackgroundProperty, "ElevatedSurfaceBrush");
            _layout.Children.Add(_status);
            _progress = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
                (_, _) =>
                {
                    _progress!.Stop();
                    _status.Visibility = Visibility.Visible;
                }, Dispatcher);
            _layer?.Add(this);
        }

        private void AddSnapshot(FrameworkElement surface, string path, FrameworkElement card)
        {
            if (card.DataContext is not ClipItem item ||
                !string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase) ||
                !card.IsVisible || card.ActualWidth < 1 || card.ActualHeight < 1) return;
            try
            {
                double width = card.ActualWidth, height = card.ActualHeight;
                var bounds = card.TransformToAncestor(surface).TransformBounds(new Rect(card.RenderSize));
                // A recycled or clipped card has no faithful on-screen rectangle to expand from.
                if (!new Rect(surface.RenderSize).Contains(bounds)) return;
                for (var parent = VisualTreeHelper.GetParent(card); parent != surface && parent != null;
                     parent = VisualTreeHelper.GetParent(parent))
                {
                    if (parent is FrameworkElement element && (element.ClipToBounds || element is ScrollContentPresenter) &&
                        !element.TransformToAncestor(surface).TransformBounds(new Rect(element.RenderSize)).Contains(bounds))
                        return;
                }
                var dpi = VisualTreeHelper.GetDpi(card);
                double scale = Math.Min(dpi.DpiScaleX, 768 / Math.Max(width, height));
                var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(width * scale)),
                    Math.Max(1, (int)Math.Ceiling(height * scale)), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(card);
                bitmap.Freeze();
                _origin = bounds;
                Thumbnail = item.Thumbnail;
                _scale = new ScaleTransform(1, 1);
                _translate = new TranslateTransform(bounds.X, bounds.Y);
                var transform = new TransformGroup { Children = { _scale, _translate } };
                _snapshot = new Image
                {
                    Source = bitmap, Width = bounds.Width, Height = bounds.Height, Stretch = Stretch.Fill,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false, RenderTransform = transform,
                };
                _layout.Children.Add(_snapshot);
                _scale.BeginAnimation(ScaleTransform.ScaleXProperty, EaseTo(1.08, 120));
                _scale.BeginAnimation(ScaleTransform.ScaleYProperty, EaseTo(1.08, 120));
                _translate.BeginAnimation(TranslateTransform.XProperty, EaseTo(bounds.X - .04 * bounds.Width, 120));
                _translate.BeginAnimation(TranslateTransform.YProperty, EaseTo(bounds.Y - .04 * bounds.Height, 120));
            }
            catch (InvalidOperationException)
            {
                // Virtualized cards can detach during layout. The preview still opens.
            }
        }

        private static DoubleAnimation EaseTo(double value, int milliseconds) =>
            new(value, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

        internal async Task RevealAsync(FrameworkElement gallery, EditorView editor, Rect target, CancellationToken token)
        {
            _progress.Stop();
            _status.Visibility = Visibility.Collapsed;
            const int duration = 150;
            _scale!.BeginAnimation(ScaleTransform.ScaleXProperty, EaseTo(target.Width / _origin.Width, duration));
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, EaseTo(target.Height / _origin.Height, duration));
            _translate!.BeginAnimation(TranslateTransform.XProperty, EaseTo(target.X, duration));
            _translate.BeginAnimation(TranslateTransform.YProperty, EaseTo(target.Y, duration));
            _snapshot!.BeginAnimation(OpacityProperty, EaseTo(0, duration));
            gallery.BeginAnimation(OpacityProperty, EaseTo(0, 95));
            var fade = EaseTo(1, duration);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fade.Completed += (_, _) => completed.TrySetResult();
            editor.BeginAnimation(OpacityProperty, fade);
            await completed.Task.WaitAsync(token);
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

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            _progress.Stop();
            _layer?.Remove(this);
        }
    }
}
