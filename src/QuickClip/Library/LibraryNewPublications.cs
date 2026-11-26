using Microsoft.Data.Sqlite;
using QuickClip.Media;
using static QuickClip.Library.LibraryDatabase;

namespace QuickClip.Library;

// No path key and no scan-time enrollment. The original publication stamp
// identifies the file incarnation, even if the catalog row is rebuilt.
internal sealed record NewClipPresentation(FileStamp Stamp, DateTimeOffset? PresentedAt)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    internal DateTimeOffset? ExpiresAt => PresentedAt?.Add(Lifetime);
}

internal sealed partial class LibraryIndex
{
    // Called only for verified successful publication, never reconciliation.
    internal static void AddNewPublication(SqliteConnection db, SqliteTransaction tx, FileStamp stamp)
    {
        if (stamp.Identity == null || stamp.Bytes <= 0) return;
        Execute(db, tx, """
            INSERT INTO new_clip_publications(file_id,created_ticks,modified_ticks,bytes,state)
            VALUES($identity,$created,$modified,$bytes,0)
            ON CONFLICT(file_id,created_ticks) DO NOTHING;
            """, StampParameters(stamp));
    }

    private static (string Name, object? Value)[] StampParameters(FileStamp stamp) =>
        [("$identity", stamp.Identity), ("$created", stamp.Created),
         ("$modified", stamp.Modified), ("$bytes", stamp.Bytes)];

    internal bool RecordNewPublicationIfMatches(string path, FileStamp staged)
    {
        if (staged.Identity == null) return false;
        var published = MediaSource.Capture(path);
        if (!staged.MatchesPublishedRename(published.Stamp) || published.Stamp.Bytes <= 0) return false;
        RecordNewPublication(published);
        return true;
    }

    internal void RecordNewPublication(MediaSource published)
    {
        if (published.Stamp.Identity == null) return;
        using var handle = published.OpenVerified();
        using var db = _database.Open();
        using var tx = db.BeginTransaction(deferred: false);
        AddNewPublication(db, tx, published.Stamp);
        tx.Commit();
    }

    private const string ExactPublication =
        "file_id=$identity AND created_ticks=$created AND modified_ticks=$modified AND bytes=$bytes";

    private static void ExpireNewPublications(SqliteConnection db, SqliteTransaction tx, DateTimeOffset now) =>
        Execute(db, tx, """
            UPDATE new_clip_publications SET state=3
            WHERE state=1 AND presented_ticks <= $cutoff;
            """, ("$cutoff", now.UtcTicks - NewClipPresentation.Lifetime.Ticks));

    // Read once on refresh or next expiration, not on every scroll/realization.
    // An unpresented record has no deadline, irrespective of publication age.
    internal Task<NewClipPresentation[]> ReadPendingNewAsync(DateTimeOffset now, CancellationToken token = default) =>
        Run(token, cancellation =>
        {
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            ExpireNewPublications(db, tx, now);
            var pending = new List<NewClipPresentation>();
            using (var cmd = Command(db, tx, """
                SELECT file_id,created_ticks,modified_ticks,bytes,presented_ticks
                FROM new_clip_publications WHERE state IN (0,1);
                """))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    cancellation.ThrowIfCancellationRequested();
                    pending.Add(new(new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(0)),
                        reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero)));
                }
            tx.Commit();
            return pending.ToArray();
        });

    // Caller must establish actual visible viewport presentation before calling.
    // Batch first presentations so one scrolling pass uses a single transaction.
    // Only a verified matching publication may transition; retry is idempotent.
    internal Task<int> PresentNewAsync(IReadOnlyList<MediaSource> visible, DateTimeOffset now, CancellationToken token = default) =>
        Run(token, cancellation =>
        {
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            int changed = 0;
            foreach (var source in visible.DistinctBy(source => source.Stamp))
            {
                cancellation.ThrowIfCancellationRequested();
                if (source.Stamp.Identity == null) continue;
                try
                {
                    using var handle = source.OpenVerified();
                    changed += Execute(db, tx, "UPDATE new_clip_publications SET state=1,presented_ticks=$now WHERE state=0 AND " +
                        ExactPublication + ";", [.. StampParameters(source.Stamp), ("$now", now.UtcTicks)]);
                }
                catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { }
            }
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return changed;
        });

    // Keep terminal tombstones. Rediscovery, duplicate notification and Undo
    // cannot turn a retired identity into a new publication.
    internal static int RetireNewPublication(SqliteConnection db, SqliteTransaction tx, FileStamp stamp) =>
        stamp.Identity == null ? 0 : Execute(db, tx,
            "UPDATE new_clip_publications SET state=2 WHERE state IN (0,1) AND " + ExactPublication + ";",
            StampParameters(stamp));

    // Use only the verified identity from a successful Player/Editor open.
    internal Task<bool> MarkNewSeenAsync(MediaSource opened, CancellationToken token = default) =>
        Run(token, cancellation =>
        {
            using var handle = opened.OpenVerified();
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            bool changed = RetireNewPublication(db, tx, opened.Stamp) != 0;
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return changed;
        });

    // The caller supplies eligible library publication stamps, including those
    // not yet presented. Never rely on current virtualized/filtered card rows.
    internal Task<int> MarkAllNewSeenAsync(IReadOnlyCollection<FileStamp> eligible, CancellationToken token = default) =>
        Run(token, cancellation =>
        {
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            int changed = 0;
            foreach (var stamp in eligible.Distinct())
            {
                cancellation.ThrowIfCancellationRequested();
                changed += RetireNewPublication(db, tx, stamp);
            }
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return changed;
        });
}
