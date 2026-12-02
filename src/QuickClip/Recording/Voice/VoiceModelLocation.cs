namespace QuickClip.Recording.Voice;

/// <summary>Whether a folder holds the three pinned voice models.</summary>
public enum VoiceModelState
{
    Ready,
    /// <summary>A model file (or the folder) is not there. Default builds bundle none.</summary>
    Missing,
    /// <summary>A model file has the wrong size or SHA-256.</summary>
    Tampered,
    /// <summary>A model file exists but could not be read.</summary>
    Unreadable,
}

/// <param name="Problem">Null when <see cref="VoiceModelState.Ready"/>; otherwise <see cref="SpeechModels.Verify"/>'s reason.</param>
public sealed record VoiceModelCheck(VoiceModelState State, string Directory, string? Problem);

/// <summary>
/// Where a build keeps the pinned voice models (<c>models\voice\</c> next to the app, filled only by a local
/// build with <c>-p:QuickClipVoiceModelsDir</c>), and whether they are usable. Checking reads and hashes the
/// files but never creates an ONNX Runtime session; <see cref="SpeechModels"/> verifies the bytes again when it loads.
/// Nothing calls this on startup.
/// </summary>
public static class VoiceModelLocation
{
    public const string RelativeDirectory = @"models\voice";

    public static string Bundled => Path.Combine(AppContext.BaseDirectory, RelativeDirectory);

    public static VoiceModelCheck CheckBundled() => Check(Bundled);

    public static VoiceModelCheck Check(string directory)
    {
        string? problem = SpeechModels.Verify(directory);
        var state = problem switch
        {
            null => VoiceModelState.Ready,
            _ when problem.StartsWith("model-missing ", StringComparison.Ordinal) => VoiceModelState.Missing,
            _ when problem.StartsWith("model-unreadable ", StringComparison.Ordinal) => VoiceModelState.Unreadable,
            _ => VoiceModelState.Tampered,
        };
        return new VoiceModelCheck(state, directory, problem);
    }
}
