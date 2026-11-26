using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal static class StandardReplayPublication
{
    internal static string Publish(ReplaySaveReceipt staged, string directory, string stem,
        Func<bool> authorized, object gate, ReplaySegmentCatalog catalog, bool trackNew = false)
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
            var newStamp = trackNew ? PersonalLibrary.CaptureNewPublicationStamp(staged.Path) : null;
            string path = ClipNaming.Publish(staged.Path, directory, stem, ".mkv", authorized, gate);
            if (trackNew) PersonalLibrary.TryRecordPublished(path, newStamp);
            if (proof is not { Stamp: { Identity: not null, Bytes: > 40 and <= 64_001_000 } } ||
                mediaStamp is not { Identity: not null })
                return path;

            string finalProof = SharedReplayStore.ProofPath(path);
            bool registered = false;
            bool movedProof = false;
            try
            {
                File.Move(stagedProof, finalProof);
                movedProof = true;
                var publishedProof = MediaSource.Capture(finalProof);
                var publishedMedia = MediaSource.Capture(path);
                if (proof.Stamp.MatchesPublishedRename(publishedProof.Stamp) &&
                    mediaStamp.Value.MatchesPublishedRename(publishedMedia.Stamp))
                    registered = catalog.Register(staged with { Path = path }, publishedProof, publishedMedia.Stamp, standard: true) != null;
            }
            catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException or
                Microsoft.Data.Sqlite.SqliteException or InvalidDataException or ArgumentException)
            {
                Log.Essential(DiagnosticCategory.Library, "Replay saved without overlap registration", ex);
            }
            if (movedProof && !registered)
            {
                // Unregistered proof is never read; remove only the sidecar, keep the media.
                try
                {
                    if (MediaSource.Capture(finalProof).Stamp == proof.Stamp)
                        File.Delete(finalProof);
                }
                catch (Exception ex) when (LibraryFiles.IsAccessError(ex) || ex is ExportException) { }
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
