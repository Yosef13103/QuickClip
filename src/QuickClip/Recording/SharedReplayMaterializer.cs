using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>
/// Transient, verified flattening for legacy single-file edit/export algorithms.
/// It is used only when an operation actually needs a physical media file;
/// gallery playback and hotkey saves always use the virtual shared timeline.
/// </summary>
internal sealed class SharedReplayMaterializer(string path) : IDisposable
{
    internal string Path { get; } = path;

    internal static async Task<SharedReplayMaterializer> PrepareAsync(
        string manifest, MediaJobContext? job, CancellationToken ct)
    {
        var directory = System.IO.Path.Combine(AppProfile.TempDirectory, "shared-media");
        Directory.CreateDirectory(directory);
        string destination = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mkv");
        try
        {
            await SharedReplayExporter.ExportAsync(manifest, destination, job, ct);
            return new(destination);
        }
        catch
        {
            try { File.Delete(destination); } catch (IOException) { }
            throw;
        }
    }

    public void Dispose()
    {
        // Do not touch any source in the user's permanent shared MKV pool.
        try { File.Delete(Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
