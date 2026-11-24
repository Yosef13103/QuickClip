using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using System.Windows.Media;

namespace QuickClip.Themes;

internal sealed record ThemeDocument(string Name, IReadOnlyDictionary<ThemeColor, Color> Palette)
{
    internal const int MaxBytes = 8192;
    internal const int MaxNameLength = 48;
    internal const int Version = 2;
    internal IReadOnlyDictionary<ThemeColor, ThemeGradient> Gradients { get; init; } =
        FrozenDictionary<ThemeColor, ThemeGradient>.Empty;

    internal static ThemeDocument Read(Stream stream)
    {
        // Read at most one byte beyond the limit, including on non-seekable streams.
        var bytes = new byte[MaxBytes + 1];
        int size = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (size > MaxBytes) throw new InvalidDataException("Theme files must be 8 KiB or smaller.");
        try
        {
            int offset = size >= 3 && bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(offset, size - offset), new JsonDocumentOptions { MaxDepth = 5 });
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("version", out var versionField) ||
                versionField.ValueKind != JsonValueKind.Number || !versionField.TryGetInt32(out int version) ||
                version is not (1 or Version))
                throw new InvalidDataException("Unsupported theme version.");
            var fields = version == 1 ? Fields(json.RootElement, ["version", "name", "colors"]) :
                Fields(json.RootElement, ["version", "name", "colors", "gradients"]);
            string name = ValidateName(fields["name"].ValueKind == JsonValueKind.String ? fields["name"].GetString() : null);
            var colors = Fields(fields["colors"], ThemePalette.Colors.Select(key => key.ToString()).ToArray());
            var palette = new Dictionary<ThemeColor, Color>();
            foreach (var key in ThemePalette.Colors)
                palette.Add(key, ReadColor(colors[key.ToString()], key.ToString()));
            return new ThemeDocument(name, palette.ToFrozenDictionary())
            {
                Gradients = version == 1 ? FrozenDictionary<ThemeColor, ThemeGradient>.Empty : ReadGradients(fields["gradients"]),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("The theme file is invalid JSON.", ex);
        }
    }

    internal string Validate()
    {
        string name = ValidateName(Name);
        if (Palette.Count != ThemePalette.Colors.Length ||
            ThemePalette.Colors.Any(role => !Palette.TryGetValue(role, out var color) || color.A != 255))
            throw new InvalidDataException("Every theme role needs an opaque #RRGGBB color.");
        foreach (var (role, gradient) in Gradients) gradient.Validate(role);
        return name;
    }

    internal IEnumerable<string> ReadabilityWarnings() => ThemePalette.ReadabilityWarnings(Palette)
        .Concat(Gradients.SelectMany(pair => GradientReadabilityWarnings(pair.Key, pair.Value)))
        .Concat(WarningTextReadabilityWarnings());

    private IEnumerable<string> WarningTextReadabilityWarnings()
    {
        foreach (var role in new[] { ThemeColor.ElevatedSurface, ThemeColor.OverlayBackground })
            if (!Gradients.ContainsKey(role) && ThemePalette.Contrast(Palette[ThemeColor.Warning], Palette[role]) < 4.5)
                yield return $"Warning on {role} is below 4.5:1.";
    }

    private IEnumerable<string> GradientReadabilityWarnings(ThemeColor role, ThemeGradient gradient)
    {
        Color background = Palette[role];
        var luminances = gradient.Stops.Select(stop => ThemePalette.Luminance(stop.CompositeOver(background))).ToArray();
        double darkest = luminances.Min(), lightest = luminances.Max();
        foreach (var foreground in new[] { ThemeColor.PrimaryText, ThemeColor.SecondaryText, ThemeColor.Accent,
                     ThemeColor.AccentHover, ThemeColor.Success, ThemeColor.Warning, ThemeColor.Danger })
        {
            double ink = ThemePalette.Luminance(Palette[foreground]);
            // Linear-light interpolation stays readable across a segment only if both ends
            // meet the threshold on the same side of the foreground luminance.
            double closest = Math.Clamp(ink, darkest, lightest);
            bool normalText = foreground is ThemeColor.PrimaryText or ThemeColor.SecondaryText or ThemeColor.Warning;
            double minimum = normalText ? 4.5 : 3;
            if ((Math.Max(ink, closest) + .05) / (Math.Min(ink, closest) + .05) < minimum)
                yield return $"{foreground} needs {(normalText ? "4.5" : "3")}:1 contrast across the {role} gradient.";
        }
    }

    internal void Write(Stream stream)
    {
        string name = Validate();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("version", Version);
        writer.WriteString("name", name);
        writer.WriteStartObject("colors");
        foreach (var key in ThemePalette.Colors) writer.WriteString(key.ToString(), ThemePalette.Hex(Palette[key]));
        writer.WriteEndObject();
        writer.WriteStartObject("gradients");
        foreach (var role in ThemePalette.Colors)
        {
            if (!Gradients.TryGetValue(role, out var gradient)) continue;
            writer.WriteStartObject(role.ToString());
            writer.WriteNumber("angle", gradient.Angle);
            writer.WriteStartArray("stops");
            foreach (var stop in gradient.Stops)
            {
                writer.WriteStartObject();
                writer.WriteNumber("position", stop.Position);
                writer.WriteString("color", ThemePalette.Hex(stop.Color));
                writer.WriteNumber("opacity", stop.Opacity);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static FrozenDictionary<ThemeColor, ThemeGradient> ReadGradients(JsonElement value)
    {
        var roles = ThemePalette.Colors.Where(ThemeGradient.Supports).Select(role => role.ToString()).ToArray();
        var gradients = new Dictionary<ThemeColor, ThemeGradient>();
        foreach (var (key, element) in Fields(value, roles, requireAll: false))
        {
            var role = Enum.Parse<ThemeColor>(key);
            var fields = Fields(element, ["angle", "stops"]);
            var values = fields["stops"];
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < ThemeGradient.MinStops or > ThemeGradient.MaxStops)
                throw new InvalidDataException($"Use {ThemeGradient.MinStops} to {ThemeGradient.MaxStops} gradient stops.");
            var stops = ImmutableArray.CreateBuilder<ThemeGradientStop>(values.GetArrayLength());
            foreach (var stop in values.EnumerateArray())
            {
                var properties = Fields(stop, ["position", "color", "opacity"]);
                stops.Add(new(ReadInteger(properties["position"]), ReadColor(properties["color"], role.ToString()),
                    ReadInteger(properties["opacity"])));
            }
            var gradient = new ThemeGradient(ReadInteger(fields["angle"]), stops.MoveToImmutable());
            gradient.Validate(role);
            gradients.Add(role, gradient);
        }
        return gradients.ToFrozenDictionary();
    }

    private static int ReadInteger(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result :
            throw new InvalidDataException("Use whole numbers for gradient angles, positions and opacity.");

    private static Color ReadColor(JsonElement value, string role) =>
        value.ValueKind == JsonValueKind.String && ThemePalette.TryParseColor(value.GetString(), out var color) ? color :
            throw new InvalidDataException($"Use #RRGGBB for {role}.");

    private static string ValidateName(string? value)
    {
        string name = value?.Trim() ?? "";
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
            throw new InvalidDataException($"Enter a theme name from 1 to {MaxNameLength} characters.");
        return name;
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element, string[] allowed, bool requireAll = true)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a JSON object.");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !result.TryAdd(field.Name, field.Value))
                throw new InvalidDataException("The theme has an unknown or duplicate field.");
        if (requireAll && result.Count != allowed.Length) throw new InvalidDataException("The theme is missing required fields.");
        return result;
    }
}


/// <summary>Validated, profile-local theme collection; never depends on imported file paths.</summary>
internal static class SavedThemes
{
    internal const int MaxThemes = 128;

    internal static string Encode(ThemeDocument theme)
    {
        using var stream = new MemoryStream();
        theme.Write(stream);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static string[] Normalize(IEnumerable<string>? themes, string? active)
    {
        var result = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Preserve the most recently active legacy palette even at the capacity limit.
        foreach (var json in new[] { active }.Concat(themes ?? []))
        {
            if (ThemeResources.ReadSaved(json) is not { } theme ||
                theme.ReadabilityWarnings().Any() || !names.Add(theme.Name)) continue;
            if (result.Count >= MaxThemes) break;
            result.Add(Encode(theme));
        }
        return [.. result];
    }

    internal static string[] Put(IEnumerable<string>? themes, ThemeDocument theme)
    {
        string name = theme.Validate();
        if (theme.ReadabilityWarnings().FirstOrDefault() is { } warning) throw new InvalidDataException(warning);
        var result = Normalize(themes, null).ToList();
        int index = result.FindIndex(json => string.Equals(ThemeResources.ReadSaved(json)?.Name, name,
            StringComparison.OrdinalIgnoreCase));
        if (index >= 0) result[index] = Encode(theme);
        else
        {
            if (result.Count >= MaxThemes) throw new InvalidDataException("The saved theme library is full (128 themes). Remove a theme first.");
            result.Add(Encode(theme));
        }
        return [.. result];
    }
}
