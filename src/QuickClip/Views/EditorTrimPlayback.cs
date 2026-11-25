namespace QuickClip.Views;

/// <summary>One-shot stop at a selected Out point. Explicit navigation or a new range
/// starts a new pass; resuming after the stop must not immediately stop again.</summary>
internal sealed class EditorTrimPlayback
{
    private bool _armed;
    internal bool PausedAtOut { get; private set; }

    internal void Reset(double position, double end)
    {
        _armed = position < end;
        PausedAtOut = false;
    }

    internal bool ShouldPause(double position, double end, double duration,
        bool playing, bool looping, bool seeking) =>
        _armed && playing && !looping && !seeking && end < duration && position >= end;

    internal void MarkPaused()
    {
        _armed = false;
        PausedAtOut = true;
    }
}
