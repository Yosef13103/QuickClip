using System.Runtime.InteropServices;
using QuickClip.Gallery;
using QuickClip.Media;
using QuickClip.Mpv;
using QuickClip.Recording;
using QuickClip.Shell;

namespace QuickClip.Tests;

public sealed class SharedReplayPlaybackSafetyTests
{
    internal static MpvPlayer Headless(IReadOnlyDictionary<string, string>? options = null) =>
        new(IntPtr.Zero, HeadlessOptions(options));

    private static Dictionary<string, string> HeadlessOptions(IReadOnlyDictionary<string, string>? options = null) =>
        new Dictionary<string, string>(options ?? new Dictionary<string, string>())
        {
            ["vo"] = "null", ["ao"] = "null", ["hwdec"] = "no", ["force-window"] = "no",
        };

    [Fact]
    public async Task Stop_before_native_StartFile_releases_the_skipped_entry_without_EndFile()
    {
        using var fixture = new SharedPlaybackFixture();
        var a = await fixture.CreateAsync("a");
        IntPtr hookClient = IntPtr.Zero;
        using var player = new MpvPlayer(IntPtr.Zero, HeadlessOptions(), ctx =>
        {
            int initialized = MpvNative.mpv_initialize(ctx);
            if (initialized < 0) return initialized;
            hookClient = mpv_create_client(ctx, "quickclip_test_gate");
            Assert.NotEqual(IntPtr.Zero, hookClient);
            return mpv_hook_add(hookClient, 0, "on_before_start_file", 0);
        }, ctx =>
        {
            if (hookClient != IntPtr.Zero) mpv_destroy(hookClient);
            MpvNative.mpv_terminate_destroy(ctx);
        });
        var lifecycle = new System.Collections.Concurrent.ConcurrentQueue<MpvEventId>();
        player.EventReceived += (id, _) =>
        {
            if (id is MpvEventId.StartFile or MpvEventId.EndFile) lifecycle.Enqueue(id);
        };
        try
        {
            Assert.True(SharedReplayPlayback.Load(player, a.Clip, new AppSettings { ClipsFolder = fixture.Root }) > 0);
            var hook = await Task.Run(() => WaitForHook(hookClient));
            Assert.True(IsLocked(a.Source));
            player.StopPlayback();
            await UntilAsync(() => !IsLocked(a.Source));
            Assert.Equal(0, mpv_hook_continue(hookClient, hook.Id));
            Assert.Empty(lifecycle);
        }
        finally { mpv_destroy(hookClient); }
    }

    [Fact]
    public async Task Native_reuse_retains_A_B_A_reads_through_async_open_and_releases_on_stop()
    {
        using var fixture = new SharedPlaybackFixture();
        var a = await fixture.CreateAsync("a");
        var b = await fixture.CreateAsync("b");
        using var player = Headless();
        using var allowEvents = new ManualResetEventSlim();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        long expected = 0;
        player.EventReceived += (id, _) =>
        {
            if (id == MpvEventId.FileLoaded && loaded.TrySetResult()) allowEvents.Wait(TimeSpan.FromSeconds(15));
        };
        player.PreviewReadyOrFailed += (entry, error) =>
        {
            if (entry == player.RequestedEntry && error == 0) ready.TrySetResult(entry);
        };
        var settings = new AppSettings { ClipsFolder = fixture.Root };
        try
        {
            long first = SharedReplayPlayback.Load(player, a.Clip, settings);
            Assert.True(first > 0);
            Assert.True(IsLocked(a.Source)); // Before playback readiness, a writer cannot swap the source.
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            player.StopPlayback();
            long second = SharedReplayPlayback.Load(player, b.Clip, settings);
            Assert.True(second > first);
            Assert.True(IsLocked(b.Source));
            expected = SharedReplayPlayback.Load(player, a.Clip, settings);
            Assert.True(expected > second);
            Assert.True(IsLocked(a.Source));
        }
        finally { allowEvents.Set(); }
        Assert.Equal(expected, await ready.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await UntilAsync(() => !IsLocked(b.Source));
        Assert.True(IsLocked(a.Source));
        player.StopPlayback();
        await UntilAsync(() => !IsLocked(a.Source));
        Assert.Equal(0, player.RequestedEntry);
    }

    [Fact]
    public async Task Native_open_cancellation_failure_and_disposal_release_verified_reads()
    {
        using var fixture = new SharedPlaybackFixture();
        var good = await fixture.CreateAsync("good");
        var bad = await fixture.CreateAsync("bad", validMedia: false);
        var settings = new AppSettings { ClipsFolder = fixture.Root };
        using var player = Headless();
        var opened = SharedReplayManifest.Read(good.Clip).OpenMpvEdl(good.Clip, settings);
        Assert.True(IsLocked(good.Source));
        Assert.Throws<OperationCanceledException>(() => player.LoadPlayback(
            opened.Input, opened.Sources, new CancellationToken(canceled: true)));
        Assert.False(IsLocked(good.Source));
        Assert.Equal(0, player.RequestedEntry);

        var failed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PreviewReadyOrFailed += (entry, error) => { if (error < 0) failed.TrySetResult(entry); };
        long id = SharedReplayPlayback.Load(player, bad.Clip, settings);
        Assert.True(id > 0);
        Assert.Equal(id, await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(IsLocked(bad.Source));

        Assert.True(SharedReplayPlayback.Load(player, good.Clip, settings) > id);
        Assert.True(IsLocked(good.Source));
        player.Dispose();
        Assert.False(IsLocked(good.Source));

        var rejected = SharedReplayManifest.Read(good.Clip).OpenMpvEdl(good.Clip, settings);
        Assert.Equal(0, player.LoadPlayback(rejected.Input, rejected.Sources));
        Assert.False(IsLocked(good.Source));
    }

    [Fact]
    public async Task Replacement_after_stamp_capture_is_rejected_before_native_open()
    {
        using var fixture = new SharedPlaybackFixture();
        var a = await fixture.CreateAsync("a");
        var b = await fixture.CreateAsync("b");
        var stamp = MediaSource.Capture(b.Source);
        var settings = new AppSettings { ClipsFolder = fixture.Root };
        using var player = Headless();
        string moved = b.Source + ".parked";
        File.Move(b.Source, moved);
        Assert.Throws<SharedReplayManifest.SourcePoolUnavailableException>(
            () => SharedReplayPlayback.Load(player, b.Clip, settings));
        File.Copy(moved, b.Source);
        File.SetCreationTimeUtc(b.Source, new DateTime(stamp.Stamp.Created, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(b.Source, new DateTime(stamp.Stamp.Modified, DateTimeKind.Utc));
        Assert.Throws<ExportException>(() => MediaSource.HoldVerifiedReads([MediaSource.Capture(a.Source), stamp]));
        Assert.False(IsLocked(a.Source)); // A partial acquisition unwinds too.
        Assert.Throws<SharedReplayManifest.SourcePoolUnavailableException>(
            () => SharedReplayPlayback.Load(player, b.Clip, settings));
        Assert.Equal(0, player.RequestedEntry);
    }

    [Fact]
    public async Task Mutators_reject_direct_sources_and_aliases_without_readers_after_root_switch()
    {
        using var fixture = new SharedPlaybackFixture();
        var shared = await fixture.CreateAsync("shared");
        string nextRoot = Path.Combine(fixture.Root, "next");
        var project = ProjectLibrary.Create(nextRoot, "Fixture");
        string alias = Path.Combine(project.Folder, "alias.mkv");
        Assert.True(CreateHardLinkW(alias, shared.Source, IntPtr.Zero));
        Assert.Equal(MediaSource.Capture(shared.Source).Stamp, MediaSource.Capture(alias).Stamp);
        Assert.False(IsLocked(shared.Source));
        Assert.False(SharedReplaySourceProtection.CanMutate(shared.Source));
        Assert.False(SharedReplaySourceProtection.CanMutate(alias));
        Assert.Throws<ExportException>(() => MediaOwnership.Current.TryMutate(shared.Source));
        Assert.Throws<ExportException>(() => MediaOwnership.Current.TryMutate(alias));
        Assert.False(RecycleBin.TrySend(shared.Source));
        Assert.False(ProjectLibrary.RemoveClip(project, alias));
        Assert.Equal(0, await ProjectLibrary.AddClipsAsync(project, [shared.Source, alias]));
        Assert.Equal(1, await ProjectLibrary.AddClipsAsync(project, [shared.Clip]));

        string standalone = Path.Combine(nextRoot, "imported.mkv");
        File.Copy(shared.Source, standalone);
        Assert.True(SharedReplaySourceProtection.CanMutate(standalone));
        Assert.Equal(1, await ProjectLibrary.AddClipsAsync(project, [standalone]));
        using (var writer = MediaOwnership.Current.TryMutate(project.Clips[^1])) Assert.NotNull(writer);

        string parked = Path.Combine(nextRoot, "recycled.mkv");
        var receipt = new RecycledFile(parked, parked + ".note",
            Path.Combine(Path.GetDirectoryName(shared.Source)!, "missing.mkv"), DateTime.UtcNow);
        var deletion = new ClipDeletion(path => { File.Move(path, parked); return true; }, (_, _) => receipt,
            (_, _) => throw new InvalidOperationException("A pooled Undo must never invoke restoration."));
        Assert.Equal((0, 2), Counts(await deletion.DeleteAsync([shared.Source, alias], _ => true)));
        Assert.Equal((1, 0), Counts(await deletion.DeleteAsync([standalone], _ => true)));
        Assert.False(deletion.CanUndo);
        Assert.Equal((0, 1), Counts(await deletion.UndoAsync()));
        Assert.Throws<ExportException>(() => RecycleBin.Restore(receipt, Path.Combine(nextRoot, "restored.mkv")));
        Assert.True(File.Exists(parked));
        Assert.False(File.Exists(receipt.OriginalPath));

        Directory.CreateDirectory(SharedReplayManifest.Pool(project.Folder));
        Assert.False(ProjectLibrary.Delete(project));
        Assert.Throws<ExportException>(() => ProjectLibrary.Rename(project, "Moved"));
        Assert.Equal(shared.Source, Assert.Single(SharedReplayManifest.Read(shared.Clip).ResolveSources(
            shared.Clip, new AppSettings { ClipsFolder = nextRoot })).Path);

        static (int, int) Counts(ClipDeletion.Result result) => (result.Deleted, result.Failed);
    }

    internal static bool IsLocked(string path)
    {
        try
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException) { return true; }
    }

    internal static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    private static NativeHook WaitForHook(IntPtr client)
    {
        while (true)
        {
            var ev = Marshal.PtrToStructure<MpvEvent>(MpvNative.mpv_wait_event(client, 5));
            if (ev.EventId == MpvEventId.Hook) return Marshal.PtrToStructure<NativeHook>(ev.Data);
            if (ev.EventId == MpvEventId.None) throw new TimeoutException("mpv did not reach its pre-open hook.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeHook
    {
        internal IntPtr Name;
        internal ulong Id;
    }

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_create_client(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mpv_destroy(IntPtr context);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_hook_add(IntPtr context, ulong userdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int priority);

    [DllImport("libmpv-2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_hook_continue(IntPtr context, ulong id);
}

internal sealed class SharedPlaybackFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("qc-shared-read-");
    internal string Root => _root.FullName;

    internal async Task<(string Source, string Clip)> CreateAsync(string name, bool validMedia = true)
    {
        string pool = Directory.CreateDirectory(SharedReplayManifest.Pool(Root)).FullName;
        string path = Path.Combine(pool, name + ".mkv");
        if (validMedia)
            await MediaFixture.Run(["-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10", "-t", "1.5",
                "-c:v", "libx264", "-threads", "1", path]);
        else File.WriteAllText(path, "Not Matroska");
        var stamp = MediaSource.Capture(path).Stamp;
        var slice = new SharedReplayManifest.Slice(Guid.NewGuid(), Path.GetRelativePath(Root, path), stamp.Identity!,
            stamp.Created, stamp.Modified, stamp.Bytes, 0, 1_500_000, 0, 1_500_000, 160, 90);
        var manifest = new SharedReplayManifest(1, Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow,
            "Fixture", 0, 1_500_000, [slice]);
        return (path, manifest.Publish(Root, name));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
