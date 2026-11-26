using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Tests;

public sealed class NewClipPublicationTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("qc-new-clips-");
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private string Db => Path.Combine(_fixture.FullName, "catalog.sqlite3");
    private string MediaRoot => Directory.CreateDirectory(Path.Combine(_fixture.FullName, "media")).FullName;
    private LibraryIndex Open() => new(Db, readHeader: _ => new ClipHeader(30, Now.AddDays(-1)));

    private MediaSource Create(string name)
    {
        string path = Path.Combine(MediaRoot, name);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        var source = MediaSource.Capture(path);
        Assert.NotNull(source.Stamp.Identity);
        return source;
    }

    [Fact]
    public async Task Publication_requires_the_same_staged_file_identity_after_rename()
    {
        var staged = Create("staged.mp4");
        string final = Path.Combine(MediaRoot, "export.mp4");
        File.Move(staged.Path, final);
        var index = Open();
        Assert.True(index.RecordNewPublicationIfMatches(final, staged.Stamp));
        Assert.Equal(MediaSource.Capture(final).Stamp, Assert.Single(await index.ReadPendingNewAsync(Now)).Stamp);

        var unrelated = Create("unrelated.mp4");
        Assert.False(index.RecordNewPublicationIfMatches(unrelated.Path, staged.Stamp));
        Assert.Single(await index.ReadPendingNewAsync(Now));
    }

    [Fact]
    public async Task Indexing_old_files_does_not_enroll_and_hidden_for_two_hours_does_not_start_expiry()
    {
        var original = Create("original.mkv");
        _ = Create("legacy.mp4");
        var index = Open();
        Guid root = await index.RegisterRootAsync(MediaRoot);
        await index.ReconcileAsync(root);
        Assert.Empty(await index.ReadPendingNewAsync(Now));

        index.RecordNewPublication(original);
        var reopened = Open();
        await reopened.ReconcileAsync(root);
        var late = Now.AddHours(2);
        var pending = Assert.Single(await reopened.ReadPendingNewAsync(late));
        Assert.Equal(original.Stamp, pending.Stamp);
        Assert.Null(pending.PresentedAt);
        Assert.Null(pending.ExpiresAt);

        // Viewport integration calls this only for visible cards. No visible
        // cards during hidden/minimized/offscreen time means no transition.
        Assert.Equal(0, await reopened.PresentNewAsync([], late));
        Assert.Null(Assert.Single(await reopened.ReadPendingNewAsync(late)).PresentedAt);
        Assert.Equal(1, await reopened.PresentNewAsync([original, original], late));
        Assert.Equal(0, await reopened.PresentNewAsync([original], late.AddMinutes(4)));
        pending = Assert.Single(await Open().ReadPendingNewAsync(late.AddMinutes(5).AddTicks(-1)));
        Assert.Equal(late, pending.PresentedAt);
        Assert.Equal(late.AddMinutes(5), pending.ExpiresAt);
        Assert.Empty(await Open().ReadPendingNewAsync(late.AddMinutes(5)));
        // Expired state stays terminal after restart or clock correction.
        reopened.RecordNewPublication(original);
        Assert.Empty(await Open().ReadPendingNewAsync(late));
    }

    [Fact]
    public async Task Rename_reindex_and_duplicate_notifications_preserve_state_and_successful_open_retires_it()
    {
        var source = Create("before.mp4");
        var index = Open();
        Guid root = await index.RegisterRootAsync(MediaRoot);
        index.RecordNewPublication(source);
        await index.ReconcileAsync(root);
        string renamed = Path.Combine(MediaRoot, "renamed.mp4");
        File.Move(source.Path, renamed);
        var current = MediaSource.Capture(renamed);
        Assert.Equal(source.Stamp, current.Stamp);
        var reopened = Open();
        await reopened.ReconcileAsync(root);
        Assert.Equal(current.Stamp, Assert.Single(await reopened.ReadPendingNewAsync(Now)).Stamp);

        // A stale/failed open may not consume the live publication.
        await Assert.ThrowsAsync<ExportException>(() => reopened.MarkNewSeenAsync(source));
        Assert.Null(Assert.Single(await reopened.ReadPendingNewAsync(Now)).PresentedAt);
        Assert.True(await reopened.MarkNewSeenAsync(current));
        Assert.False(await reopened.MarkNewSeenAsync(current));
        reopened.RecordNewPublication(current);
        Assert.Empty(await Open().ReadPendingNewAsync(Now.AddHours(2)));
    }

    [Fact]
    public async Task Replacement_at_same_path_is_not_new_and_stale_stamp_cannot_present_or_consume_it()
    {
        var old = Create("clip.mp4");
        var index = Open();
        index.RecordNewPublication(old);
        File.Move(old.Path, Path.Combine(MediaRoot, "old-occupant.mp4"));
        var replacement = Create("clip.mp4");
        Assert.NotEqual(old.Stamp.Identity, replacement.Stamp.Identity);
        Assert.Equal(0, await index.PresentNewAsync([old, replacement], Now));
        await Assert.ThrowsAsync<ExportException>(() => index.MarkNewSeenAsync(old));
        Assert.False(await index.MarkNewSeenAsync(replacement));
        var pending = Assert.Single(await index.ReadPendingNewAsync(Now));
        Assert.Equal(old.Stamp, pending.Stamp);
        Assert.Null(pending.PresentedAt);
        // An explicitly published replacement is a different identity.
        index.RecordNewPublication(replacement);
        Assert.Equal(2, (await index.ReadPendingNewAsync(Now)).Length);
    }

    [Fact]
    public async Task Mark_all_eligible_includes_unpresented_but_not_excluded_records()
    {
        var presented = Create("presented.mp4");
        var unseen = Create("unpresented.mp4");
        var excluded = Create("excluded.mp4");
        var index = Open();
        foreach (var source in new[] { presented, unseen, excluded }) index.RecordNewPublication(source);
        await index.PresentNewAsync([presented], Now);
        Assert.Equal(2, await index.MarkAllNewSeenAsync([presented.Stamp, unseen.Stamp, unseen.Stamp]));
        Assert.Equal(excluded.Stamp, Assert.Single(await Open().ReadPendingNewAsync(Now)).Stamp);
        index.RecordNewPublication(unseen);
        Assert.Equal(excluded.Stamp, Assert.Single(await Open().ReadPendingNewAsync(Now)).Stamp);
    }

    [Fact]
    public async Task Migration_from_v9_creates_empty_publication_state_without_backfill()
    {
        var original = Create("legacy.mp4");
        var index = Open();
        Guid root = await index.RegisterRootAsync(MediaRoot);
        await index.ReconcileAsync(root);
        using (var db = new LibraryDatabase(Db).Open())
            LibraryDatabase.Execute(db, null, "DROP TABLE new_clip_publications; PRAGMA user_version=9;");
        var reopened = Open();
        Assert.Empty(await reopened.ReadPendingNewAsync(Now));
        Assert.Single(await reopened.QueryClipsAsync(new()));
        reopened.RecordNewPublication(original);
        Assert.Single(await reopened.ReadPendingNewAsync(Now));
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
