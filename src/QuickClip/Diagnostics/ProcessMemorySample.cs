using System.Diagnostics;
using System.Globalization;
using QuickClip.Recording;

namespace QuickClip;

/// <summary>
/// One opt-in development memory reading. Current values are the settled state; the two peaks are the operating
/// system's process-lifetime maxima, so a transient spike (a save, opening the editor) stays visible after it ends.
/// GC figures come from the last collection the runtime already performed; nothing here triggers one.
/// </summary>
internal readonly record struct ProcessMemorySample(
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    long PrivateBytes,
    long PeakCommitBytes,
    long GcHeapBytesAtLastGc,
    long GcCommittedBytesAtLastGc,
    long GcFragmentedBytesAtLastGc,
    long ManagedAllocatedBytes,
    int Gen2Collections)
{
    internal static ProcessMemorySample Capture()
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        return new(process.WorkingSet64, process.PeakWorkingSet64, process.PrivateMemorySize64,
            // PeakPagefileUsage: the peak private commit charge, comparable with PrivateMemorySize64.
            process.PeakPagedMemorySize64,
            gc.HeapSizeBytes, gc.TotalCommittedBytes, gc.FragmentedBytes,
            GC.GetTotalAllocatedBytes(precise: false), GC.CollectionCount(2));
    }

    /// <summary>
    /// The development log line. With replay ring figures it keeps the established <c>replay-memory</c> keys and
    /// appends the process fields; without them (recorder off or its lock busy) it is a <c>process-memory</c> line.
    /// </summary>
    internal string ToLogLine(CaptureEngine.ReplayMemoryStats? ring)
    {
        string process = string.Create(CultureInfo.InvariantCulture,
            $"workingSetBytes={WorkingSetBytes} privateBytes={PrivateBytes} gcCommittedBytesAtLastGc={GcCommittedBytesAtLastGc} " +
            $"peakWorkingSetBytes={PeakWorkingSetBytes} peakCommitBytes={PeakCommitBytes} " +
            $"gcHeapBytesAtLastGc={GcHeapBytesAtLastGc} gcFragmentedBytesAtLastGc={GcFragmentedBytesAtLastGc} " +
            $"managedAllocatedBytes={ManagedAllocatedBytes} gen2Collections={Gen2Collections}");
        if (ring is not { } r) return "process-memory " + process;
        return string.Create(CultureInfo.InvariantCulture,
            $"replay-memory videoPayloadBytes={r.VideoPayloadBytes} audioPayloadBytes={r.AudioPayloadBytes} " +
            $"videoPackets={r.VideoPackets} audioPackets={r.AudioPackets} " +
            $"retainedSpanUs={r.RetainedSpanUs} videoSpanUs={r.VideoSpanUs} " +
            $"referencedBufferBytes={r.ReferencedBufferBytes} sideDataBytes={r.SideDataBytes} ") + process;
    }
}
