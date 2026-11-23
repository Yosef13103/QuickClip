using QuickClip.Gallery;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class ReplaySegmentCatalogTests
{
    [Fact]
    public void Personal_origins_are_mkv_but_upstream_remains_mp4()
    {
        Assert.Equal(".mkv", ReplayOriginalFormat.Extension(personal: true));
        Assert.Equal(".mp4", ReplayOriginalFormat.Extension(personal: false));
        Assert.Equal("Test", ClipNaming.Stem("{game}.mkv", "Test", DateTimeOffset.UtcNow, null));
    }

    [Fact]
    public void Independent_saved_sources_are_indexed_by_verified_file_identity()
    {
        using var tmp = new Scratch();
        var session = Guid.NewGuid();
        var catalog = new ReplaySegmentCatalog(Path.Combine(tmp.Root, "index", "sources.sqlite3"));
        var a = tmp.File("a.mkv");
        var b = tmp.File("b.mkv");
        var first = Receipt(a, session, 0, 30);
        var second = Receipt(b, session, 20, 50);

        catalog.Register(first);
        catalog.Register(first); // duplicate notification is idempotent
        catalog.Register(second);

        var found = catalog.Candidates(session);
        Assert.Equal(2, found.Length);
        Assert.Equal(new long[] { 0, 20_000_000 }, found.Select(f => f.FirstUs));
        Assert.Equal(new long[] { 30_000_000, 50_000_000 }, found.Select(f => f.LastUs));
        Assert.Equal(new[] { a, b }, found.Select(f => f.Media.Path));

        Assert.Empty(catalog.Candidates(Guid.NewGuid()));
        File.AppendAllText(a, "changed");
        Assert.Equal(b, Assert.Single(catalog.Candidates(session)).Media.Path);
        // We never garbage-collect or replace a source based on estimated overlap.
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public void Incomplete_or_unidentified_receipts_do_not_create_sources()
    {
        using var tmp = new Scratch();
        string path = tmp.File("clip.mkv");
        var catalog = new ReplaySegmentCatalog(Path.Combine(tmp.Root, "sources.sqlite3"));
        var session = Guid.NewGuid();
        catalog.Register(Receipt(path, session, 5, 5));
        catalog.Register(Receipt(path, Guid.Empty, 0, 10));
        Assert.Empty(catalog.Candidates(session));
    }

    [Fact]
    public void Virtual_selection_reuses_two_sources_without_copying_their_bytes()
    {
        using var tmp = new Scratch();
        var session = Guid.NewGuid();
        var catalog = new ReplaySegmentCatalog(Path.Combine(tmp.Root, "catalog", "selections.sqlite3"));
        string a = tmp.File("a.mkv"), b = tmp.File("b.mkv");
        catalog.Register(Receipt(a, session, 0, 30));
        catalog.Register(Receipt(b, session, 20, 50));
        var sources = catalog.Candidates(session);
        Assert.Equal(2, sources.Length);

        var parts = new[]
        {
            new ReplaySegmentCatalog.Part(sources[0].Id, 0, 30_000_000),
            new ReplaySegmentCatalog.Part(sources[1].Id, 30_000_000, 50_000_000),
        };
        var selection = catalog.CreateSelection(session, parts);
        Assert.Equal(parts, catalog.ReadSelection(selection.Id)?.Parts);
        Assert.Equal(2, Directory.GetFiles(tmp.Root, "*.mkv").Length);

        // No repeated coverage, missing frames or cross-session references.
        Assert.Throws<InvalidDataException>(() => catalog.CreateSelection(session, [
            parts[0], parts[1] with { FirstUs = 29_000_000 }
        ]));
        Assert.Throws<InvalidDataException>(() => catalog.CreateSelection(session, [
            parts[0], parts[1] with { FirstUs = 31_000_000 }
        ]));
        Assert.Throws<InvalidDataException>(() => catalog.CreateSelection(Guid.NewGuid(), parts));

        System.IO.File.AppendAllText(b, "mutated");
        Assert.Null(catalog.ReadSelection(selection.Id));
        Assert.True(System.IO.File.Exists(a) && System.IO.File.Exists(b));
    }

    [Fact]
    public void Source_end_uses_exclusive_duration_not_last_frame_timestamp()
    {
        using var tmp = new Scratch();
        var session = Guid.NewGuid();
        var catalog = new ReplaySegmentCatalog(Path.Combine(tmp.Root, "exclusive.sqlite3"));
        var receipt = Receipt(tmp.File("end.mkv"), session, 0, 10) with
        {
            LastFrameTime = TimeSpan.FromSeconds(9.983334),
        };
        catalog.Register(receipt);
        var item = Assert.Single(catalog.Candidates(session));
        Assert.Equal(0, item.FirstUs);
        Assert.Equal(10_000_000, item.LastUs);
    }

    [Fact]
    public void Matroska_duration_with_an_audio_tail_cannot_extend_source_coverage()
    {
        using var tmp = new Scratch();
        var session = Guid.NewGuid();
        var catalog = new ReplaySegmentCatalog(Path.Combine(tmp.Root, "audio-tail.sqlite3"));
        catalog.Register(Receipt(tmp.File("audio-tail.mkv"), session, 4, 10) with
        {
            LastFrameTime = TimeSpan.FromSeconds(9.983333),
            ActualVideoDuration = TimeSpan.FromSeconds(6.5),
        });

        var source = Assert.Single(catalog.Candidates(session));
        Assert.Equal(4_000_000, source.FirstUs);
        Assert.Equal(10_000_000, source.LastUs);
    }

    private static ReplaySaveReceipt Receipt(string path, Guid session, int first, int last) =>
        new(path, "Test", session, last - first, TimeSpan.FromSeconds(last - first),
            TimeSpan.FromSeconds(last), TimeSpan.FromSeconds(first), TimeSpan.FromSeconds(last),
            1, 1, DateTimeOffset.UtcNow, [])
        {
            VideoOutput = new ReplayVideoOutput(1920, 1080, 60)
        };

    private sealed class Scratch : IDisposable
    {
        internal readonly string Root = Directory.CreateTempSubdirectory("qc-replay-source-").FullName;
        internal string File(string name)
        {
            string path = Path.Combine(Root, name);
            System.IO.File.WriteAllText(path, "fake source");
            return path;
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
