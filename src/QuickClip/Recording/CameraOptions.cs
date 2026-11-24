namespace QuickClip.Recording;

internal enum CameraStatus
{
    Off = 0,
    Waiting = 1,
    Unavailable = 2,
    Live = 3,
    Hidden = 4,
    ChooseDevice = 5,
    Unsupported = 6,
}

internal sealed record CameraOptions
{
    internal const double MinimumSize = .05;
    public bool Enabled { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceName { get; init; }
    public bool Visible { get; init; } = true;
    public double X { get; init; } = .71;
    public double Y { get; init; } = .71;
    public double Width { get; init; } = .26;
    public double Height { get; init; } = .26;
    public bool Crop { get; init; }
    public bool Mirror { get; init; }

    internal CameraOptions Normalized()
    {
        var defaults = new CameraOptions();
        double width = Bound(Width, defaults.Width, MinimumSize, 1);
        double height = Bound(Height, defaults.Height, MinimumSize, 1);
        return this with
        {
            Width = width,
            Height = height,
            X = Bound(X, defaults.X, 0, 1 - width),
            Y = Bound(Y, defaults.Y, 0, 1 - height),
        };
    }

    internal CameraOptions Adjust(double dx, double dy, bool resize) => resize
        ? this with
        {
            Width = Math.Clamp(Width + dx, MinimumSize, 1 - X),
            Height = Math.Clamp(Height + dy, MinimumSize, 1 - Y),
        }
        : (this with { X = X + dx, Y = Y + dy }).Normalized();

    internal CaptureEngine.CameraLayout Layout =>
        new((float)X, (float)Y, (float)Width, (float)Height, Crop ? 1 : 0, Mirror ? 1 : 0);

    internal CameraStatus PreferenceStatus => !Enabled ? CameraStatus.Off :
        !HasDevice ? CameraStatus.ChooseDevice :
        !Visible ? CameraStatus.Hidden : CameraStatus.Waiting;

    internal bool MayOpen(bool personal, bool recordingEnabled, bool authorizedGraph) =>
        personal && recordingEnabled && authorizedGraph && PreferenceStatus == CameraStatus.Waiting;

    internal bool ToggleAllowed => Enabled && HasDevice;

    private bool HasDevice => DeviceId is { Length: > 0 } id && !id.Contains('\0');

    private static double Bound(double value, double fallback, double min, double max) =>
        Math.Clamp(double.IsFinite(value) ? value : fallback, min, max);
}
