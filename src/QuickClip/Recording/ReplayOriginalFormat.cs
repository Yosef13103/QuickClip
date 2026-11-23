namespace QuickClip.Recording;

/// <summary>
/// File container for freshly saved, unmodified replay footage.
/// Personal keeps its original compressed streams in Matroska so that
/// editing/export decisions do not change capture-time encoding. Upstream
/// retains its existing MP4 behavior.
/// </summary>
internal static class ReplayOriginalFormat
{
    internal static string Extension(bool personal) => personal ? ".mkv" : ".mp4";
}
