using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal static class StandardReplayPublication
{
    internal static string Publish(ReplaySaveReceipt staged, string directory, string stem,
        Func<bool> authorized, object gate, ReplaySegmentCatalog catalog)
    {
        string stagedProof = SharedReplayStore.ProofPath(staged.Path);
        MediaSource? proof = null;
        FileStamp? mediaStamp = null;
        try
        {
            try
            {
                proof = MediaSource.Capture(stagedProof);
                mediaStamp = MediaSource.Capture(staged.Path).Stamp;
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException)
            {
                // Packet evidence is optional for an independent original.
            }

            using (var file = new FileStream(staged.Path, FileMode.Open, FileAccess.Write, FileShare.None))
                file.Flush(flushToDisk: true);
            string path = ClipNaming.Publish(staged.Path, directory, stem, ".mkv", authorized, gate);
            if (proof is not { Stamp: { Identity: not null, Bytes: > 40 and <= 64_001_000 } } ||
                mediaStamp is not { Identity: not null })
                return path;

            try
            {
                string finalProof = SharedReplayStore.ProofPath(path);
                File.Move(stagedProof, finalProof);
                var publishedProof = MediaSource.Capture(finalProof);
                if (publishedProof.Stamp == proof.Stamp)
                    catalog.Register(staged with { Path = path }, publishedProof, mediaStamp, standard: true);
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException or
                Microsoft.Data.Sqlite.SqliteException or InvalidDataException or ArgumentException)
            {
                Log.Essential(DiagnosticCategory.Library, "Replay saved without overlap registration", ex);
            }
            return path;
        }
        finally
        {
            try { File.Delete(stagedProof); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
