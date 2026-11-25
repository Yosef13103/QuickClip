// Adapted from Kairos 1.1.2 (2df7237c) src/Kairos/Settings/AppSettings.cs (VoiceSensitivity,
// VoiceSettings.MaxThreshold and VoiceSettings.Threshold), GPL-2.0-or-later, used here under
// GPL-3.0. The settings properties are not carried over; this slice persists no setting.

namespace QuickClip.Recording.Voice;

public enum VoiceSensitivity { Strict, Normal, Easy }

/// <summary>How close a heard phrase must be to the recorded one to count.</summary>
public static class VoiceThresholds
{
    /// <summary>
    /// Normal talk scored 0.114 and up against a real user's phrase while their attempts scored 0.05-0.08,
    /// so no threshold goes past 0.100, keeping a margin against saving on ordinary conversation.
    /// </summary>
    public const double MaxThreshold = 0.100;

    /// <summary>
    /// Highest phrase-matching cost that still counts as the phrase. <paramref name="spread"/> is how far the
    /// user's own samples are from each other (<see cref="VoicePhrase.Spread"/>): a real voice varies
    /// more than the synthetic voices the floors came from, so the threshold grows with it.
    /// </summary>
    public static double Threshold(VoiceSensitivity s, double spread = 0)
    {
        (double floor, double factor) = s switch
        {
            VoiceSensitivity.Strict => (0.052, 1.5),
            VoiceSensitivity.Easy => (0.066, 2.1),
            _ => (0.060, 1.8),
        };
        return Math.Min(MaxThreshold, Math.Max(floor, factor * spread));
    }
}
