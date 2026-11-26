using QuickClip.Gallery;

namespace QuickClip.Tests;

public sealed class GalleryDayFeedTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("qc-day-feed-").FullName;
    private static readonly DateTimeOffset First = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Newly_saved_replay_age_uses_file_creation_not_first_retained_frame()
    {
        var clip = Clip(99, DateTimeOffset.UtcNow.AddMinutes(-2), "Desktop", DateTimeOffset.UtcNow);
        Assert.Equal("just now", clip.Ago);
        Assert.True(clip.Created < DateTime.Now.AddMinutes(-1));
        Assert.Equal("just now", TimeAgo.Format(clip.FileCreatedAt, clip.FileCreatedAt.AddSeconds(59)));
        Assert.Equal("1 minute ago", TimeAgo.Format(clip.FileCreatedAt, clip.FileCreatedAt.AddMinutes(1)));
        Assert.Equal("2 minutes ago", TimeAgo.Format(clip.FileCreatedAt, clip.FileCreatedAt.AddMinutes(2)));
    }

    [Fact]
    public void Groups_by_local_midnight_across_source_offsets_and_uses_corrected_games()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("fixture+03", TimeSpan.FromHours(3), "fixture", "fixture");
        var first = Clip(1, new DateTimeOffset(2026, 11, 11, 23, 59, 0, TimeSpan.FromHours(3)), "Original");
        first.ApplyDetails(first.Details with { Game = "Renamed game" });
        var sameDay = Clip(2, new DateTimeOffset(2026, 11, 12, 1, 55, 0, TimeSpan.FromHours(5)), "Another game");
        var other = Clip(3, new DateTimeOffset(2026, 11, 11, 21, 1, 0, TimeSpan.Zero), "Renamed game");
        var rows = GalleryDayFeed.Build([first, sameDay, other], 4, zone).OfType<GalleryDayHeader>().ToArray();
        Assert.Equal(new DateTime(2026, 11, 12), rows[0].Day);
        Assert.Equal(new DateTime(2026, 11, 11), rows[1].Day);
        Assert.Equal("Renamed game, Another game · 2 clips", rows[1].Summary);
    }

    [Fact]
    public void Day_selection_supports_mixed_state_and_keeps_other_days_and_filtered_clips()
    {
        var clips = Enumerable.Range(0, 5).Select(i => Clip(i, i < 3 ? First : First.AddDays(-1), "Game")).ToArray();
        var days = GalleryDayFeed.Build(clips, 2, TimeZoneInfo.Utc).OfType<GalleryDayHeader>().ToArray();
        clips[0].IsSelected = true;
        days[0].RefreshSelection();
        Assert.Null(days[0].Selection);
        foreach (var clip in days.SelectMany(day => day.Clips)) clip.IsSelected = true;
        foreach (var day in days) day.RefreshSelection();
        Assert.All(days, day => Assert.Equal(true, day.Selection));
        Assert.Equal(5, GalleryDayFeed.SelectedPaths(clips).Count);
        foreach (var clip in days[0].Clips) clip.IsSelected = false;
        days[0].RefreshSelection();
        Assert.Equal(false, days[0].Selection);
        Assert.Equal(true, days[1].Selection);
        Assert.Equal(2, GalleryDayFeed.SelectedPaths(clips).Count);
        Assert.Single(GalleryDayFeed.SelectedPaths([clips[4]]));
        Assert.True(clips[3].IsSelected); // Hidden by the filter, but retained for when it is cleared.
    }

    [Fact]
    public void Orders_years_and_repeated_fall_back_hour_by_creation_instant()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var firstSaved = new DateTimeOffset(2026, 11, 1, 5, 45, 0, TimeSpan.Zero);
        var firstHour = Clip(1, First.AddYears(-2), "Game", firstSaved);
        var repeatedHour = Clip(2, First.AddYears(-3), "Game", firstSaved.AddMinutes(30));
        var earlierYear = Clip(3, First.AddYears(-1), "Game", firstSaved.AddYears(-1));

        var days = GalleryDayFeed.Build([firstHour, earlierYear, repeatedHour], 4, zone)
            .OfType<GalleryDayHeader>().ToArray();
        Assert.Equal([2026, 2025], days.Select(day => day.Day.Year));
        Assert.Equal([repeatedHour, firstHour], days[0].Clips);
    }

    [Fact]
    public void Filtered_day_and_folder_selection_leave_hidden_clips_selected_but_out_of_bulk_paths()
    {
        var visible = Clip(1, First, "Game A");
        var hiddenBySearch = Clip(2, First.AddMinutes(-1), "Game A");
        var hiddenByFolder = Clip(3, First.AddDays(-1), "Game B");
        ClipItem[] library = [visible, hiddenBySearch, hiddenByFolder];
        hiddenBySearch.IsSelected = hiddenByFolder.IsSelected = true;
        var filter = new GalleryClipFilter("1.mp4", "", false, false);
        var matches = filter.Apply(library, "Game A");
        var header = Assert.Single(GalleryDayFeed.Build(matches, 4).OfType<GalleryDayHeader>());

        Assert.Equal(false, header.Selection);
        foreach (var clip in header.Clips) clip.IsSelected = true;
        header.RefreshSelection();
        Assert.Equal(true, header.Selection);
        Assert.Equal([visible.Path], GalleryDayFeed.SelectedPaths(matches));
        Assert.Equal(3, library.Count(clip => clip.IsSelected));

        foreach (var clip in header.Clips) clip.IsSelected = false;
        var cleared = (filter with { Search = "" }).Apply(library, "Game A");
        Assert.Equal([hiddenBySearch.Path], GalleryDayFeed.SelectedPaths(cleared));
        Assert.Empty(GalleryDayFeed.SelectedPaths(filter.Apply(library, "Game B")));
        Assert.True(hiddenByFolder.IsSelected);
    }

    [Fact]
    public void Legacy_gallery_scan_excludes_nested_moments_archive()
    {
        string parent = Directory.CreateDirectory(Path.Combine(_directory, "Parent")).FullName;
        string archive = Directory.CreateDirectory(Path.Combine(parent, "sTEELsERIES mOMENTS")).FullName;
        string live = Path.Combine(parent, "visible.mp4");
        File.WriteAllText(live, "fixture");
        File.WriteAllText(Path.Combine(archive, "private.mp4"), "fixture");

        Assert.Equal(live, Assert.Single(ClipLibrary.Scan(_directory)).Path);
        Assert.True(ClipLibrary.IsMomentsPath(Path.Combine(parent, "STEELSERIES MOMENTS. ", "clip.mp4")));
        Assert.Empty(ClipLibrary.Scan(archive));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(50, 4)]
    public void Flattens_one_thousand_clips_into_day_headers_and_bounded_rows(int dayCount, int columns)
    {
        var clips = Enumerable.Range(0, 1000)
            .Select(i => Clip(i, First.AddDays(-i % dayCount), $"Game {i % 4}")).ToArray();
        var feed = GalleryDayFeed.Build(clips, columns, TimeZoneInfo.Utc);
        var headers = feed.OfType<GalleryDayHeader>().ToArray();
        var rows = feed.OfType<GalleryClipRow>().ToArray();
        Assert.Equal(dayCount, headers.Length);
        Assert.All(rows, row => Assert.InRange(row.Clips.Count, 1, columns));
        Assert.Equal(1000, rows.Sum(row => row.Clips.Count));
        Assert.Equal(1000, rows.SelectMany(row => row.Clips).Select(clip => clip.Path).Distinct().Count());
    }

    [Fact]
    public void Saves_from_one_partially_filled_buffer_order_latest_saved_first_with_numeric_ordinals()
    {
        // Owner regression: five saves seconds apart shared the first kept
        // frame (ms jitter) and showed as 1, (2), (5), (3), (4).
        var start = new DateTimeOffset(2026, 11, 25, 5, 10, 55, TimeSpan.FromHours(3));
        var saves = new[]
        {
            Named("Desktop__2026-11-25-05-10-55.mkv", start.AddMilliseconds(4), 7),
            Named("Desktop__2026-11-25-05-10-55 (2).mkv", start.AddMilliseconds(1), 14),
            Named("Desktop__2026-11-25-05-10-55 (3).mkv", start.AddMilliseconds(3), 21),
            Named("Desktop__2026-11-25-05-10-55 (4).mkv", start.AddMilliseconds(2), 28),
            Named("Desktop__2026-11-25-05-10-55 (5).mkv", start, 35),
        };
        var external = Named("external.mkv", start.AddSeconds(30), null);
        var tiedTwo = Named("Tie (2).mp4", start.AddHours(1), 10);
        var tiedTen = Named("Tie (10).mp4", start.AddHours(1), 10);
        var tiedBase = Named("Tie.mp4", start.AddHours(1), 10);
        var midnight = Named("late.mkv", new DateTimeOffset(2026, 11, 24, 23, 59, 50, TimeSpan.Zero), 60);
        ClipItem[] input = [saves[2], tiedTwo, saves[0], external, saves[4], tiedBase, midnight, saves[3], tiedTen, saves[1]];
        string[] expected =
        [
            "Tie (10).mp4", "Tie (2).mp4", "Tie.mp4",
            "Desktop__2026-11-25-05-10-55 (5).mkv", "external.mkv", "Desktop__2026-11-25-05-10-55 (4).mkv",
            "Desktop__2026-11-25-05-10-55 (3).mkv", "Desktop__2026-11-25-05-10-55 (2).mkv", "Desktop__2026-11-25-05-10-55.mkv",
        ];
        for (int pass = 0; pass < 2; pass++)
        {
            var days = GalleryDayFeed.GroupDays(input, TimeZoneInfo.Utc, favoritesFirst: false);
            // The cross-midnight replay belongs to its creation day, not the first retained frame's day.
            var day = Assert.Single(days);
            Assert.Equal(new DateTime(2026, 11, 25), day.Day);
            Assert.Equal(expected.Append("late.mkv"), day.Clips.Select(clip => Path.GetFileName(clip.Path)));
            Assert.Equal(expected.Append("late.mkv"),
                input.Order(GalleryDayFeed.NewestSaved).Select(clip => Path.GetFileName(clip.Path)));
            input = input.Reverse().ToArray();
        }
        // Capture time and the visible duration are untouched by ordering.
        Assert.Equal(start, saves[4].Details.CapturedAt);
        Assert.Equal("35s", saves[4].DurationText);
        Assert.Equal("", external.DurationText);
    }

    [Fact]
    public void Exports_with_preserved_capture_time_sort_by_file_creation_not_duration_or_suffix()
    {
        var older = Named("Desktop (2).mp4", First, 120, First.AddMinutes(1));
        var later = Named("Desktop (3).mp4", First, 8, First.AddMinutes(7));
        var newest = Named("Desktop.mp4", First, 8, First.AddMinutes(8));
        // Metadata edits and renames must not change the creation-based order.
        older.ApplyDetails(older.Details with { Title = "Newest?" });
        File.SetLastWriteTimeUtc(older.Path, First.AddHours(1).UtcDateTime);
        var input = new[] { older, newest, later };
        Assert.Equal([newest, later, older], input.Order(GalleryDayFeed.NewestSaved));
        var day = Assert.Single(GalleryDayFeed.GroupDays(input, TimeZoneInfo.Utc, favoritesFirst: false));
        Assert.Equal([newest, later, older], day.Clips);
        Assert.All(input, clip => Assert.Equal(First, clip.Details.CapturedAt));
    }

    [Fact]
    public void Cross_day_exports_group_by_local_creation_day_and_keep_favorites_and_capture_metadata()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("fixture+03", TimeSpan.FromHours(3), "fixture", "fixture");
        // Local midnight is 21:00 UTC. All four files are created on the same UTC day.
        var boundary = new DateTimeOffset(2026, 11, 11, 21, 0, 0, TimeSpan.Zero);
        var exported = Named("Export.mp4", First.AddDays(-3), 8, boundary.AddMinutes(3));
        var regular = Named("Regular.mp4", First, 20, boundary.AddMinutes(2));
        var favorite = Named("Favorite.mp4", First.AddDays(-1), 10, boundary.AddMinutes(1));
        var yesterday = Named("Yesterday.mp4", First.AddDays(-2), 10, boundary.AddMinutes(-1));
        favorite.ApplyDetails(favorite.Details with { IsFavorite = true });
        yesterday.ApplyDetails(yesterday.Details with { IsFavorite = true });
        ClipItem[] input = [yesterday, regular, favorite, exported];
        var captures = input.Select(clip => clip.Details.CapturedAt).ToArray();

        var days = GalleryDayFeed.GroupDays(input, zone, favoritesFirst: false);
        Assert.Equal([new DateTime(2026, 11, 12), new DateTime(2026, 11, 11)], days.Select(day => day.Day));
        Assert.Equal([exported, regular, favorite], days[0].Clips);
        Assert.Same(yesterday, Assert.Single(days[1].Clips));

        days = GalleryDayFeed.GroupDays(input, zone, favoritesFirst: true);
        Assert.Equal([favorite, exported, regular], days[0].Clips);
        Assert.Same(yesterday, Assert.Single(days[1].Clips));
        var filtered = new GalleryClipFilter("", "", true, true).Apply(input, ClipLibrary.AllClips);
        var filteredDays = GalleryDayFeed.GroupDays(filtered, zone, favoritesFirst: true);
        Assert.Equal(2, filteredDays.Length);
        Assert.Same(favorite, Assert.Single(filteredDays[0].Clips));
        Assert.Same(yesterday, Assert.Single(filteredDays[1].Clips));
        Assert.Equal(captures, input.Select(clip => clip.Details.CapturedAt));
    }

    [Fact]
    public void Equal_creation_times_use_numeric_collision_order_before_capture_jitter()
    {
        var saved = First.AddMinutes(5);
        var alphaBase = Named("Alpha.mkv", First.AddMilliseconds(4), 5, saved);
        var alphaTwo = Named("Alpha (2).mkv", First.AddMilliseconds(2), 10, saved);
        var alphaFive = Named("Alpha (5).mkv", First.AddMilliseconds(1), 15, saved);
        var alphaTen = Named("Alpha (10).mkv", First, 20, saved);
        var betaBase = Named("Beta.mkv", First.AddMilliseconds(3), 8, saved);
        var betaTwo = Named("Beta (2).mkv", First.AddMilliseconds(2), 9, saved);
        var newer = Named("Alpha (3).mkv", First.AddSeconds(-1), 5, saved.AddSeconds(1));
        var older = Named("Alpha (20).mkv", First.AddSeconds(1), 5, saved.AddSeconds(-1));

        ClipItem[] expected = [newer, alphaTen, alphaFive, alphaTwo, alphaBase, betaTwo, betaBase, older];
        Assert.All(expected.Skip(1).Take(6), clip => Assert.Equal(saved.UtcDateTime, clip.FileCreatedAt));
        var random = new Random(17);
        for (int pass = 0; pass < 12; pass++)
        {
            var shuffled = expected.OrderBy(_ => random.Next()).ToArray();
            Assert.Equal(expected, shuffled.Order(GalleryDayFeed.NewestSaved));
            Assert.Equal(expected, Assert.Single(GalleryDayFeed.GroupDays(shuffled, TimeZoneInfo.Utc, false)).Clips);
        }

        // A single global comparison must give consistent order even across families.
        for (int i = 0; i < expected.Length; i++)
        for (int j = i + 1; j < expected.Length; j++)
        {
            Assert.True(GalleryDayFeed.NewestSaved.Compare(expected[i], expected[j]) < 0);
            Assert.True(GalleryDayFeed.NewestSaved.Compare(expected[j], expected[i]) > 0);
        }
        Assert.Equal(First.AddMilliseconds(4), alphaBase.Details.CapturedAt);
        Assert.Equal(First, alphaTen.Details.CapturedAt);
    }

    private ClipItem Named(string name, DateTimeOffset captured, double? seconds, DateTimeOffset? created = null)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, "fixture");
        // Explicit simulated save instants, independent of test creation order
        // and the host filesystem's timestamp resolution.
        File.SetCreationTimeUtc(path, (created ?? captured.AddSeconds(seconds ?? 0)).UtcDateTime);
        return new ClipItem(new FileInfo(path), new(captured, "Desktop"), new(seconds, captured));
    }

    private ClipItem Clip(int id, DateTimeOffset captured, string game, DateTimeOffset? created = null)
    {
        string path = Path.Combine(_directory, $"{id}.mp4");
        File.WriteAllText(path, "fixture");
        File.SetCreationTimeUtc(path, (created ?? captured).UtcDateTime);
        return new ClipItem(new FileInfo(path), new(captured, game), new(3, captured));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
