using QuickClip.Gallery;

namespace QuickClip.Tests;

public sealed class MkvGalleryCacheTests
{
    [Fact]
    public void Identity_bound_replay_duration_skips_external_probe_and_invalidates_on_media_change()
    {
        if (!AppProfile.IsPersonal) return;
        var directory = Directory.CreateTempSubdirectory("qc-mkv-cache-");
        try
        {
            string media = Path.Combine(directory.FullName, "test.mkv");
            File.WriteAllText(media, "synthetic marker; not a decodable video");
            var detail = new ClipDetails(DateTimeOffset.UtcNow.AddMinutes(-1), "Test game")
            {
                RecordedDurationSeconds = 27.5
            };
            ClipDetailsStore.Write(media, detail);
            var item = Assert.Single(ClipLibrary.Scan(directory.FullName));
            Assert.Equal(27.5, item.Duration);
            Assert.Equal("Test game", item.Details.Game);
            File.AppendAllText(media, " replacement"); // invalidates length-bound sidecar
            var reloaded = Assert.Single(ClipLibrary.Scan(directory.FullName));
            Assert.Null(reloaded.Details.RecordedDurationSeconds);
            Assert.NotEqual(27.5, reloaded.Duration);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Transformed_media_does_not_inherit_stale_original_duration()
    {
        var original = new ClipDetails(DateTimeOffset.UtcNow, "Test")
        {
            RecordedDurationSeconds = 120
        };
        Assert.Null(original.ForExport(10, 15).RecordedDurationSeconds);
        Assert.Null((original with { RecordedDurationSeconds = double.NaN }).Normalize().RecordedDurationSeconds);
    }
}
