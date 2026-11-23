using System.Text.Json;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal sealed partial class ReplaySegmentCatalog
{
    internal sealed record PacketSource(Source Source, MediaSource Proof);

    /// <summary>Match manifest intervals to the exact selection saved by Recorder, then
    /// bind each source and its packet timing to their independently recorded file stamps.</summary>
    internal Dictionary<SharedReplayManifest, PacketSource[]> VerifyUnionSelections(
        IReadOnlyList<SharedReplayManifest> manifests, CancellationToken token)
    {
        var result = new Dictionary<SharedReplayManifest, PacketSource[]>();
        if (manifests.Count == 0) return result;
        using var db = Open();
        var sources = new Dictionary<Guid, PacketSource?>();
        foreach (var batch in manifests.Distinct().Chunk(256))
        {
            var parts = new Dictionary<Guid, List<(Guid Session, Part Part)>>();
            using (var query = Command(db, null, """
                SELECT s.id,s.session,p.source_id,p.first_us,p.last_us
                FROM selections s JOIN selection_parts p ON p.selection_id=s.id
                WHERE s.id IN (SELECT value FROM json_each($ids)) ORDER BY s.id,p.ordinal;
                """, ("$ids", JsonSerializer.Serialize(batch.Select(m => m.Id.ToString("N"))))))
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                {
                    var id = Guid.ParseExact(reader.GetString(0), "N");
                    if (!parts.TryGetValue(id, out var list)) parts.Add(id, list = []);
                    list.Add((Guid.ParseExact(reader.GetString(1), "N"), new(
                        Guid.ParseExact(reader.GetString(2), "N"), reader.GetInt64(3), reader.GetInt64(4))));
                }

            foreach (var manifest in batch)
            {
                token.ThrowIfCancellationRequested();
                if (!parts.TryGetValue(manifest.Id, out var registered) || registered.Count != manifest.Slices.Length)
                    continue;
                var matches = new List<PacketSource>(registered.Count);
                for (int i = 0; i < registered.Count; i++)
                {
                    var (session, part) = registered[i];
                    var slice = manifest.Slices[i];
                    if (session != manifest.Session || part.SourceId != slice.Source ||
                        part.FirstUs != slice.FirstUs || part.LastUs != slice.LastUs)
                        break;
                    if (!sources.TryGetValue(slice.Source, out var source))
                        sources.Add(slice.Source, source = ReadPacketSource(slice.Source));
                    if (source == null || !Matches(manifest, slice, source.Source)) break;
                    matches.Add(source);
                }
                if (matches.Count == manifest.Slices.Length) result.Add(manifest, matches.ToArray());
            }
        }
        return result;

        PacketSource? ReadPacketSource(Guid id)
        {
            using var query = Command(db, null, """
                SELECT s.session,s.first_us,s.last_us,s.first_source,s.last_source,s.width,s.height,
                    s.path,s.created_ticks,s.modified_ticks,s.bytes,s.file_identity,
                    p.path,p.created_ticks,p.modified_ticks,p.bytes,p.file_identity
                FROM sources s JOIN packet_proofs p ON p.source_id=s.id WHERE s.id=$id;
                """, ("$id", id.ToString("N")));
            using var reader = query.ExecuteReader();
            if (!reader.Read()) return null;
            var media = new MediaSource(reader.GetString(7), new(reader.GetInt64(8), reader.GetInt64(9),
                reader.GetInt64(10), reader.GetString(11)));
            var proof = new MediaSource(reader.GetString(12), new(reader.GetInt64(13), reader.GetInt64(14),
                reader.GetInt64(15), reader.GetString(16)));
            if (!ClipLibrary.IsSourcePoolPath(media.Path) ||
                !SavedRecordingFolders.Paths.Equals(proof.Path, SharedReplayStore.ProofPath(media.Path)))
                return null;
            try
            {
                media.Verify();
                proof.Verify();
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { return null; }
            return new(new(id, Guid.ParseExact(reader.GetString(0), "N"), reader.GetInt64(1),
                reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt32(5),
                reader.GetInt32(6), media), proof);
        }
    }

    private static bool Matches(SharedReplayManifest manifest, SharedReplayManifest.Slice slice, Source source)
    {
        var stamp = source.Media.Stamp;
        // Check the relative path from the actual recorded pool, independently
        // of the .qclip's current Gallery folder.
        string? root = Path.GetDirectoryName(source.Media.Path);
        while (root != null && !Path.GetFileName(root).Equals(SharedReplayManifest.PoolFolder, StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root);
        if (root == null || Path.GetDirectoryName(root) is not { } clipsRoot) return false;
        try
        {
            return source.Session == manifest.Session && source.FirstSourceId == manifest.Epoch &&
                source.LastSourceId == manifest.Epoch && source.Id == slice.Source &&
                source.FirstUs == slice.SourceFirstUs && source.LastUs == slice.SourceLastUs &&
                source.Width == slice.Width && source.Height == slice.Height &&
                stamp == new FileStamp(slice.CreatedTicks, slice.ModifiedTicks, slice.Bytes, slice.Identity) &&
                SavedRecordingFolders.Paths.Equals(source.Media.Path,
                    SharedReplayManifest.ResolveSource(clipsRoot, slice.RelativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { return false; }
    }
}
