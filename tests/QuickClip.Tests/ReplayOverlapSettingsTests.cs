namespace QuickClip.Tests;

public sealed class ReplayOverlapSettingsTests
{
    [Fact]
    public void New_and_legacy_profiles_default_to_separate_clips_and_ten_minutes()
    {
        var fresh = new AppSettings();
        var legacy = AppSettings.Parse("""{"MinimizeToTray":false,"BufferSeconds":90,"RecordingEnabled":false}""");

        Assert.Equal(ReplayOverlapMode.Separate, fresh.OverlapMode);
        Assert.Equal(600, fresh.MaximumCombinedReplaySeconds);
        Assert.Equal(ReplayOverlapMode.Separate, legacy.OverlapMode);
        Assert.Equal(600, legacy.MaximumCombinedReplaySeconds);
        Assert.False(legacy.StartInTray);
        Assert.Equal(90, legacy.BufferSeconds);
        Assert.False(legacy.RecordingEnabled);
    }

    [Theory]
    [InlineData("Separate")]
    [InlineData("ExtendPrevious")]
    [InlineData("CombineAfterRecording")]
    public void Replay_policy_round_trips_with_stable_names_and_exact_seconds(string name)
    {
        var settings = AppSettings.Parse($$"""{"OverlapMode":"{{name}}","MaximumCombinedReplaySeconds":137}""");
        string json = settings.ToJson();
        var reloaded = AppSettings.Parse(json);

        Assert.Contains($"\"OverlapMode\": \"{name}\"", json);
        Assert.Equal(name, reloaded.OverlapMode.ToString());
        Assert.Equal(137, reloaded.MaximumCombinedReplaySeconds);
    }

    [Theory]
    [InlineData(29, 30)]
    [InlineData(30, 30)]
    [InlineData(3600, 3600)]
    [InlineData(3601, 3600)]
    public void Combined_clip_limit_is_bounded_on_assignment_and_load(int seconds, int expected)
    {
        var assigned = new AppSettings { MaximumCombinedReplaySeconds = seconds };
        var loaded = AppSettings.Parse($$"""{"MaximumCombinedReplaySeconds":{{seconds}}}""");

        Assert.Equal(expected, assigned.MaximumCombinedReplaySeconds);
        Assert.Equal(expected, loaded.MaximumCombinedReplaySeconds);
    }

    [Theory]
    [InlineData("\"FutureMode\"")]
    [InlineData("999")]
    public void Unknown_policy_falls_back_to_separate_without_discarding_other_settings(string token)
    {
        var settings = AppSettings.Parse($$"""{"OverlapMode":{{token}},"BufferSeconds":90,"MaximumCombinedReplaySeconds":137}""");

        Assert.Equal(ReplayOverlapMode.Separate, settings.OverlapMode);
        Assert.Equal(90, settings.BufferSeconds);
        Assert.Equal(137, settings.MaximumCombinedReplaySeconds);
    }
}
