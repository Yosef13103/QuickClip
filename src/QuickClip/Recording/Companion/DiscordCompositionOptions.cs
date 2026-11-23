namespace QuickClip.Recording.Companion;

// The recorder reads these preferences when reconciling sources and starting a session.
internal sealed record DiscordCompositionOptions(
    bool DiscordIncludeMainWindow = true,
    bool DiscordIncludePopouts = true,
    int DiscordMainWindowWidthPercent = AppSettings.DiscordMainWidthDefault,
    string DiscordMaxLayoutAspectRatio = AppSettings.DiscordDefaultLayoutAspectRatio,
    string DiscordPlaceholderMode = AppSettings.DiscordMessagePlaceholder,
    string DiscordPlaceholderText = AppSettings.DiscordDefaultPlaceholderText,
    string DiscordPlaceholderImagePath = "")
{
    internal static DiscordCompositionOptions Default { get; } = new();
    internal static DiscordCompositionOptions FromSettings(AppSettings settings) => new(
        settings.DiscordIncludeMainWindow, settings.DiscordIncludePopouts, settings.DiscordMainWindowWidthPercent,
        settings.DiscordMaxLayoutAspectRatio, settings.DiscordPlaceholderMode, settings.DiscordPlaceholderText,
        settings.DiscordPlaceholderImagePath);

    internal int MainWidth => Math.Clamp(DiscordMainWindowWidthPercent,
        AppSettings.DiscordMainWidthMinimum, AppSettings.DiscordMainWidthMaximum);
    internal bool AllowWide => DiscordMaxLayoutAspectRatio == AppSettings.DiscordDefaultLayoutAspectRatio;
    internal string Message => string.IsNullOrWhiteSpace(DiscordPlaceholderText) ? Default.DiscordPlaceholderText
        : DiscordPlaceholderText[..Math.Min(DiscordPlaceholderText.Length, 160)];
    internal string? ImagePath => DiscordPlaceholderMode == AppSettings.DiscordImagePlaceholder
        ? DiscordPlaceholderImage.LocalImagePath(DiscordPlaceholderImagePath) : null;

    internal (int Width, int Height) InitialCanvas(DiscordGroupDecision group, int resolution,
        Func<WindowOwner, bool> drawable, Func<WindowOwner, (int Width, int Height)?> dimensions)
    {
        int height = RecordingPresets.OutputSize(1920, 1080, resolution).Height;
        int minimum = (height * 16 + 71) / 72 * 8;
        int maximum = height * 2560 / (1080 * 8) * 8;
        if (!AllowWide || group.Main is not { } main || !drawable(main)) return (minimum, height);
        if (group.Targets.Any(owner => owner != main && drawable(owner))) return (maximum, height);
        if (dimensions(main) is not { Width: > 0, Height: > 0 } size) return (minimum, height);
        int width = (int)Math.Round(Math.Clamp(height * (double)size.Width / size.Height, minimum, maximum) / 8,
            MidpointRounding.AwayFromZero) * 8;
        return (width, height);
    }
}
