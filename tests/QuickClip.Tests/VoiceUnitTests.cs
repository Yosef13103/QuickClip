// Ported from Kairos 1.1.2 (2df7237c) tests/Kairos.Tests/VoiceUnitTests.cs, GPL-2.0-or-later,
// used here under GPL-3.0. Changes: xunit assertions; settings-store tests are not carried over
// (QuickClip has no voice settings yet); routing, persistence and model-pin tests added.

using System.Security.Cryptography;
using QuickClip.Recording.Voice;

namespace QuickClip.Tests;

public sealed class VoiceUnitTests
{
    static float[] Sine(double hz, int rate, double seconds, double amp = 0.5) =>
        [.. Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(amp * Math.Sin(2 * Math.PI * hz * i / rate)))];

    static double Rms(ReadOnlySpan<float> x)
    {
        double s = 0;
        foreach (float v in x)
            s += v * v;
        return Math.Sqrt(s / Math.Max(1, x.Length));
    }

    static int ZeroCrossings(ReadOnlySpan<float> x)
    {
        int n = 0;
        for (int i = 1; i < x.Length; i++)
            if ((x[i - 1] < 0) != (x[i] < 0))
                n++;
        return n;
    }

    static float[][] RandomSeq(int n, int seed)
    {
        var rnd = new Random(seed);
        return [.. Enumerable.Range(0, n).Select(_ => Enumerable.Range(0, 96).Select(_ => (float)(rnd.NextDouble() * 2 - 1)).ToArray())];
    }

    static void Near(double expected, double actual, double tolerance) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);

    [Fact]
    public void Resampler_keeps_speech_and_divides_the_rate_by_three()
    {
        var r = new Resampler48To16();
        var input = Sine(1000, 48000, 1.0);
        var output = new List<float>();
        for (int i = 0; i < input.Length; i += 480)
            output.AddRange(r.Process(input.AsSpan(i, 480)));
        Assert.Equal(16000, output.Count);
        var tail = output.Skip(1000).ToArray();
        Near(0.5 / Math.Sqrt(2), Rms(tail), 0.02);
        Near(2000.0 * tail.Length / 16000, ZeroCrossings(tail), 4);
    }

    [Fact]
    public void Resampler_removes_tones_above_eight_kilohertz()
    {
        var output = new Resampler48To16().Process(Sine(12000, 48000, 1.0));
        Assert.True(Rms(output.AsSpan(1000)) < 0.5 / Math.Sqrt(2) * 0.03);
    }

    [Fact]
    public void Wsola_changes_length_but_not_pitch()
    {
        var x = Sine(220, 16000, 1.0);
        foreach (double rate in new[] { 0.9, 1.1 })
        {
            var y = Wsola.Stretch(x, rate);
            Near(16000 / rate, y.Length, 2);
            var middle = y.AsSpan(800, y.Length - 1600);
            Near(220, ZeroCrossings(middle) / 2.0 / (middle.Length / 16000.0), 6);
        }
    }

    [Fact]
    public void Matcher_finds_the_phrase_inside_a_longer_sequence()
    {
        var phrase = RandomSeq(15, 1);
        var query = RandomSeq(10, 2).Concat(phrase).Concat(RandomSeq(10, 3)).ToArray();
        Near(0, PhraseMatcher.Cost(phrase, query), 1e-6);
        Assert.True(PhraseMatcher.Cost(phrase, RandomSeq(35, 4)) > 0.5);
        Assert.True(double.IsPositiveInfinity(PhraseMatcher.Cost(phrase, RandomSeq(5, 9))));
    }

    [Fact]
    public void Matcher_can_ask_the_phrase_to_start_near_the_beginning()
    {
        var phrase = RandomSeq(15, 1);
        var first = phrase.Concat(RandomSeq(20, 2)).ToArray();
        var later = RandomSeq(40, 3).Concat(phrase).ToArray();
        Near(0, PhraseMatcher.Cost(phrase, first, maxStart: 5), 1e-6);
        Assert.True(PhraseMatcher.Cost(phrase, later, maxStart: 5) > 0.3);
        Near(0, PhraseMatcher.Cost(phrase, later), 1e-6);
    }

    [Fact]
    public void Matcher_tolerates_speaking_faster_or_slower()
    {
        var phrase = RandomSeq(16, 5);
        var slower = phrase.SelectMany((f, i) => i % 2 == 0 ? new[] { f, f } : [f]).ToArray();
        var faster = phrase.Where((_, i) => i % 3 != 2).ToArray();
        Assert.True(PhraseMatcher.Cost(phrase, slower) < 0.01);
        Assert.True(PhraseMatcher.Cost(phrase, faster) < 0.01);
    }

    [Fact]
    public void Score_is_the_mean_of_the_two_closest_templates()
    {
        var a = RandomSeq(12, 6);
        var b = RandomSeq(12, 7);
        Near(0, PhraseMatcher.Score([a, a, b], a), 1e-6);
        Near(PhraseMatcher.Cost(b, a) / 2, PhraseMatcher.Score([a, b], a), 1e-6);
    }

    [Fact]
    public void Match_strength_is_full_well_below_the_threshold_and_empty_far_above()
    {
        Near(1, PhraseMatcher.Strength(0.03, 0.06), 1e-9);
        Near(0.6, PhraseMatcher.Strength(0.06, 0.06), 1e-9);
        Near(0, PhraseMatcher.Strength(0.2, 0.06), 1e-9);
    }

    static List<float[]> Feed(VoiceSegmenter seg, int chunks, float prob)
    {
        var found = new List<float[]>();
        var chunk = new float[VoiceSegmenter.Chunk];
        for (int i = 0; i < chunks; i++)
            found.AddRange(seg.Push(chunk, prob));
        return found;
    }

    const int Hangover = VoiceSegmenter.HangoverChunks;

    [Fact]
    public void Segmenter_checks_a_phrase_said_on_its_own()
    {
        var seg = new VoiceSegmenter();
        Assert.Equal(0, Feed(seg, 10, 0.05f).Count + Feed(seg, 30, 0.9f).Count);
        Assert.Empty(Feed(seg, Hangover - 1, 0.05f));
        var found = Feed(seg, 1, 0.05f);
        Assert.Single(found);
        Assert.Equal((VoiceSegmenter.PreRollChunks + 30 + Hangover) * VoiceSegmenter.Chunk, found[0].Length);
    }

    [Fact]
    public void Segmenter_keeps_a_phrase_with_a_comma_pause_together()
    {
        var seg = new VoiceSegmenter();
        var found = Feed(seg, 10, 0.05f).Concat(Feed(seg, 15, 0.9f)).Concat(Feed(seg, 18, 0.05f))
            .Concat(Feed(seg, 15, 0.9f)).Concat(Feed(seg, 40, 0.05f)).ToList();
        Assert.Equal((VoiceSegmenter.PreRollChunks + 15 + 18 + 15 + Hangover) * VoiceSegmenter.Chunk, found[0].Length);
        Assert.Equal(2, found.Count);
    }

    [Fact]
    public void Segmenter_checks_the_start_of_talk_so_the_phrase_said_first_counts()
    {
        var seg = new VoiceSegmenter { HeadChunks = 60 };
        Feed(seg, 10, 0.05f);
        var head = Feed(seg, 200, 0.9f);
        Assert.Single(head);
        Assert.Equal((VoiceSegmenter.PreRollChunks + 60) * VoiceSegmenter.Chunk, head[0].Length);
        Assert.Empty(Feed(seg, 100, 0.9f));
    }

    [Fact]
    public void Segmenter_starts_again_after_a_breath_but_not_inside_a_sentence()
    {
        var seg = new VoiceSegmenter { HeadChunks = 60 };
        Feed(seg, 10, 0.05f);
        Feed(seg, 120, 0.9f);
        Assert.Equal(0, Feed(seg, VoiceSegmenter.BreathChunks - 1, 0.05f).Count + Feed(seg, 80, 0.9f).Count);
        Feed(seg, VoiceSegmenter.BreathChunks, 0.05f);
        var after = Feed(seg, 80, 0.9f);
        Assert.Single(after);
        Assert.Equal((VoiceSegmenter.BreathChunks + 60) * VoiceSegmenter.Chunk, after[0].Length);
        Assert.Empty(Feed(seg, 40, 0.05f));
    }

    [Fact]
    public void Segmenter_keeps_a_breath_when_a_doubtful_chunk_comes_before_the_next_words()
    {
        var seg = new VoiceSegmenter { HeadChunks = 60 };
        Feed(seg, 10, 0.05f);
        Feed(seg, 120, 0.9f);
        Feed(seg, VoiceSegmenter.BreathChunks + 2, 0.05f);
        Feed(seg, 1, 0.4f);
        var after = Feed(seg, 80, 0.9f);
        Assert.Single(after);
        Assert.Equal((VoiceSegmenter.PreRollChunks + 60) * VoiceSegmenter.Chunk, after[0].Length);
    }

    [Fact]
    public void Enrollment_segmenter_hands_over_a_long_sample_so_it_can_be_called_too_long()
    {
        var seg = new VoiceSegmenter(enrolling: true);
        Feed(seg, 10, 0.05f);
        int during = Feed(seg, 150, 0.9f).Count;
        var found = Feed(seg, 40, 0.05f);
        Assert.Equal(0, during);
        Assert.Single(found);
    }

    [Fact]
    public void Enrollment_segmenter_keeps_a_comma_pause_inside_one_sample()
    {
        var seg = new VoiceSegmenter(enrolling: true);
        int count = Feed(seg, 10, 0.05f).Count + Feed(seg, 15, 0.9f).Count + Feed(seg, 18, 0.05f).Count + Feed(seg, 15, 0.9f).Count;
        var found = Feed(seg, 40, 0.05f);
        Assert.Equal(0, count);
        Assert.Single(found);
        Assert.Equal((VoiceSegmenter.PreRollChunks + 15 + 18 + 15 + Hangover) * VoiceSegmenter.Chunk, found[0].Length);
    }

    [Fact]
    public void An_accepted_phrase_always_keeps_strict_below_the_cap()
    {
        Assert.True(VoiceThresholds.Threshold(VoiceSensitivity.Strict, VoicePhrase.MaxSpread) < VoiceThresholds.MaxThreshold);
        Assert.True(VoicePhrase.MaxSpread >= 0.064);
        Assert.True(VoicePhrase.MaxSpread < 0.074);
    }

    [Fact]
    public void Loose_samples_are_asked_again_twice_then_kept_with_a_warning()
    {
        Assert.Equal(EnrollVerdict.Keep, VoicePhrase.Verdict(0.045, retries: 0));
        Assert.Equal(EnrollVerdict.SayAgain, VoicePhrase.Verdict(0.065, retries: 0));
        Assert.Equal(EnrollVerdict.SayAgain, VoicePhrase.Verdict(0.065, retries: 1));
        Assert.Equal(EnrollVerdict.KeepLoose, VoicePhrase.Verdict(0.065, retries: 2));
        Assert.Equal(EnrollVerdict.SayAgain, VoicePhrase.Verdict(0.074, retries: 5));
        Assert.True(VoiceThresholds.Threshold(VoiceSensitivity.Normal, VoicePhrase.TightSpread) <= VoiceThresholds.MaxThreshold);
    }

    [Fact]
    public void Normal_sensitivity_has_the_measured_floor_and_strict_is_stricter()
    {
        Near(0.060, VoiceThresholds.Threshold(VoiceSensitivity.Normal), 1e-9);
        Assert.True(VoiceThresholds.Threshold(VoiceSensitivity.Strict) < VoiceThresholds.Threshold(VoiceSensitivity.Easy));
    }

    [Fact]
    public void Threshold_follows_how_much_the_users_own_samples_vary()
    {
        Near(0.060, VoiceThresholds.Threshold(VoiceSensitivity.Normal, spread: 0.02), 1e-9);
        double normal = VoiceThresholds.Threshold(VoiceSensitivity.Normal, spread: 0.052);
        Assert.InRange(normal, 0.085, 0.105);
        double strict = VoiceThresholds.Threshold(VoiceSensitivity.Strict, 0.052), easy = VoiceThresholds.Threshold(VoiceSensitivity.Easy, 0.052);
        Assert.True(strict < normal && normal < easy);
        Assert.True(VoiceThresholds.Threshold(VoiceSensitivity.Easy, 0.2) <= VoiceThresholds.MaxThreshold);
        Assert.True(VoiceThresholds.Threshold(VoiceSensitivity.Easy, 0.064) <= 0.100);
    }

    [Fact]
    public void Routing_hears_only_scores_under_the_threshold_and_waits_out_the_cooldown()
    {
        Assert.False(VoiceRouting.Heard(null, 0.06));
        Assert.True(VoiceRouting.Heard(0.059, 0.06));
        Assert.False(VoiceRouting.Heard(0.06, 0.06));
        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(VoiceRouting.Ready(DateTime.MinValue, now));
        Assert.False(VoiceRouting.Ready(now - VoiceTrigger.Cooldown + TimeSpan.FromMilliseconds(1), now));
        Assert.True(VoiceRouting.Ready(now - VoiceTrigger.Cooldown, now));
    }

    [Fact]
    public void Test_mode_logs_every_score_and_listening_only_near_matches()
    {
        Assert.True(VoiceTrigger.ShouldLog("testing", 0.5, 0.06));
        Assert.True(VoiceTrigger.ShouldLog("idle", 0.089, 0.06));
        Assert.False(VoiceTrigger.ShouldLog("idle", 0.091, 0.06));
    }

    [Fact]
    public void Phrase_samples_round_trip_and_delete_in_their_own_folder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "qc-voice-" + Guid.NewGuid().ToString("N"));
        try
        {
            var samples = new[] { Sine(200, 16000, 0.5, 0.3), Sine(300, 16000, 0.6, 0.3), Sine(400, 16000, 0.7, 0.3) };
            Assert.False(VoicePhrase.HasSamples(dir));
            Assert.Empty(VoicePhrase.LoadSamples(dir));
            VoicePhrase.SaveSamples(dir, samples);
            Assert.True(VoicePhrase.HasSamples(dir));
            var loaded = VoicePhrase.LoadSamples(dir);
            Assert.Equal(3, loaded.Count);
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(samples[i].Length, loaded[i].Length);
                Assert.True(samples[i].Zip(loaded[i]).All(p => Math.Abs(p.First - p.Second) < 1e-4));
            }
            VoicePhrase.DeleteSamples(dir);
            Assert.False(VoicePhrase.HasSamples(dir));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Trim_cuts_leading_and_trailing_quiet()
    {
        var tone = Sine(440, 16000, 0.5, 0.5);
        var padded = new float[8000].Concat(tone).Concat(new float[8000]).ToArray();
        var trimmed = VoicePhrase.Trim(padded);
        Assert.InRange(trimmed.Length, tone.Length, tone.Length + 4096);
        var tiny = new float[1000];
        Assert.Same(tiny, VoicePhrase.Trim(tiny));
    }

    [Fact]
    public void Models_are_refused_unless_every_pinned_file_matches()
    {
        string dir = Path.Combine(Path.GetTempPath(), "qc-voice-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal("model-missing melspectrogram.onnx", SpeechModels.Verify(dir));
            Assert.False(SpeechModels.Available(dir));

            var mel = SpeechModels.Pins[0];
            string path = Path.Combine(dir, mel.File);
            File.WriteAllBytes(path, new byte[16]);
            Assert.Equal("model-size-mismatch melspectrogram.onnx", SpeechModels.Verify(dir));

            File.WriteAllBytes(path, new byte[mel.Bytes]);
            Assert.Equal("model-hash-mismatch melspectrogram.onnx", SpeechModels.Verify(dir));
            var refused = Assert.Throws<InvalidDataException>(() => new SpeechModels(dir));
            Assert.Equal("model-hash-mismatch melspectrogram.onnx", refused.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Model_pins_are_full_sha256_hashes()
    {
        Assert.Equal(["melspectrogram.onnx", "embedding_model.onnx", "silero_vad.onnx"], SpeechModels.Pins.Select(p => p.File));
        foreach (var pin in SpeechModels.Pins)
        {
            Assert.Equal(SHA256.HashSizeInBytes * 2, pin.Sha256.Length);
            Assert.Matches("^[0-9A-F]+$", pin.Sha256);
            Assert.True(pin.Bytes > 0);
        }
    }
}
