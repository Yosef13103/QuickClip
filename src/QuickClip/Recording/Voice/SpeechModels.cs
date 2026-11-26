// Adapted from Kairos 1.1.2 (2df7237c) src/Kairos/Engine/Voice/SpeechModels.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Changes: every model file is pinned by
// size and SHA-256 and the sessions are built from the verified bytes (no second open
// of the path); ONNX Runtime is first touched only after verification; Kairos's
// detector-only mode (captions) and its default models directory are not carried over.
//
// Models: openWakeWord v0.5.1 melspectrogram.onnx and embedding_model.onnx (Apache-2.0 per Kairos;
// redistribution license unresolved upstream) and Silero VAD silero_vad.onnx as packaged there (MIT).
// See THIRD-PARTY-NOTICES.md; the pins below are repeated in QuickClip.csproj for the build-time check.

using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;

namespace QuickClip.Recording.Voice;

/// <summary>Silero VAD state for one audio stream (the model is recurrent).</summary>
public sealed class VadState
{
    internal readonly float[] H = new float[2 * 64];
    internal readonly float[] C = new float[2 * 64];
}

/// <summary>A model file accepted only with exactly this size and SHA-256.</summary>
public sealed record ModelPin(string File, long Bytes, string Sha256);

/// <summary>
/// The three small ONNX models behind voice clipping, run on one CPU thread:
/// Silero VAD (is someone talking?) and openWakeWord's mel front end + Google speech embedding
/// (a 96-number fingerprint of every 80 ms, robust to noise and voice changes).
/// </summary>
public sealed class SpeechModels : IDisposable
{
    public const int SampleRate = 16000;
    const int MelWindow = 76, MelStep = 8, MelBands = 32;
    internal const int EmbeddingSize = 96;

    /// <summary>Kairos 1.1.2's bundled copies, unchanged from openWakeWord v0.5.1.</summary>
    public static readonly IReadOnlyList<ModelPin> Pins =
    [
        new("melspectrogram.onnx", 1087958, "BA2B0E0F8B7B875369A2C89CB13360FF53BAC436F2895CCED9F479FA65EB176F"),
        new("embedding_model.onnx", 1326578, "70D164290C1D095D1D4EE149BC5E00543250A7316B59F31D056CFF7BD3075C1F"),
        new("silero_vad.onnx", 1807522, "A35EBF52FD3CE5F1469B2A36158DBA761BC47B973EA3382B3186CA15B1F5AF28"),
    ];

    readonly InferenceSession _mel, _embedding, _vad;
    readonly RunOptions _run;
    readonly OrtValue _sampleRate;

    /// <summary>Null when every pinned model is present with its exact size and hash; otherwise why not.</summary>
    public static string? Verify(string directory)
    {
        foreach (var pin in Pins)
            if (TryRead(directory, pin, out _) is { } problem)
                return problem;
        return null;
    }

    public static bool Available(string directory) => Verify(directory) == null;

    /// <exception cref="InvalidDataException">A model is missing or not the pinned file; nothing was loaded.</exception>
    public SpeechModels(string directory)
    {
        var bytes = new byte[Pins.Count][];
        for (int i = 0; i < Pins.Count; i++)
            if (TryRead(directory, Pins[i], out bytes[i]) is { } problem)
                throw new InvalidDataException(problem);

        var sessions = new List<IDisposable>();
        try
        {
            using var options = new SessionOptions
            {
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            _mel = Track(sessions, new InferenceSession(bytes[0], options));
            _embedding = Track(sessions, new InferenceSession(bytes[1], options));
            _vad = Track(sessions, new InferenceSession(bytes[2], options));
            _run = Track(sessions, new RunOptions());
            _sampleRate = Track(sessions, OrtValue.CreateTensorValueFromMemory(new long[] { SampleRate }, []));
        }
        catch
        {
            foreach (var s in sessions)
                s.Dispose();
            throw;
        }
    }

    static T Track<T>(List<IDisposable> list, T item) where T : IDisposable
    {
        list.Add(item);
        return item;
    }

    /// <summary>Reads a model only if it has the pinned size, then checks the hash of what was read.</summary>
    static string? TryRead(string directory, ModelPin pin, out byte[] bytes)
    {
        bytes = [];
        string path = Path.Combine(directory, pin.File);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != pin.Bytes)
                return $"model-size-mismatch {pin.File}";
            var buffer = new byte[pin.Bytes];
            stream.ReadExactly(buffer);
            if (!Convert.ToHexString(SHA256.HashData(buffer)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return $"model-hash-mismatch {pin.File}";
            bytes = buffer;
            return null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return $"model-missing {pin.File}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"model-unreadable {pin.File}";
        }
    }

    public VadState NewVad() => new();

    /// <summary>The detector's input, filled for each question (one thread asks at a time, like the rest of this class).</summary>
    readonly float[] _vadInput = new float[512];

    /// <summary>Probability (0..1) that a 512-sample chunk of 16 kHz audio is speech.</summary>
    public float SpeechProbability(VadState state, ReadOnlySpan<float> chunk)
    {
        float[] sound = chunk.Length == _vadInput.Length ? _vadInput : new float[chunk.Length];
        chunk.CopyTo(sound);
        using var input = OrtValue.CreateTensorValueFromMemory(sound, [1, chunk.Length]);
        using var h = OrtValue.CreateTensorValueFromMemory(state.H, [2, 1, 64]);
        using var c = OrtValue.CreateTensorValueFromMemory(state.C, [2, 1, 64]);
        using var outputs = _vad.Run(_run, ["input", "sr", "h", "c"], [input, _sampleRate, h, c], ["output", "hn", "cn"]);
        outputs[1].GetTensorDataAsSpan<float>().CopyTo(state.H);
        outputs[2].GetTensorDataAsSpan<float>().CopyTo(state.C);
        return outputs[0].GetTensorDataAsSpan<float>()[0];
    }

    /// <summary>One 96-number embedding per 80 ms of <paramref name="audio"/> (16 kHz), padded with 0.4 s of silence each side.</summary>
    public float[][] Embed(ReadOnlySpan<float> audio)
    {
        int pad = (int)(0.4 * SampleRate);
        var x = new float[audio.Length + 2 * pad];
        for (int i = 0; i < audio.Length; i++)
            x[pad + i] = audio[i] * 32767f;

        float[] mel;
        int frames;
        using (var input = OrtValue.CreateTensorValueFromMemory(x, [1, x.Length]))
        using (var outputs = _mel.Run(_run, ["input"], [input], ["output"]))
        {
            var shape = outputs[0].GetTensorTypeAndShape().Shape;
            frames = (int)shape[2];
            mel = outputs[0].GetTensorDataAsSpan<float>().ToArray();
        }
        for (int i = 0; i < mel.Length; i++)
            mel[i] = mel[i] / 10f + 2f;
        if (frames < MelWindow)
        {
            float floor = mel.Length > 0 ? mel.Min() : 0;
            var padded = Enumerable.Repeat(floor, MelWindow * MelBands).ToArray();
            mel.CopyTo(padded, 0);
            mel = padded;
            frames = MelWindow;
        }

        int windows = (frames - MelWindow) / MelStep + 1;
        var batch = new float[windows * MelWindow * MelBands];
        for (int w = 0; w < windows; w++)
            Array.Copy(mel, w * MelStep * MelBands, batch, w * MelWindow * MelBands, MelWindow * MelBands);
        using var batchValue = OrtValue.CreateTensorValueFromMemory(batch, [windows, MelWindow, MelBands, 1]);
        using var embOut = _embedding.Run(_run, ["input_1"], [batchValue], ["conv2d_19"]);
        var flat = embOut[0].GetTensorDataAsSpan<float>();
        var result = new float[windows][];
        for (int w = 0; w < windows; w++)
            result[w] = flat.Slice(w * EmbeddingSize, EmbeddingSize).ToArray();
        return result;
    }

    public void Dispose()
    {
        _mel.Dispose();
        _embedding.Dispose();
        _vad.Dispose();
        _sampleRate.Dispose();
        _run.Dispose();
    }
}
