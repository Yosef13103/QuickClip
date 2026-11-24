using Microsoft.Data.Sqlite;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>
/// Durable inventory of original encoded replay sources. One saved clip can later
/// reference slices of multiple sources; this first stage records the immutable
/// media identity and capture-time bounds, never guesses packet-level overlap.
/// Deletion/replacement must fail closed until its stamps and references reconcile.
/// Independent of the versioned Gallery index and excluded from shipped assets.
/// </summary>
internal sealed partial class ReplaySegmentCatalog
{
    internal static ReplaySegmentCatalog Current { get; } = new(
        Path.Combine(AppProfile.LocalDirectory, "replay-timeline", "sources.sqlite3"));

    private readonly string _database;
    private readonly object _gate = new();

    internal ReplaySegmentCatalog(string database)
    {
        if (!Path.IsPathFullyQualified(database))
            throw new ArgumentException("Use an absolute private catalog location.", nameof(database));
        _database = Path.GetFullPath(database);
    }

    internal sealed record Source(
        Guid Id, Guid Session, long FirstUs, long LastUs,
        long FirstSourceId, long LastSourceId,
        int Width, int Height, MediaSource Media);

    // A logical clip references immutable slices of existing saved source files.
    // Creating such a selection performs no remux, re-encode or media deletion.
    internal sealed record Part(Guid SourceId, long FirstUs, long LastUs);
    internal sealed record Selection(Guid Id, Guid Session, IReadOnlyList<Part> Parts);

    /// <summary>Call only after final published file exists; does not mutate or copy media.</summary>
    internal Source? Register(ReplaySaveReceipt saved, MediaSource? proof = null, FileStamp? capturedStage = null,
        bool standard = false)
    {
        if (saved.SessionId == Guid.Empty || saved.VideoOutput == null ||
            saved.VideoOutput.Width <= 0 || saved.VideoOutput.Height <= 0 ||
            saved.FirstFrameTime.Ticks < 0 || saved.LastFrameTime < saved.FirstFrameTime ||
            (saved.LastFrameTime == saved.FirstFrameTime &&
             saved.ActualVideoDuration is not { Ticks: > 0 }))
            return null;

        var media = MediaSource.Capture(saved.Path);
        if (media.Stamp.Identity == null) return null; // Do not invent file identity.
        long first = saved.FirstFrameTime.Ticks / 10;
        double fps = saved.VideoOutput.AverageFps is double measured && double.IsFinite(measured)
            ? Math.Clamp(measured, 1, 240) : 30;
        // LastFrameTime is the final video PTS, not an exclusive end boundary.
        // Matroska container duration can include an audio tail. Keep source
        // coverage within the final video PTS plus one estimated frame.
        // This interval is never proof that packets can be concatenated.
        long videoEnd = checked(saved.LastFrameTime.Ticks / 10 +
            (long)Math.Ceiling(1_000_000d / fps));
        long last = saved.ActualVideoDuration is { Ticks: > 0 } duration
            ? Math.Min(checked(first + duration.Ticks / 10), videoEnd)
            : videoEnd;
        if (last <= first) return null;
        long selectionEnd = standard ? saved.LastFrameTime.Ticks / 10 : last;
        if (selectionEnd <= first || (standard && (saved.FirstSourceId <= 0 ||
            saved.FirstSourceId != saved.LastSourceId || media.Stamp != capturedStage ||
            proof is not { Stamp: { Identity: not null, Bytes: > 40 and <= 64_001_000 } })))
            return null;

        lock (_gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using (var existing = Command(db, tx, """
                SELECT file_identity,created_ticks,modified_ticks,bytes,first_us,last_us,id
                FROM sources WHERE path=$path;
                """, ("$path", media.Path)))
            using (var reader = existing.ExecuteReader())
            {
                if (reader.Read())
                {
                    if (reader.GetString(0) != media.Stamp.Identity ||
                        reader.GetInt64(1) != media.Stamp.Created ||
                        reader.GetInt64(2) != media.Stamp.Modified ||
                        reader.GetInt64(3) != media.Stamp.Bytes ||
                        reader.GetInt64(4) != first || reader.GetInt64(5) != last)
                        throw new InvalidDataException("Replay source was replaced; stale timeline reference rejected.");
                    return Result(Guid.ParseExact(reader.GetString(6), "N")); // Idempotent publisher callback.
                }
            }

            string sourceId = Guid.NewGuid().ToString("N");
            using var insert = Command(db, tx, """
                INSERT INTO sources(id,session,path,file_identity,created_ticks,modified_ticks,bytes,
                                    first_us,last_us,first_source,last_source,width,height)
                VALUES($id,$session,$path,$identity,$created,$modified,$bytes,
                       $first,$last,$first_source,$last_source,$width,$height);
                """, ("$id", sourceId),
                ("$session", saved.SessionId.ToString("N")), ("$path", media.Path),
                ("$identity", media.Stamp.Identity), ("$created", media.Stamp.Created),
                ("$modified", media.Stamp.Modified), ("$bytes", media.Stamp.Bytes),
                ("$first", first), ("$last", last),
                ("$first_source", saved.FirstSourceId), ("$last_source", saved.LastSourceId),
                ("$width", saved.VideoOutput.Width), ("$height", saved.VideoOutput.Height));
            insert.ExecuteNonQuery();
            if (media.Stamp == capturedStage && proof is { Stamp: { Identity: not null, Bytes: > 40 and <= 64_001_000 } })
            {
                using var bind = Command(db, tx, """
                    INSERT INTO packet_proofs(source_id,path,file_identity,created_ticks,modified_ticks,bytes)
                    VALUES($id,$path,$identity,$created,$modified,$bytes);
                    """, ("$id", sourceId), ("$path", proof.Path), ("$identity", proof.Stamp.Identity),
                    ("$created", proof.Stamp.Created), ("$modified", proof.Stamp.Modified), ("$bytes", proof.Stamp.Bytes));
                bind.ExecuteNonQuery();
            }
            // The original save is already one logical selection of this source.
            // Later editing can create a new selection that references any
            // compatible subset of existing sources without copying their bytes.
            // Standard originals are looked up by source ID and exact final PTS.
            var selectionId = standard ? sourceId : Guid.NewGuid().ToString("N");
            using var clip = Command(db, tx, """
                INSERT INTO selections(id,session) VALUES($id,$session);
                """, ("$id", selectionId),
                ("$session", saved.SessionId.ToString("N")));
            clip.ExecuteNonQuery();
            using var part = Command(db, tx, """
                INSERT INTO selection_parts(selection_id,ordinal,source_id,first_us,last_us)
                VALUES($selection,0,$source,$first,$last);
                """, ("$selection", selectionId),
                ("$source", sourceId),
                ("$first", first), ("$last", selectionEnd));
            part.ExecuteNonQuery();
            tx.Commit();
            return Result(Guid.ParseExact(sourceId, "N"));
        }

        Source Result(Guid id) => new(id, saved.SessionId, first, last, saved.FirstSourceId,
            saved.LastSourceId, saved.VideoOutput.Width, saved.VideoOutput.Height, media);
    }

    /// <summary>
    /// Potential same-session sources for overlap inspection, not permission to
    /// packet-copy or automatically delete anything. Revalidates current file IDs.
    /// </summary>
    internal Source[] Candidates(Guid session, long? fromUs = null, long? toUs = null,
        long? epoch = null)
    {
        if (session == Guid.Empty) return [];
        if (fromUs is < 0 || toUs is < 0 ||
            fromUs.HasValue && toUs.HasValue && toUs <= fromUs ||
            epoch is <= 0)
            throw new ArgumentOutOfRangeException(nameof(fromUs), "Invalid source query.");
        lock (_gate)
        {
            using var db = Open();
            return CandidatesUnlocked(db, session, fromUs, toUs, epoch);
        }
    }

    /// <summary>
    /// Manual storage maintenance only. Verify persistent file identity before
    /// considering a source for deletion. Never derive ownership from filenames
    /// or directories alone.
    /// </summary>
    internal Source[] VerifiedAll()
    {
        lock (_gate)
        {
            using var db = Open();
            using var query = Command(db, null, "SELECT DISTINCT session FROM sources;");
            using var reader = query.ExecuteReader();
            var sessions = new List<Guid>();
            while (reader.Read())
                if (Guid.TryParseExact(reader.GetString(0), "N", out var session))
                    sessions.Add(session);
            reader.Close();
            return sessions.SelectMany(session => CandidatesUnlocked(db, session)).ToArray();
        }
    }

    /// <summary>
    /// Create an immutable virtual edit referencing previously published media.
    /// This never writes video bytes, deletes originals or claims packet-level
    /// compatibility. Adjacent source slices must cover one monotonic interval
    /// without duplicate coverage or unrepresented gaps.
    /// </summary>
    internal Selection CreateSelection(Guid session, IReadOnlyList<Part> parts, Guid? selectionId = null)
    {
        if (session == Guid.Empty || parts == null || parts.Count is < 1 or > 128)
            throw new ArgumentException("A selection requires 1–128 verified source slices.", nameof(parts));
        long next = parts[0].FirstUs;
        if (next < 0) throw new ArgumentOutOfRangeException(nameof(parts));
        foreach (var p in parts)
        {
            if (p.SourceId == Guid.Empty || p.FirstUs != next || p.LastUs <= p.FirstUs)
                throw new InvalidDataException("Selection slices must be adjacent, ordered and nonduplicated.");
            next = p.LastUs;
        }
        lock (_gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            foreach (var part in parts)
            {
                using var source = Command(db, tx, """
                    SELECT path,first_us,last_us,file_identity,created_ticks,modified_ticks,bytes
                    FROM sources WHERE id=$id AND session=$session;
                    """, ("$id", part.SourceId.ToString("N")),
                    ("$session", session.ToString("N")));
                using var reader = source.ExecuteReader();
                if (!reader.Read() || part.FirstUs < reader.GetInt64(1) ||
                    part.LastUs > reader.GetInt64(2))
                    throw new InvalidDataException("The selected range does not belong to a verified source.");
                string path = reader.GetString(0);
                string identity = reader.GetString(3);
                long created = reader.GetInt64(4), modified = reader.GetInt64(5), bytes = reader.GetInt64(6);
                reader.Close();
                var actual = MediaSource.Capture(path);
                if (actual.Stamp.Identity != identity || actual.Stamp.Created != created ||
                    actual.Stamp.Modified != modified || actual.Stamp.Bytes != bytes)
                    throw new InvalidDataException("An edited or replaced source cannot be referenced.");
            }
            var id = selectionId ?? Guid.NewGuid();
            using (var insert = Command(db, tx, """
                INSERT INTO selections(id,session) VALUES($id,$session);
                """, ("$id", id.ToString("N")), ("$session", session.ToString("N"))))
                insert.ExecuteNonQuery();
            for (int i = 0; i < parts.Count; ++i)
            {
                var p = parts[i];
                using var insert = Command(db, tx, """
                    INSERT INTO selection_parts(selection_id,ordinal,source_id,first_us,last_us)
                    VALUES($selection,$ordinal,$source,$first,$last);
                    """, ("$selection", id.ToString("N")), ("$ordinal", i),
                    ("$source", p.SourceId.ToString("N")),
                    ("$first", p.FirstUs), ("$last", p.LastUs));
                insert.ExecuteNonQuery();
            }
            tx.Commit();
            return new(id, session, parts.ToArray());
        }
    }

    /// <summary>Missing or replaced sources make the virtual edit unavailable.</summary>
    internal Selection? ReadSelection(Guid id)
    {
        if (id == Guid.Empty) return null;
        lock (_gate)
        {
            using var db = Open();
            using var cmd = Command(db, null, """
                SELECT s.session,p.source_id,p.first_us,p.last_us
                FROM selections s JOIN selection_parts p ON p.selection_id=s.id
                WHERE s.id=$id ORDER BY p.ordinal;
                """, ("$id", id.ToString("N")));
            using var reader = cmd.ExecuteReader();
            Guid session = Guid.Empty;
            var parts = new List<Part>();
            while (reader.Read())
            {
                var rowSession = Guid.ParseExact(reader.GetString(0), "N");
                if (session != Guid.Empty && session != rowSession) return null;
                session = rowSession;
                parts.Add(new(Guid.ParseExact(reader.GetString(1), "N"),
                    reader.GetInt64(2), reader.GetInt64(3)));
            }
            reader.Close();
            if (session == Guid.Empty || parts.Count == 0) return null;
            // Recheck file identity on read. No cached path is proof of ownership.
            var eligible = CandidatesUnlocked(db, session).ToDictionary(source => source.Id);
            long next = parts[0].FirstUs;
            foreach (var part in parts)
            {
                if (!eligible.TryGetValue(part.SourceId, out var source) ||
                    part.FirstUs != next || part.FirstUs < source.FirstUs ||
                    part.LastUs > source.LastUs || part.LastUs <= part.FirstUs)
                    return null;
                next = part.LastUs;
            }
            return new(id, session, parts);
        }
    }

    private static Source[] CandidatesUnlocked(SqliteConnection db, Guid session,
        long? fromUs = null, long? toUs = null, long? epoch = null)
    {
        var candidates = new List<Source>();
        using var cmd = Command(db, null, """
            SELECT id,first_us,last_us,first_source,last_source,width,height,path,
                   file_identity,created_ticks,modified_ticks,bytes
            FROM sources
            WHERE session=$session
              AND ($from IS NULL OR last_us>$from)
              AND ($to IS NULL OR first_us<$to)
              AND ($epoch IS NULL OR (first_source=$epoch AND last_source=$epoch))
            ORDER BY first_us,last_us,id;
            """, ("$session", session.ToString("N")),
            ("$from", fromUs.HasValue ? fromUs.Value : DBNull.Value),
            ("$to", toUs.HasValue ? toUs.Value : DBNull.Value),
            ("$epoch", epoch.HasValue ? epoch.Value : DBNull.Value));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var actual = MediaSource.Capture(reader.GetString(7));
                if (actual.Stamp.Identity != reader.GetString(8) ||
                    actual.Stamp.Created != reader.GetInt64(9) ||
                    actual.Stamp.Modified != reader.GetInt64(10) ||
                    actual.Stamp.Bytes != reader.GetInt64(11)) continue;
                candidates.Add(new(Guid.ParseExact(reader.GetString(0), "N"), session,
                    reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                    reader.GetInt64(4), reader.GetInt32(5), reader.GetInt32(6), actual));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                ExportException or InvalidDataException or ArgumentException) { }
        }
        return candidates.ToArray();
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_database)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _database, Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5, Pooling = false, ForeignKeys = true,
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS sources(
              id TEXT PRIMARY KEY, session TEXT NOT NULL, path TEXT COLLATE NOCASE NOT NULL UNIQUE,
              file_identity TEXT NOT NULL, created_ticks INTEGER NOT NULL,
              modified_ticks INTEGER NOT NULL, bytes INTEGER NOT NULL,
              first_us INTEGER NOT NULL, last_us INTEGER NOT NULL,
              first_source INTEGER NOT NULL, last_source INTEGER NOT NULL,
              width INTEGER NOT NULL, height INTEGER NOT NULL,
              CHECK(first_us>=0 AND last_us>first_us),
              CHECK(width>0 AND height>0)
            );
            CREATE INDEX IF NOT EXISTS sources_session_time ON sources(session,first_us,last_us);
            CREATE TABLE IF NOT EXISTS selections(
              id TEXT PRIMARY KEY,session TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS selection_parts(
              selection_id TEXT NOT NULL REFERENCES selections(id) ON DELETE CASCADE,
              ordinal INTEGER NOT NULL,
              source_id TEXT NOT NULL REFERENCES sources(id),
              first_us INTEGER NOT NULL, last_us INTEGER NOT NULL,
              CHECK(first_us>=0 AND last_us>first_us),
              PRIMARY KEY(selection_id,ordinal)
            );
            CREATE INDEX IF NOT EXISTS selection_parts_source ON selection_parts(source_id);
            CREATE TABLE IF NOT EXISTS packet_proofs(
              source_id TEXT PRIMARY KEY REFERENCES sources(id),
              path TEXT NOT NULL, file_identity TEXT NOT NULL, created_ticks INTEGER NOT NULL,
              modified_ticks INTEGER NOT NULL, bytes INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx,
        string sql, params (string Key, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value);
        return cmd;
    }
}
