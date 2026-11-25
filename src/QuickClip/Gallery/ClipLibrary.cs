using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using QuickClip.Media;
using QuickClip.Library;

namespace QuickClip.Gallery;

/// <summary>One clip file shown in the gallery.</summary>
public sealed class ClipItem : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private string _ago = "";
    private bool _selected;

    internal ClipItem(FileInfo file, ClipDetails details, ClipHeader header)
    {
        Path = file.FullName;
        Details = details;
        Header = header;
        Created = details.CapturedAt.LocalDateTime;
        FileCreatedAt = file.CreationTimeUtc;
        Size = file.Length;
        Duration = header.Duration;
        File = file;
        RefreshAgo();
    }

    public string Path { get; }
    public string Folder => Details.Game;
    public string Title => Details.Title ?? System.IO.Path.GetFileNameWithoutExtension(File.Name);
    public bool IsFavorite => Details.IsFavorite;
    public bool IsCombined => Header.IsCombined;
    public string TagText => string.Join("  \u00B7  ", Details.Collection is { } collection ? new[] { collection.Name }.Concat(Details.Tags) : Details.Tags);
    public sealed record TagBadge(string Name, Brush Fill, Brush Ink, string Tooltip, Guid? CollectionId = null, long? TagId = null);
    public TagBadge[] TagBadges
    {
        get
        {
            var tags = Details.Tags.Select(tag => MakeBadge(tag, Details.TagColors.GetValueOrDefault(LibraryFiles.TextKey(tag)), null, Details.TagDefinitions.FirstOrDefault(t => LibraryFiles.TextKey(t.Name) == LibraryFiles.TextKey(tag))?.Id));
            return Details.Collection is { } collection
                ? [MakeBadge(collection.Name, collection.Color, collection.Id), .. tags]
                : tags.ToArray();
        }
    }
    private static TagBadge MakeBadge(string tag, string? color, Guid? collectionId, long? tagId = null)
    {

        // Neutral tags remain visible on both light and dark cards. Palette fills
        // are intentionally light enough for a dark label, independent of theme.
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(TagPalette.Valid(color) && color != null ? color : "#CBD5E1"));
        brush.Freeze();
        return new TagBadge(tag, brush, Brushes.Black, collectionId == null ? $"Filter by {tag}" : $"Open folder {tag}", collectionId, tagId);
    }
    public DateTime Created { get; }
    public DateTime FileCreatedAt { get; }
    public string DateTooltip => $"Footage captured: {Created:F}\nFile created: {FileCreatedAt.ToLocalTime():F}\nRelative age uses the local file creation time.";
    public long Size { get; }
    public double? Duration { get; }
    internal FileInfo File { get; }
    internal ClipDetails Details { get; private set; }
    internal ClipHeader Header { get; }
    internal int ThumbnailWidth { get; set; }
    internal int DecodedThumbnailWidth { get; set; }

    internal ClipDraftRange? EditRange { get; private set; }
    internal double? SelectedDuration => EditRange is { } range ? range.End - range.Start : Duration;
    public string DurationText => SelectedDuration is double d ? Fmt.CompactDuration(d) : "";

    internal void ApplyEditRange(ClipDraftRange? range)
    {
        if (EditRange == range) return;
        EditRange = range;
        OnChanged(nameof(DurationText));
    }
    public string SizeText => Fmt.Size(Size);

    internal void ApplyDetails(ClipDetails details)
    {
        Details = details;
        OnChanged(nameof(Folder));
        OnChanged(nameof(Title));
        OnChanged(nameof(IsFavorite));
        OnChanged(nameof(TagText));
        OnChanged(nameof(TagBadges));
    }

    public string Ago
    {
        get => _ago;
        private set { if (_ago == value) return; _ago = value; OnChanged(); }
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnChanged(); }
    }

    /// <summary>Ticked in the gallery, for adding to a project or copying out.</summary>
    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            OnChanged();
            SelectionChanged?.Invoke(this);
        }
    }

    public event Action<ClipItem>? SelectionChanged;

    public void RefreshAgo() => Ago = TimeAgo.Format(FileCreatedAt, DateTime.UtcNow);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal static class TimeAgo
{
    public static string Format(DateTime then, DateTime now)
    {
        var d = now - then;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return Plural((int)d.TotalMinutes, "minute");
        if (d.TotalHours < 24) return Plural((int)d.TotalHours, "hour");
        if (d.TotalDays < 2) return "yesterday";
        if (d.TotalDays < 7) return Plural((int)d.TotalDays, "day");
        if (d.TotalDays < 31) return Plural((int)(d.TotalDays / 7), "week");
        if (d.TotalDays < 365) return Plural(Math.Max(1, (int)(d.TotalDays / 30.4)), "month");
        return Plural((int)(d.TotalDays / 365.25), "year");
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit} ago" : $"{n} {unit}s ago";
}

/// <summary>
/// Finds clips in the clips folder: each subfolder is a game, files directly inside count as "Desktop".
/// The Projects folder holds montage projects, not more clips.
/// </summary>
internal static class ClipLibrary
{
    public const string AllClips = "All clips";
    private const string MomentsArchive = "SteelSeries Moments";
    private static readonly string[] Extensions = [".mp4", ".mkv", ".mov", ".webm", ".m4v"];

    public static bool IsClipFile(string path) =>
        (Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
         AppProfile.IsPersonal && Recording.SharedReplayManifest.IsManifest(path)) &&
        !path.Contains(".quickclip-tmp", StringComparison.OrdinalIgnoreCase) &&
        !IsSourcePoolPath(path);

    public static bool IsMomentsPath(string path) => ContainsMomentsDirectory(Path.GetFullPath(path));
    public static bool IsSharedCopyPath(string path) =>
        IsWithin(Path.GetFullPath(path), Path.TrimEndingDirectorySeparator(AppProfile.SharedDirectory));

    private static bool ContainsMomentsDirectory(string path) => path.Split('\\', '/')
        .Any(part => part.TrimEnd(' ', '.').Equals(MomentsArchive, StringComparison.OrdinalIgnoreCase));

    internal static bool IsSourcePoolPath(string path) => path.Split('\\', '/')
        .Any(part => part.TrimEnd(' ', '.').Equals(Recording.SharedReplayManifest.PoolFolder,
            StringComparison.OrdinalIgnoreCase));

    public static bool IsExcluded(string relative, IEnumerable<string>? exclusions)
    {
        relative = relative.Replace('/', '\\');
        return ContainsMomentsDirectory(relative) ||
            IsSourcePoolPath(relative) ||
            IsWithin(relative, "QuickClip") ||
            (exclusions ?? []).Any(excluded => IsWithin(relative, excluded.Trim().Replace('/', '\\').TrimEnd('\\')));
    }

    private static bool IsWithin(string path, string folder) => folder.Length > 0 &&
        (path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));

    public static string InitialGame(string root, string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        string relative = Path.GetRelativePath(root, parent);
        return relative == "." ? "Desktop" : AppProfile.IsPersonal ? Path.GetFileName(parent)
            : relative.Split(Path.DirectorySeparatorChar)[0];
    }

    public static List<ClipItem> Scan(string root, string[]? exclusions = null, IReadOnlyDictionary<string, ClipItem>? previous = null)
    {
        var clips = new List<ClipItem>();
        if (IsMomentsPath(root) || IsSharedCopyPath(root) || !Directory.Exists(root)) return clips;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 16, // Supports validated nested per-game save paths (up to 12 levels).
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var files = new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                string relative = Path.GetRelativePath(root, entry.ToFullPath());
                return !IsWithin(relative, ProjectLibrary.FolderName) && !IsExcluded(relative, exclusions) && !IsSharedCopyPath(entry.ToFullPath());
            },
        };
        foreach (var path in files)
        {
            if (!IsClipFile(path) || Recording.SharedReplayManifest.IsCombinedPath(path)) continue;
            try
            {
                var file = new FileInfo(path);
                string game = InitialGame(root, path);
                // Identity-stamped metadata from native Save Clip avoids one
                // FFprobe process per MKV on large Gallery scans.
                ClipDetails? cached = null;
                if (AppProfile.IsPersonal && Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                {
                    var details = ClipDetailsStore.Read(file, game, null);
                    if (details.RecordedDurationSeconds is > 0) cached = details;
                }
                var header = previous != null && previous.TryGetValue(path, out var old) &&
                    old.Size == file.Length && old.File.LastWriteTimeUtc == file.LastWriteTimeUtc &&
                    old.File.CreationTimeUtc == file.CreationTimeUtc ? old.Header :
                    cached != null ? new ClipHeader(cached.RecordedDurationSeconds, cached.CapturedAt) :
                    ReadHeader(path);
                if (header.IsCombined) continue;
                clips.Add(new ClipItem(file, cached ?? ClipDetailsStore.Read(file, game, header.CaptureTime), header));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidDataException or System.Text.Json.JsonException or NotSupportedException)
            {
                // A corrupt/unavailable shared manifest cannot abort the entire
                // Gallery scan or conceal other healthy saved recordings.
            }
        }
        return clips.Order(GalleryDayFeed.NewestSaved).ToList();
    }

    private static ClipHeader ReadHeader(string path)
    {
        if (AppProfile.IsPersonal && Recording.SharedReplayManifest.IsManifest(path))
        {
            var logical = Recording.SharedReplayManifest.Read(path);
            return new(logical.Duration, logical.CapturedAt) { IsCombined = logical.IsCombined };
        }
        if (!AppProfile.IsPersonal || Path.GetExtension(path).ToLowerInvariant() is not (".mkv" or ".webm"))
            return Mp4Info.Read(path);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var info = Task.Run(() => MediaInfo.ProbeAsync(path, deadline.Token, localOnly: true)).GetAwaiter().GetResult();
            return new ClipHeader(info.Duration, info.EmbeddedCreationTime);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or
            System.Text.Json.JsonException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return default;
        }
    }
}

internal readonly record struct ClipHeader(double? Duration, DateTimeOffset? CaptureTime)
{
    internal bool IsCombined { get; init; }
}

/// <summary>Reads MP4/MOV duration and creation time from the movie header without decoding media.</summary>
internal static class Mp4Info
{
    public static double? TryReadDuration(string path) => Read(path).Duration;

    public static ClipHeader Read(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".mp4" or ".mov" or ".m4v")) return default;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            return FindMvhd(fs, 0, fs.Length, insideMovie: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static ClipHeader FindMvhd(FileStream fs, long start, long end, bool insideMovie)
    {
        Span<byte> header = stackalloc byte[16];
        long pos = start;
        while (pos + 8 <= end)
        {
            fs.Position = pos;
            if (fs.Read(header[..8]) < 8) return default;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = Encoding.ASCII.GetString(header.Slice(4, 4));
            int headerSize = 8;
            if (size == 1)
            {
                if (fs.Read(header[8..16]) < 8) return default;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerSize = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < headerSize || size > end - pos) return default;

            if (type == "moov" && !insideMovie) return FindMvhd(fs, pos + headerSize, pos + size, insideMovie: true);
            if (type == "mvhd" && insideMovie)
            {
                Span<byte> body = stackalloc byte[32];
                if (size - headerSize < 32 || fs.Read(body) < 32 || body[0] > 1) return default;
                bool v1 = body[0] == 1;
                uint timescale = BinaryPrimitives.ReadUInt32BigEndian(v1 ? body.Slice(20, 4) : body.Slice(12, 4));
                ulong duration = v1 ? BinaryPrimitives.ReadUInt64BigEndian(body.Slice(24, 8)) : BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
                ulong created = v1 ? BinaryPrimitives.ReadUInt64BigEndian(body[4..]) : BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                const ulong unixEpochInMp4 = 2_082_844_800;
                DateTimeOffset? time = created >= unixEpochInMp4 &&
                    created - unixEpochInMp4 <= (ulong)DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                    ? DateTimeOffset.FromUnixTimeSeconds((long)(created - unixEpochInMp4)) : null;
                return new ClipHeader(timescale > 0 ? duration / (double)timescale : null, time);
            }
            pos += size;
        }
        return default;
    }
}

/// <summary>Small JPEG previews of clips, made once with FFmpeg and cached in %LOCALAPPDATA%\QuickClip\thumbs.</summary>
internal static class ThumbnailCache
{
    private static readonly string Dir = System.IO.Path.Combine(AppProfile.LocalDirectory, "thumbs");
    private static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>Reads a cached thumbnail, scaled down to <paramref name="width"/> pixels (call off the UI thread; the image is frozen).</summary>
    public static ImageSource LoadImage(string path, int width)
    {
        var image = new System.Windows.Media.Imaging.BitmapImage();
        image.BeginInit();
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = width;
        image.UriSource = new Uri(path);
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static int WidthFor(double devicePixels) => devicePixels switch
    {
        <= 480 => 480,
        <= 720 => 720,
        _ => 960,
    };

    public static string PathFor(FileInfo file, int width = 480)
    {
        var key = $"v2|{WidthFor(width)}|{file.FullName.ToUpperInvariant()}|{file.Length}|{file.CreationTimeUtc.Ticks}|{file.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20];
        return System.IO.Path.Combine(Dir, hash + ".jpg");
    }

    public static async Task<string?> GetAsync(FileInfo file, double? duration, int width = 480, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        width = WidthFor(width);
        string thumb = PathFor(file, width);
        Recording.SharedReplayManifest? shared = null;
        string[]? sourcePaths = null;
        if (AppProfile.IsPersonal && Recording.SharedReplayManifest.IsManifest(file.FullName))
        {
            // Validate every referenced source before returning even a cached
            // thumbnail, so stale previews do not conceal missing shared media.
            shared = Recording.SharedReplayManifest.Read(file.FullName);
            sourcePaths = shared.ResolveSources(file.FullName, AppSettings.Current).Select(source => source.Path).ToArray();
        }
        if (File.Exists(thumb)) return thumb;
        if (Deps.FFmpeg == null) return null;
        await Gate.WaitAsync(cancellationToken);
        string staging = Path.ChangeExtension(thumb, $".{Guid.NewGuid():N}.jpg");
        try
        {
            if (File.Exists(thumb)) return thumb;
            Directory.CreateDirectory(Dir);
            // A third of the way in tends to show the action rather than the lead-up.
            double at = duration is > 0.5 ? duration.Value * 0.33 : 0;
            foreach (double seek in at > 0 ? new[] { at, 0 } : [0])
            {
                cancellationToken.ThrowIfCancellationRequested();
                string input = file.FullName;
                double inputSeek = seek;
                if (shared != null && sourcePaths != null)
                {
                    long atUs = shared.FirstUs + (long)(seek * 1_000_000);
                    int index = Array.FindIndex(shared.Slices, s => atUs >= s.FirstUs && atUs < s.LastUs);
                    if (index < 0) index = shared.Slices.Length - 1;
                    input = sourcePaths[index];
                    inputSeek = Math.Max(0, (atUs - shared.Slices[index].SourceFirstUs) / 1_000_000d);
                }
                using var p = Process.Start(Proc.StartInfo(Deps.FFmpeg,
                [
                    "-hide_banner", "-nostdin", "-v", "error", "-ss", Fmt.Num(inputSeek), "-i", input,
                    "-frames:v", "1", "-vf", $"scale='min({width},iw)':-2:flags=lanczos", "-q:v", "3", "-y", staging,
                ]));
                if (p == null) return null;
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                var drain = p.StandardError.ReadToEndAsync();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try { await p.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    try { p.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { } // Exited after the deadline.
                    await p.WaitForExitAsync();
                    await drain;
                    return null;
                }
                await drain;
                if (p.ExitCode == 0 && File.Exists(staging) && new FileInfo(staging).Length > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(staging, thumb, overwrite: true);
                    return thumb;
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Failure(DiagnosticCategory.Library, "Thumbnail generation failed", ex);
            return null;
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Gate.Release();
        }
    }
}
