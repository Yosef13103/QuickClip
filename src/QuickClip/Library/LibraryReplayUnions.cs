using Microsoft.Data.Sqlite;
using QuickClip.Gallery;
using QuickClip.Media;
using QuickClip.Recording;
using static QuickClip.Library.LibraryDatabase;

namespace QuickClip.Library;

internal sealed partial class LibraryIndex
{
    internal async Task<Dictionary<string, GalleryRow>> ReadReplayRowsAsync(IEnumerable<string> paths,
        CancellationToken token) =>
        (await ReadGalleryAsync(null, null, token, replayPaths: paths.Select(LibraryFiles.PathKey).ToArray())
            .ConfigureAwait(false)).ToDictionary(row => row.Path, SavedRecordingFolders.Paths);

    internal Task<bool> IndexRecordedReplayAsync(Guid rootId, ReplayAutoConsolidation.Save save, CancellationToken token) =>
        Run(token, cancellation =>
        {
            var media = save.Media;
            using var handle = media.OpenVerified();
            var manifest = SharedReplayManifest.Read(LibraryFiles.StablePath(handle));
            if (manifest.IsCombined || manifest.Id != save.Manifest.Id || media.Stamp.Identity == null) return false;
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            var root = ReadRoots(db, tx).Single(r => r.Id == rootId);
            if (!LibraryFiles.Within(media.Path, root.Directory) ||
                LibraryFiles.InspectPath(root.Directory, directory: true) != ClipAvailability.Available ||
                LibraryFiles.IsExcluded(root.Directory, media.Path, root.ExcludedDirectories)) return false;
            string key = LibraryFiles.PathKey(media.Path);
            using var command = Command(db, tx, """
                SELECT path_key,created_ticks,modified_ticks,bytes,file_id,availability FROM clips
                WHERE root_id=$root AND (path_key=$path OR (file_id=$identity AND created_ticks=$created));
                """, ("$root", Id(rootId)), ("$path", key),
                ("$identity", media.Stamp.Identity), ("$created", media.Stamp.Created));
            using (var reader = command.ExecuteReader())
                if (reader.Read())
                    return reader.GetValue(0) is string path && path == key &&
                        new FileStamp(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), ReadText(reader, 4)) == media.Stamp &&
                        reader.GetInt32(5) == (int)ClipAvailability.Available && !reader.Read();

            ApplyObservation(db, tx, root, key, new(media.Path, media.Stamp,
                new(manifest.Duration, manifest.CapturedAt), new(LegacyMetadataStatus.Imported, save.Details)), null);
            Execute(db, tx, """
                UPDATE roots SET availability=0,scan_revision=scan_revision+1 WHERE id=$root;
                """, ("$root", Id(rootId)));
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return true;
        });

    private static List<string> ReadAvailableReplayUnions(SqliteConnection db, SqliteTransaction tx, CancellationToken token)
    {
        using var cmd = Command(db, tx, """
            SELECT u.clip_id,u.result_path,u.result_created,u.result_modified,u.result_bytes,u.result_identity,
                u.media_path,u.media_created,u.media_modified,u.media_bytes,u.media_identity
            FROM replay_unions u JOIN clips c ON c.id=u.clip_id JOIN roots r ON r.id=c.root_id
            WHERE u.active=1 AND c.availability=0 AND r.availability=0 AND c.path=u.result_path
                AND c.file_id=u.result_identity AND c.created_ticks=u.result_created
                AND c.modified_ticks=u.result_modified AND c.bytes=u.result_bytes;
            """);
        using var reader = cmd.ExecuteReader();
        var visible = new List<string>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ReadSource(reader, 1).Verify();
                ReadSource(reader, 6).Verify();
                visible.Add(reader.GetString(0));
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { }
        }
        return visible;
    }

    private static MediaSource ReadSource(SqliteDataReader row, int column) => new(row.GetString(column),
        new(row.GetInt64(column + 1), row.GetInt64(column + 2), row.GetInt64(column + 3), row.GetString(column + 4)));

    internal Task<Guid> PublishReplayUnionAsync(ReplayOverlap.Group selection, SharedReplayManifest manifest,
        MediaSource result, MediaSource playback, CancellationToken token, Action? beforeCommit = null,
        ReplayOverlapService.Published? previous = null, Action<Action>? commit = null) =>
        Run(token, cancellation =>
        {
            bool standard = selection.Clips[0].IsStandard;
            bool validOutput = standard
                ? result == playback && Path.GetExtension(result.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    !ClipLibrary.IsSourcePoolPath(result.Path) && !ClipLibrary.IsMomentsPath(result.Path)
                : SharedReplayManifest.IsCombinedPath(result.Path);
            if (!manifest.IsCombined || !validOutput ||
                manifest.FirstUs != selection.FirstUs || manifest.LastUs != selection.LastUs ||
                manifest.Session != selection.Clips[0].Manifest.Session || manifest.Epoch != selection.Clips[0].Manifest.Epoch)
                throw new InvalidDataException("Invalid combined clip publication.");
            using var reads = MediaSource.HoldVerifiedReads(selection.Clips.Select(clip => clip.Media)
                .Append(result).Append(playback).Distinct(), cancellation);
            if (!standard)
            {
                using var resultHandle = result.OpenVerified();
                var written = SharedReplayManifest.Read(LibraryFiles.StablePath(resultHandle));
                var stampOfPlayback = playback.Stamp;
                var slice = manifest.Slices.Single();
                if (written != (manifest with { Slices = written.Slices }) || !written.Slices.SequenceEqual(manifest.Slices) ||
                    stampOfPlayback != new FileStamp(slice.CreatedTicks, slice.ModifiedTicks, slice.Bytes, slice.Identity))
                    throw new InvalidDataException("Combined clip publication did not match the verified result.");
            }
            using var db = _database.Open();
            using var tx = db.BeginTransaction(deferred: false);
            var first = selection.Clips[0];
            string? predecessor = previous == null ? null : Id(previous.Id);
            if (previous != null &&
                (Convert.ToInt64(Scalar(db, tx, """
                    SELECT count(*) FROM replay_unions u JOIN clips c ON c.id=u.clip_id
                    WHERE u.clip_id=$id AND u.active=1 AND c.hidden=0 AND c.availability=0
                        AND c.path=u.result_path AND u.result_path=$path AND c.file_id=$identity
                        AND c.created_ticks=$created AND c.modified_ticks=$modified AND c.bytes=$bytes
                        AND NOT EXISTS(SELECT 1 FROM edit_drafts d WHERE d.file_id=c.file_id
                            AND d.created_ticks=c.created_ticks AND d.modified_ticks=c.modified_ticks AND d.bytes=c.bytes);
                    """, ("$id", predecessor), ("$path", previous.Media.Path), ("$identity", previous.Media.Stamp.Identity),
                    ("$created", previous.Media.Stamp.Created), ("$modified", previous.Media.Stamp.Modified),
                    ("$bytes", previous.Media.Stamp.Bytes))) != 1 ||
                Convert.ToInt64(Scalar(db, tx, """
                    SELECT count(*) FROM replay_union_members
                    WHERE union_id=$id AND clip_id IN (SELECT value FROM json_each($members));
                    """, ("$id", predecessor), ("$members", System.Text.Json.JsonSerializer.Serialize(
                        selection.Clips.Select(clip => Id(clip.Row.Details.IndexId ?? Guid.Empty))))))
                    != selection.Clips.Length - 1))
                throw new LibraryConflictException("The previous combined replay changed.");
            string? rootId = null;
            foreach (var clip in selection.Clips)
            {
                cancellation.ThrowIfCancellationRequested();
                var stamp = clip.Media.Stamp;
                var root = Scalar(db, tx, """
                    SELECT c.root_id FROM clips c JOIN roots r ON r.id=c.root_id
                    WHERE c.id=$id AND c.path_key=$path AND c.file_id=$identity AND c.created_ticks=$created
                        AND c.modified_ticks=$modified AND c.bytes=$bytes AND c.revision=$revision
                        AND c.hidden=0 AND c.availability=0 AND r.availability=0
                        AND NOT EXISTS(SELECT 1 FROM replay_union_members m JOIN replay_unions u ON u.clip_id=m.union_id
                            WHERE m.clip_id=c.id AND u.active=1 AND u.clip_id IS NOT $previous AND m.file_id=c.file_id
                                AND m.created_ticks=c.created_ticks AND m.modified_ticks=c.modified_ticks AND m.bytes=c.bytes);
                    """, ("$id", Id(clip.Row.Details.IndexId ?? Guid.Empty)), ("$path", LibraryFiles.PathKey(clip.Media.Path)),
                    ("$identity", stamp.Identity), ("$created", stamp.Created), ("$modified", stamp.Modified),
                    ("$bytes", stamp.Bytes), ("$revision", clip.Row.Details.IndexRevision), ("$previous", predecessor)) as string;
                if (root == null) throw new LibraryConflictException("A selected clip changed. Find overlapping clips again.");
                rootId ??= root;
            }
            var outputRoot = ReadRoots(db, tx).Single(r => Id(r.Id) == rootId);
            if (!LibraryFiles.Within(result.Path, outputRoot.Directory) ||
                LibraryFiles.IsExcluded(outputRoot.Directory, result.Path, outputRoot.ExcludedDirectories))
                throw new LibraryConflictException("The Gallery location is unavailable or excluded.");

            var title = "Combined · " + first.Title;
            if (title.Length > 256) title = title[..256];
            var details = new ClipDetails(first.Row.Details.CapturedAt, first.Row.Details.Game, title)
            {
                IsFavorite = selection.Clips.Any(clip => clip.Row.Details.IsFavorite),
                GameId = first.Row.Details.GameId,
                RecordingSessionId = manifest.Session,
                RecordedDurationSeconds = manifest.Duration,
                InitialAudioMix = standard ? first.Row.Details.InitialAudioMix : null,
            };
            string pathKey = LibraryFiles.PathKey(result.Path);
            ApplyObservation(db, tx, outputRoot, pathKey, new(result.Path, result.Stamp,
                new(manifest.Duration, manifest.CapturedAt), new(LegacyMetadataStatus.Imported, details)), null);
            string id = (string)Scalar(db, tx, "SELECT id FROM clips WHERE root_id=$root AND path_key=$path;",
                ("$root", rootId), ("$path", pathKey))!;
            Execute(db, tx, """
                INSERT INTO replay_unions(clip_id,result_path,result_identity,result_created,result_modified,result_bytes,
                    media_path,media_identity,media_created,media_modified,media_bytes,published_ticks,predecessor_id)
                VALUES($id,$path,$identity,$created,$modified,$bytes,$media,$mediaIdentity,$mediaCreated,$mediaModified,$mediaBytes,$now,$previous);
                """, ("$id", id), ("$path", result.Path), ("$identity", result.Stamp.Identity),
                ("$created", result.Stamp.Created), ("$modified", result.Stamp.Modified), ("$bytes", result.Stamp.Bytes),
                ("$media", playback.Path), ("$mediaIdentity", playback.Stamp.Identity), ("$mediaCreated", playback.Stamp.Created),
                ("$mediaModified", playback.Stamp.Modified), ("$mediaBytes", playback.Stamp.Bytes),
                ("$now", DateTime.UtcNow.Ticks), ("$previous", predecessor));
            var collection = first.Row.Details.Collection?.Id;
            if (previous == null && collection is Guid shared && selection.Clips.All(clip => clip.Row.Details.Collection?.Id == shared))
                Execute(db, tx, """
                    INSERT INTO clip_collections(clip_id,collection_id)
                    SELECT c.id,d.id FROM clips c JOIN collections d ON d.id=$collection
                    WHERE c.id=$id AND (d.game_id='' OR d.game_id=c.game_id);
                    """, ("$id", id), ("$collection", Id(shared)));
            foreach (var clip in selection.Clips)
            {
                string original = Id(clip.Row.Details.IndexId!.Value);
                var stamp = clip.Media.Stamp;
                long shift = (clip.Manifest.FirstUs - manifest.FirstUs) * 10;
                Execute(db, tx, """
                    INSERT INTO replay_union_members(union_id,clip_id,file_id,created_ticks,modified_ticks,bytes)
                    VALUES($id,$original,$identity,$created,$modified,$bytes);
                    INSERT OR IGNORE INTO clip_tags(clip_id,tag_id)
                    SELECT $id,ct.tag_id FROM clip_tags ct JOIN tags t ON t.id=ct.tag_id
                    WHERE $previous IS NULL AND ct.clip_id=$original AND (t.game_id='' OR t.game_id=$game);
                    INSERT INTO bookmarks(id,clip_id,offset_ticks,label,origin,session_id,captured_ticks,captured_offset)
                    SELECT lower(hex(randomblob(16))),$id,b.offset_ticks+$shift,b.label,b.origin,b.session_id,b.captured_ticks,b.captured_offset
                    FROM bookmarks b WHERE b.clip_id=$original AND b.offset_ticks<$length
                        AND ($previous IS NULL OR ($shift+b.offset_ticks<$previousStart OR $shift+b.offset_ticks>=$previousEnd)
                            AND NOT EXISTS(SELECT 1 FROM replay_union_members WHERE union_id=$previous AND clip_id=$original))
                        AND NOT EXISTS(SELECT 1 FROM bookmarks e WHERE e.clip_id=$id AND e.offset_ticks=b.offset_ticks+$shift
                            AND e.label IS b.label AND e.session_id IS b.session_id);
                    """, ("$id", id), ("$original", original), ("$identity", stamp.Identity), ("$created", stamp.Created),
                    ("$modified", stamp.Modified), ("$bytes", stamp.Bytes), ("$shift", shift),
                    ("$length", (clip.Manifest.LastUs - clip.Manifest.FirstUs) * 10), ("$game", details.GameId),
                    ("$previous", predecessor), ("$previousStart", (previous?.Manifest.FirstUs - manifest.FirstUs) * 10),
                    ("$previousEnd", (previous?.Manifest.LastUs - manifest.FirstUs) * 10));
            }
            if (previous != null)
            {
                // Keep original packet membership for playback and visibility,
                // but use the current visible card as the metadata and Undo predecessor.
                Execute(db, tx, """
                    UPDATE replay_unions SET active=0 WHERE clip_id=$previous;
                    UPDATE clips SET (title,title_key,title_edited,game,game_key,game_edited,game_id,favorite)=(
                        SELECT title,title_key,title_edited,game,game_key,game_edited,game_id,favorite
                        FROM clips WHERE id=$previous)
                    WHERE id=$id;
                    INSERT INTO clip_collections(clip_id,collection_id)
                    SELECT $id,collection_id FROM clip_collections WHERE clip_id=$previous;
                    INSERT OR IGNORE INTO clip_tags(clip_id,tag_id)
                    SELECT $id,tag_id FROM clip_tags WHERE clip_id=$previous;
                    INSERT INTO bookmarks(id,clip_id,offset_ticks,label,origin,session_id,captured_ticks,captured_offset)
                    SELECT lower(hex(randomblob(16))),$id,b.offset_ticks+$shift,b.label,b.origin,b.session_id,b.captured_ticks,b.captured_offset
                    FROM bookmarks b WHERE b.clip_id=$previous AND NOT EXISTS(
                        SELECT 1 FROM bookmarks e WHERE e.clip_id=$id AND e.offset_ticks=b.offset_ticks+$shift
                            AND e.label IS b.label AND e.session_id IS b.session_id);
                    """, ("$id", id), ("$previous", predecessor),
                    ("$shift", (previous.Manifest.FirstUs - manifest.FirstUs) * 10));
            }
            // The result is a new publication even if its footage is old.
            // Retire consumed originals and the predecessor in the same commit.
            AddNewPublication(db, tx, result.Stamp);
            foreach (var clip in selection.Clips) RetireNewPublication(db, tx, clip.Media.Stamp);
            if (previous != null) RetireNewPublication(db, tx, previous.Media.Stamp);
            // Fence scans that began before the catalog-only publication.
            Execute(db, tx, "UPDATE roots SET scan_revision=scan_revision+1 WHERE id=$id;", ("$id", rootId));
            beforeCommit?.Invoke();
            cancellation.ThrowIfCancellationRequested();
            if (commit == null) tx.Commit();
            else commit(tx.Commit);
            return Guid.ParseExact(id, "N");
        });

    internal Task<bool> UndoReplayUnionAsync(AppSettings settings, CancellationToken token, Guid? resultId = null) => Run(token, cancellation =>
    {
        using var db = _database.Open();
        using var tx = db.BeginTransaction(deferred: false);
        var active = new List<(string Id, string? Predecessor)>();
        using (var unions = Command(db, tx, """
            SELECT clip_id,predecessor_id FROM replay_unions WHERE active=1 AND ($result IS NULL OR clip_id=$result) ORDER BY published_ticks DESC,clip_id DESC;
            """, ("$result", resultId?.ToString("N"))))
        using (var reader = unions.ExecuteReader())
            while (reader.Read()) active.Add((reader.GetString(0), ReadText(reader, 1)));
        bool draftBlocked = false;
        foreach (var (id, predecessor) in active)
        {
            cancellation.ThrowIfCancellationRequested();
            using var visibility = ReserveUndoVisibility(db, tx, id);
            if (visibility == null) continue;
            if (HasResultDraft(db, tx, id))
            {
                // A saved edit on the visible result has its own timeline; never hide it.
                draftBlocked = true;
                continue;
            }
            using var reads = HoldUndoSources(db, tx, id, predecessor, settings, cancellation);
            if (reads == null) continue;
            Execute(db, tx, """
                UPDATE replay_unions SET active=0 WHERE clip_id=$id;
                UPDATE replay_unions SET active=1 WHERE clip_id=$previous;
                """, ("$id", id), ("$previous", predecessor));
            // Undo restores visibility, not NEW status.
            Execute(db, tx, """
                UPDATE new_clip_publications SET state=2 WHERE state IN (0,1)
                    AND EXISTS(SELECT 1 FROM replay_unions u WHERE u.clip_id=$id
                        AND u.result_identity=new_clip_publications.file_id
                        AND u.result_created=new_clip_publications.created_ticks
                        AND u.result_modified=new_clip_publications.modified_ticks
                        AND u.result_bytes=new_clip_publications.bytes);
                """, ("$id", id));
            cancellation.ThrowIfCancellationRequested();
            tx.Commit();
            return true;
        }
        if (draftBlocked)
            throw new LibraryConflictException("The combined clip has a saved edit. Finish or discard the edit before undoing the combination.");
        if (active.Count != 0)
            throw new LibraryConflictException("The clips or footage needed to undo these combinations are unavailable.");
        return false;
    });

    private static bool HasResultDraft(SqliteConnection db, SqliteTransaction tx, string id) =>
        Convert.ToInt64(Scalar(db, tx, """
            SELECT count(*) FROM replay_unions u JOIN clips c ON c.id=u.clip_id
            WHERE u.clip_id=$id AND u.active=1 AND c.path=u.result_path AND c.file_id=u.result_identity
                AND c.created_ticks=u.result_created AND c.modified_ticks=u.result_modified AND c.bytes=u.result_bytes
                AND EXISTS(SELECT 1 FROM edit_drafts d WHERE d.file_id=c.file_id
                    AND d.created_ticks=c.created_ticks AND d.modified_ticks=c.modified_ticks AND d.bytes=c.bytes);
            """, ("$id", id))) == 1;

    private static IDisposable? ReserveUndoVisibility(SqliteConnection db, SqliteTransaction tx, string id)
    {
        MediaSource result;
        using (var command = Command(db, tx, """
            SELECT result_path,result_created,result_modified,result_bytes,result_identity
            FROM replay_unions WHERE clip_id=$id AND active=1;
            """, ("$id", id)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            result = ReadSource(reader, 0);
        }
        try
        {
            using var handle = result.OpenVerified();
            Guid[] replayIds = SharedReplayManifest.IsManifest(result.Path)
                ? [SharedReplayManifest.Read(LibraryFiles.StablePath(handle)).Id] : [];
            return MediaOwnership.Current.TryReserveVisibility([result], replayIds);
        }
        catch (Exception ex) when (LibraryFiles.IsAccessError(ex) ||
            ex is ExportException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static IDisposable? HoldUndoSources(SqliteConnection db, SqliteTransaction tx, string id,
        string? predecessor, AppSettings settings, CancellationToken cancellation)
    {
        using var command = Command(db, tx, """
            SELECT c.path,m.created_ticks,m.modified_ticks,m.bytes,m.file_id
            FROM replay_union_members m JOIN clips c ON c.id=m.clip_id WHERE m.union_id=$id;
            """, ("$id", id));
        var originals = new List<MediaSource>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) originals.Add(ReadSource(reader, 0));
        var footage = new List<MediaSource>();
        if (originals.Count == 0) return null;
        // The visible result is about to be hidden: require it to be current,
        // unedited (no draft) and leased for the whole transaction.
        using (var current = Command(db, tx, """
            SELECT u.result_path,u.result_created,u.result_modified,u.result_bytes,u.result_identity,
                u.media_path,u.media_created,u.media_modified,u.media_bytes,u.media_identity
            FROM replay_unions u JOIN clips c ON c.id=u.clip_id JOIN roots r ON r.id=c.root_id
            WHERE u.clip_id=$id AND u.active=1 AND c.hidden=0 AND c.availability=0
                AND r.availability=0 AND c.path=u.result_path AND c.file_id=u.result_identity
                AND c.created_ticks=u.result_created AND c.modified_ticks=u.result_modified AND c.bytes=u.result_bytes
                AND NOT EXISTS(SELECT 1 FROM edit_drafts d WHERE d.file_id=c.file_id
                    AND d.created_ticks=c.created_ticks AND d.modified_ticks=c.modified_ticks AND d.bytes=c.bytes);
            """, ("$id", id)))
        using (var reader = current.ExecuteReader())
        {
            if (!reader.Read()) return null;
            footage.Add(ReadSource(reader, 0));
            footage.Add(ReadSource(reader, 5));
        }
        if (predecessor != null)
        {
            using var previous = Command(db, tx, """
                SELECT u.result_path,u.result_created,u.result_modified,u.result_bytes,u.result_identity,
                    u.media_path,u.media_created,u.media_modified,u.media_bytes,u.media_identity
                FROM replay_unions u JOIN clips c ON c.id=u.clip_id JOIN roots r ON r.id=c.root_id
                WHERE u.clip_id=$previous AND u.active=0 AND c.hidden=0 AND c.availability=0
                    AND r.availability=0 AND c.path=u.result_path AND c.file_id=u.result_identity
                    AND c.created_ticks=u.result_created AND c.modified_ticks=u.result_modified AND c.bytes=u.result_bytes;
                """, ("$previous", predecessor));
            using var reader = previous.ExecuteReader();
            if (!reader.Read()) return null;
            footage.Add(ReadSource(reader, 0));
            footage.Add(ReadSource(reader, 5));
        }
        try
        {
            using var reads = MediaSource.HoldVerifiedReads(originals, cancellation);
            foreach (var source in originals)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!SharedReplayManifest.IsManifest(source.Path)) continue;
                using var handle = source.OpenVerified();
                footage.AddRange(SharedReplayManifest.Read(LibraryFiles.StablePath(handle)).ResolveSources(source.Path, settings));
            }
            return MediaSource.HoldVerifiedReads(originals.Concat(footage).Distinct(), cancellation);
        }
        catch (Exception ex) when (LibraryFiles.IsAccessError(ex) ||
            ex is ExportException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
