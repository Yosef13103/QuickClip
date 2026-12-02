using System.Runtime.InteropServices;

namespace QuickClip.Recording;

internal static partial class CaptureEngine
{
    /// <summary>Whether the running recording captures a selected microphone the voice listener could hear.</summary>
    internal static bool VoiceTapAvailable() => Volatile.Read(ref _initialized) && qc_voice_tap_available() != 0;

    /// <summary>
    /// Opens the mono copy of the selected microphone stem the running recording already captures, or 0 when there is no
    /// recording or it has no microphone. Opens no device.
    /// </summary>
    internal static long OpenVoiceTap() => Volatile.Read(ref _initialized) ? qc_voice_tap_open() : 0;

    internal static void CloseVoiceTap(long token)
    {
        if (token != 0 && Volatile.Read(ref _initialized)) qc_voice_tap_close(token);
    }

    /// <summary>48 kHz mono samples moved into <paramref name="buffer"/>; 0 when none are ready, -1 when the token no longer works.</summary>
    internal static int ReadVoiceTap(long token, float[] buffer, out long dropped)
    {
        dropped = 0;
        if (token == 0 || buffer.Length == 0 || !Volatile.Read(ref _initialized)) return -1;
        return qc_voice_tap_read(token, buffer, buffer.Length, out dropped);
    }

    [DllImport(Dll)] private static extern int qc_voice_tap_available();
    [DllImport(Dll)] private static extern long qc_voice_tap_open();
    [DllImport(Dll)] private static extern void qc_voice_tap_close(long token);
    [DllImport(Dll)] private static extern int qc_voice_tap_read(long token, [Out] float[] samples, int capacity, out long dropped);
}
