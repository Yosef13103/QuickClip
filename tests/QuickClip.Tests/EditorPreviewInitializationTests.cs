using System.Windows;
using System.Windows.Threading;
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

    private static Window CreateWindow(EditorView editor) => new()
    {
        Content = editor, Width = 1000, Height = 720, Left = -16000, Top = -16000,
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
