namespace QuickClip.Recording.Companion;

internal sealed class DiscordDisplayAuthorization
{
    internal readonly record struct WindowDisplay(string Device, IntPtr Monitor);
    private readonly Dictionary<WindowOwner, WindowDisplay> _windows = [];
    private readonly HashSet<string> _sessionDisplays = new(StringComparer.OrdinalIgnoreCase);

    internal IntPtr Monitor(WindowOwner owner) => _windows.GetValueOrDefault(owner).Monitor;

    internal bool TryBind(DiscordGroupDecision group, IReadOnlyList<MonitorInfo> displays,
        Func<WindowOwner, WindowDisplay?> locate, Func<string, bool> permits)
    {
        if (!RetainsDisplays(permits) || group.Status != DiscordGroupStatus.Eligible) return false;
        if (group.PlaceholderOnly) return _sessionDisplays.Count > 0 && group.Targets.Count == 0;
        if (group.Targets.Count == 0) return false;

        var next = new Dictionary<WindowOwner, WindowDisplay>(group.Targets.Count);
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // An exact bound identity may rebind when it moves, but only onto a display
        // that is itself permitted; the move never widens the grant.
        foreach (var owner in group.Targets)
        {
            if (locate(owner) is not { } window || Permitted(displays, window, permits) is not { } identity)
                return false;
            next.Add(owner, window);
            identities.Add(identity);
        }

        _windows.Clear();
        foreach (var (owner, display) in next) _windows.Add(owner, display);
        _sessionDisplays.UnionWith(identities);
        return true;
    }

    internal bool MaySave(DiscordGroupDecision group, IReadOnlyList<MonitorInfo> displays,
        Func<WindowOwner, WindowDisplay?> locate, Func<string, bool> permits, Func<WindowOwner, bool>? exists = null)
    {
        if (_sessionDisplays.Count == 0 || !RetainsDisplays(permits)) return false;
        if (group.PlaceholderOnly) return true;
        // Every live window must be bound and currently on a permitted display. A window
        // that closed since the last probe is skipped, but at least one must remain.
        var live = group.Targets.Where(owner => exists?.Invoke(owner) ?? true).ToArray();
        return live.Length > 0 && live.All(owner => _windows.ContainsKey(owner) &&
            locate(owner) is { } current && Permitted(displays, current, permits) is not null);
    }

    internal bool RetainsDisplays(Func<string, bool> permits) => _sessionDisplays.All(permits);

    internal bool RetainsWindows(IReadOnlyList<MonitorInfo> displays, Func<WindowOwner, bool> exists,
        Func<WindowOwner, WindowDisplay?> locate, Func<string, bool> permits) =>
        _windows.Keys.All(owner => !exists(owner) ||
            locate(owner) is { } current && Permitted(displays, current, permits) is not null);

    internal void Clear()
    {
        _windows.Clear();
        _sessionDisplays.Clear();
    }

    private static string? Permitted(IReadOnlyList<MonitorInfo> displays, WindowDisplay window,
        Func<string, bool> permits) =>
        window.Monitor != IntPtr.Zero &&
        displays.FirstOrDefault(d => string.Equals(d.DeviceName, window.Device, StringComparison.OrdinalIgnoreCase))
            ?.CaptureIdentity is { } identity && permits(identity) ? identity : null;
}
