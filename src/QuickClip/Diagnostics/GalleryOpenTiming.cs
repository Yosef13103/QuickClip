using System.Diagnostics;

namespace QuickClip;

internal enum GalleryOpenStage
{
    Click,
    PlayerCreated,
    PlayerReady,
    Lookup,
    Probe,
    Metadata,
    Drafts,
    LoadRequested,
    FirstFrame,
    Ready,
    Presented,
    Cancelled,
    Failed,
}

/// <summary>Opt-in elapsed times only, with a process-local request number.</summary>
internal sealed class GalleryOpenTiming
{
    private static long _nextId;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly long _id = Interlocked.Increment(ref _nextId);

    internal void Mark(GalleryOpenStage stage) => Log.OperationEvent(DiagnosticCategory.Editor,
        FormattableString.Invariant($"Gallery open id={_id} stage={stage} elapsed_ms={Stopwatch.GetElapsedTime(_started).TotalMilliseconds:F3}"));
}
