using System.Text.Json;
using QuickClip.Recording.Voice;

namespace QuickClip.Tests;

/// <summary>P17-01D: phrase-clip preferences and the audio-free enrolled-phrase profile. No models, no microphone.</summary>
public sealed class VoicePreferencesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "qc-voice-profile-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Fresh_and_older_profiles_are_opted_out_at_normal()
    {
        foreach (var settings in new[] { new AppSettings(), AppSettings.Parse("""{"BufferSeconds":90}"""), AppSettings.Parse("""{"Voice":null}""") })
        {
            Assert.NotNull(settings.Voice);
            Assert.False(settings.Voice.Enabled);
            Assert.Equal(VoiceSensitivity.Normal, settings.Voice.Sensitivity);
        }
        Assert.Equal(90, AppSettings.Parse("""{"BufferSeconds":90}""").BufferSeconds);
    }

    [Theory]
    [InlineData("Strict")]
    [InlineData("Normal")]
    [InlineData("Easy")]
    public void Opt_in_and_sensitivity_round_trip_with_stable_names(string name)
    {
        var settings = AppSettings.Parse($$$"""{"Voice":{"Enabled":true,"Sensitivity":"{{{name}}}"}}""");
        Assert.True(settings.Voice.Enabled);
        Assert.Equal(Enum.Parse<VoiceSensitivity>(name), settings.Voice.Sensitivity);

        using var json = JsonDocument.Parse(settings.ToJson());
        var voice = json.RootElement.GetProperty("Voice");
        Assert.Equal(JsonValueKind.True, voice.GetProperty("Enabled").ValueKind);
        Assert.Equal(name, voice.GetProperty("Sensitivity").GetString());
        Assert.Equal(2, voice.EnumerateObject().Count());

        var again = AppSettings.Parse(settings.ToJson());
        Assert.True(again.Voice.Enabled);
        Assert.Equal(settings.Voice.Sensitivity, again.Voice.Sensitivity);
    }

    [Theory]
    [InlineData("""{"Voice":{"Enabled":"true","Sensitivity":"Loose"},"BufferSeconds":75}""")]
    [InlineData("""{"Voice":{"Enabled":1,"Sensitivity":7},"BufferSeconds":75}""")]
    [InlineData("""{"Voice":{"Enabled":null,"Sensitivity":"2"},"BufferSeconds":75}""")]
    [InlineData("""{"Voice":{"Enabled":{},"Sensitivity":[]},"BufferSeconds":75}""")]
    [InlineData("""{"Voice":"on","BufferSeconds":75}""")]
    [InlineData("""{"Voice":[true],"BufferSeconds":75}""")]
    [InlineData("""{"Voice":true,"BufferSeconds":75}""")]
    public void Malformed_values_stay_off_and_keep_the_rest_of_the_profile(string json)
    {
        var settings = AppSettings.Parse(json);
        Assert.False(settings.Voice.Enabled);
        Assert.Equal(VoiceSensitivity.Normal, settings.Voice.Sensitivity);
        Assert.Equal(75, settings.BufferSeconds);
    }

    [Fact]
    public void Defined_numbers_are_read_and_unknown_fields_are_dropped()
    {
        var settings = AppSettings.Parse("""{"Voice":{"Enabled":true,"Sensitivity":0,"ModelsDir":"C:\\x","Samples":[0.1,0.2]}}""");
        Assert.True(settings.Voice.Enabled);
        Assert.Equal(VoiceSensitivity.Strict, settings.Voice.Sensitivity);
        string written = settings.ToJson();
        Assert.DoesNotContain("ModelsDir", written);
        Assert.DoesNotContain("Samples", written);
    }

    [Fact]
    public void An_out_of_range_sensitivity_set_in_code_is_written_as_normal()
    {
        var settings = new AppSettings();
        settings.Voice.Sensitivity = (VoiceSensitivity)42;
        Assert.Equal(VoiceSensitivity.Normal, AppSettings.Parse(settings.ToJson()).Voice.Sensitivity);
        Assert.Equal(VoiceSensitivity.Normal, VoiceClipSettings.Normalize((VoiceSensitivity)(-1)));
    }

    // ------------------------------------------------------------------ enrolled phrase profile

    static VoicePhrase Phrase(int frames = 30, double spread = 0.05, int worst = 1, double seconds = 1.2)
    {
        var random = new Random(17);
        var templates = new List<float[][]>();
        for (int t = 0; t < VoicePhraseProfile.TemplateCount; t++)
        {
            var template = new float[frames + t][];
            for (int f = 0; f < template.Length; f++)
            {
                template[f] = new float[SpeechModels.EmbeddingSize];
                for (int i = 0; i < SpeechModels.EmbeddingSize; i++)
                    template[f][i] = (float)(random.NextDouble() * 2 - 1);
            }
            templates.Add(template);
        }
        return VoicePhrase.FromTemplates(templates, spread, worst, seconds);
    }

    [Fact]
    public void A_missing_profile_loads_as_missing()
    {
        Assert.False(VoicePhraseProfile.Exists(_dir));
        var load = VoicePhraseProfile.Load(_dir);
        Assert.Equal(VoiceProfileState.Missing, load.State);
        Assert.Null(load.Phrase);
    }

    [Fact]
    public void A_saved_phrase_loads_back_exactly_and_holds_no_audio()
    {
        var phrase = Phrase();
        VoicePhraseProfile.Save(_dir, phrase);

        Assert.Equal(VoicePhraseProfile.FileName, Path.GetFileName(Assert.Single(Directory.GetFiles(_dir))));
        Assert.False(VoicePhrase.HasSamples(_dir));
        Assert.Empty(Directory.GetFiles(_dir, "*.wav"));

        var load = VoicePhraseProfile.Load(_dir);
        Assert.Equal(VoiceProfileState.Ready, load.State);
        var back = Assert.IsType<VoicePhrase>(load.Phrase);
        Assert.Equal(phrase.Spread, back.Spread);
        Assert.Equal(phrase.WorstSample, back.WorstSample);
        Assert.Equal(phrase.Seconds, back.Seconds);
        Assert.Equal(phrase.Templates.Count, back.Templates.Count);
        for (int t = 0; t < phrase.Templates.Count; t++)
        {
            Assert.Equal(phrase.Templates[t].Length, back.Templates[t].Length);
            for (int f = 0; f < phrase.Templates[t].Length; f++)
                Assert.Equal(phrase.Templates[t][f], back.Templates[t][f]);
        }
        Assert.Equal(PhraseMatcher.Score(phrase.Templates, phrase.Templates[0]), PhraseMatcher.Score(back.Templates, back.Templates[0]));

        VoicePhraseProfile.Delete(_dir);
        Assert.Equal(VoiceProfileState.Missing, VoicePhraseProfile.Load(_dir).State);
        VoicePhraseProfile.Delete(_dir); // already gone: no throw
    }

    [Fact]
    public void Saving_again_replaces_the_profile_and_leaves_no_temporary_file()
    {
        VoicePhraseProfile.Save(_dir, Phrase(spread: 0.04));
        VoicePhraseProfile.Save(_dir, Phrase(spread: 0.06));
        Assert.Equal(0.06, VoicePhraseProfile.Load(_dir).Phrase!.Spread);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(0)]     // magic
    [InlineData(4)]     // version
    [InlineData(10)]    // mel pin hash
    [InlineData(80)]    // worst sample
    [InlineData(200)]   // a template value
    [InlineData(-1)]    // the checksum itself
    public void Any_flipped_byte_fails_closed(int offset)
    {
        VoicePhraseProfile.Save(_dir, Phrase());
        string path = VoicePhraseProfile.PathIn(_dir);
        var bytes = File.ReadAllBytes(path);
        bytes[offset < 0 ? bytes.Length + offset : offset] ^= 0x5A;
        File.WriteAllBytes(path, bytes);

        var load = VoicePhraseProfile.Load(_dir);
        Assert.Equal(VoiceProfileState.Corrupt, load.State);
        Assert.Null(load.Phrase);
    }

    [Fact]
    public void Truncated_empty_or_oversized_files_fail_closed()
    {
        VoicePhraseProfile.Save(_dir, Phrase());
        string path = VoicePhraseProfile.PathIn(_dir);
        var bytes = File.ReadAllBytes(path);
        foreach (var bad in new[] { bytes[..^1], bytes[..40], Array.Empty<byte>(), new byte[(1 << 20) + 1] })
        {
            File.WriteAllBytes(path, bad);
            Assert.Equal(VoiceProfileState.Corrupt, VoicePhraseProfile.Load(_dir).State);
        }
    }

    /// <summary>A consistent file (valid checksum) whose fields break a bound: rebuilt here, re-hashed, then loaded.</summary>
    static byte[] Rehashed(byte[] valid, Action<byte[]> edit)
    {
        var body = valid[..^32];
        edit(body);
        return [.. body, .. System.Security.Cryptography.SHA256.HashData(body)];
    }

    [Fact]
    public void A_profile_made_by_other_models_or_a_newer_version_is_incompatible()
    {
        VoicePhraseProfile.Save(_dir, Phrase());
        var valid = File.ReadAllBytes(VoicePhraseProfile.PathIn(_dir));
        Assert.Equal(VoiceProfileState.Incompatible, VoicePhraseProfile.Parse(Rehashed(valid, b => b[8] ^= 1)).State);   // mel pin
        Assert.Equal(VoiceProfileState.Incompatible, VoicePhraseProfile.Parse(Rehashed(valid, b => b[40] ^= 1)).State);  // embedding pin
        Assert.Equal(VoiceProfileState.Incompatible, VoicePhraseProfile.Parse(Rehashed(valid, b => b[4] = 2)).State);    // version
        Assert.Equal(VoiceProfileState.Ready, VoicePhraseProfile.Parse(Rehashed(valid, _ => { })).State);
    }

    [Fact]
    public void Consistent_files_outside_the_bounds_are_corrupt()
    {
        VoicePhraseProfile.Save(_dir, Phrase());
        var valid = File.ReadAllBytes(VoicePhraseProfile.PathIn(_dir));
        const int spreadAt = 72, worstAt = 80, secondsAt = 84, countAt = 92, firstFramesAt = 96, firstWidthAt = 100, firstValueAt = 104;
        void Put(byte[] b, int at, int v) => BitConverter.TryWriteBytes(b.AsSpan(at), v);
        void PutD(byte[] b, int at, double v) => BitConverter.TryWriteBytes(b.AsSpan(at), v);

        Assert.Equal(0.05, BitConverter.ToDouble(valid, spreadAt)); // the layout the offsets assume
        foreach (var edit in new Action<byte[]>[]
        {
            b => PutD(b, spreadAt, double.NaN),
            b => PutD(b, spreadAt, VoicePhrase.MaxSpread + 0.001),
            b => PutD(b, spreadAt, -0.01),
            b => Put(b, worstAt, 3),
            b => Put(b, worstAt, -2),
            b => PutD(b, secondsAt, VoicePhrase.MaxSeconds + 0.1),
            b => PutD(b, secondsAt, 0.1),
            b => PutD(b, secondsAt, double.PositiveInfinity),
            b => Put(b, countAt, 8),
            b => Put(b, countAt, int.MaxValue),
            b => Put(b, firstFramesAt, 0),
            b => Put(b, firstFramesAt, VoicePhraseProfile.MaxFrames + 1),
            b => Put(b, firstFramesAt, -5),
            b => Put(b, firstWidthAt, 95),
            b => BitConverter.TryWriteBytes(b.AsSpan(firstValueAt), float.NaN),
            b => BitConverter.TryWriteBytes(b.AsSpan(firstValueAt), float.NegativeInfinity),
        })
        {
            var load = VoicePhraseProfile.Parse(Rehashed(valid, edit));
            Assert.Equal(VoiceProfileState.Corrupt, load.State);
            Assert.Null(load.Phrase);
        }
        // Trailing bytes inside the checksummed body.
        byte[] longer = [.. valid[..^32], 0];
        Assert.Equal(VoiceProfileState.Corrupt, VoicePhraseProfile.Parse([.. longer, .. System.Security.Cryptography.SHA256.HashData(longer)]).State);
    }

    [Fact]
    public void A_phrase_that_would_not_load_is_never_written()
    {
        Assert.Throws<ArgumentException>(() => VoicePhraseProfile.Save(_dir, Phrase(spread: VoicePhrase.MaxSpread * 2)));
        Assert.Throws<ArgumentException>(() => VoicePhraseProfile.Save(_dir, Phrase(frames: VoicePhraseProfile.MaxFrames)));
        Assert.Throws<ArgumentException>(() => VoicePhraseProfile.Save(_dir, Phrase(seconds: double.NaN)));
        Assert.Throws<ArgumentException>(() =>
            VoicePhraseProfile.Save(_dir, VoicePhrase.FromTemplates([new float[1][] { new float[SpeechModels.EmbeddingSize] }], 0.05, 0, 1)));
        Assert.False(Directory.Exists(_dir) && Directory.EnumerateFileSystemEntries(_dir).Any());
    }

    [Fact]
    public void A_locked_profile_is_unreadable()
    {
        VoicePhraseProfile.Save(_dir, Phrase());
        using var hold = new FileStream(VoicePhraseProfile.PathIn(_dir), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(VoiceProfileState.Unreadable, VoicePhraseProfile.Load(_dir).State);
    }
}
