using QuickClip.Recording;
using QuickClip.Recording.Companion;

namespace QuickClip.Tests;

public sealed class DiscordDisplayAuthorizationTests
{
    [Fact]
    public void Every_window_requires_a_physical_grant_and_a_move_rebinds_only_to_a_permitted_display()
    {
        var main = new WindowOwner((IntPtr)1, 1, 1, 1);
        var popout = new WindowOwner((IntPtr)2, 1, 1, 1);
        var first = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY1", (IntPtr)1);
        var second = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY2", (IntPtr)2);
        MonitorInfo[] displays = [new(first.Device, "", 0, 0, 1920, 1080) { CaptureIdentity = "physical-1" },
            new(second.Device, "", 1920, 0, 1920, 1080) { CaptureIdentity = "physical-2" }];
        var settings = new AppSettings { AllowRecordingDisplaysByDefault = false, AllowedRecordingDisplays = [] };
        bool Permits(string identity) => CaptureSourcePolicy.AllowsRecordingDisplay(settings, identity);
        var authorization = new DiscordDisplayAuthorization();
        var group = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [main, popout], main);
        var popoutDisplay = second;
        DiscordDisplayAuthorization.WindowDisplay? Locate(WindowOwner owner) => owner == main ? first : popoutDisplay;

        Assert.False(authorization.TryBind(group, displays, Locate, Permits));
        settings.AllowedRecordingDisplays = ["physical-1"];
        Assert.False(authorization.TryBind(group, displays, Locate, Permits));
        settings.AllowedRecordingDisplays = ["physical-1", "physical-2"];
        Assert.True(authorization.TryBind(group, displays, Locate, Permits));
        Assert.True(authorization.MaySave(group, displays, Locate, Permits));

        // Moving between permitted displays keeps the exact identity and rebinds it.
        popoutDisplay = first;
        Assert.True(authorization.RetainsWindows(displays, _ => true, Locate, Permits));
        Assert.True(authorization.MaySave(group, displays, Locate, Permits));
        Assert.True(authorization.TryBind(group, displays, Locate, Permits));
        Assert.Equal(first.Monitor, authorization.Monitor(popout));
        popoutDisplay = second;
        Assert.True(authorization.TryBind(group, displays, Locate, Permits));
        Assert.Equal(second.Monitor, authorization.Monitor(popout));

        // A move onto a display without its own grant never extends the session.
        settings.AllowedRecordingDisplays = ["physical-1"];
        Assert.False(authorization.RetainsDisplays(Permits));
        Assert.False(authorization.MaySave(group, displays, Locate, Permits));
        Assert.False(authorization.TryBind(group, displays, Locate, Permits));
        settings.AllowedRecordingDisplays = ["physical-1", "physical-2"];
        settings.ExcludedGameDisplays = ["physical-2"];
        Assert.False(authorization.MaySave(group, displays, Locate, Permits));
    }

    [Fact]
    public void A_window_moving_onto_an_unpermitted_or_unknown_display_is_not_retained()
    {
        var owner = new WindowOwner((IntPtr)1, 1, 1, 1);
        var first = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY1", (IntPtr)1);
        var denied = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY2", (IntPtr)2);
        var unknown = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY9", (IntPtr)9);
        MonitorInfo[] displays = [new(first.Device, "", 0, 0, 1920, 1080) { CaptureIdentity = "physical-1" },
            new(denied.Device, "", 1920, 0, 1920, 1080) { CaptureIdentity = "physical-2" }];
        bool Permits(string identity) => identity == "physical-1";
        var group = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [owner], owner);
        var authorization = new DiscordDisplayAuthorization();
        var current = first;
        DiscordDisplayAuthorization.WindowDisplay? Locate(WindowOwner _) => current;
        Assert.True(authorization.TryBind(group, displays, Locate, Permits));

        foreach (var target in new[] { denied, unknown, first with { Monitor = IntPtr.Zero } })
        {
            current = target;
            Assert.False(authorization.RetainsWindows(displays, _ => true, Locate, Permits));
            Assert.False(authorization.MaySave(group, displays, Locate, Permits));
            Assert.False(authorization.TryBind(group, displays, Locate, Permits));
            // The failed rebind keeps the previous binding; it never adopts the new display.
            Assert.Equal(first.Monitor, authorization.Monitor(owner));
        }
        current = first;
        Assert.True(authorization.MaySave(group, displays, Locate, Permits));
        // A window that was never bound cannot be saved even on a permitted display.
        var stranger = new WindowOwner((IntPtr)2, 1, 1, 1);
        Assert.False(authorization.MaySave(new DiscordGroupDecision(DiscordGroupStatus.Eligible, [stranger], stranger),
            displays, Locate, Permits));
    }

    [Fact]
    public void Closed_or_minimized_windows_cannot_create_or_extend_a_display_grant()
    {
        var authorization = new DiscordDisplayAuthorization();
        var display = new MonitorInfo("DISPLAY1", "", 0, 0, 1920, 1080) { CaptureIdentity = "physical-1" };
        var owner = new WindowOwner((IntPtr)1, 1, 1, 1);
        var window = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [owner], owner);
        var placeholder = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [], PlaceholderOnly: true);
        DiscordDisplayAuthorization.WindowDisplay? Locate(WindowOwner _) => new(display.DeviceName, (IntPtr)1);
        Assert.False(authorization.TryBind(placeholder, [display], Locate, _ => true));
        Assert.True(authorization.TryBind(window, [display], Locate, _ => true));
        Assert.True(authorization.TryBind(placeholder, [display], _ => null, _ => true));
        Assert.True(authorization.MaySave(placeholder, [display], _ => null, _ => true));
        Assert.False(authorization.MaySave(placeholder, [display], _ => null, _ => false));
        Assert.False(authorization.RetainsWindows([display], _ => true, _ => new("DISPLAY2", (IntPtr)2), _ => true));
        Assert.False(authorization.RetainsWindows([display], _ => true, _ => null, _ => true));
        Assert.True(authorization.RetainsWindows([display], _ => false, _ => null, _ => true));
        authorization.Clear();
        Assert.False(authorization.MaySave(placeholder, [display], _ => null, _ => true));
    }

    [Fact]
    public void A_popout_closing_before_the_next_probe_does_not_reject_the_remaining_bound_window()
    {
        var main = new WindowOwner((IntPtr)1, 1, 1, 1);
        var popout = new WindowOwner((IntPtr)2, 1, 1, 1);
        var display = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY1", (IntPtr)1);
        var other = new DiscordDisplayAuthorization.WindowDisplay("DISPLAY2", (IntPtr)2);
        MonitorInfo[] displays = [new(display.Device, "", 0, 0, 1920, 1080) { CaptureIdentity = "physical-1" },
            new(other.Device, "", 1920, 0, 1920, 1080) { CaptureIdentity = "physical-2" }];
        var group = new DiscordGroupDecision(DiscordGroupStatus.Eligible, [main, popout], main);
        var authorization = new DiscordDisplayAuthorization();
        var mainDisplay = display;
        DiscordDisplayAuthorization.WindowDisplay? Locate(WindowOwner owner) => owner == main ? mainDisplay : display;
        Assert.True(authorization.TryBind(group, displays, Locate, _ => true));

        bool popoutOpen = false;
        bool Exists(WindowOwner owner) => owner == main || popoutOpen;
        bool Permits(string identity) => identity == "physical-1";
        Assert.True(authorization.MaySave(group, displays, Locate, Permits, Exists));
        // The surviving window still cannot move onto a display without its own grant.
        mainDisplay = other;
        Assert.False(authorization.MaySave(group, displays, Locate, Permits, Exists));
        mainDisplay = display;
        // Nothing alive and no placeholder: never save.
        Assert.False(authorization.MaySave(group, displays, Locate, Permits, _ => false));
    }
}
