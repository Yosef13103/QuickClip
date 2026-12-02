// Shape adapted from Kairos 1.1.2 (2df7237c) src/Kairos/Settings/AppSettings.cs (VoiceSettings),
// GPL-2.0-or-later, used here under GPL-3.0. Only the opt-in and sensitivity are carried over.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickClip.Recording.Voice;

/// <summary>
/// Phrase-clip preferences. Off by default, and off for every profile saved before this existed. They hold no audio, no
/// model path and no device id; reading or saving them never loads a model or opens a microphone. The enrolled phrase is
/// kept apart from settings (<see cref="VoicePhraseProfile"/>).
/// </summary>
[JsonConverter(typeof(Converter))]
public sealed class VoiceClipSettings
{
    /// <summary>The user's explicit opt-in. Only an exact JSON <c>true</c> turns it on.</summary>
    public bool Enabled { get; set; }

    public VoiceSensitivity Sensitivity { get; set; } = VoiceSensitivity.Normal;

    /// <summary>Unknown numbers (a hand-edited file) mean Normal, never a looser threshold.</summary>
    public static VoiceSensitivity Normalize(VoiceSensitivity sensitivity) =>
        Enum.IsDefined(sensitivity) ? sensitivity : VoiceSensitivity.Normal;

    /// <summary>
    /// Reads leniently: anything malformed falls back to the default (off, Normal) for that field and never discards the
    /// rest of the settings file or turns the feature on.
    /// </summary>
    internal sealed class Converter : JsonConverter<VoiceClipSettings>
    {
        public override bool HandleNull => true;

        public override VoiceClipSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var settings = new VoiceClipSettings();
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return settings;
            }
            using var document = JsonDocument.ParseValue(ref reader);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals(nameof(Enabled)))
                    settings.Enabled = property.Value.ValueKind == JsonValueKind.True;
                else if (property.NameEquals(nameof(Sensitivity)))
                    settings.Sensitivity = ReadSensitivity(property.Value);
            }
            return settings;
        }

        static VoiceSensitivity ReadSensitivity(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } name &&
                Enum.TryParse(name, ignoreCase: true, out VoiceSensitivity named) &&
                string.Equals(name, Enum.GetName(named), StringComparison.OrdinalIgnoreCase))
                return named;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
                return Normalize((VoiceSensitivity)number);
            return VoiceSensitivity.Normal;
        }

        public override void Write(Utf8JsonWriter writer, VoiceClipSettings value, JsonSerializerOptions options)
        {
            value ??= new VoiceClipSettings();
            writer.WriteStartObject();
            writer.WriteBoolean(nameof(Enabled), value.Enabled);
            writer.WriteString(nameof(Sensitivity), Enum.GetName(Normalize(value.Sensitivity)));
            writer.WriteEndObject();
        }
    }
}
