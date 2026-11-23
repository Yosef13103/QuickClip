using QuickClip.Library;
using QuickClip.Recording;

namespace QuickClip.Gallery;

/// <summary>Publishes complete project JSON without reopening the previous file for writing.</summary>
internal static class ProjectMetadataWrite
{
    internal static void Commit(string destination, Action<Stream> serialize,
        Action? beforePublish, string expectedDirectory, string expectedIdentity)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        // Prevent a mapped drive from silently retargeting an already loaded project.
        using var parent = LibraryFiles.OpenSafeDirectory(directory);
        string fixedDirectory = LibraryFiles.StablePath(parent);
        if (!string.Equals(fixedDirectory.TrimEnd('\\'), expectedDirectory.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase) ||
            LibraryFiles.ReadStamp(parent).Identity != expectedIdentity)
            throw new IOException("The project folder identity changed since it was opened.");

        string final = Path.Combine(fixedDirectory, Path.GetFileName(destination));
        SharedReplaySourceProtection.RequireMutable(final);
        string staged = Path.Combine(fixedDirectory, ".quickclip-project-" + Guid.NewGuid().ToString("N") + ".tmp");
        FileStamp? owned = null;
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                // Record ownership immediately so serialization failures can clean up
                // their own staging entry, but not an unrelated preexisting one.
                owned = LibraryFiles.ReadStamp(stream.SafeFileHandle);
                serialize(stream);
                stream.Flush(flushToDisk: true);
                owned = LibraryFiles.ReadStamp(stream.SafeFileHandle);
            }

            beforePublish?.Invoke();
            // Only publish the specific staging file written by this invocation.
            if (!StillOwned(staged, owned.Value))
                throw new IOException("The project staging file changed during publication.");
            SharedReplaySourceProtection.RequireMutable(final);
            File.Move(staged, final, overwrite: true);
        }
        finally
        {
            // Never delete a substitute staging entry that this call did not create.
            if (owned is { } stamp && StillOwned(staged, stamp))
                try { File.Delete(staged); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Preserve recoverable staging without hiding the original failure.
                }
        }
    }

    private static bool StillOwned(string path, FileStamp expected)
    {
        try
        {
            using var handle = LibraryFiles.OpenMedia(path);
            return LibraryFiles.ReadStamp(handle).SameOccupant(expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
