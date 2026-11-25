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
        foreach (var owner in group.Targets)
        {
            if (locate(owner) is not { } window || window.Monitor == IntPtr.Zero ||
                (_windows.TryGetValue(owner, out var previous) && !Matches(previous, window)) ||
                displays.FirstOrDefault(d => string.Equals(d.DeviceName, window.Device, StringComparison.OrdinalIgnoreCase))
                    ?.CaptureIdentity is not { } identity || !permits(identity))
                return false;
            next.Add(owner, window);
            identities.Add(identity);
        }

        _windows.Clear();
        foreach (var (owner, display) in next) _windows.Add(owner, display);
        _sessionDisplays.UnionWith(identities);
        return true;
    }

    internal bool MaySave(DiscordGroupDecision group, Func<WindowOwner, WindowDisplay?> locate,
        Func<string, bool> permits, Func<WindowOwner, bool>? exists = null)
    {
        if (_sessionDisplays.Count == 0 || !RetainsDisplays(permits)) return false;
        if (group.PlaceholderOnly) return true;
        // Every live window must still be on its bound display. A window that closed
        // since the last probe is skipped, but at least one must remain.
        var live = group.Targets.Where(owner => exists?.Invoke(owner) ?? true).ToArray();
        return live.Length > 0 && live.All(owner =>
            _windows.TryGetValue(owner, out var bound) && locate(owner) is { } current && Matches(bound, current));
    }

    internal bool RetainsDisplays(Func<string, bool> permits) => _sessionDisplays.All(permits);

    internal bool RetainsWindows(Func<WindowOwner, bool> exists, Func<WindowOwner, WindowDisplay?> locate) =>
        _windows.All(item => !exists(item.Key) || locate(item.Key) is { } current && Matches(item.Value, current));

    internal void Clear()
    {
        _windows.Clear();
        _sessionDisplays.Clear();
    }

    private static bool Matches(WindowDisplay first, WindowDisplay second) => first.Monitor == second.Monitor &&
        string.Equals(first.Device, second.Device, StringComparison.OrdinalIgnoreCase);
}
