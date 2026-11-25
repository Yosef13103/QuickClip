using QuickClip.Gallery;

namespace QuickClip.Tests;

public sealed class ClipNamingTests
{
    private static readonly DateTimeOffset Captured = new(2023, 8, 4, 6, 44, 24, TimeSpan.FromHours(3));

    [Theory]
    [InlineData(ClipNaming.DefaultTemplate, null, "PlateUp__2023-08-04-06-44-24")]
    [InlineData(ClipNaming.DefaultTemplate, "最後の回", "PlateUp__2023-08-04-06-44-24 - 最後の回")]
    [InlineData(ClipNaming.DefaultTemplate, "  ", "PlateUp__2023-08-04-06-44-24")]
    [InlineData("{game}__{yyyy-MM-dd}__{HH-mm-ss}_{custom_title}", "Final", "PlateUp__2023-08-04__06-44-24_Final")]
    [InlineData("{game}_{custom_title}__{yyyy-MM-dd}-{HH-mm-ss}.mp4", "Final", "PlateUp_Final__2023-08-04-06-44-24")]
    [InlineData("{game}_{custom_title}__{yyyy-MM-dd}-{HH-mm-ss}.mp4", "", "PlateUp__2023-08-04-06-44-24")]
    public void Templates_use_the_original_offset_and_handle_missing_titles(string template, string? title, string expected) =>
        Assert.Equal(expected, ClipNaming.Stem(template, "PlateUp", Captured, title));

    [Fact]
    public void Replay_saves_are_named_by_request_time_and_suffix_only_same_second_collisions()
    {
        // Owner regression: saves seconds apart from a partially filled buffer
        // share their first kept frame and were all named after it, (2)..(5).
        var bufferStart = new DateTimeOffset(2026, 11, 25, 5, 10, 55, TimeSpan.FromHours(3));
        string dir = Directory.CreateTempSubdirectory("quickclip-naming-").FullName;
        try
        {
            string Save(DateTimeOffset requestedAt)
            {
                string staged = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".partial");
                File.WriteAllBytes(staged, [1]);
                return Path.GetFileName(ClipNaming.Publish(staged, dir,
                    QuickClip.Recording.Recorder.SaveStem(ClipNaming.DefaultTemplate, "Desktop", requestedAt), ".mkv"));
            }
            Assert.Equal(
                ["Desktop__2026-11-25-05-11-02.mkv", "Desktop__2026-11-25-05-11-09.mkv", "Desktop__2026-11-25-05-11-09 (2).mkv"],
                [Save(bufferStart.AddSeconds(7)), Save(bufferStart.AddSeconds(14)), Save(bufferStart.AddSeconds(14.6))]);
            Assert.Equal("Desktop__2026-11-25-05-11-02_Final",
                QuickClip.Recording.Recorder.SaveStem("{game}__{yyyy-MM-dd}-{HH-mm-ss}_Final", "Desktop", bufferStart.AddSeconds(7)));
        }
        finally { Directory.Delete(dir, true); }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "src", "QuickClip"))) root = root.Parent;
        string recorder = File.ReadAllText(Path.Combine(root!.FullName, "src", "QuickClip", "Recording", "Recorder.cs"));
        Assert.Contains("SaveStem(s.ClipFilenameTemplate, folder, requestedAt)", recorder);
        Assert.DoesNotContain("ClipNaming.Stem(s.ClipFilenameTemplate, folder, capture", recorder);
    }

    [Fact]
    public void Existing_configured_templates_are_preserved_and_new_settings_use_the_new_default()
    {
        const string legacy = "{game}__{yyyy-MM-dd}__{HH-mm-ss}_{custom_title}";
        Assert.Equal(legacy, AppSettings.Parse("{\"ClipFilenameTemplate\":\"" + legacy + "\"}").ClipFilenameTemplate);
        Assert.Equal(ClipNaming.DefaultTemplate, AppSettings.Parse("{}").ClipFilenameTemplate);
    }

    [Theory]
    [InlineData("COM1.mp4", "_COM1.mp4")]
    [InlineData("LPT²", "_LPT²")]
    [InlineData("a/b:c*?", "a_b_c__")]
    [InlineData(" ... ", "Clip")]
    public void Sanitizes_windows_names(string name, string expected) => Assert.Equal(expected, ClipNaming.SafeComponent(name));

    [Fact]
    public void Limits_paths_and_preserves_unicode_pairs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "clips");
        string path = ClipNaming.Candidate(dir, new string('a', 500) + "🦊", ".mp4", 2);
        Assert.EndsWith(" (2).mp4", path);
        Assert.True(path.Length <= 240);
        Assert.Equal("a", ClipNaming.SafeComponent("a🦊", 2));
        Assert.Throws<IOException>(() => ClipNaming.Candidate(Path.Combine(dir, new string('d', 240)), "clip", ".mp4"));
        Assert.Throws<ArgumentException>(() => ClipNaming.Stem("{wrong}", "game", Captured, ""));
    }

    [Fact]
    public void Publication_leaves_existing_files_intact()
    {
        using var fixture = new TempFiles();
        string existing = Path.Combine(fixture.Directory, "Clip.mp4");
        File.WriteAllText(existing, "existing");
        string staged = ClipNaming.ReserveStagingPath(fixture.Directory, ".mp4");
        File.WriteAllText(staged, "new");
        string result = ClipNaming.Publish(staged, fixture.Directory, "Clip", ".mp4");
        Assert.Equal("Clip (2).mp4", Path.GetFileName(result));
        Assert.Equal("existing", File.ReadAllText(existing));
        Assert.Equal("new", File.ReadAllText(result));
    }

    [Theory]
    [InlineData(".qclip", false)]
    [InlineData(".qclip", true)]
    [InlineData(".mkv", false)]
    [InlineData(".mkv", true)]
    public void A_collision_inside_the_rename_requires_fresh_authorization_for_either_format(string extension, bool cancel)
    {
        using var fixture = new TempFiles();
        using var cts = new CancellationTokenSource();
        var gate = new object();
        string staged = ClipNaming.ReserveStagingPath(fixture.Directory, extension);
        File.WriteAllText(staged, "staged media");
        int checks = 0, moves = 0;
        bool authorized = true;
        void Publish() => ClipNaming.Publish(staged, fixture.Directory, "Clip", extension, () =>
        {
            Assert.True(Monitor.IsEntered(gate));
            checks++;
            cts.Token.ThrowIfCancellationRequested();
            return authorized;
        }, gate, (_, destination) =>
        {
            Assert.True(Monitor.IsEntered(gate));
            moves++;
            File.WriteAllText(destination, "concurrent clip");
            if (cancel) cts.Cancel();
            else authorized = false;
            throw new IOException("Injected racing destination collision.", unchecked((int)0x800700B7));
        });

        if (cancel) Assert.Throws<OperationCanceledException>(Publish);
        else Assert.Throws<IOException>(Publish);
        Assert.Equal(2, checks);
        Assert.Equal(1, moves);
        Assert.Equal("concurrent clip", File.ReadAllText(Path.Combine(fixture.Directory, "Clip" + extension)));
        Assert.Equal("staged media", File.ReadAllText(staged));
        Assert.False(File.Exists(Path.Combine(fixture.Directory, "Clip (2)" + extension)));
    }

    [Fact]
    public void Title_and_classification_are_local_overrides_and_do_not_follow_a_replaced_file()
    {
        if (!AppProfile.IsPersonal) return;
        using var fixture = new TempFiles();
        string path = Path.Combine(fixture.Directory, "existing.mp4");
        File.WriteAllText(path, "original");
        var details = new ClipDetails(Captured, "Corrected game", "Custom title");
        ClipDetailsStore.Write(path, details);
        Assert.Equal(details, ClipDetailsStore.Read(new FileInfo(path), "Folder", null));
        Assert.Equal("original", File.ReadAllText(path));
        File.AppendAllText(path, " changed");
        Assert.Equal("Folder", ClipDetailsStore.Read(new FileInfo(path), "Folder", null).Game);
    }

    private sealed class TempFiles : IDisposable
    {
        public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("qc-naming-").FullName;
        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
