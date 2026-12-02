// Opt-in model and fixture tests for the voice clip core. Adapted from Kairos 1.1.2 (2df7237c)
// tests/Kairos.Tests/VoiceModelTests.cs, VoiceTriggerTests.cs and VoiceEvalTests.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Changes: xUnit; only the clip phrase (Kairos's screenshot
// phrase is not carried over); the microphone is authorized explicitly; enrollment and test mode are
// also checked never to raise Triggered or rewrite the saved samples; models and fixtures are not in
// this repository and are read only from the folders named below, each file pinned by size and SHA-256.
//
// QUICKCLIP_VOICE_MODELS   folder with the three pinned ONNX models (SpeechModels.Pins).
// QUICKCLIP_VOICE_FIXTURES folder with Kairos 1.1.2's tests/Kairos.Tests/Fixtures/Voice WAVs (synthetic
//                          Windows text-to-speech, 16 kHz mono; no recorded human voice), pinned below.
// QUICKCLIP_VOICE_EVAL     optional folder made by Kairos tools/make-voice-eval.ps1 (generated locally, not pinned).
// Without them every test here is skipped: default runs stay model- and microphone-free.

using System.Security.Cryptography;
using QuickClip.Recording.Voice;

namespace QuickClip.Tests;

internal sealed class VoiceFixtureFactAttribute : FactAttribute
{
    public VoiceFixtureFactAttribute(bool eval = false)
    {
        if (VoiceFixtures.ModelsDir is null || VoiceFixtures.FixturesDir is null)
            Skip = "Set QUICKCLIP_VOICE_MODELS and QUICKCLIP_VOICE_FIXTURES to run the voice model tests.";
        else if (eval && VoiceFixtures.EvalDir is null)
            Skip = "Set QUICKCLIP_VOICE_EVAL to a folder made by Kairos tools/make-voice-eval.ps1.";
    }
}

internal static class VoiceFixtures
{
    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    public static string? ModelsDir => Env("QUICKCLIP_VOICE_MODELS");
    public static string? FixturesDir => Env("QUICKCLIP_VOICE_FIXTURES");
    public static string? EvalDir => Env("QUICKCLIP_VOICE_EVAL");

    /// <summary>
    /// The test collection of every class that uses the shared <see cref="Models"/>: one instance answers one thread at a
    /// time, so those classes must not run in parallel.
    /// </summary>
    public const string SharedModels = "Shared voice models";

    /// <summary>Kairos 1.1.2 (2df7237c) tests/Kairos.Tests/Fixtures/Voice, byte for byte.</summary>
    static readonly Dictionary<string, (long Bytes, string Sha256)> Pins = new()
    {
        ["chat_v1_1"] = (165166, "7871B647AE8448DDE9F5CD6C5CBEE49B899E5B536D11B2C193D70610343B11DC"),
        ["chat_v1_2"] = (116846, "44D5B76B42636281092E8615EDA8EBD6E3F82CD87581AA52524FF68C9CF628B4"),
        ["chat_v2_3"] = (125326, "EF9EA9C5BECEBD389CC6DB44D031F364B2BEE68CB0E5478E5616994237DB4194"),
        ["near_v1_1"] = (43406, "D7F3ED61947456D91BD48B838071DE9541DCC92FB15482B72849479FB626EC1E"),
        ["near_v1_12"] = (58446, "16463C3A30D16049162D64CD10FA61685138A9A22F9C441E9BF646F0C0886FF3"),
        ["near_v1_2"] = (41966, "FB5F27717C07CCDECFE1B029103C856DA7F0F46A81F6906274ED32413AD07339"),
        ["near_v1_3"] = (43086, "73FAA1D13F94DCEA192E6FCB5F516280F0F0EB26497B6AA7A9E6A9FF55BFBBF9"),
        ["near_v1_4"] = (58126, "42C90938D51FF3E399B0AA166D2EDDB5FC0A5876B453FE1C0E79B947F0AE6883"),
        ["near_v1_5"] = (69006, "F5018DDD9AE9C52AEE895B4AECB541149584BDCC52693FF46EC9C822A3E97025"),
        ["pos_ar_v2_r0"] = (88686, "BDC29AD3684BBA0D9F2E14D27ED338CA412A15F578FC57122EABBBE38701AC49"),
        ["pos_ar_v2_r1"] = (79726, "B2A0D2FE30B332A2390BB980FA64A76FCB53EB0B92388EE2436915EBD6634EDC"),
        ["pos_ar_v2_r2"] = (72206, "FE47A7418FA6FA749106C322B55E438B4ACB0B57477BC60CDB504AE4677D08BE"),
        ["pos_ar_v2_r3"] = (63886, "98C8ADDB254403358C146617CBCB0231A1AFC3FD2A8908CBF142C97C64924ECD"),
        ["pos_ar_v2_r4"] = (57646, "2E0C61F1A0140A2E0454D09BE549022B90F75B886DC875A4CC49BBB5FE2F4AD9"),
        ["pos_en_v1_r0"] = (86606, "2CD80583FE83EB007EDE85B6E8DE8F03AD089EEE26FD598181DF1C0460A732CB"),
        ["pos_en_v1_r1"] = (77326, "CCB5827FBBD2E023EB329DE95C04C66CD8F37C72D2F501A04AF7AB8310633777"),
        ["pos_en_v1_r2"] = (70286, "E30F33F7FB9BFC9129A942E0382EEFF80758897D1A5FFC0124D75AD02B33B78F"),
        ["pos_en_v1_r3"] = (61966, "FF6083FB790C73D81D8830A14B41B27F4B6A348C76049CD465C2500F08C9A0BF"),
        ["pos_en_v1_r4"] = (55514, "654FFB3EBAFA1A18D38737F550953E9F400D1D058E254AE31C89BBBFEF67BB6F"),
    };

    static readonly Dictionary<string, float[]> Cache = [];

    /// <summary>A pinned fixture (16 kHz mono); a wrong or missing file fails the test instead of skipping it.</summary>
    public static float[] Load(string name)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var cached))
                return cached;
            var (bytes, sha) = Pins[name];
            string path = Path.Combine(FixturesDir!, name + ".wav");
            var data = File.ReadAllBytes(path);
            Assert.True(data.Length == bytes, $"{name}.wav: {data.Length} bytes, pinned {bytes}");
            Assert.True(Convert.ToHexString(SHA256.HashData(data)) == sha, $"{name}.wav: SHA-256 differs from the pin");
            return Cache[name] = WavFile.Read(path);
        }
    }

    static readonly Lazy<SpeechModels> Shared = new(() =>
    {
        Assert.Null(SpeechModels.Verify(ModelsDir!));
        return new SpeechModels(ModelsDir!);
    });

    /// <summary>One model set for the direct model tests (xUnit runs one class's tests one at a time).</summary>
    public static SpeechModels Models => Shared.Value;

    public static VoicePhrase Enroll(string lang, string voice) =>
        VoicePhrase.Build(Models, [.. new[] { 1, 2, 3 }.Select(r => Load($"pos_{lang}_{voice}_r{r}"))]);

    public static string TempDir() => Path.Combine(Path.GetTempPath(), "qc-voice-fixture-" + Guid.NewGuid().ToString("N"));
}

/// <summary>The real ONNX models on the pinned synthetic-voice fixtures.</summary>
[Collection(VoiceFixtures.SharedModels)]
public sealed class VoiceModelFixtureTests
{
    static readonly double Normal = VoiceThresholds.Threshold(VoiceSensitivity.Normal);
    static float[] Load(string name) => VoiceFixtures.Load(name);

    [VoiceFixtureFact]
    public void Model_and_fixture_pins_hold()
    {
        Assert.Null(SpeechModels.Verify(VoiceFixtures.ModelsDir!));
        foreach (string name in new[] { "chat_v1_1", "chat_v1_2", "chat_v2_3", "near_v1_1", "near_v1_12", "near_v1_2", "near_v1_3",
                     "near_v1_4", "near_v1_5", "pos_ar_v2_r0", "pos_ar_v2_r1", "pos_ar_v2_r2", "pos_ar_v2_r3", "pos_ar_v2_r4",
                     "pos_en_v1_r0", "pos_en_v1_r1", "pos_en_v1_r2", "pos_en_v1_r3", "pos_en_v1_r4" })
            Assert.True(Load(name).Length > 8000, name);
    }

    [VoiceFixtureFact]
    public void Asking_the_speech_detector_makes_no_copy_of_the_sound()
    {
        var m = VoiceFixtures.Models;
        var chunk = new float[512];
        for (int i = 0; i < chunk.Length; i++)
            chunk[i] = 0.3f * MathF.Sin(i * 0.07f);
        var state = m.NewVad();
        m.SpeechProbability(state, chunk); // warm up
        float first = m.SpeechProbability(m.NewVad(), chunk);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            m.SpeechProbability(state, chunk);
        long perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        Assert.True(perCall < 2048, $"no copy of the 2 KB of sound: {perCall} bytes per question");
        Assert.Equal(first, m.SpeechProbability(m.NewVad(), chunk));
    }

    [VoiceFixtureFact]
    public void Wav_files_round_trip_as_16_khz_mono()
    {
        var audio = Load("pos_en_v1_r2");
        Assert.True(audio.Length > 8000 && audio.Max(Math.Abs) > 0.05f, "speech loaded");
        string dir = VoiceFixtures.TempDir();
        try
        {
            string path = Path.Combine(dir, "round-trip.wav");
            Directory.CreateDirectory(dir);
            WavFile.Write(path, audio);
            var back = WavFile.Read(path);
            Assert.Equal(audio.Length, back.Length);
            Assert.True(audio.Zip(back).All(p => Math.Abs(p.First - p.Second) < 1e-3f), "samples");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [VoiceFixtureFact]
    public void Embeddings_are_96_numbers_every_80_ms()
    {
        var e = VoiceFixtures.Models.Embed(new float[16000]);
        Assert.Equal(96, e[0].Length);
        // 1 s + 0.8 s padding = 180 mel frames -> (180 - 76) / 8 + 1 windows
        Assert.InRange(e.Length, 13, 15);
    }

    [VoiceFixtureFact]
    public void Voice_detector_hears_speech_and_ignores_silence()
    {
        var m = VoiceFixtures.Models;
        static float Max(SpeechModels m, float[] audio)
        {
            var vad = m.NewVad();
            float max = 0;
            for (int i = 0; i + 512 <= audio.Length; i += 512)
                max = Math.Max(max, m.SpeechProbability(vad, audio.AsSpan(i, 512)));
            return max;
        }
        Assert.True(Max(m, Load("chat_v1_1")) > 0.8f, "speech");
        Assert.True(Max(m, new float[16000]) < 0.2f, "silence");
    }

    [VoiceFixtureFact]
    public void Trim_drops_the_silence_around_a_spoken_phrase()
    {
        var raw = Load("pos_en_v1_r2");
        var trimmed = VoicePhrase.Trim(raw);
        Assert.True(trimmed.Length < raw.Length && trimmed.Length > 8000, $"{raw.Length} -> {trimmed.Length}");
    }

    [VoiceFixtureFact]
    public void Enrolled_phrase_is_recognised_faster_slower_and_inside_a_sentence()
    {
        var m = VoiceFixtures.Models;
        var phrase = VoiceFixtures.Enroll("en", "v1");
        foreach (string name in new[] { "pos_en_v1_r0", "pos_en_v1_r4" })
        {
            double s = phrase.Score(m, Load(name));
            Assert.True(s < Normal, $"{name}: {s:F3}");
        }
        var gap = new float[2400];
        var sentence = Load("chat_v1_1")[^16000..].Concat(gap).Concat(VoicePhrase.Trim(Load("pos_en_v1_r0"))).Concat(gap).Concat(Load("chat_v1_2")[..16000]).ToArray();
        double inside = phrase.Score(m, sentence);
        Assert.True(inside < Normal, $"inside a sentence: {inside:F3}");

        var arabic = VoiceFixtures.Enroll("ar", "v2");
        foreach (string name in new[] { "pos_ar_v2_r0", "pos_ar_v2_r4" })
        {
            double s = arabic.Score(m, Load(name));
            Assert.True(s < Normal, $"{name}: {s:F3}");
        }
    }

    [VoiceFixtureFact]
    public void Samples_too_unlike_each_other_name_the_one_to_say_again()
    {
        var steady = VoiceFixtures.Enroll("en", "v1");
        Assert.True(steady.Spread > 0 && steady.Spread < 0.04, $"synthetic voice is very steady: {steady.Spread:F3}");
        Assert.True(steady.Spread <= VoicePhrase.MaxSpread, $"kept: {steady.Spread:F3}");
        var mixed = VoicePhrase.Build(VoiceFixtures.Models, [Load("pos_en_v1_r1"), Load("pos_en_v1_r2"), Load("pos_ar_v2_r1")]);
        Assert.True(mixed.Spread > VoicePhrase.MaxSpread, $"a third sample unlike the other two: {mixed.Spread:F3}");
        Assert.Equal(2, mixed.WorstSample);
    }

    [VoiceFixtureFact]
    public void Similar_words_and_chatter_do_not_match()
    {
        var m = VoiceFixtures.Models;
        var phrase = VoiceFixtures.Enroll("en", "v1");
        foreach (string name in new[] { "near_v1_1", "near_v1_2", "near_v1_3", "near_v1_4", "near_v1_5", "near_v1_12", "chat_v1_1", "chat_v1_2", "chat_v2_3" })
        {
            double s = phrase.Score(m, Load(name));
            Assert.True(s > Normal, $"{name}: {s:F3}");
        }
    }

    [VoiceFixtureFact]
    public void Enrollment_samples_are_checked_for_length_and_consistency()
    {
        var m = VoiceFixtures.Models;
        Assert.Equal(EnrollProblem.TooShort, VoicePhrase.Check(m, new float[3000], []));
        Assert.Equal(EnrollProblem.TooLong, VoicePhrase.Check(m, Load("chat_v1_1").Concat(Load("chat_v1_2")).ToArray(), []));
        var first = Load("pos_en_v1_r1");
        Assert.Equal(EnrollProblem.None, VoicePhrase.Check(m, first, []));
        Assert.Equal(EnrollProblem.None, VoicePhrase.Check(m, Load("pos_en_v1_r2"), [first]));
        Assert.Equal(EnrollProblem.Different, VoicePhrase.Check(m, Load("near_v1_4"), [first]));
        Assert.Equal(EnrollProblem.Different, VoicePhrase.Check(m, Load("near_v1_4"), [first, Load("pos_en_v1_r2")]));
    }
}

/// <summary>Fixture speech through the whole listener: 48 kHz blocks in, worker thread, VAD, matching.</summary>
public sealed class VoiceTriggerFixtureTests
{
    static float[] Load(string name) => VoiceFixtures.Load(name);

    /// <summary>16 kHz fixture as 48 kHz blocks of 480 frames, the way a microphone tap would deliver it.</summary>
    static void Say(VoiceTrigger v, float[] audio16k, double silenceAfter = 0.8)
    {
        var at48 = new float[(audio16k.Length + (int)(silenceAfter * 16000)) * 3];
        for (int i = 0; i < audio16k.Length; i++)
            at48[3 * i] = at48[3 * i + 1] = at48[3 * i + 2] = audio16k[i];
        for (int i = 0, n = 0; i + 480 <= at48.Length; i += 480, n++)
        {
            v.Feed(at48.AsSpan(i, 480));
            // The worker loads the models on the first sound; at most ~1 s of sound waits for it so the bounded
            // queue never drops the start (a block is 160 samples at 16 kHz).
            if (n % 50 == 49)
                WaitFor(() => v.BlocksReceived - v.ChunksAnalysed * VoiceSegmenter.Chunk / 160 <= 100);
        }
    }

    static bool WaitFor(Func<bool> condition, int ms = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (condition())
                return true;
            Thread.Sleep(20);
        }
        return condition();
    }

    sealed class Rig : IDisposable
    {
        public readonly string Dir = VoiceFixtures.TempDir();
        public readonly VoiceTrigger V;
        int _triggers;
        public int Triggers => Volatile.Read(ref _triggers);

        public Rig(bool savedPhrase = false)
        {
            if (savedPhrase)
                VoicePhrase.SaveSamples(Dir, [.. new[] { 1, 2, 3 }.Select(r => Load($"pos_en_v1_r{r}"))]);
            V = new VoiceTrigger(VoiceFixtures.ModelsDir!, Dir);
            V.Triggered += () => Interlocked.Increment(ref _triggers);
            V.SetMicAuthorized(true);
        }

        public void Dispose()
        {
            V.Dispose();
            if (Directory.Exists(Dir))
                Directory.Delete(Dir, recursive: true);
        }
    }

    static Dictionary<string, (long, DateTime)> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)));

    [VoiceFixtureFact]
    public void Nothing_listens_until_voice_clipping_is_on_with_a_phrase_or_one_is_being_recorded()
    {
        using var r = new Rig();
        var v = r.V;
        Assert.False(v.Listening);
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        Assert.False(v.Listening);
        Assert.True(v.StartEnroll());
        Assert.True(v.Listening);
        v.Cancel();
        Assert.False(v.Listening);
    }

    [VoiceFixtureFact]
    public void Recording_three_samples_saves_the_phrase_without_a_clip_then_saying_it_triggers_once()
    {
        using var r = new Rig();
        var v = r.V;
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        Assert.True(v.StartEnroll());
        for (int n = 1; n <= 3; n++)
        {
            Say(v, Load($"pos_en_v1_r{n}"));
            int expected = n;
            Assert.True(WaitFor(() => v.Status().Samples >= expected || v.Status().HasPhrase), $"sample {n} accepted ({v.Status().Message})");
        }
        Assert.True(WaitFor(() => v.Status().HasPhrase), "phrase ready");
        Assert.Equal("idle", v.Status().Mode);
        Assert.Equal(3, VoicePhrase.LoadSamples(r.Dir).Count);
        Assert.Equal(0, r.Triggers); // enrollment never saves a clip

        Say(v, Load("near_v1_5"));
        Say(v, Load("chat_v1_1"));
        Assert.True(WaitFor(() => v.Status().LastScore != null), "heard something");
        Thread.Sleep(500);
        Assert.Equal(0, r.Triggers); // similar words and chatter

        Say(v, Load("pos_en_v1_r0"));
        Assert.True(WaitFor(() => r.Triggers == 1), $"the phrase saves ({v.Status().LastScore})");
        Say(v, Load("pos_en_v1_r4"));
        Thread.Sleep(1500);
        Assert.True(v.Status().LastMatch, $"the second phrase was heard ({v.Status().LastScore})");
        Assert.Equal(1, r.Triggers); // cooldown
    }

    [VoiceFixtureFact]
    public void The_phrase_inside_talk_does_not_save_but_said_on_its_own_it_does()
    {
        using var r = new Rig(savedPhrase: true);
        var v = r.V;
        v.Configure(enabled: true, VoiceSensitivity.Easy);
        var gap = new float[2400]; // 0.15 s: a breath between words
        var talk = VoicePhrase.Trim(Load("chat_v1_1"))[^24000..].Concat(gap).Concat(VoicePhrase.Trim(Load("pos_en_v1_r0"))).Concat(gap)
            .Concat(VoicePhrase.Trim(Load("chat_v1_2"))[..24000]).ToArray();
        Say(v, talk, silenceAfter: 1.5);
        Thread.Sleep(1500);
        Assert.Equal(0, r.Triggers);
        Say(v, Load("pos_en_v1_r4"), silenceAfter: 1.5);
        Assert.True(WaitFor(() => r.Triggers == 1), $"said on its own: saved ({v.Status().LastScore})");
    }

    [VoiceFixtureFact]
    public void The_phrase_said_first_saves_even_when_talk_follows_at_once()
    {
        using var r = new Rig(savedPhrase: true);
        var v = r.V;
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        var talk = VoicePhrase.Trim(Load("pos_en_v1_r0")).Concat(VoicePhrase.Trim(Load("chat_v1_1"))).Concat(VoicePhrase.Trim(Load("chat_v1_2"))).ToArray();
        Say(v, talk, silenceAfter: 1.5);
        Assert.True(WaitFor(() => r.Triggers == 1), $"the phrase, then talk with no pause: saved ({v.Status().LastScore})");
    }

    [VoiceFixtureFact]
    public void The_phrase_after_a_breath_saves()
    {
        using var r = new Rig(savedPhrase: true);
        var v = r.V;
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        var breath = new float[5600]; // 0.35 s
        var talk = VoicePhrase.Trim(Load("chat_v1_1"))[^24000..].Concat(breath).Concat(VoicePhrase.Trim(Load("pos_en_v1_r4")))
            .Concat(VoicePhrase.Trim(Load("chat_v1_2"))).ToArray();
        Say(v, talk, silenceAfter: 1.5);
        Assert.True(WaitFor(() => r.Triggers == 1), $"after a breath, talk on both sides: saved ({v.Status().LastScore})");
    }

    [VoiceFixtureFact]
    public void Talk_and_near_phrases_alone_never_save()
    {
        using var r = new Rig(savedPhrase: true);
        var v = r.V;
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        var breath = new float[5600];
        // near_v1_3 first: near_v1_1 or near_v1_2 just before it is the phrase said in two parts (Kairos's note).
        foreach (string name in new[] { "chat_v1_1", "chat_v1_2", "chat_v2_3", "near_v1_3", "near_v1_1", "near_v1_2", "near_v1_4", "near_v1_5", "near_v1_12" })
            Say(v, VoicePhrase.Trim(Load(name)).Concat(breath).ToArray(), silenceAfter: 0.3);
        Say(v, [], silenceAfter: 1.5);
        Assert.True(WaitFor(() => v.Status().LastScore != null), "heard something");
        Thread.Sleep(1500);
        Assert.Equal(0, r.Triggers);
    }

    [VoiceFixtureFact]
    public void Test_mode_reports_a_match_without_saving_a_clip_or_the_phrase()
    {
        using var r = new Rig(savedPhrase: true);
        var v = r.V;
        v.Configure(enabled: false, VoiceSensitivity.Normal);
        Assert.True(v.Status().HasPhrase);
        var before = Snapshot(r.Dir);
        Assert.True(v.StartTest());
        Say(v, Load("pos_en_v1_r0"));
        Assert.True(WaitFor(() => v.Status().LastMatch), $"matched ({v.Status().LastScore})");
        Assert.Equal(0, r.Triggers);
        Assert.Equal("testing", v.Status().Mode);
        Assert.Equal(before, Snapshot(r.Dir));

        // Testing with voice clipping on saves nothing either.
        v.Configure(enabled: true, VoiceSensitivity.Normal);
        Assert.True(v.StartTest());
        Say(v, Load("pos_en_v1_r4"));
        Assert.True(WaitFor(() => v.Status().LastMatch), $"matched again ({v.Status().LastScore})");
        Thread.Sleep(500);
        Assert.Equal(0, r.Triggers);
        Assert.Equal(before, Snapshot(r.Dir));
    }

    [VoiceFixtureFact]
    public void A_different_second_sample_is_rejected_and_can_be_said_again()
    {
        using var r = new Rig();
        var v = r.V;
        Assert.True(v.StartEnroll());
        Say(v, Load("pos_en_v1_r1"));
        Assert.True(WaitFor(() => v.Status().Samples == 1), "first sample");
        Say(v, Load("near_v1_4"));
        Assert.True(WaitFor(() => v.Status().Message == "voice.err.different"), $"rejected ({v.Status().Message})");
        Assert.Equal(1, v.Status().Samples);
        Say(v, Load("pos_en_v1_r2"));
        Assert.True(WaitFor(() => v.Status().Samples == 2), "second sample after retry");
        Assert.Equal(0, r.Triggers);
    }

    [VoiceFixtureFact]
    public void Revoking_the_microphone_mid_enrollment_forgets_the_samples_and_stops_the_worker()
    {
        using var r = new Rig();
        var v = r.V;
        Assert.True(v.StartEnroll());
        Say(v, Load("pos_en_v1_r1"));
        Assert.True(WaitFor(() => v.Status().Samples == 1), "first sample");
        Assert.True(v.ModelsLoaded);
        v.SetMicAuthorized(false);
        Assert.Equal(0, v.Status().Samples);
        Assert.Equal("idle", v.Status().Mode);
        Assert.True(WaitFor(() => !v.WorkerRunning && !v.ModelsLoaded), "worker stopped and models unloaded");
        Assert.Empty(VoicePhrase.LoadSamples(r.Dir));
    }
}

/// <summary>
/// The larger generated set (two Windows voices, five speeds, ~105 s of gaming talk with near words) from Kairos
/// tools/make-voice-eval.ps1. It must neither miss the phrase nor take any talk for it.
/// </summary>
[Collection(VoiceFixtures.SharedModels)]
public sealed class VoiceEvalFixtureTests
{
    [VoiceFixtureFact(eval: true)]
    public void The_phrase_is_caught_said_first_or_after_a_breath_and_talk_never_is()
    {
        string dir = VoiceFixtures.EvalDir!;
        var m = VoiceFixtures.Models;
        foreach (string voice in new[] { "david", "zira" })
        {
            float[] Wav(string name) => WavFile.Read(Path.Combine(dir, $"{voice}-{name}.wav"));
            var phrase = VoicePhrase.Build(m, [Wav("phrase-r1"), Wav("phrase-r2"), Wav("phrase-r3")]);
            double strict = VoiceThresholds.Threshold(VoiceSensitivity.Strict, phrase.Spread);
            double easy = VoiceThresholds.Threshold(VoiceSensitivity.Easy, phrase.Spread);
            foreach (string name in new[] { "phrase-r0", "phrase-r4", "first-then-talk", "after-breath", "after-long-breath" })
            {
                double best = Scores(m, Wav(name), phrase).Min();
                Assert.True(best < strict, $"{voice} {name}: caught even at Strict ({best:F3} vs {strict:F3})");
            }
            foreach (string name in new[] { "inside-sentence", "talk" })
            {
                double best = Scores(m, Wav(name), phrase).Min();
                Assert.True(best > easy, $"{voice} {name}: never taken for the phrase, even at Easy ({best:F3} vs {easy:F3})");
            }
        }
    }

    /// <summary>Each start the listener checks in <paramref name="at16"/> (as 48 kHz, resampled), scored.</summary>
    static List<double> Scores(SpeechModels m, float[] at16, VoicePhrase phrase)
    {
        var resampler = new Resampler48To16();
        var at48 = at16.Concat(new float[24000]).SelectMany(x => new[] { x, x, x }).ToArray();
        var audio = new List<float>();
        for (int b = 0; b + 480 <= at48.Length; b += 480)
            audio.AddRange(resampler.Process(at48.AsSpan(b, 480)));
        var segmenter = new VoiceSegmenter { HeadChunks = VoiceSegmenter.HeadFor(phrase.Seconds) };
        var vad = m.NewVad();
        var chunk = new float[VoiceSegmenter.Chunk];
        var scores = new List<double> { double.PositiveInfinity };
        for (int i = 0; i + VoiceSegmenter.Chunk <= audio.Count; i += VoiceSegmenter.Chunk)
        {
            audio.CopyTo(i, chunk, 0, VoiceSegmenter.Chunk);
            foreach (var segment in segmenter.Push(chunk, m.SpeechProbability(vad, chunk)))
                scores.Add(phrase.ScoreAtStart(m, segment, VoiceSegmenter.PhraseStartsWithin));
        }
        return scores;
    }
}
