// Gate tests for the voice trigger core. They need no models and no microphone: every
// check is about what happens before (or without) authorization. Kairos-derived code is
// GPL-2.0-or-later, used here under GPL-3.0.

using QuickClip.Recording.Voice;

namespace QuickClip.Tests;

public sealed class VoiceTriggerTests
{
    static string TempDir() => Path.Combine(Path.GetTempPath(), "qc-voice-trigger-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Nothing_listens_or_records_until_the_mic_is_authorized()
    {
        string data = TempDir(), models = TempDir();
        try
        {
            using var v = new VoiceTrigger(models, data);
            v.Configure(true, VoiceSensitivity.Normal);
            Assert.False(v.Listening);
            Assert.False(v.StartEnroll());
            Assert.False(v.StartTest());
            v.Feed(new float[480]);
            Assert.Equal(0, v.BlocksReceived);
            Assert.False(v.WorkerRunning);
            Assert.False(v.ModelsLoaded);
            var status = v.Status();
            Assert.False(status.Available);
            Assert.Equal(VoiceThresholds.Threshold(VoiceSensitivity.Normal), status.Threshold, 9);
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void Test_mode_needs_an_enrolled_phrase()
    {
        string data = TempDir(), models = TempDir();
        try
        {
            using var v = new VoiceTrigger(models, data);
            v.SetMicAuthorized(true);
            Assert.False(v.StartTest());
            Assert.False(v.Listening);
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void Deleting_the_phrase_removes_the_saved_samples()
    {
        string data = TempDir(), models = TempDir();
        try
        {
            VoicePhrase.SaveSamples(data, [new float[8000], new float[8000], new float[8000]]);
            using var v = new VoiceTrigger(models, data);
            Assert.True(v.Status().HasPhrase);
            v.DeletePhrase();
            Assert.False(v.Status().HasPhrase);
            Assert.Empty(VoicePhrase.LoadSamples(data));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }
}
