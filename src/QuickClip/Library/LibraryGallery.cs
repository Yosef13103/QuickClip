using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuickClip.Gallery;
using static QuickClip.Library.LibraryDatabase;

namespace QuickClip.Library;

internal sealed partial class LibraryIndex
{
    internal sealed record GalleryRow(string Path, ClipMediaStamp Stamp, ClipDetails Details, double? Duration, string? Identity) { internal bool IsCombined { get; init; } }
    private sealed record BookmarkRow(string Id, long Ticks, string? Label, string? Session);

    internal Task<List<GalleryRow>> ReadGalleryAsync(Guid? root, string? path, CancellationToken token = default,
        string? exactTag = null, string[]? replayPaths = null) =>
        Run(token, cancellation =>
        {
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var activeUnions = path == null && replayPaths == null
                ? ReadAvailableReplayUnions(connection, transaction, cancellation) : [];
            using var command = Command(connection, transaction, """
                WITH visible_unions AS (SELECT value AS id FROM json_each($unions))
                SELECT c.id,c.path,c.bytes,c.modified_ticks,c.created_ticks,c.captured_ticks,c.captured_offset,c.game,
                    CASE WHEN c.title_edited=1 THEN c.title END,c.favorite,c.revision,c.duration_ticks,
                    (SELECT json_group_array(name) FROM
                        (SELECT t.name FROM clip_tags ct JOIN tags t ON t.id=ct.tag_id WHERE ct.clip_id=c.id ORDER BY t.name_key)),
                    (SELECT json_group_array(json_object('Id',id,'Ticks',offset_ticks,'Label',label,'Session',session_id))
                        FROM bookmarks WHERE clip_id=c.id), c.file_id,c.hidden,
                    (SELECT json_group_object(t.name_key,t.color) FROM clip_tags ct JOIN tags t ON t.id=ct.tag_id
                        WHERE ct.clip_id=c.id AND t.color IS NOT NULL),
                    c.game_id,d.id,d.name,d.game_id,d.color,d.folder_leaf,
                    (SELECT json_group_array(json_object('Id',t.id,'Name',t.name,'GameId',nullif(t.game_id,''),'Color',t.color))
                        FROM clip_tags ct JOIN tags t ON t.id=ct.tag_id WHERE ct.clip_id=c.id),c.session_id, EXISTS(SELECT 1 FROM visible_unions v WHERE v.id=c.id)
                FROM clips c JOIN roots r ON r.id=c.root_id
                LEFT JOIN clip_collections cc ON cc.clip_id=c.id
                LEFT JOIN collections d ON d.id=cc.collection_id
                WHERE r.availability=0 AND c.availability=0
                    AND ($root IS NULL OR c.root_id=$root) AND ($path IS NULL OR c.path_key=$path)
                    AND ($replayPaths IS NULL OR c.path_key IN (SELECT value FROM json_each($replayPaths)))
                    AND ($path IS NOT NULL OR $replayPaths IS NOT NULL OR (
                        NOT EXISTS(SELECT 1 FROM replay_unions u WHERE u.clip_id=c.id
                            AND NOT EXISTS(SELECT 1 FROM visible_unions v WHERE v.id=u.clip_id))
                        AND NOT EXISTS(SELECT 1 FROM replay_union_members m JOIN visible_unions v ON m.union_id=v.id
                            WHERE m.clip_id=c.id AND m.file_id=c.file_id AND m.created_ticks=c.created_ticks
                                AND m.modified_ticks=c.modified_ticks AND m.bytes=c.bytes)))
                    AND ($tag IS NULL OR EXISTS(SELECT 1 FROM clip_tags ct JOIN tags t ON t.id=ct.tag_id
                        WHERE ct.clip_id=c.id AND t.name_key=$tag AND t.game_id=''))
                ORDER BY c.captured_ticks DESC,c.id;
                """, ("$root", root?.ToString("N")), ("$path", path == null ? null : LibraryFiles.PathKey(path)),
                ("$tag", exactTag == null ? null : LibraryFiles.TextKey(exactTag)),
                ("$unions", JsonSerializer.Serialize(activeUnions)),
                ("$replayPaths", replayPaths == null ? null : JsonSerializer.Serialize(replayPaths)));
            using var reader = command.ExecuteReader();
            var rows = new List<GalleryRow>();
            while (reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                var details = new ClipDetails(ReadDate(reader, 5, 6), reader.GetString(7), ReadText(reader, 8))
                {
                    IndexId = Guid.Parse(reader.GetString(0)),
                    IndexRevision = reader.GetInt64(10),
                    IsFavorite = reader.GetBoolean(9),
                    IsHidden = reader.GetBoolean(15),
                    GameId = ReadText(reader, 17),
                    RecordingSessionId = Guid.TryParse(ReadText(reader, 24), out var session) && session != Guid.Empty ? session : null,
                    Collection = reader.IsDBNull(18) ? null : new LibraryCollection(
                        Guid.Parse(reader.GetString(18)), reader.GetString(19),
                        reader.GetString(20) is { Length: > 0 } scope ? scope : null,
                        ReadText(reader, 21), ReadText(reader, 22)),
                    TagColors = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(16)) ?? new(),
                    TagDefinitions = JsonSerializer.Deserialize<LibraryTagDefinition[]>(reader.GetString(23)) ?? [],
                    Tags = JsonSerializer.Deserialize<string[]>(reader.GetString(12)) ?? [],
                    Bookmarks = (JsonSerializer.Deserialize<BookmarkRow[]>(reader.GetString(13)) ?? [])
                        .Select(mark => new Gallery.ClipBookmark(TimeSpan.FromTicks(mark.Ticks).TotalSeconds, mark.Label ?? "Marker")
                        { Id = Guid.Parse(mark.Id), SessionId = mark.Session == null ? null : Guid.Parse(mark.Session) }).OrderBy(mark => mark.Seconds).ToArray(),
                };
                rows.Add(new(reader.GetString(1), new(reader.GetInt64(2),
                    new DateTime(reader.GetInt64(3), DateTimeKind.Utc), new DateTime(reader.GetInt64(4), DateTimeKind.Utc)),
                    details, reader.IsDBNull(11) ? null : TimeSpan.FromTicks(reader.GetInt64(11)).TotalSeconds, ReadText(reader, 14)) { IsCombined = reader.GetBoolean(25) });
            }
            return rows;
        });

    internal Task<long> SaveGalleryDetailsAsync(ClipAnnotationTarget target, ClipDetails draft, CancellationToken token)
    {
        FileStamp stamp = default;
        return Mutate(target.Details.IndexId ?? Guid.Empty, target.Details.IndexRevision, token, (connection, transaction, id) =>
        {
            // Check both the indexed path and current file identity before editing a cached card or draft.
            if (stamp.Bytes != target.Stamp.Length || stamp.Created != target.Stamp.Created.Ticks ||
                stamp.Modified != target.Stamp.Modified.Ticks || (target.Source is { } expected && stamp != expected) ||
                Convert.ToInt64(Scalar(connection, transaction, """
                    SELECT count(*) FROM clips c JOIN roots r ON r.id=c.root_id
                    WHERE c.id=$id AND c.path_key=$path AND c.availability=0 AND r.availability=0
                        AND c.created_ticks=$created AND c.modified_ticks=$modified AND c.bytes=$bytes AND c.file_id IS $identity;
                    """, ("$id", id), ("$path", LibraryFiles.PathKey(target.Path)), ("$created", stamp.Created),
                    ("$modified", stamp.Modified), ("$bytes", stamp.Bytes), ("$identity", stamp.Identity))) != 1)
                throw new LibraryConflictException("The media changed. Reopen it before saving details.");

            string? titleOverride = OptionalText(draft.Title, 256, nameof(draft.Title));
            string title = titleOverride ?? Path.GetFileNameWithoutExtension(target.Path);
            string game = RequiredText(draft.Game, 256, nameof(draft.Game));
            Execute(connection, transaction, """
                UPDATE clips SET title=$title,title_key=$titleKey,title_edited=$titleEdited,
                    game=$game,game_key=$gameKey,game_edited=1 WHERE id=$id;
                """, ("$title", title), ("$titleKey", LibraryFiles.TextKey(title)), ("$titleEdited", titleOverride == null ? 0 : 1),
                ("$game", game), ("$gameKey", LibraryFiles.TextKey(game)), ("$id", id));
            var ticks = Scalar(connection, transaction, "SELECT duration_ticks FROM clips WHERE id=$id;", ("$id", id));
            WriteGalleryAnnotations(connection, transaction, id, draft.Normalize(), ticks as long?, preserveExisting: true);
        }, leaseSource: () =>
        {
            var handle = LibraryFiles.OpenMedia(target.Path);
            try
            {
                stamp = LibraryFiles.ReadStamp(handle);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        });
    }

    private static void WriteGalleryAnnotations(SqliteConnection connection, SqliteTransaction transaction,
        string id, ClipDetails details, long? durationTicks, bool preserveExisting = false)
    {
        Execute(connection, transaction, """
            UPDATE clips SET favorite=$favorite WHERE id=$id;
            """, ("$id", id), ("$favorite", details.IsFavorite ? 1 : 0));
        ReplaceAssignedTags(connection, transaction, id, details.Tags, legacyImport: !preserveExisting);

        var retained = new HashSet<string>();
        foreach (var mark in details.Bookmarks)
        {
            long offset = TimeSpan.FromSeconds(mark.Seconds).Ticks;
            if (durationTicks is long bound && offset >= bound)
            {
                if (preserveExisting) throw new ArgumentException("The bookmark must fall within the clip.");
                continue;
            }
            // Newly copied/exported legacy metadata belongs to a new clip. Its bookmarks get new row IDs.
            string markerId = Id(preserveExisting ? mark.Id ?? Guid.NewGuid() : Guid.NewGuid());
            retained.Add(markerId);
            if (Execute(connection, transaction, """
                INSERT INTO bookmarks(id,clip_id,offset_ticks,label,origin,session_id)
                VALUES($marker,$id,$offset,$label,$origin,$session)
                ON CONFLICT(id) DO UPDATE SET offset_ticks=excluded.offset_ticks,label=excluded.label
                WHERE clip_id=excluded.clip_id;
                """, ("$marker", markerId), ("$id", id), ("$offset", offset), ("$label", mark.Label),
                ("$origin", mark.SessionId.HasValue ? (int)BookmarkOrigin.Live : (int)BookmarkOrigin.Editor),
                ("$session", mark.SessionId?.ToString("N"))) != 1)
                throw new LibraryConflictException("A bookmark belongs to another clip.");
        }

        if (!preserveExisting) return;
        using var command = Command(connection, transaction, "SELECT id FROM bookmarks WHERE clip_id=$id;", ("$id", id));
        var removed = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (!retained.Contains(reader.GetString(0))) removed.Add(reader.GetString(0));
        foreach (string markerId in removed)
            Execute(connection, transaction, "DELETE FROM bookmarks WHERE id=$marker AND clip_id=$id;",
                ("$marker", markerId), ("$id", id));
    }
}
