namespace QuickClip.Tests;

// Source-contract regressions for native Discord mirror behavior that cannot run
// headless: a minimized authorized pop-out must not abort the whole group, and
// must never be replaced by another window.
public sealed class DiscordMinimizedCaptureSourceTests
{
    private static string Native(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "QuickClip.Capture"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "QuickClip.Capture", file));
    }

    [Fact]
    public void Mirror_refresh_skips_hidden_source_without_failing_group()
    {
        string host = Native("DiscordDwmHost.cpp");
        int refresh = host.IndexOf("bool DiscordDwmHost::Refresh", StringComparison.Ordinal);
        Assert.True(refresh > 0);
        int valid = host.IndexOf("ValidSource()", refresh, StringComparison.Ordinal);
        int hidden = host.IndexOf("SourceHidden(source_.handle)) return true;", refresh, StringComparison.Ordinal);
        int dwm = host.IndexOf("DwmQueryThumbnailSourceSize", refresh, StringComparison.Ordinal);
        Assert.True(valid > 0 && valid < hidden && hidden < dwm, "identity check, then hidden skip, then DWM query");
    }

    [Fact]
    public void Group_sizes_minimized_sources_from_restored_placement()
    {
        string host = Native("DiscordDwmHost.cpp");
        Assert.Contains("rcNormalPosition", host);
        string group = Native("GroupCapture.cpp");
        Assert.DoesNotContain("GetWindowRect(target.handle", group);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(group, "RestoredSize\\(target\\.handle").Count);
    }
}
