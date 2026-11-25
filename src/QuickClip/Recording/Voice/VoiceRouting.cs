// Adapted from Kairos 1.1.2 (2df7237c) src/Kairos/Engine/Voice/VoiceRouting.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Kairos's second (screenshot) phrase, its
// two-phrase pick and its too-close cross-check are deliberately not carried over:
// the only voice action here is saving a clip.

namespace QuickClip.Recording.Voice;

/// <summary>Whether the clip phrase was said and may act now.</summary>
public static class VoiceRouting
{
    /// <summary>The phrase was heard: its matching cost is under the threshold (Kairos's Pick, one phrase).</summary>
    public static bool Heard(double? score, double threshold) => score is { } s && s < threshold;

    /// <summary>The cooldown since the last clip has passed.</summary>
    public static bool Ready(DateTime last, DateTime now) => now - last >= VoiceTrigger.Cooldown;
}
