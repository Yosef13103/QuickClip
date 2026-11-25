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
    public void Mirror_refresh_tolerates_transient_geometry_failure_but_never_a_proven_uncloak()
    {
        string host = Native("DiscordDwmHost.cpp");
        int refresh = host.IndexOf("bool DiscordDwmHost::Refresh", StringComparison.Ordinal);
        int uncloaked = host.IndexOf("SUCCEEDED(hr) && !(cloak&DWM_CLOAKED_APP)", refresh, StringComparison.Ordinal);
        int transient = host.IndexOf("now-transientSince_<TransientFailureMs", refresh, StringComparison.Ordinal);
        int budget = host.IndexOf("> pixelBudget", refresh, StringComparison.Ordinal);
        Assert.True(uncloaked > refresh && transient > uncloaked && budget > transient,
            "a proven uncloak fails first; only DWM geometry failures are tolerated; the pixel budget stays a hard limit");
    }

    [Fact]
    public void Compositor_hides_undrawable_sources_before_acquisition()
    {
        string group = Native("GroupCapture.cpp");
        int read = group.IndexOf("int ReadSources(", StringComparison.Ordinal);
        Assert.True(read > 0);
        int drawable = group.IndexOf("DiscordWindowDrawable(s.identity.handle)", read, StringComparison.Ordinal);
        int acquire = group.IndexOf("ReadSource(s, now, budget, startupGrant)", read, StringComparison.Ordinal);
        Assert.True(drawable > read && acquire > drawable, "minimized or hidden tiles are hidden, never acquired");
    }
}
