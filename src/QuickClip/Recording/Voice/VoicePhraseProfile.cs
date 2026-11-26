using System.Security.Cryptography;

namespace QuickClip.Recording.Voice;

public enum VoiceProfileState { Ready, Missing, Corrupt, Incompatible, Unreadable }

public sealed record VoiceProfileLoad(VoiceProfileState State, VoicePhrase? Phrase);

/// <summary>
/// The enrolled phrase kept without audio: only its embedding templates (96 numbers per 80 ms), spread and length, bound
/// to the pinned mel and embedding models that made them. A file that is not provably intact, in range and made by the
/// current pins loads as nothing (re-enroll); it never loads a model or opens a microphone.
/// Layout (little-endian): "QCVP", version, mel SHA-256, embedding SHA-256, spread, worst sample, seconds, template count,
/// then per template frames, width and floats, then a SHA-256 of everything before it.
/// </summary>
public static class VoicePhraseProfile
{
    public const string FileName = "phrase.profile";
    const int Version = 1;
    static ReadOnlySpan<byte> Magic => "QCVP"u8;

    /// <summary>
    /// Frames per template. Samples are at most 2.5 s, stretched 1.1× and padded 0.4 s each side: about 45 frames, so 128
    /// is a generous bound that still caps a file near 450 KB.
    /// </summary>
    internal const int MaxFrames = 128;
    internal const int TemplateCount = VoicePhrase.SampleCount * VoicePhrase.TemplatesPerSample;
    const long MaxFileBytes = 1 << 20;
    const int HashBytes = 32;

    public static string PathIn(string directory) => Path.Combine(directory, FileName);

    public static bool Exists(string directory) => File.Exists(PathIn(directory));

    /// <summary>Writes <paramref name="phrase"/> atomically (temporary file, then replace). Refuses a phrase that would not load.</summary>
    public static void Save(string directory, VoicePhrase phrase)
    {
        ArgumentNullException.ThrowIfNull(phrase);
        if (!IsValid(phrase.Templates, phrase.Spread, phrase.WorstSample, phrase.Seconds))
            throw new ArgumentException("The phrase is outside the stored profile's bounds.", nameof(phrase));

        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(PinHash("melspectrogram.onnx"));
            writer.Write(PinHash("embedding_model.onnx"));
            writer.Write(phrase.Spread);
            writer.Write(phrase.WorstSample);
            writer.Write(phrase.Seconds);
            writer.Write(phrase.Templates.Count);
            foreach (var template in phrase.Templates)
            {
                writer.Write(template.Length);
                writer.Write(SpeechModels.EmbeddingSize);
                foreach (var frame in template)
                    foreach (float v in frame)
                        writer.Write(v);
            }
        }
        body.Write(SHA256.HashData(body.GetBuffer().AsSpan(0, (int)body.Length)));

        Directory.CreateDirectory(directory);
        string path = PathIn(directory), temp = path + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                body.Position = 0;
                body.CopyTo(file);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public static VoiceProfileLoad Load(string directory)
    {
        string path = PathIn(directory);
        byte[] bytes;
        try
        {
            if (!File.Exists(path))
                return new(VoiceProfileState.Missing, null);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxFileBytes)
                return new(VoiceProfileState.Corrupt, null);
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(VoiceProfileState.Unreadable, null);
        }
        return Parse(bytes);
    }

    public static void Delete(string directory) => File.Delete(PathIn(directory));

    internal static VoiceProfileLoad Parse(byte[] bytes)
    {
        if (bytes.Length < Magic.Length + 4 + HashBytes || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            return new(VoiceProfileState.Corrupt, null);
        int bodyLength = bytes.Length - HashBytes;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes.AsSpan(0, bodyLength)), bytes.AsSpan(bodyLength)))
            return new(VoiceProfileState.Corrupt, null);
        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, 0, bodyLength, writable: false));
            reader.ReadBytes(Magic.Length);
            if (reader.ReadInt32() != Version)
                return new(VoiceProfileState.Incompatible, null);
            if (!reader.ReadBytes(HashBytes).AsSpan().SequenceEqual(PinHash("melspectrogram.onnx")) ||
                !reader.ReadBytes(HashBytes).AsSpan().SequenceEqual(PinHash("embedding_model.onnx")))
                return new(VoiceProfileState.Incompatible, null);
            double spread = reader.ReadDouble();
            int worst = reader.ReadInt32();
            double seconds = reader.ReadDouble();
            int count = reader.ReadInt32();
            if (count != TemplateCount)
                return new(VoiceProfileState.Corrupt, null);
            var templates = new List<float[][]>(count);
            for (int t = 0; t < count; t++)
            {
                int frames = reader.ReadInt32(), width = reader.ReadInt32();
                if (frames is < 1 or > MaxFrames || width != SpeechModels.EmbeddingSize)
                    return new(VoiceProfileState.Corrupt, null);
                var template = new float[frames][];
                for (int f = 0; f < frames; f++)
                {
                    template[f] = new float[width];
                    for (int i = 0; i < width; i++)
                        template[f][i] = reader.ReadSingle();
                }
                templates.Add(template);
            }
            if (reader.BaseStream.Position != bodyLength || !IsValid(templates, spread, worst, seconds))
                return new(VoiceProfileState.Corrupt, null);
            return new(VoiceProfileState.Ready, VoicePhrase.FromTemplates(templates, spread, worst, seconds));
        }
        catch (EndOfStreamException)
        {
            return new(VoiceProfileState.Corrupt, null);
        }
    }

    /// <summary>
    /// What an enrollment can produce: nine templates of 96-wide finite frames, a spread no larger than a kept phrase's
    /// (<see cref="VoicePhrase.MaxSpread"/>), a worst sample among the three, and a sample length enrollment accepts.
    /// </summary>
    static bool IsValid(IReadOnlyList<float[][]> templates, double spread, int worst, double seconds) =>
        templates.Count == TemplateCount &&
        templates.All(t => t.Length is >= 1 and <= MaxFrames &&
            t.All(f => f.Length == SpeechModels.EmbeddingSize && f.All(float.IsFinite))) &&
        double.IsFinite(spread) && spread is >= 0 and <= VoicePhrase.MaxSpread &&
        worst is >= -1 and < VoicePhrase.SampleCount &&
        double.IsFinite(seconds) && seconds is >= VoicePhrase.MinSeconds and <= VoicePhrase.MaxSeconds;

    static byte[] PinHash(string file) =>
        Convert.FromHexString(SpeechModels.Pins.Single(p => p.File == file).Sha256);
}
