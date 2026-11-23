using QuickClip.Mpv;

namespace QuickClip.Recording;

/// <summary>Transfers verified source reads to the native playback session.</summary>
internal static class SharedReplayPlayback
{
    internal static long Load(MpvPlayer player, string path, AppSettings settings, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!SharedReplayManifest.IsManifest(path)) return player.LoadPlayback(path, null, token);
        var opened = SharedReplayManifest.Read(path).OpenMpvEdl(path, settings, token);
        return player.LoadPlayback(opened.Input, opened.Sources, token);
    }
}
