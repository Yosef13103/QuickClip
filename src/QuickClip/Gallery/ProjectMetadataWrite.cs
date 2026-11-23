using QuickClip.Library;
using QuickClip.Recording;

namespace QuickClip.Gallery;

/// <summary>Publishes complete project JSON without ever reopening the previous file for writing.</summary>
internal static class ProjectMetadataWrite
{
    internal static void Commit(string destination, Action<Stream> serialize, Action? beforePublish = null)
    {
        SharedReplaySourceProtection.RequireMutable(destination);
        string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        // Pin the physical directory, not a mutable DOS-device alias such as a SUBST letter.
        using var parent = LibraryFiles.OpenSafeDirectory(directory);
        string fixedDirectory = LibraryFiles.StablePath(parent);
        string final = Path.Combine(fixedDirectory, Path.GetFileName(destination));
        SharedReplaySourceProtection.RequireMutable(final);

        string staged = Path.Combine(fixedDirectory, ".quickclip-project-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                serialize(stream);
                stream.Flush(flushToDisk: true);
            }

            beforePublish?.Invoke();
            // A substituted hard-link destination must never be opened or truncated in place.
            // This also rechecks a destination that changed while serialization was in progress.
            SharedReplaySourceProtection.RequireMutable(final);
            File.Move(staged, final, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged))
                try { File.Delete(staged); } catch (IOException) { /* Retain recoverable staged file. */ }
        }
    }
}
