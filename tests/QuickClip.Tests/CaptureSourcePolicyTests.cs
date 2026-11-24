using QuickClip.Recording;
using Backend = QuickClip.Recording.CaptureEngine.MonitorBackend;

namespace QuickClip.Tests;

public sealed class CaptureSourcePolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Windows10_keeps_saved_isolation_blocked_until_an_allowed_physical_display_is_confirmed(bool fallback)
    {
        var saved = fallback ? AutomaticGameCaptureSource.AllowDisplayFallback : AutomaticGameCaptureSource.GameWindowOnly;
        var settings = new AppSettings { AutomaticGameCaptureSource = saved, AllowRecordingDisplaysByDefault = true };
        Assert.False(CaptureSourcePolicy.AllowsGameDisplay(settings, "A", windowOptionsAvailable: false));
        Assert.True(CaptureSourcePolicy.AllowsGameDisplay(settings, "A", windowOptionsAvailable: true));
        settings.Windows10GameDisplayIdentity = "A";
        Assert.True(CaptureSourcePolicy.AllowsGameDisplay(settings, "a", windowOptionsAvailable: false));
        Assert.False(CaptureSourcePolicy.AllowsGameDisplay(settings, "B", windowOptionsAvailable: false));
        Assert.True(CaptureSourcePolicy.AllowsGameDisplay(settings, "B", windowOptionsAvailable: true));
        settings.ExcludedGameDisplays = ["A"];
        Assert.False(CaptureSourcePolicy.AllowsGameDisplay(settings, "A", windowOptionsAvailable: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Game_window_only_starts_fixed_hwnd_wgc_and_never_falls_back(bool available)
    {
        var result = CaptureSourcePolicy.StartGame(AutomaticGameCaptureSource.GameWindowOnly, () => null, backend =>
        {
            Assert.Equal(Backend.GameWindowGraphics, backend);
            return available ? default : new("WGC unavailable", WindowUnavailable: true);
        });
        Assert.Equal(available ? null : "WGC unavailable", result.Error);
        Assert.Null(result.FallbackReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Automatic_preserves_granted_display_duplication(bool authorized)
    {
        var settings = new AppSettings { AllowRecordingDisplaysByDefault = false, AllowedRecordingDisplays = authorized ? ["fixture"] : [] };
        int starts = 0;
        var result = CaptureSourcePolicy.StartGame(AutomaticGameCaptureSource.Automatic,
            () => CaptureSourcePolicy.AllowsRecordingDisplay(settings, "fixture") ? null : "Permission denied", backend =>
            {
                starts++;
                Assert.Equal(Backend.MonitorOnlyDuplication, backend);
                return default;
            });
        Assert.Equal(authorized ? null : "Permission denied", result.Error);
        Assert.Equal(authorized ? 1 : 0, starts);
    }

    [Theory]
    [InlineData("Window closed")]
    [InlineData("Window minimized")]
    [InlineData("Window occluded")]
    [InlineData("Window identity changed")]
    [InlineData("Encoder failed")]
    [InlineData("Video conversion failed")]
    [InlineData("Graph configuration failed")]
    [InlineData("Sink failed")]
    [InlineData("Access denied")]
    public void Fallback_choice_does_not_widen_scope_on_source_loss_or_encoder_failure(string error)
    {
        var result = CaptureSourcePolicy.StartGame(AutomaticGameCaptureSource.AllowDisplayFallback, () => null, backend =>
        {
            Assert.Equal(Backend.GameWindowGraphics, backend);
            return new(error);
        });
        Assert.Equal(error, result.Error);
        Assert.Null(result.FallbackReason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Explicit_fallback_requires_a_fresh_grant_and_reports_why(bool grantRetained, bool displayFails)
    {
        var settings = new AppSettings { AllowRecordingDisplaysByDefault = false, AllowedRecordingDisplays = ["fixture"] };
        var starts = new List<Backend>();
        var result = CaptureSourcePolicy.StartGame(AutomaticGameCaptureSource.AllowDisplayFallback,
            () => CaptureSourcePolicy.AllowsRecordingDisplay(settings, "fixture") ? null : "Permission denied", backend =>
            {
                starts.Add(backend);
                if (backend == Backend.GameDisplayFallback) return displayFails ? new("DDA failed") : default;
                if (!grantRetained) CaptureSourcePolicy.SetDisplayPermission(settings, "fixture", false);
                return new("WGC unavailable", WindowUnavailable: true);
            });
        Assert.Equal(grantRetained ? [Backend.GameWindowGraphics, Backend.GameDisplayFallback] : new[] { Backend.GameWindowGraphics }, starts);
        Assert.Equal(!grantRetained ? "Permission denied" : displayFails ? "WGC unavailable Display fallback failed. DDA failed" : null, result.Error);
        Assert.Equal(grantRetained && !displayFails ? "WGC unavailable" : null, result.FallbackReason);
    }

    [Fact]
    public void Saved_scope_defaults_to_auto_and_does_not_grant_display_permission()
    {
        Assert.Equal(AutomaticGameCaptureSource.Automatic, AppSettings.Parse("{}").AutomaticGameCaptureSource);
        var settings = new AppSettings { AutomaticGameCaptureSource = AutomaticGameCaptureSource.AllowDisplayFallback, AllowRecordingDisplaysByDefault = false };
        var restored = AppSettings.Parse(settings.ToJson());
        Assert.Equal(settings.AutomaticGameCaptureSource, restored.AutomaticGameCaptureSource);
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(restored, "fixture"));
    }

    [Fact]
    public void Successful_wgc_stays_window_scoped_even_with_fallback_enabled()
    {
        var result = CaptureSourcePolicy.StartGame(AutomaticGameCaptureSource.AllowDisplayFallback, () => null, backend =>
        {
            Assert.Equal(Backend.GameWindowGraphics, backend);
            return default;
        });
        Assert.Equal(default, result);
    }

    [Fact]
    public void Losing_an_explicit_display_does_not_select_another_display()
    {
        var primary = new MonitorInfo("DISPLAY1", "Main", 0, 0, 3440, 1440);
        var secondary = new MonitorInfo("DISPLAY2", "Secondary", 3440, 0, 1920, 1080);
        Assert.Same(secondary, CaptureSourcePolicy.SelectMonitor([primary, secondary], "display2", requireSelected: true));
        Assert.Null(CaptureSourcePolicy.SelectMonitor([primary], "display2", requireSelected: true));
        Assert.Same(primary, CaptureSourcePolicy.SelectMonitor([primary], "", requireSelected: true));
    }

    [Fact]
    public void Receipt_distinguishes_graph_epochs_independently_of_verified_desktop_source()
    {
        var receipt = new ReplaySaveReceipt("fixture.mp4", "Desktop", Guid.NewGuid(), 15, TimeSpan.FromSeconds(12),
            TimeSpan.FromSeconds(12), TimeSpan.Zero, TimeSpan.FromSeconds(12), 1, 3, null, [])
        {
            DesktopSource = new("DISPLAY2", ReplayCaptureBackend.DesktopDuplication),
        };
        Assert.True(receipt.SpansCaptureEpochs);
        Assert.Equal("DISPLAY2", receipt.DesktopSource.DisplayDevice);
        Assert.True((receipt with { DesktopSource = null }).SpansCaptureEpochs);
        Assert.False((receipt with { FirstSourceId = 3 }).SpansCaptureEpochs);
        Assert.Equal("Game window (Windows Graphics Capture)",
            (receipt with { DesktopSource = null, GameWindowSource = true, FirstSourceId = 3 }).SourceDescription);
    }
    [Fact]
    public void Display_exclusions_restrict_an_existing_grant_without_creating_one()
    {
        var settings = new AppSettings { AllowRecordingDisplaysByDefault = false, ExcludedGameDisplays = ["blocked"] };
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(settings, "other"));
        CaptureSourcePolicy.SetDisplayPermission(settings, "other", true);
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(settings, "other"));
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(settings, "BLOCKED"));
        var restored = AppSettings.Parse(settings.ToJson());
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(restored, "blocked"));
    }

    [Fact]
    public void Library_catalog_defaults_on_for_new_personal_profiles_but_respects_opt_out()
    {
        Assert.Equal(AppProfile.IsPersonal, new AppSettings().EnableLibraryIndex);
        Assert.False(AppSettings.Parse("{\"EnableLibraryIndex\":false}").EnableLibraryIndex);
    }

    [Fact]
    public void Allowing_and_revoking_one_display_leaves_other_displays_unchanged()
    {
        var s = new AppSettings { RecordingEnabled = false, AllowRecordingDisplaysByDefault = false, AllowedRecordingDisplays = ["other"], ExcludedGameDisplays = ["blocked"] };
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(s, "BLOCKED"));
        CaptureSourcePolicy.SetDisplayPermission(s, "BLOCKED", true);
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(s, "blocked"));
        Assert.False(s.RecordingEnabled);
        CaptureSourcePolicy.SetDisplayPermission(s, "Blocked", false);
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(s, "other"));
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(s, "blocked"));
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(s, "new"));
    }
    [Fact]
    public void Default_on_displays_persist_explicit_denials_and_keep_master_independent()
    {
        var settings = new AppSettings { AllowRecordingDisplaysByDefault = true, RecordingEnabled = false };
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(settings, "one"));
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(settings, "two"));
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(settings, ""));
        CaptureSourcePolicy.SetDisplayPermission(settings, "one", false);
        var restored = AppSettings.Parse(settings.ToJson());
        Assert.False(restored.RecordingEnabled);
        Assert.False(CaptureSourcePolicy.AllowsRecordingDisplay(restored, "ONE"));
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(restored, "two"));
        CaptureSourcePolicy.SetDisplayPermission(restored, "one", true);
        Assert.True(CaptureSourcePolicy.AllowsRecordingDisplay(restored, "one"));
    }
}
