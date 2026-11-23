using QuickClip.Recording;
using QuickClip.Media;
using QuickClip.Gallery;
using QuickClip.Library;

namespace QuickClip.Tests;

public sealed class SharedReplayManifestTests
{
    [Fact]
    public void Manifest_references_shared_MKV_without_copying_and_rejects_mutation()
    {
        string root = Directory.CreateTempSubdirectory("qc-shared-manifest-").FullName;
        try
        {
            var session = Guid.NewGuid();
            string sourceDir = Path.Combine(SharedReplayManifest.Pool(root), session.ToString("N"));
            Directory.CreateDirectory(sourceDir);
            string a = Path.Combine(sourceDir, "a.mkv"), b = Path.Combine(sourceDir, "b.mkv");
            File.WriteAllText(a, "source1");
            File.WriteAllText(b, "source2");
            var sources = new[]
            {
                Source(session, a, 0, 30_000_000),
                Source(session, b, 28_000_000, 50_000_000)
            };
            var parts = new[]
            {
                new ReplaySegmentCatalog.Part(sources[0].Id, 20_000_000, 30_000_000),
                new ReplaySegmentCatalog.Part(sources[1].Id, 30_000_000, 50_000_000)
            };
            var manifest = SharedReplayManifest.FromSources(root, session, 1,
                DateTimeOffset.UtcNow, "Game", parts, sources);
            string file = manifest.Publish(Path.Combine(root, "Game"), "Saved overlap");
            Assert.EndsWith(".qclip", file, StringComparison.OrdinalIgnoreCase);
            var loaded = SharedReplayManifest.Read(file);
            Assert.Equal(30, loaded.Duration);
            Assert.Equal(2, loaded.VerifiedPaths(root).Length);
            string edl = loaded.MpvEdl(root);
            Assert.StartsWith("edl://", edl);
            Assert.Contains(a, edl);
            Assert.Contains(b, edl);
            Assert.Equal(2, Directory.GetFiles(sourceDir, "*.mkv").Length);
            File.AppendAllText(a, "altered");
            Assert.Throws<InvalidDataException>(() => loaded.VerifiedPaths(root));
            Assert.True(File.Exists(b));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Gallery_discovers_only_logical_clips_and_old_roots_remain_playable()
    {
        if (!AppProfile.IsPersonal) return;
        string root = Directory.CreateTempSubdirectory("qc-shared-gallery-").FullName;
        string newRoot = Directory.CreateTempSubdirectory("qc-new-clips-root-").FullName;
        string externalRoot = Directory.CreateTempSubdirectory("qc-external-clip-").FullName;
        try
        {
            var session = Guid.NewGuid();
            string pool = Path.Combine(SharedReplayManifest.Pool(root), session.ToString("N"));
            Directory.CreateDirectory(pool);
            string source = Path.Combine(pool, "encoded.mkv");
            File.WriteAllText(source, "synthetic immutable source");
            var stamp = MediaSource.Capture(source).Stamp;
            var slice = new SharedReplayManifest.Slice(Guid.NewGuid(),
                Path.GetRelativePath(root, source).Replace('\\', '/'),
                stamp.Identity!, stamp.Created, stamp.Modified, stamp.Bytes,
                0, 2_000_000, 0, 2_000_000, 1920, 1080);
            var manifest = new SharedReplayManifest(1, Guid.NewGuid(), session, 1,
                DateTimeOffset.UtcNow, "Game", 0, 2_000_000, [slice]);
            string gameDir = Path.Combine(root, "Game");
            string logical = manifest.Publish(gameDir, "saved");
            File.WriteAllText(Path.Combine(gameDir, "legacy.mp4"), "legacy clip");
            File.WriteAllText(Path.Combine(gameDir, "standalone.mkv"), "standalone clip");
            File.WriteAllText(Path.Combine(gameDir, "corrupt.qclip"), "{invalid-json");

            var items = ClipLibrary.Scan(root);
            Assert.Equal(new[] { "legacy.mp4", "saved.qclip", "standalone.mkv" },
                items.Select(item => Path.GetFileName(item.Path)).OrderBy(x => x).ToArray());
            Assert.Equal(2, items.Single(item => item.Path == logical).Duration);
            Assert.DoesNotContain(items, item => item.Path == source);

            var settings = new AppSettings { ClipsFolder = root };
            string nested = Path.Combine(root, "nested");
            Directory.CreateDirectory(SharedReplayManifest.Pool(nested));
            Assert.Throws<ArgumentException>(() => SavedRecordingFolders.PlanChange(settings, nested));
            (settings.ClipsFolder, settings.AdditionalClipSources) = SavedRecordingFolders.PlanChange(settings, newRoot);
            Assert.Equal(root, Assert.Single(settings.AdditionalClipSources));
            Directory.CreateDirectory(SharedReplayManifest.Pool(newRoot));
            Assert.Equal(Path.GetFullPath(root),
                SharedReplayManifest.LocateRoot(logical, settings.ClipsFolder));
            Assert.StartsWith("edl://",
                SharedReplayPlayback.MpvInput(logical, settings.ClipsFolder));
            Assert.Equal(source, Assert.Single(
                SharedReplayManifest.Read(logical).VerifiedPaths(
                    SharedReplayManifest.LocateRoot(logical, settings.ClipsFolder))));

            // An external copy uses the preferred pool when it has no pool
            // ancestor. Switching destinations leaves the original pinned.
            string copied = Path.Combine(externalRoot, "copied.qclip");
            File.Copy(logical, copied);
            Assert.StartsWith("edl://", SharedReplayPlayback.MpvInput(copied, root));
            Assert.Throws<ExportException>(() => SharedReplayPlayback.MpvInput(copied, settings.ClipsFolder));
            Assert.True(File.Exists(source));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(newRoot, recursive: true);
            Directory.Delete(externalRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("../steal.mkv")]
    [InlineData("..\\steal.mkv")]
    [InlineData("C:/Windows/System32/steal.mkv")]
    [InlineData(".quickclip-sources/../outside.mkv")]
    [InlineData(".quickclip-sources/../../private.mkv")]
    [InlineData(".quickclip-sources/session.mp4")]
    public void Reference_paths_cannot_escape_private_source_pool(string relative)
    {
        string root = Path.Combine(Path.GetTempPath(), "qc-manifest-test");
        Assert.Throws<InvalidDataException>(() => SharedReplayManifest.ResolveSource(root, relative));
    }

    [Fact]
    public void A_gap_or_overlapping_segment_is_not_a_valid_virtual_clip()
    {
        var p = new SharedReplayManifest.Slice(
            Guid.NewGuid(), ".quickclip-sources/s/file.mkv", "fileid",
            1, 1, 100, 0, 100, 0, 50, 100, 100);
        var wrong = new SharedReplayManifest(1, Guid.NewGuid(), Guid.NewGuid(),
            1, DateTimeOffset.UtcNow, "Game", 0, 100,
            [p, p with { FirstUs = 49, LastUs = 100 }]);
        Assert.Throws<InvalidDataException>(wrong.Validate);
        var gap = wrong with { Slices = [p, p with { FirstUs = 51, LastUs = 100 }] };
        Assert.Throws<InvalidDataException>(gap.Validate);
    }

    private static ReplaySegmentCatalog.Source Source(Guid session, string path, long first, long last) =>
        new(Guid.NewGuid(), session, first, last, 1, 1, 1920, 1080,
            MediaSource.Capture(path));
}
