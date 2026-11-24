using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QuickClip.Gallery;
using QuickClip.Media;
using QuickClip.Mpv;
using QuickClip.Recording;
using QuickClip.Views;

namespace QuickClip.Tests;

[Collection("WPF controls")]
public sealed class EditorPreviewInitializationTests
{
    private static readonly IReadOnlyDictionary<string, string> HeadlessOptions = new Dictionary<string, string>
    {
        ["vo"] = "null", ["ao"] = "null", ["hwdec"] = "no", ["force-window"] = "no",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Construction_failure_releases_the_allocated_native_context(bool initializeFirst)
    {
        IntPtr allocated = IntPtr.Zero;
        var destroyed = new List<IntPtr>();
        var error = Assert.Throws<InvalidOperationException>(() => new MpvPlayer(IntPtr.Zero, HeadlessOptions,
            context =>
            {
                allocated = context;
                if (initializeFirst) Assert.Equal(0, MpvNative.mpv_initialize(context));
                return -1;
            },
            context =>
            {
                MpvNative.mpv_terminate_destroy(context);
                destroyed.Add(context);
            }));
        Assert.Contains("mpv_initialize failed:", error.Message);
        Assert.NotEqual(IntPtr.Zero, allocated);
        Assert.Equal(allocated, Assert.Single(destroyed));
    }

    [Fact]
    public async Task Gallery_preparation_can_retry_failed_initialization_and_reuse_the_player()
    {
        var fixture = Directory.CreateTempSubdirectory("qc-editor-preview-");
        string path = Path.Combine(fixture.FullName, "preview.mp4");
        try
        {
            await MediaFixture.Run(["-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10", "-t", "1",
                "-c:v", "libx264", "-threads", "1", path]);

            await OnDispatcher(() => ExerciseGalleryRetry(path));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public async Task Gallery_presentation_restores_playback_focus_over_bookmarks()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("bookmark-focus");
        ClipDetailsStore.TryWrite(shared.Clip, new ClipDetails(DateTimeOffset.UtcNow, "Fixture")
            { Bookmarks = [new(0.4, "Fixture bookmark")] });
        await OnDispatcher(async () =>
        {
            MpvPlayer? player = null;
            var editor = new EditorView { PreviewPlayerFactory = (_, _) => player = new MpvPlayer(IntPtr.Zero, HeadlessOptions) };
            var window = CreateWindow(editor);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                editor.BeginGalleryPreview();
                window.Show();
                Assert.True(await editor.PreparePreviewAsync(shared.Clip, timeout.Token));
                var details = (ClipDetailsEditor)editor.FindName("MetadataEditor");
                var row = Assert.IsAssignableFrom<Panel>(Assert.Single(details.BookmarkRows.Children));
                var button = Assert.IsType<Button>(row.Children[0]);
                var root = (UIElement)editor.FindName("Root");
                var scope = FocusManager.GetFocusScope(root);
                FocusManager.SetFocusedElement(scope, button);
                editor.EndGalleryPreview(present: true);
                Assert.Same(root, FocusManager.GetFocusedElement(scope));
                Assert.Equal("yes", player!.GetString("pause"));
                var space = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(root), Environment.TickCount, Key.Space)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                root.RaiseEvent(space);
                Assert.True(space.Handled);
                Assert.Equal("no", player.GetString("pause"));
            }
            finally
            {
                try { Assert.True(await editor.CloseAsync()); }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public async Task Shared_Gallery_handoff_requires_the_verified_EDL_entry_and_holds_its_original()
    {
        var fixture = Directory.CreateTempSubdirectory("qc-shared-editor-");
        try
        {
            string pool = Directory.CreateDirectory(SharedReplayManifest.Pool(fixture.FullName)).FullName;
            string path = Path.Combine(pool, "source, one.mkv");
            await MediaFixture.Run(["-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10", "-t", "2",
                "-c:v", "libx264", "-threads", "1", path]);
            var stamp = MediaSource.Capture(path).Stamp;
            Guid sourceId = Guid.NewGuid();
            string relative = Path.GetRelativePath(fixture.FullName, path);
            var first = new SharedReplayManifest.Slice(sourceId, relative, stamp.Identity!, stamp.Created, stamp.Modified,
                stamp.Bytes, 0, 2_000_000, 0, 500_000, 160, 90);
            var manifest = new SharedReplayManifest(SharedReplayManifest.CurrentVersion, Guid.NewGuid(), Guid.NewGuid(),
                1, DateTimeOffset.UtcNow, "Fixture", 0, 1_500_000, [first, first with { FirstUs = 500_000, LastUs = 1_500_000 }]);
            string clip = manifest.Publish(fixture.FullName, "shared");

            await OnDispatcher(async () =>
            {
                var editor = new EditorView { PreviewPlayerFactory = (_, _) => new MpvPlayer(IntPtr.Zero, HeadlessOptions) };
                var window = CreateWindow(editor);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    editor.BeginGalleryPreview();
                    window.Show();
                    Assert.True(await editor.PreparePreviewAsync(clip, timeout.Token));
                    Assert.True(await editor.VerifyPreparedPreviewAsync(clip, timeout.Token));
                    Assert.False(await editor.VerifyPreparedPreviewAsync(path, timeout.Token));
                    Assert.ThrowsAny<IOException>(() => File.Move(path, path + ".moved"));
                    File.Move(clip, clip + ".moved");
                    Assert.False(await editor.VerifyPreparedPreviewAsync(clip, timeout.Token));
                    editor.EndGalleryPreview(present: false);
                    // Editor must use the same native entry lease retirement as Player/Project.
                    await SharedReplayPlaybackSafetyTests.UntilAsync(
                        () => !SharedReplayPlaybackSafetyTests.IsLocked(path));
                }
                finally
                {
                    try { Assert.True(await editor.CloseAsync()); }
                    finally { window.Close(); }
                }
            });
            File.Move(path, path + ".moved");
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public async Task Automatic_combination_flushes_the_editor_draft_and_waits_for_native_release()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("automatic");
        var clip = MediaSource.Capture(shared.Clip);
        await OnDispatcher(async () =>
        {
            var editor = new EditorView { PreviewPlayerFactory = (_, _) => SharedReplayPlaybackSafetyTests.Headless() };
            var window = CreateWindow(editor);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                editor.BeginGalleryPreview();
                window.Show();
                Assert.True(await editor.PreparePreviewAsync(shared.Clip, timeout.Token));
                editor.EndGalleryPreview(present: true);
                Assert.Null(MediaOwnership.Current.TryReserveVisibility([clip]));
                var end = (TextBox)editor.FindName("OutBox");
                end.Text = "0:01.000";
                end.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice, Environment.TickCount, end, null)
                    { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
                Assert.True(await editor.FlushForReplayCombinationAsync());
                var draft = await QuickClip.Library.PersonalLibrary.Current.ReadEditDraftAsync(clip.Path, clip.Stamp);
                Assert.Equal(1, draft?.State?.End);
                editor.SuspendPagePreview();
                using var visibility = await ReplayOverlapService.ReserveVisibilityAsync([clip], true, timeout.Token);
                Assert.False(SharedReplayPlaybackSafetyTests.IsLocked(shared.Source));
            }
            finally
            {
                try { Assert.True(await editor.CloseAsync()); }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public async Task Direct_pooled_MKV_blocks_Editor_Save_Over_Delete_and_stale_Undo()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("shared");
        string standalone = Path.Combine(fixture.Root, "imported.mkv");
        File.Copy(shared.Source, standalone);
        await OnDispatcher(async () =>
        {
            var editor = new EditorView { PreviewPlayerFactory = (_, _) => new MpvPlayer(IntPtr.Zero, HeadlessOptions) };
            var window = CreateWindow(editor);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            const BindingFlags methods = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                editor.BeginGalleryPreview();
                window.Show();
                Assert.True(await editor.PreparePreviewAsync(shared.Source, timeout.Token));
                editor.EndGalleryPreview(present: true);
                Assert.False(((Button)editor.FindName("SaveOverButton")).IsEnabled);
                Assert.False(((Button)editor.FindName("DeleteMediaButton")).IsEnabled);
                Assert.False(((Button)editor.FindName("UndoButton")).IsEnabled);
                Assert.True(((Button)editor.FindName("ExportButton")).IsEnabled);
                var replace = typeof(EditorView).GetMethod("ReplaceOriginalAsync", methods)!;
                var stamp = MediaSource.Capture(shared.Source).Stamp;
                var denied = await Assert.ThrowsAsync<ExportException>(() => (Task)replace.Invoke(editor, [standalone, null])!);
                Assert.Equal(SharedReplaySourceProtection.Message, denied.Message);

                var receipt = typeof(EditorView).GetNestedType("OverwriteUndo", BindingFlags.NonPublic)!;
                typeof(EditorView).GetField("_undo", methods)!.SetValue(editor,
                    Activator.CreateInstance(receipt, shared.Source, DateTime.UtcNow, null));
                var undo = typeof(EditorView).GetMethod("UndoAsync", methods)!;
                await (Task)undo.Invoke(editor, null)!;
                Assert.Equal(stamp, MediaSource.Capture(shared.Source).Stamp);

                await editor.OpenAsync(standalone);
                Assert.Equal(standalone, editor.CurrentFile);
                Assert.True(((Button)editor.FindName("SaveOverButton")).IsEnabled);
                Assert.True(((Button)editor.FindName("DeleteMediaButton")).IsEnabled);
            }
            finally
            {
                try { Assert.True(await editor.CloseAsync()); }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public async Task Player_rapid_reuse_and_unload_release_only_the_retired_entry()
    {
        using var fixture = new SharedPlaybackFixture();
        var a = await fixture.CreateAsync("a");
        var b = await fixture.CreateAsync("b");
        var items = ClipLibrary.Scan(fixture.Root).OrderBy(item => item.Path).ToArray();
        await OnDispatcher(async () =>
        {
            var view = new PlayerView { PlayerFactory = _ => SharedReplayPlaybackSafetyTests.Headless() };
            var window = CreateWindow(view);
            try
            {
                window.Show();
                view.Play(items, 0);
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                view.Play(items, 1);
                view.Play(items, 0);
                var video = (FrameworkElement)view.FindName("Video");
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => video.Visibility == Visibility.Visible);
                Assert.True(SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                Assert.False(SharedReplayPlaybackSafetyTests.IsLocked(b.Source));
                Assert.Equal("a", view.ClipTitle);
                Assert.Equal(a.Clip, view.CurrentClipPath);
                view.Unload();
                Assert.Equal(Visibility.Hidden, video.Visibility);
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => !SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
            }
            finally
            {
                try { await view.CloseAsync(); }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public async Task Project_advance_and_hover_close_release_their_own_sources()
    {
        using var fixture = new SharedPlaybackFixture();
        var a = await fixture.CreateAsync("a");
        var b = await fixture.CreateAsync("b");
        var project = ProjectLibrary.Create(fixture.Root, "Fixture");
        Assert.Equal(2, await ProjectLibrary.AddClipsAsync(project, [a.Clip, b.Clip]));
        var item = ClipLibrary.Scan(fixture.Root).Single(clip => clip.Path == a.Clip);
        await OnDispatcher(async () =>
        {
            var view = new ProjectView { PlayerFactory = _ => SharedReplayPlaybackSafetyTests.Headless() };
            var projectWindow = CreateWindow(view);
            var poster = new Grid { DataContext = item };
            poster.Children.Add(new Border());
            poster.Children.Add(new Border());
            var hoverWindow = CreateWindow(poster);
            var hover = new GalleryHoverPreview { PlayerFactory = (_, options) => SharedReplayPlaybackSafetyTests.Headless(options) };
            try
            {
                projectWindow.Show();
                var interrupted = view.ShowAsync(project);
                view.Unload();
                await interrupted;
                Assert.False(SharedReplayPlaybackSafetyTests.IsLocked(a.Source));

                await view.ShowAsync(project);
                var video = (FrameworkElement)view.FindName("Video");
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => video.Visibility == Visibility.Visible &&
                    SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                ((Button)view.FindName("PlayButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => SharedReplayPlaybackSafetyTests.IsLocked(b.Source) &&
                    !SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                Assert.Equal(project.Clips[1], view.CurrentClipPath);
                Assert.True(view.CanCloseForReplayCombination);

                hoverWindow.Show();
                var cancelled = hover.StartAsync(poster, item, requireHover: false);
                hover.Stop();
                await cancelled;
                Assert.False(SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                await hover.StartAsync(poster, item, requireHover: false);
                Assert.True(SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                Assert.Equal(a.Clip, hover.CurrentClipPath);
                hover.Stop();
                hoverWindow.Close();
                Assert.False(hover.IsActive);
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => !SharedReplayPlaybackSafetyTests.IsLocked(a.Source));
                Assert.True(SharedReplayPlaybackSafetyTests.IsLocked(b.Source));
                view.Unload();
                await SharedReplayPlaybackSafetyTests.UntilAsync(() => !SharedReplayPlaybackSafetyTests.IsLocked(b.Source));
            }
            finally
            {
                hover.Stop();
                if (hoverWindow.IsVisible) hoverWindow.Close();
                try { await view.CloseAsync(); }
                finally { projectWindow.Close(); }
            }
        });
    }

    private static Task OnDispatcher(Func<Task> exercise)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await exercise();
                    result.SetResult();
                }
                catch (Exception ex) { result.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static Window CreateWindow(UIElement content) => new()
    {
        Content = content, Width = 1000, Height = 720, Left = -16000, Top = -16000,
        ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
    };

    private static async Task ExerciseGalleryRetry(string path)
    {
        int attempts = 0;
        var editor = new EditorView
        {
            PreviewPlayerFactory = (_, _) => ++attempts == 1
                ? throw new InvalidOperationException("Injected initial mpv creation failure.")
                : new MpvPlayer(IntPtr.Zero, HeadlessOptions),
        };
        var window = CreateWindow(editor);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            editor.BeginGalleryPreview();
            window.Show();
            Assert.False(await editor.PreparePreviewAsync(path, timeout.Token));
            editor.EndGalleryPreview(present: false);
            Assert.Null(editor.CurrentFile);
            Assert.Equal(1, attempts);

            editor.BeginGalleryPreview();
            Assert.True(await editor.PreparePreviewAsync(path, timeout.Token));
            Assert.True(await editor.VerifyPreparedPreviewAsync(path, timeout.Token));
            editor.EndGalleryPreview(present: true);
            Assert.Equal(path, editor.CurrentFile);
            Assert.Equal(2, attempts);

            editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, editor));
            Assert.Equal(2, attempts);
            Assert.Equal(path, editor.CurrentFile);
        }
        finally
        {
            try { Assert.True(await editor.CloseAsync()); }
            finally { window.Close(); }
        }
    }
}
