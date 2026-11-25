using QuickClip.Gallery;
using QuickClip.Shell;
using QuickClip.Views;

namespace QuickClip.Tests;

public sealed class EditorSourceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("qc-editor-source-").FullName;

    [Fact]
    public async Task Gallery_recycle_and_undo_change_the_source_only_for_the_confirmed_path()
    {
        string source = Fixture("clip.mp4"), other = Fixture("other.mp4"), bin = Path.Combine(_directory, "bin.mp4");
        Assert.Equal(EditorSourceState.Ready, EditorSource.Check(source, null, out var stamp));
        var deletion = new ClipDeletion(path => { File.Move(path, bin); return true; },
            (path, _) => new RecycledFile(bin, bin + ".note", path, DateTime.UtcNow),
            (item, destination) => File.Move(item.DataPath, destination));
        int releases = 0;
        var states = new List<EditorSourceState>();
        deletion.Releasing += paths => { if (EditorSource.Matches(source, paths)) releases++; };
        deletion.Changed += () => states.Add(EditorSource.Check(source, stamp, out _));
        Assert.True((await deletion.DeleteAsync([source], _ => false)).Cancelled);
        Assert.Equal(1, (await deletion.DeleteAsync([other], _ => true)).Deleted);
        Assert.Equal(1, (await deletion.UndoAsync()).Deleted);
        Assert.Equal(0, releases);
        Assert.True(EditorSource.Matches(source, [source.ToUpperInvariant()]));
        Assert.Equal(1, (await deletion.DeleteAsync([source], _ => true)).Deleted);
        Assert.Equal(1, (await deletion.UndoAsync()).Deleted);
        Assert.Equal(1, releases);
        Assert.Equal(new[] { EditorSourceState.Ready, EditorSourceState.Ready, EditorSourceState.Ready,
            EditorSourceState.Missing, EditorSourceState.Ready }, states);
    }

    [Fact]
    public async Task Failed_recycle_leaves_the_original_readable_after_release()
    {
        string source = Fixture("clip.mp4");
        EditorSource.Check(source, null, out var stamp);
        var deletion = new ClipDeletion(_ => false, (_, _) => null, (_, _) => { });
        Assert.Equal(1, (await deletion.DeleteAsync([source], _ => true)).Failed);
        Assert.Equal(EditorSourceState.Ready, EditorSource.Check(source, stamp, out _));
    }

    [Fact]
    public void Export_checks_reject_locked_missing_and_replaced_source_without_touching_existing_output()
    {
        string source = Fixture("clip.mp4"), existing = Fixture("existing.mp4");
        Assert.Equal(EditorSourceState.Ready, EditorSource.Check(source, null, out var stamp));
        using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(EditorSourceState.Unreadable, EditorSource.Check(source, stamp, out _));
        string moved = Path.Combine(_directory, "moved.mp4");
        File.Move(source, moved);
        Assert.Equal(EditorSourceState.Missing, EditorSource.Check(source, stamp, out _));
        Fixture("clip.mp4");
        Assert.Equal(EditorSourceState.Replaced, EditorSource.Check(source, stamp, out _));
        Assert.Equal("existing.mp4", File.ReadAllText(existing));
    }

    [Fact]
    public void Late_mpv_file_loaded_event_must_match_the_current_requested_clip()
    {
        string deleted = Fixture("deleted clip.mp4"), replacement = Fixture("replacement clip.mp4");
        Assert.False(EditorSource.MatchesLoadedPreview(null, replacement));
        Assert.False(EditorSource.MatchesLoadedPreview(deleted, replacement));
        Assert.True(EditorSource.MatchesLoadedPreview(replacement, replacement));
        Assert.True(EditorSource.MatchesLoadedPreview(replacement.ToUpperInvariant(), replacement));
        Assert.True(EditorSource.MatchesLoadedPreview(new Uri(replacement).AbsoluteUri, replacement));
        Assert.False(EditorSource.MatchesLoadedPreview("https://example.test/clip.mp4", replacement));
    }

    [Theory]
    [InlineData(7, 8, true, false)] // Superseded load of the same path.
    [InlineData(7, 7, false, false)] // A different path under the expected entry.
    [InlineData(0, 0, true, false)] // Editor stopped or has not bound a playlist entry.
    [InlineData(7, 7, true, true)]
    public void Gallery_handoff_requires_the_exact_playlist_entry_and_path(
        long expectedEntry, long actualEntry, bool samePath, bool expected)
    {
        string requested = Fixture("requested.mp4");
        string loaded = samePath ? requested : Fixture("previous.mp4");
        Assert.Equal(expected, EditorSource.MatchesPreparedFrame(expectedEntry, actualEntry, loaded, requested));
    }

    [Theory]
    [InlineData(true, false, true, true, true, true, true)]
    [InlineData(true, true, true, true, true, true, false)] // taskbar minimized
    [InlineData(false, false, true, true, true, true, false)] // hidden in tray
    [InlineData(true, false, false, true, true, true, false)] // Gallery visible
    [InlineData(true, false, true, false, true, true, false)] // missing/deleted source
    [InlineData(true, false, true, true, false, true, false)] // loadfile in flight
    [InlineData(true, false, true, true, true, false, false)] // cleared editor
    public void Native_mpv_surface_is_repainted_only_when_window_and_current_preview_are_ready(
        bool windowVisible, bool minimized, bool editorVisible, bool sourceReady,
        bool previewLoaded, bool hasMedia, bool expected) =>
        Assert.Equal(expected, EditorSource.ShouldRepaintNativePreview(
            windowVisible, minimized, editorVisible, sourceReady, previewLoaded, hasMedia));

    [Theory]
    [InlineData(false, true, false, true, true, true, true)]
    [InlineData(true, true, false, true, true, true, false)]  // editor closed
    [InlineData(false, false, false, true, true, true, false)] // superseded: Gallery still visible
    [InlineData(false, true, true, true, true, true, false)]  // page preview suspended
    [InlineData(false, true, false, false, true, true, false)] // source revoked or missing
    [InlineData(false, true, false, true, false, true, false)] // no verified frame
    [InlineData(false, true, false, true, true, false, false)] // cleared editor
    public void Autoplay_starts_only_for_the_committed_verified_preview(
        bool closed, bool visible, bool suspended, bool sourceReady, bool previewReady, bool hasMedia, bool expected) =>
        Assert.Equal(expected, EditorSource.CanAutoplay(closed, visible, suspended, sourceReady, previewReady, hasMedia));

    [Theory]
    [InlineData(5, 2, 9, false)]  // inside selection: keep the restored playhead
    [InlineData(1, 2, 9, true)]   // before trim start
    [InlineData(8.97, 2, 9, true)] // at trim end
    [InlineData(0, 0, 0, false)]  // untrimmed, unknown duration
    public void Autoplay_restarts_from_the_trim_start_only_outside_the_selection(
        double position, double trimIn, double trimOut, bool expected) =>
        Assert.Equal(expected, EditorSource.AutoplayNeedsTrimSeek(position, trimIn, trimOut));

    [Fact]
    public void Gallery_open_feedback_is_the_accepted_in_place_emphasis_not_a_poster_flight()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "QuickClip", "MainWindow.GalleryOpen.cs"));
        Assert.DoesNotContain("TrackDestination", source, StringComparison.Ordinal);
        Assert.DoesNotContain("LayoutUpdated", source, StringComparison.Ordinal);
        Assert.Contains("new DoubleAnimation(1, 1.065, TimeSpan.FromMilliseconds(420))", source, StringComparison.Ordinal);
        Assert.Contains("GalleryEditorAutoplay", source, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "QuickClip.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    private string Fixture(string name)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, name);
        return path;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
