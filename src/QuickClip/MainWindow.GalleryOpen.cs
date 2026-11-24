using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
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

    private void CancelGalleryOpen()
    {
        _galleryOpenVisual?.Dispose();
        _galleryOpenVisual = null;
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
        // Show a fixed loading destination immediately; the actual native editor remains staged.
        var visual = _galleryOpenVisual = new GalleryOpenVisual(Pages, System.IO.Path.GetFileName(path), AppProfile.IsPersonal && AppSettings.Current.GalleryEditorAutoplay, CancelGalleryOpen);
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
                using var total = Log.Begin(DiagnosticCategory.Editor, "Gallery open total");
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
                editor.BeginGalleryPreview(visual.StartAtTrim);
                editor.RenderTransform = new TranslateTransform(-offset, 0);
                editor.IsEnabled = false;
                editor.Visibility = Visibility.Visible;

                var flush = _navigationFlush is { IsCompleted: false } pending ? pending : Gallery.FlushAnnotationsAsync();
                _navigationFlush = flush;
                using var annotationWait = Log.Begin(DiagnosticCategory.Editor, "Gallery annotation flush");
                if (!await flush.WaitAsync(token))
                {
                    failure = "Gallery changes could not be saved.";
                    return;
                }
                if (!CanPresentGalleryOpen(request)) return;
                annotationWait?.Complete();
                annotationWait?.Dispose();
                using var previewWait = Log.Begin(DiagnosticCategory.Editor, "Gallery preview preparation");
                if (!await editor.PreparePreviewAsync(path, token))
                {
                    failure = "Could not open the preview.";
                    return;
                }
#if DEBUG
                if (_galleryPresentationGate is { } gate) await gate(path, token);
#endif
                previewWait?.Complete();
                previewWait?.Dispose();
                using var verifyWait = Log.Begin(DiagnosticCategory.Editor, "Gallery prepared frame verification");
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

                verifyWait?.Complete();
                verifyWait?.Dispose();
                editor.SetNavigationClips(Gallery.EditorNavigationPaths());
                visual.Dispose();
                editor.RenderTransform = Transform.Identity;
                editor.IsEnabled = true;
                // Show the WPF page and remove the adorner before exposing the native child.
                ShowPage(editor);
                editor.EndGalleryPreview(present: true, autoplay: visual.PlayWhenReady);
                committed = true;
                total?.Complete();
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
                    Gallery.SuppressHoverPreview = false;
                }
            }
        }
    }

    private bool CanPresentGalleryOpen(long request) => request == _pageRequest && !_closing &&
        IsVisible && WindowState != WindowState.Minimized && Gallery.IsVisible;

    // A lightweight pending destination, never a bitmap of the Gallery card.
    // The real Editor and HWND stay hidden until the verified handoff.
    private sealed class GalleryOpenVisual : Adorner, IDisposable
    {
        private readonly AdornerLayer? _layer;
        private readonly Grid _layout = new() { ClipToBounds = true };
        private readonly Border _surface = new();
        private readonly Grid _shell = new() { Margin = new Thickness(12) };
        private readonly Border _feedback = new()
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 12, 12, 24), Padding = new Thickness(12, 8, 8, 8),
            CornerRadius = new CornerRadius(8), MaxWidth = 720,
        };
        private readonly TextBlock _message = new()
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0),
        };
        private readonly Button _retry = new() { Content = "Retry", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
        private readonly Button _cancel = new() { Content = "Back to Gallery" };
        private readonly CheckBox _playWhenReady = new() { Content = "Play when ready", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        internal bool StartAtTrim { get; }
        internal bool PlayWhenReady => StartAtTrim && _playWhenReady.IsChecked == true;
        internal bool IsDisposed { get; private set; }
#if DEBUG
        internal bool LoadingForRender => _shell.IsVisible;
        internal void PauseWhenReadyForRender() => _playWhenReady.IsChecked = false;
        internal Rect LoadingBoundsForRender => new(_shell.RenderSize);
        internal bool FeedbackForRender => _feedback.IsVisible;
        internal Button ActionForRender => _cancel;
        internal Button RetryForRender => _retry;
        internal string MessageForRender => _message.Text;
#endif

        internal GalleryOpenVisual(FrameworkElement host, string title, bool autoplay, Action cancel) : base(host)
        {
            StartAtTrim = autoplay;
            _playWhenReady.IsChecked = autoplay;
            _playWhenReady.Visibility = autoplay ? Visibility.Visible : Visibility.Collapsed;
            _layer = AdornerLayer.GetAdornerLayer(host);
            AddVisualChild(_layout);
            // Opaque, hit-testable surface covers the Gallery during loading.
            _surface.SetResourceReference(Border.BackgroundProperty, "BackgroundBrush");
            _surface.Child = _shell;
            _layout.Children.Add(_surface);
            _shell.ColumnDefinitions.Add(new ColumnDefinition());
            _shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            _shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
            _shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(260) });
            var heading = new TextBlock
            {
                Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 10)
            };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            _shell.Children.Add(heading);
            var preview = Placeholder("Loading preview...", "BackgroundBrush");
            Grid.SetRow(preview, 1);
            _shell.Children.Add(preview);
            var timeline = Placeholder("Timeline and audio tracks", "SurfaceBrush");
            timeline.Margin = new Thickness(0, 12, 0, 0);
            Grid.SetRow(timeline, 2);
            _shell.Children.Add(timeline);
            var inspector = Placeholder("Clip details and export options", "SurfaceBrush");
            Grid.SetColumn(inspector, 2);
            Grid.SetRowSpan(inspector, 3);
            _shell.Children.Add(inspector);

            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(_playWhenReady);
            actions.Children.Add(_retry);
            actions.Children.Add(_cancel);
            DockPanel.SetDock(actions, Dock.Right);
            var content = new DockPanel();
            content.Children.Add(actions);
            content.Children.Add(_message);
            _message.Text = "Opening recording...";
            AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
            _message.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            _cancel.Click += (_, _) => cancel();
            _feedback.Child = content;
            _feedback.SetResourceReference(Border.BackgroundProperty, "ElevatedSurfaceBrush");
            _layout.Children.Add(_feedback);
            _layer?.Add(this);

            // The opaque cover must also own the keyboard: otherwise Enter/Delete/arrows would
            // still reach the Gallery card underneath. Remember the origin to restore on cancel.
            AutomationProperties.SetName(_layout, "Opening recording");
            _returnFocus = Keyboard.FocusedElement as IInputElement;
            Dispatcher.BeginInvoke(() => { if (!IsDisposed && !_retry.IsVisible) _cancel.Focus(); }, DispatcherPriority.Loaded);
        }

        private readonly IInputElement? _returnFocus;

        private static Border Placeholder(string text, string brush)
        {
            var label = new TextBlock
            {
                Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
            var panel = new Border { Child = label, Padding = new Thickness(12), CornerRadius = new CornerRadius(6) };
            panel.SetResourceReference(Border.BackgroundProperty, brush);
            return panel;
        }

        internal void ShowFailure(string message, Action retry)
        {
            _surface.Visibility = Visibility.Collapsed;
            _playWhenReady.Visibility = Visibility.Collapsed;
            _message.Text = message;
            _retry.Visibility = Visibility.Visible;
            _retry.Click += (_, _) => retry();
            _cancel.Content = "Dismiss";
            Dispatcher.BeginInvoke(() => { if (!IsDisposed) _retry.Focus(); }, DispatcherPriority.Loaded);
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
            bool ownedFocus = _layout.IsKeyboardFocusWithin;
            _layer?.Remove(this);
            if (ownedFocus && _returnFocus is UIElement { IsVisible: true } origin) origin.Focus();
        }
    }
}
