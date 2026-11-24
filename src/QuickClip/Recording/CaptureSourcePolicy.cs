namespace QuickClip.Recording;

internal enum AutomaticGameCaptureSource { Automatic, GameWindowOnly, AllowDisplayFallback }

internal readonly record struct GameCaptureStart(string? Error, string? FallbackReason = null);

internal static class CaptureSourcePolicy
{
    internal static bool GameWindowOptionsAvailable => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    internal static bool AllowsGameDisplay(AppSettings settings, string identity, bool windowOptionsAvailable) =>
        AllowsRecordingDisplay(settings, identity) && (windowOptionsAvailable ||
            (settings.Windows10GameDisplayIdentity is { } confirmed
                ? string.Equals(confirmed, identity, StringComparison.OrdinalIgnoreCase)
                : settings.AutomaticGameCaptureSource == AutomaticGameCaptureSource.Automatic));

    internal static string? NextAuthorizedDisplay(IReadOnlyList<MonitorInfo> monitors, IReadOnlySet<string> authorized, string current)
    {
        var connected = monitors.Select(monitor => monitor.CaptureIdentity)
            .OfType<string>().Where(authorized.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int index = Array.FindIndex(connected, display => string.Equals(display, current, StringComparison.OrdinalIgnoreCase));
        if (connected.Length == 0 || (connected.Length == 1 && index >= 0)) return null;
        return connected[(index + 1) % connected.Length];
    }
    internal static bool IsEligibleGame(GameCaptureObservation observation, Func<WindowOwner, bool> current,
        Func<string, bool, Discovery.CatalogMatch> match)
    {
        return RefreshEligibleGame(observation, current, match) != null;
    }

    internal static GameCaptureObservation? RefreshEligibleGame(GameCaptureObservation observation,
        Func<WindowOwner, bool> current, Func<string, bool, Discovery.CatalogMatch> match)
    {
        if (observation.VerifiedTarget is not { } target || target.Owner != observation.Owner ||
            observation.Match.Entry == null) return null;

        // Revalidate the retained row even when it is the foreground. The selector's
        // foreground fast path assumes the producer already observed the latest match.
        var refreshed = GameDetector.SelectVerifiedObservation(observation, null, current,
            (path, _) => match(path, observation.IsForeground));
        return refreshed == null ? null : refreshed with { IsForeground = observation.IsForeground };
    }

    internal static GameCaptureStart StartGame(AutomaticGameCaptureSource source, Func<string?> validate,
        Func<CaptureEngine.MonitorBackend, CaptureEngine.StartResult> start)
    {
        if (validate() is { } denied) return new(denied);
        if (source == AutomaticGameCaptureSource.Automatic)
            return new(start(CaptureEngine.MonitorBackend.MonitorOnlyDuplication).Error);
        if (source is not (AutomaticGameCaptureSource.GameWindowOnly or AutomaticGameCaptureSource.AllowDisplayFallback))
            return new("The automatic game capture source setting is invalid. Choose a source in Recording settings.");

        var window = start(CaptureEngine.MonitorBackend.GameWindowGraphics);
        if (source != AutomaticGameCaptureSource.AllowDisplayFallback || !window.WindowUnavailable)
            return new(window.Error);
        if (validate() is { } revoked) return new(revoked);
        var display = start(CaptureEngine.MonitorBackend.GameDisplayFallback);
        return display.Error == null ? new(null, window.Error) : new($"{window.Error} Display fallback failed. {display.Error}");
    }

    internal static void SetDisplayPermission(AppSettings settings, string identity, bool allowed)
    {
        if (string.IsNullOrWhiteSpace(identity)) return;
        var displays = new HashSet<string>(settings.AllowedRecordingDisplays ?? [], StringComparer.OrdinalIgnoreCase);
        if (allowed)
        {
            displays.Add(identity);
            settings.ExcludedGameDisplays = [.. (settings.ExcludedGameDisplays ?? [])
                .Where(blocked => !string.Equals(blocked, identity, StringComparison.OrdinalIgnoreCase))];
        }
        else
        {
            displays.Remove(identity);
            settings.ExcludedGameDisplays = [.. (settings.ExcludedGameDisplays ?? [])
                .Append(identity).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        settings.AllowedRecordingDisplays = [.. displays];
    }

    internal static MonitorInfo? ResolveGameDisplay(GameCaptureObservation game,
        IReadOnlyList<MonitorInfo> displays, Func<WindowOwner, string?> windowDisplay)
    {
        if (game.VerifiedTarget?.Owner != game.Owner || windowDisplay(game.Owner) is not { } device) return null;
        return displays.FirstOrDefault(m => m.CaptureIdentity != null &&
            string.Equals(m.DeviceName, device, StringComparison.OrdinalIgnoreCase));
    }

    // Retain the serialized name for backwards compatibility; exclusions now
    // veto either Personal capture mode, without granting any source permission.
    internal static bool IsDisplayExcluded(AppSettings settings, string identity) =>
        (settings.ExcludedGameDisplays ?? []).Contains(identity, StringComparer.OrdinalIgnoreCase);

    internal static bool AllowsRecordingDisplay(AppSettings settings, string identity) =>
        !string.IsNullOrWhiteSpace(identity) && !IsDisplayExcluded(settings, identity) &&
        (settings.AllowRecordingDisplaysByDefault ||
            (settings.AllowedRecordingDisplays ?? []).Contains(identity, StringComparer.OrdinalIgnoreCase));

    internal static bool TrySelectManualTarget(AppSettings settings, MonitorInfo selected, Func<AppSettings, bool> persist)
    {
        if (string.IsNullOrWhiteSpace(selected.CaptureIdentity)) return false;
        var previous = (settings.RecordMonitor, settings.RecordMonitorIdentity);
        settings.RecordMonitor = selected.DeviceName;
        settings.RecordMonitorIdentity = selected.CaptureIdentity;
        if (persist(settings)) return true;
        (settings.RecordMonitor, settings.RecordMonitorIdentity) = previous;
        return false;
    }

    internal static bool TryClearManualTarget(AppSettings settings, Func<AppSettings, bool> persist)
    {
        var previous = (settings.RecordMonitor, settings.RecordMonitorIdentity);
        settings.RecordMonitor = "";
        settings.RecordMonitorIdentity = null;
        if (persist(settings)) return true;
        (settings.RecordMonitor, settings.RecordMonitorIdentity) = previous;
        return false;
    }

    internal static MonitorInfo? StoredManualTarget(AppSettings settings, IReadOnlyList<MonitorInfo> monitors)
    {
        // Legacy targets had only a GDI display name; that name can be reassigned
        // after hot-plug or topology changes. Keep the saved choice but require one
        // deliberate physical-target confirmation rather than choosing a wrong screen.
        if (string.IsNullOrWhiteSpace(settings.RecordMonitor) ||
            string.IsNullOrWhiteSpace(settings.RecordMonitorIdentity)) return null;
        return monitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, settings.RecordMonitor, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.CaptureIdentity, settings.RecordMonitorIdentity, StringComparison.OrdinalIgnoreCase));
    }

    internal static MonitorInfo? SelectMonitor(IReadOnlyList<MonitorInfo> monitors, string device, bool requireSelected)
    {
        if (!string.IsNullOrEmpty(device))
        {
            var selected = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, device, StringComparison.OrdinalIgnoreCase));
            if (selected != null || requireSelected) return selected;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
    }
}
