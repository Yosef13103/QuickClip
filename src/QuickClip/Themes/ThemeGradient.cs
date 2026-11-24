using System.Collections.Immutable;
using System.Windows;
using System.Windows.Media;

namespace QuickClip.Themes;

internal readonly record struct ThemeGradientStop(int Position, Color Color, int Opacity)
{
    internal Color CompositeOver(Color background)
    {
        int opacity = Opacity;
        byte Blend(byte foreground, byte basis) =>
            (byte)((foreground * opacity + basis * (100 - opacity) + 50) / 100);
        return Color.FromRgb(Blend(Color.R, background.R), Blend(Color.G, background.G), Blend(Color.B, background.B));
    }
}

internal sealed record ThemeGradient(int Angle, ImmutableArray<ThemeGradientStop> Stops)
{
    internal const int MinStops = 2;
    internal const int MaxStops = 6;
    internal const int MaxAngle = 359;

    internal static bool Supports(ThemeColor role) =>
        role is ThemeColor.Background or ThemeColor.Surface or ThemeColor.ElevatedSurface or ThemeColor.Sidebar;

    internal void Validate(ThemeColor role)
    {
        if (!Supports(role)) throw new InvalidDataException($"{role} must use a solid color.");
        if (Angle is < 0 or > MaxAngle) throw new InvalidDataException("Gradient angle must be 0 to 359 degrees.");
        if (Stops.IsDefault || Stops.Length is < MinStops or > MaxStops)
            throw new InvalidDataException($"Use {MinStops} to {MaxStops} gradient stops.");
        int previous = -1;
        foreach (var stop in Stops)
        {
            if (stop.Position <= previous || stop.Position > 100)
                throw new InvalidDataException("Gradient positions must increase from 0 to 100%.");
            if (stop.Opacity is < 0 or > 100 || stop.Color.A != 255)
                throw new InvalidDataException("Use #RRGGBB and 0 to 100% opacity for gradient stops.");
            previous = stop.Position;
        }
    }

    internal LinearGradientBrush CreateBrush(Color background)
    {
        double radians = Angle * Math.PI / 180;
        double x = Math.Cos(radians), y = Math.Sin(radians);
        // Project the full relative bounds, including the corners at diagonal angles.
        double halfSpan = (Math.Abs(x) + Math.Abs(y)) / 2;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(.5 - x * halfSpan, .5 - y * halfSpan),
            EndPoint = new Point(.5 + x * halfSpan, .5 + y * halfSpan),
            ColorInterpolationMode = ColorInterpolationMode.ScRgbLinearInterpolation,
        };
        foreach (var stop in Stops)
            brush.GradientStops.Add(new GradientStop(stop.CompositeOver(background), stop.Position / 100d));
        brush.Freeze();
        return brush;
    }
}
