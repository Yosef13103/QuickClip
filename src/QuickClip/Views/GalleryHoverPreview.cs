using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QuickClip.Library;
using QuickClip.Gallery;
using QuickClip.Controls;
using QuickClip.Mpv;

namespace QuickClip.Views;

/// <summary>One muted decoder for the visible gallery, opened only while a poster is hovered.</summary>
internal sealed class GalleryHoverPreview
{
    private Border? _surface;
    private Grid? _poster;
    private CancellationTokenSource? _pending;
    private DispatcherTimer? _previewTimer;
    private Border? _mkvSurface;
    private MpvPlayer? _mkvPlayer;

    internal bool IsActive => _poster != null;
    internal string? CurrentClipPath => (_poster?.DataContext as ClipItem)?.Path;
    internal Func<IntPtr, IReadOnlyDictionary<string, string>, MpvPlayer> PlayerFactory { get; init; } =
        (hwnd, options) => new MpvPlayer(hwnd, options);

    public void Start(Grid poster, ClipItem item) => _ = StartAsync(poster, item, requireHover: true);

    internal async Task StartAsync(Grid poster, ClipItem item, bool requireHover)
    {
        Stop();
        _poster = poster;
        poster.DataContextChanged += PosterChanged;
        using var pending = new CancellationTokenSource();
        _pending = pending;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), pending.Token);
            if (_pending != pending) return;
            if (!IsCurrentPoster(poster, item, requireHover))
            {
                Stop(poster);
                return;
            }
            if (Path.GetExtension(item.Path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                Recording.SharedReplayManifest.IsManifest(item.Path))
            {
                await StartMkvAsync(poster, item, pending, requireHover);
                return;
            }
            var surface = _surface ??= CreateSurface();
            var media = (MediaElement)surface.Child;
            poster.Children.Insert(2, surface);
            media.Source = new Uri(item.Path);
            media.Pause();
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Library, "Gallery hover playback failed", ex);
            if (_pending == pending) Stop(poster);
        }
        finally
        {
            if (_pending == pending) _pending = null;
        }
    }

    /// <summary>
    /// Matroska/HEVC isn't consistently decoded by Windows MediaElement.
    /// Use the same bundled libmpv backend as the Player, Editor and Projects.
    /// Only one hovered card can own this decoder at a time.
    /// </summary>
    private async Task StartMkvAsync(Grid poster, ClipItem item, CancellationTokenSource pending, bool requireHover)
    {
        var host = new VideoHost { IsHitTestVisible = false, Visibility = Visibility.Hidden };
        var surface = new Border { Background = Brushes.Black, Child = host,
            IsHitTestVisible = false, Opacity = 0 };
        _mkvSurface = surface;
        poster.Children.Insert(2, surface);
        await host.Created.WaitAsync(TimeSpan.FromSeconds(4), pending.Token);
        if (_pending != pending) return;
        if (!IsCurrentPoster(poster, item, requireHover))
        {
            Stop(poster);
            return;
        }
        var player = PlayerFactory(host.Hwnd, new Dictionary<string, string>
        {
            ["aid"] = "no",
            ["mute"] = "yes",
            ["loop-file"] = "inf",
            ["keep-open"] = "no",
        });
        _mkvPlayer = player;
        player.PreviewReadyOrFailed += (entry, error) =>
        {
            if (poster.Dispatcher.HasShutdownStarted) return;
            poster.Dispatcher.BeginInvoke(() =>
            {
                if (_mkvPlayer != player || _mkvSurface != surface || _poster != poster ||
                    player.RequestedEntry != entry) return;
                if (error < 0) { Stop(poster); return; }
                surface.Opacity = 1;
                host.Visibility = Visibility.Visible;
                host.DisableChildWindows();
            });
        };
        if (Recording.SharedReplayPlayback.Load(player, item.Path, AppSettings.Current, pending.Token) == 0)
            throw new InvalidOperationException("mpv could not open this clip.");
        player.SetProperty("pause", false);
    }

    public void Stop(Grid? poster = null)
    {
        if (_poster is not { } active || (poster != null && active != poster)) return;
        _poster = null;
        _previewTimer?.Stop();
        active.DataContextChanged -= PosterChanged;
        _pending?.Cancel();
        _pending = null;
        // mpv tears down native child windows. Do not block the WPF dispatcher
        // while waiting for its playback thread to finish.
        var mkv = _mkvPlayer;
        _mkvPlayer = null;
        if (mkv != null) _ = Task.Run(mkv.Dispose);
        if (_mkvSurface is { } mkvSurface)
        {
            mkvSurface.Opacity = 0;
            if (mkvSurface.Child is VideoHost host) host.Visibility = Visibility.Hidden;
            if (active.Children.Contains(mkvSurface)) active.Children.Remove(mkvSurface);
            _mkvSurface = null;
        }
        if (_surface is not { Child: MediaElement media } surface || !active.Children.Contains(surface)) return;
        media.Close();
        media.Source = null;
        surface.Opacity = 0;
        active.Children.Remove(surface);
    }

    internal Border CreateSurface()
    {
        var media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            IsMuted = true,
            Volume = 0,
            Stretch = Stretch.Uniform,
        };
        var surface = new Border
        {
            Background = Brushes.Black,
            Child = media,
            IsHitTestVisible = false,
            Opacity = 0,
        };
        media.MediaOpened += (_, _) =>
        {
            if (_poster == null) return;
            surface.Opacity = 1;
            media.Play();
            _previewTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background,
                (_, _) =>
                {
                    if (_poster != null && media.Position.TotalSeconds >= 5)
                        media.Position = TimeSpan.Zero;
                }, media.Dispatcher);
            _previewTimer.Start();
        };
        media.MediaEnded += (_, _) =>
        {
            if (_poster == null) return;
            media.Position = TimeSpan.Zero;
            media.Play();
        };
        media.MediaFailed += (_, _) => Stop();
        return surface;
    }

    private bool IsCurrentPoster(Grid poster, ClipItem item, bool requireHover) =>
        poster == _poster && poster.IsVisible && poster.DataContext == item &&
        (!requireHover || poster.IsMouseOver && Window.GetWindow(poster)?.IsActive == true);

#if DEBUG
    internal Task StartForRenderAsync(Grid poster, ClipItem item) => StartAsync(poster, item, requireHover: false);
    internal double? VisiblePositionForRender => _surface is { Opacity: 1, Child: MediaElement player }
        ? player.Position.TotalSeconds : null;
#endif

    private void PosterChanged(object sender, DependencyPropertyChangedEventArgs e) => Stop((Grid)sender);
}
