namespace QuickClip.Recording;

/// <summary>Same virtual playlist for Player, Editor, Gallery hover and Projects.</summary>
internal static class SharedReplayPlayback
{
    internal static string MpvInput(string path, string clipsRoot)
    {
        if (!SharedReplayManifest.IsManifest(path)) return path;
        var manifest = SharedReplayManifest.Read(path);
        return manifest.MpvEdl(SharedReplayManifest.LocateRoot(path, clipsRoot));
    }
}
