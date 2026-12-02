// Voice model packaging and resolution. Default runs need no model and no microphone: they use temporary
// folders of fake bytes, the project file and the notices the build copies. Set QUICKCLIP_VOICE_BUNDLED=1 after a
// local build with -p:QuickClipVoiceModelsDir=<pinned folder> to also check the bundled copies.

using System.Security.Cryptography;
using System.Xml.Linq;
using QuickClip.Recording.Voice;

namespace QuickClip.Tests;

internal sealed class VoiceBundledFactAttribute : FactAttribute
{
    public VoiceBundledFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_VOICE_BUNDLED") != "1")
            Skip = "Set QUICKCLIP_VOICE_BUNDLED=1 after building with -p:QuickClipVoiceModelsDir to check bundled models.";
    }
}

public class VoiceModelPackagingTests
{
    static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "qc-voice-pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "QuickClip.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("QuickClip.slnx not found above the test output.");
    }

    static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void Bundled_location_is_models_voice_next_to_the_app()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "models", "voice"), VoiceModelLocation.Bundled);
        Assert.Equal(VoiceModelLocation.Bundled, VoiceModelLocation.CheckBundled().Directory);
    }

    [Fact]
    public void Missing_folder_or_file_is_missing_not_ready()
    {
        string absent = Path.Combine(Path.GetTempPath(), "qc-voice-pack-absent-" + Guid.NewGuid().ToString("N"));
        var check = VoiceModelLocation.Check(absent);
        Assert.Equal(VoiceModelState.Missing, check.State);
        Assert.Equal("model-missing melspectrogram.onnx", check.Problem);
        Assert.False(Directory.Exists(absent));

        string dir = TempDir();
        try
        {
            Assert.Equal(VoiceModelState.Missing, VoiceModelLocation.Check(dir).State);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Wrong_size_or_wrong_bytes_is_tampered_and_never_loads()
    {
        string dir = TempDir();
        try
        {
            var mel = SpeechModels.Pins[0];
            string path = Path.Combine(dir, mel.File);
            File.WriteAllBytes(path, new byte[mel.Bytes + 1]);
            Assert.Equal(new VoiceModelCheck(VoiceModelState.Tampered, dir, "model-size-mismatch melspectrogram.onnx"),
                VoiceModelLocation.Check(dir));

            File.WriteAllBytes(path, new byte[mel.Bytes]);
            Assert.Equal(new VoiceModelCheck(VoiceModelState.Tampered, dir, "model-hash-mismatch melspectrogram.onnx"),
                VoiceModelLocation.Check(dir));
            Assert.Throws<InvalidDataException>(() => new SpeechModels(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Locked_file_is_unreadable_not_ready()
    {
        string dir = TempDir();
        try
        {
            var mel = SpeechModels.Pins[0];
            string path = Path.Combine(dir, mel.File);
            File.WriteAllBytes(path, new byte[mel.Bytes]);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(new VoiceModelCheck(VoiceModelState.Unreadable, dir, "model-unreadable melspectrogram.onnx"),
                    VoiceModelLocation.Check(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Build_pins_equal_the_runtime_pins_and_publishing_models_is_refused()
    {
        var project = XDocument.Load(Path.Combine(RepoRoot(), "src", "QuickClip", "QuickClip.csproj"));
        var buildPins = project.Descendants("QuickClipVoiceModelPin")
            .Select(e => ((string)e.Attribute("Include")!, (string)e.Attribute("Sha256")!)).ToList();
        Assert.Equal(SpeechModels.Pins.Select(p => (p.File, p.Sha256)), buildPins);

        var targets = project.Descendants("Target").ToDictionary(t => (string)t.Attribute("Name")!);
        var include = targets["IncludeVoiceModels"];
        Assert.Equal("'$(QuickClipVoiceModelsDir)' != ''", (string?)include.Attribute("Condition"));
        Assert.Single(include.Descendants("GetFileHash"));
        var refuse = targets["RefuseVoiceModelsInPublish"];
        Assert.Equal("PrepareForPublish", (string?)refuse.Attribute("BeforeTargets"));
        Assert.Equal("'$(QuickClipVoiceModelsDir)' != ''", (string?)refuse.Attribute("Condition"));
        Assert.Single(refuse.Elements("Error"));
    }

    [Fact]
    public void Build_output_carries_the_onnx_runtime_and_quickclip_notices()
    {
        string root = AppContext.BaseDirectory;
        Assert.Equal("C250D6278F0B47A6439FB7592B08B58A55EB9F535AA49A1DB63211C3F982B674",
            Sha256(Path.Combine(root, "licenses", "ONNX-Runtime-LICENSE.txt")));
        Assert.Equal("C53A76501EF60DB6F865F20599F220761201AC4057683ACEFDAB37D861B86622",
            Sha256(Path.Combine(root, "licenses", "ONNX-Runtime-ThirdPartyNotices.txt")));
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", File.ReadAllText(Path.Combine(root, "LICENSE")));
        string notices = File.ReadAllText(Path.Combine(root, "THIRD-PARTY-NOTICES.md"));
        Assert.Contains("ONNX Runtime 1.30.0", notices);
        Assert.Contains("CC BY-NC-SA 4.0", notices);
    }

    [Fact]
    public void Repository_keeps_the_model_license_texts()
    {
        string licenses = Path.Combine(RepoRoot(), "licenses");
        string apache = File.ReadAllText(Path.Combine(licenses, "Apache-2.0.txt"));
        Assert.Contains("Version 2.0, January 2004", apache);
        Assert.Contains("END OF TERMS AND CONDITIONS", apache);
        string silero = File.ReadAllText(Path.Combine(licenses, "Silero-VAD-LICENSE.txt"));
        Assert.StartsWith("MIT License", silero);
        Assert.Contains("Copyright (c) 2020-present Silero Team", silero);
    }

    [VoiceBundledFact]
    public void Bundled_models_are_ready_with_their_license_texts()
    {
        var check = VoiceModelLocation.CheckBundled();
        Assert.Equal(VoiceModelState.Ready, check.State);
        Assert.Null(check.Problem);
        foreach (var pin in SpeechModels.Pins)
            Assert.Equal(pin.Sha256, Sha256(Path.Combine(VoiceModelLocation.Bundled, pin.File)));
        Assert.Equal(SpeechModels.Pins.Select(p => p.File).Order(),
            Directory.GetFiles(VoiceModelLocation.Bundled).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "licenses", "Apache-2.0.txt")));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "licenses", "Silero-VAD-LICENSE.txt")));
    }
}
