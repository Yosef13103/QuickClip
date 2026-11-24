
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

    private void SetUpReplayOverlapChoices()
    {
        OverlapModeCombo.ItemsSource = new Choice[]
        {
            new("Separate clips", ReplayOverlapMode.Separate),
            new("Extend previous", ReplayOverlapMode.ExtendPrevious),
            new("Combine on session end", ReplayOverlapMode.CombineAfterRecording),
        };
    }

    private void RefreshReplayOverlapSettings(AppSettings settings)
    {
        Select(OverlapModeCombo, settings.OverlapMode);
        ShowOverlapModeHint(settings.OverlapMode);
        RefreshCombinedLengthChoices(settings.MaximumCombinedReplaySeconds);
        OverlapLimitHint.Text = OverlapLimitInstructions;
    }

    private void ShowOverlapModeHint(ReplayOverlapMode mode) => OverlapModeHint.Text = mode switch
    {
        ReplayOverlapMode.ExtendPrevious => "A new save can extend the previous clip when both contain some of the same footage.",
        ReplayOverlapMode.CombineAfterRecording => "Clips that share footage can be joined when the recording session ends.",
        _ => "Each press of Save Clip creates a separate clip, even when clips contain some of the same footage.",
    };

    private void OverlapMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded || !AppProfile.IsPersonal || _guideActive ||
            OverlapModeCombo.SelectedItem is not Choice { Value: ReplayOverlapMode mode }) return;

        var settings = AppSettings.Current;
        var previous = settings.OverlapMode;
        if (mode == previous) return;

        settings.OverlapMode = mode;
        if (settings.TrySave())
        {
            Recording.ReplayAutoConsolidation.Current.Reset();
            ShowOverlapModeHint(mode);
            return;
        }

        settings.OverlapMode = previous;
        Select(OverlapModeCombo, previous);
        ModalDialog.Show(Window.GetWindow(this), "Could not save your overlapping clips preference.", "Recording");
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
            if (seconds != previous) Recording.ReplayAutoConsolidation.Current.Reset();
            RefreshCombinedLengthChoices(seconds);
            OverlapLimitHint.Text = $"Clip length limit saved. {OverlapLimitInstructions}";
            return;
        }

        settings.MaximumCombinedReplaySeconds = previous;
        OverlapLimitHint.Text = "Could not save the clip length limit. Try again.";
    }
}
