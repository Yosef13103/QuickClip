
using System.Windows;
using System.Windows.Controls;

namespace QuickClip.Views;

public partial class SettingsView
{
    private const string OverlapLimitInstructions = "Longer or incompatible clips stay separate.";
    private static readonly int[] CombinedLengthChoices = [60, 120, 300, 600, 900, 1200, 1800, 3600];

    private void RefreshCombinedLengthChoices(int current)
    {
        OverlapLimitBox.ItemsSource = CombinedLengthChoices.Append(current).Distinct().Order()
            .Select(seconds => new Choice($"{seconds / 60d:0.##} {(seconds == 60 ? "minute" : "minutes")}", seconds)).ToArray();
        Select(OverlapLimitBox, current);
    }

    private void RefreshReplayOverlapSettings(AppSettings settings)
    {
        RefreshCombinedLengthChoices(settings.MaximumCombinedReplaySeconds);
        OverlapLimitHint.Text = OverlapLimitInstructions;
    }

    private void OverlapLimit_Apply(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded || !AppProfile.IsPersonal || _guideActive) return;
        if (OverlapLimitBox.SelectedItem is not Choice { Value: int seconds } ||
            seconds is < AppSettings.MinimumCombinedReplaySeconds or > AppSettings.MaximumCombinedReplaySecondsLimit)
        {
            OverlapLimitHint.Text = $"Clip length limit was not saved. {OverlapLimitInstructions}";
            return;
        }

        var settings = AppSettings.Current;
        int previous = settings.MaximumCombinedReplaySeconds;
        settings.MaximumCombinedReplaySeconds = seconds;
        if (seconds == previous || settings.TrySave())
        {
            RefreshCombinedLengthChoices(seconds);
            OverlapLimitHint.Text = $"Clip length limit saved. {OverlapLimitInstructions}";
            return;
        }

        settings.MaximumCombinedReplaySeconds = previous;
        OverlapLimitHint.Text = "Could not save the clip length limit. Try again.";
    }
}
