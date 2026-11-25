using System.ComponentModel;

namespace QuickClip.Gallery;

public sealed class GalleryDayHeader : INotifyPropertyChanged
{
    private bool? _selection;
    internal GalleryDayHeader(DateTime day, IReadOnlyList<ClipItem> clips)
    {
        Day = day;
        Clips = clips;
        var games = clips.Select(clip => clip.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string summary = string.Join(", ", games.Take(2));
        if (games.Length > 2) summary += $" +{games.Length - 2} more";
        Summary = $"{summary} · {clips.Count:N0} {(clips.Count == 1 ? "clip" : "clips")}";
        RefreshSelection();
    }

    internal DateTime Day { get; }
    internal IReadOnlyList<ClipItem> Clips { get; }
    public string Heading => Day.ToString("D");
    public string Summary { get; }
    public string SelectionLabel => $"Select clips for {Heading}";
    public bool? Selection => _selection;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshSelection()
    {
        int selected = Clips.Count(clip => clip.IsSelected);
        bool? state = selected == 0 ? false : selected == Clips.Count ? true : null;
        if (_selection == state) return;
        _selection = state;
        PropertyChanged?.Invoke(this, new(nameof(Selection)));
    }
}

public sealed record GalleryClipRow(IReadOnlyList<ClipItem> Clips);

internal static class GalleryDayFeed
{
    internal static List<object> Build(IReadOnlyList<ClipItem> clips, int columns, TimeZoneInfo? zone = null, bool favoritesFirst = false)
        => BuildRows(GroupDays(clips, zone ?? TimeZoneInfo.Local, favoritesFirst), columns);

    internal static GalleryDayHeader[] GroupDays(IReadOnlyList<ClipItem> clips, TimeZoneInfo zone, bool favoritesFirst) =>
        clips.GroupBy(clip => TimeZoneInfo.ConvertTime(clip.Details.CapturedAt, zone).Date)
            .OrderByDescending(group => group.Key)
            .Select(group => new GalleryDayHeader(group.Key, group.OrderByDescending(clip => favoritesFirst && clip.IsFavorite)
                .ThenBy(clip => clip, NewestSaved).ToArray()))
            .ToArray();

    // Use the same local file creation instant as the card's relative age.
    // Capture time and duration describe the footage, not when an export or
    // a replay file appeared. Days still group by the truthful capture date.
    // Exact ties use capture time and then numeric collision ordinals.
    internal static readonly IComparer<ClipItem> NewestSaved = Comparer<ClipItem>.Create((a, b) =>
    {
        int order = b.FileCreatedAt.CompareTo(a.FileCreatedAt);
        if (order == 0) order = b.Details.CapturedAt.UtcTicks.CompareTo(a.Details.CapturedAt.UtcTicks);
        if (order != 0) return order;
        var (baseA, ordinalA) = Collision(a.Path);
        var (baseB, ordinalB) = Collision(b.Path);
        order = StringComparer.OrdinalIgnoreCase.Compare(baseA, baseB);
        if (order == 0) order = ordinalB.CompareTo(ordinalA);
        if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        return order != 0 ? order : StringComparer.Ordinal.Compare(a.Path, b.Path);
    });

    private static (string Base, int Ordinal) Collision(string path)
    {
        string directory = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        if (stem.EndsWith(')') && stem.LastIndexOf(" (", StringComparison.Ordinal) is int open and > 0 &&
            int.TryParse(stem.AsSpan(open + 2, stem.Length - open - 3), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int ordinal) && ordinal >= 2)
            return (Path.Combine(directory, stem[..open] + extension), ordinal);
        return (path, 1);
    }

    internal static List<object> BuildRows(IReadOnlyList<GalleryDayHeader> days, int columns)
    {
        var rows = new List<object>();
        foreach (var day in days)
        {
            rows.Add(day);
            rows.AddRange(day.Clips.Chunk(columns).Select(row => new GalleryClipRow(row)));
        }
        return rows;
    }

    internal static List<string> SelectedPaths(IEnumerable<ClipItem> visible) =>
        visible.Where(clip => clip.IsSelected).OrderBy(clip => clip.Details.CapturedAt).Select(clip => clip.Path).ToList();
}
