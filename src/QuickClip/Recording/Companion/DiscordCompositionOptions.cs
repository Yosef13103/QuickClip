namespace QuickClip.Recording.Companion;

// The settings owner can populate this snapshot at capture start.
internal sealed record DiscordCompositionOptions(
    bool DiscordIncludeMainWindow = true,
    bool DiscordIncludePopouts = true,
    int DiscordMainWindowWidthPercent = 60,
    string DiscordMaxLayoutAspectRatio = "21:9",
    string DiscordPlaceholderMode = "Message",
    string DiscordPlaceholderText = "Discord is minimized",
    string DiscordPlaceholderImagePath = "")
{
    internal static DiscordCompositionOptions Default { get; } = new();
    internal int MainWidth => Math.Clamp(DiscordMainWindowWidthPercent, 40, 80);
    internal bool AllowWide => DiscordMaxLayoutAspectRatio == "21:9";
    internal string Message => string.IsNullOrWhiteSpace(DiscordPlaceholderText) ? Default.DiscordPlaceholderText
        : DiscordPlaceholderText[..Math.Min(DiscordPlaceholderText.Length, 160)];
    internal string? ImagePath => DiscordPlaceholderMode == "CustomImage" &&
        !string.IsNullOrWhiteSpace(DiscordPlaceholderImagePath) ? DiscordPlaceholderImagePath : null;

    internal (int Width, int Height) InitialCanvas(DiscordGroupDecision group, Func<WindowOwner, bool> drawable) =>
        (AllowWide && group.Main is { } main && drawable(main) &&
            group.Targets.Any(owner => owner != main && drawable(owner)) ? 2520 : 1920, 1080);
}
