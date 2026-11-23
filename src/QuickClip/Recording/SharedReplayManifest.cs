using System.Text;
using System.Text.Json;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

/// <summary>
/// Small durable user-visible logical clip. Video and independent AAC stems live
/// in immutable private MKV sources; slices form one continuous presentation.
/// References are portable with the configured clips directory, not absolute
/// paths inside JSON. Only the app-owned source pool is ever accepted.
/// </summary>
internal sealed record SharedReplayManifest(
    int Version, Guid Id, Guid Session, long Epoch, DateTimeOffset CapturedAt,
    string Game, long FirstUs, long LastUs, SharedReplayManifest.Slice[] Slices)
{
    internal const string Extension = ".qclip";
    internal const int CurrentVersion = 1;
    internal const string PoolFolder = ".quickclip-sources";
    internal const string CombinedPrefix = ".quickclip-combined-";
    internal const int MaxBytes = 262_144;
    internal const int MaxSlices = 128;

    internal sealed class SourcePoolUnavailableException() : IOException(
        "The original shared MKVs could not be verified in one local source pool. " +
        "Make the original Gallery folder available or use a standalone export.");

    internal sealed record Slice(Guid Source, string RelativePath, string Identity,
        long CreatedTicks, long ModifiedTicks, long Bytes,
        long SourceFirstUs, long SourceLastUs,
        long FirstUs, long LastUs, int Width, int Height);

    public bool IsCombined { get; init; }

    internal double Duration => (LastUs - FirstUs) / 1_000_000d;

    internal static string Pool(string root) => Path.Combine(Path.GetFullPath(root), PoolFolder);

    /// <summary>Resolve every slice in one local pool proven by its file
    /// identities. An external copy can use a retained Gallery root.</summary>
    internal MediaSource[] ResolveSources(string manifestPath, AppSettings settings)
    {
        Validate();
        foreach (string root in CandidateRoots().Distinct(SavedRecordingFolders.Paths))
        {
            if (ClipLibrary.IsMomentsPath(root) ||
                LibraryFiles.InspectPath(Pool(root), directory: true) != ClipAvailability.Available)
                continue;
            try { return CaptureSources(root); }
            catch (Exception ex) when (ex is InvalidDataException or ExportException || LibraryFiles.IsAccessError(ex))
            {
                // A different allowed root may still contain the exact originals.
            }
        }
        throw new SourcePoolUnavailableException();

        IEnumerable<string> CandidateRoots()
        {
            if (Path.IsPathFullyQualified(settings.ClipsFolder)) yield return Path.GetFullPath(settings.ClipsFolder);
            for (string? ancestor = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
                 ancestor != null && ancestor != Path.GetPathRoot(ancestor); ancestor = Path.GetDirectoryName(ancestor))
                yield return ancestor;
            foreach (string additional in SavedRecordingFolders.Additional(settings)) yield return additional;
        }
    }

    internal static bool IsManifest(string path) =>
        Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);

    internal static bool IsCombinedPath(string path) => IsManifest(path) &&
        Path.GetFileNameWithoutExtension(path).StartsWith(CombinedPrefix, StringComparison.OrdinalIgnoreCase);

    internal static SharedReplayManifest FromSources(string root, Guid session, long epoch,
        DateTimeOffset capturedAt, string game,
        IReadOnlyList<ReplaySegmentCatalog.Part> parts,
        IReadOnlyList<ReplaySegmentCatalog.Source> sources)
    {
        if (session == Guid.Empty || epoch <= 0 || parts.Count is < 1 or > MaxSlices)
            throw new InvalidDataException("Invalid shared clip session or source count.");
        var indexed = sources.ToDictionary(source => source.Id);
        long next = parts[0].FirstUs;
        var slices = new List<Slice>(parts.Count);
        foreach (var part in parts)
        {
            if (part.FirstUs != next || part.LastUs <= part.FirstUs ||
                !indexed.TryGetValue(part.SourceId, out var source) ||
                source.Session != session || source.FirstSourceId != epoch || source.LastSourceId != epoch ||
                part.FirstUs < source.FirstUs || part.LastUs > source.LastUs ||
                source.Media.Stamp.Identity == null)
                throw new InvalidDataException("A source does not belong to the recorded timeline.");
            string relative = Path.GetRelativePath(Path.GetFullPath(root), source.Media.Path);
            _ = ResolveSource(root, relative); // assert this source really is inside app-owned pool
            var stamp = source.Media.Stamp;
            slices.Add(new(source.Id, relative.Replace('\\', '/'), stamp.Identity,
                stamp.Created, stamp.Modified, stamp.Bytes,
                source.FirstUs, source.LastUs, part.FirstUs, part.LastUs,
                source.Width, source.Height));
            next = part.LastUs;
        }
        return new(CurrentVersion, Guid.NewGuid(), session, epoch, capturedAt,
            game, parts[0].FirstUs, next, slices.ToArray());
    }

    internal static SharedReplayManifest Read(string path)
    {
        if (!IsManifest(path)) throw new InvalidDataException("Not a QuickClip shared clip.");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.SequentialScan);
        if (source.Length is < 2 or > MaxBytes)
            throw new InvalidDataException("Shared clip manifest has an invalid size.");
        var doc = JsonSerializer.Deserialize<SharedReplayManifest>(source);
        if (doc is null) throw new InvalidDataException("Invalid shared clip.");
        doc.Validate();
        return doc;
    }

    internal void Validate()
    {
        if (Version != CurrentVersion || Id == Guid.Empty || Session == Guid.Empty ||
            Epoch <= 0 || string.IsNullOrWhiteSpace(Game) || Game.Length > 256 ||
            FirstUs < 0 || LastUs <= FirstUs ||
            Slices is null || Slices.Length is < 1 or > MaxSlices || (IsCombined && Slices.Length != 1) ||
            LastUs - FirstUs > 3_600_000_000L)
            throw new InvalidDataException("Unsupported or invalid shared clip metadata.");
        long next = FirstUs;
        foreach (var p in Slices)
        {
            if (p is null || p.Source == Guid.Empty || string.IsNullOrWhiteSpace(p.RelativePath) ||
                string.IsNullOrWhiteSpace(p.Identity) || p.Identity.Length > 128 ||
                p.CreatedTicks <= 0 || p.ModifiedTicks <= 0 || p.Bytes <= 0 ||
                p.Width <= 0 || p.Height <= 0 ||
                p.SourceFirstUs < 0 || p.SourceLastUs <= p.SourceFirstUs ||
                p.FirstUs != next || p.LastUs <= p.FirstUs ||
                p.FirstUs < p.SourceFirstUs || p.LastUs > p.SourceLastUs)
                throw new InvalidDataException("Invalid or non-contiguous source reference.");
            next = p.LastUs;
        }
        if (next != LastUs) throw new InvalidDataException("Shared clip has a timeline gap.");
    }

    internal static string ResolveSource(string root, string relative, bool combined = false)
    {
        string pool = Pool(root);
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains(':') || relative.Any(char.IsControl))
            throw new InvalidDataException("Shared source path is not local and relative.");
        string path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        bool original = Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase);
        bool packed = combined && Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileNameWithoutExtension(path).StartsWith("union-", StringComparison.Ordinal) &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(path)[6..], "N", out _);
        if (!LibraryFiles.Within(path, pool) || !(original || packed))
            throw new InvalidDataException("Shared source escapes the app-owned MKV pool.");
        return path;
    }

    internal string[] VerifiedPaths(string root)
    {
        Validate();
        return CaptureSources(root).Select(source => source.Path).ToArray();
    }

    private MediaSource[] CaptureSources(string root)
    {
        var sources = new MediaSource[Slices.Length];
        for (int i = 0; i < Slices.Length; ++i)
        {
            var slice = Slices[i];
            string path = ResolveSource(root, slice.RelativePath, IsCombined);
            var actual = MediaSource.Capture(path);
            if (actual.Stamp.Identity != slice.Identity ||
                actual.Stamp.Created != slice.CreatedTicks ||
                actual.Stamp.Modified != slice.ModifiedTicks ||
                actual.Stamp.Bytes != slice.Bytes)
                throw new InvalidDataException("An original shared MKV is missing or has changed.");
            sources[i] = actual;
        }
        return sources;
    }

    /// <summary>
    /// mpv EDL decodes/precisely seeks each referenced slice without remuxing,
    /// scaling or writing duplicate media; geometry can change between parts.
    /// All paths are verified before being placed in the virtual URL.
    /// </summary>
    internal string MpvEdl(string root) => FormatMpvEdl(VerifiedPaths(root));

    internal (string Input, IDisposable Sources) OpenMpvEdl(string path, AppSettings settings,
        CancellationToken token = default)
    {
        var manifest = MediaSource.Capture(path);
        var ownership = MediaOwnership.Current.TryAcquirePlayback(manifest, Id) ??
            throw new ExportException("This clip is being combined. Try opening it again.");
        try
        {
            var sources = ResolveSources(path, settings);
            var verified = MediaSource.HoldVerifiedPaths(sources, token);
            try { return (FormatMpvEdl(verified.Paths), new PlaybackReads(verified.Reads, ownership)); }
            catch { verified.Reads.Dispose(); throw; }
        }
        catch { ownership.Dispose(); throw; }
    }

    private sealed class PlaybackReads(IDisposable sources, IDisposable ownership) : IDisposable
    {
        public void Dispose()
        {
            sources.Dispose();
            ownership.Dispose();
        }
    }

    private string FormatMpvEdl(string[] paths)
    {
        var sections = new string[Slices.Length];
        for (int i = 0; i < sections.Length; ++i)
        {
            var part = Slices[i];
            string path = paths[i];
            string position = ((part.FirstUs - part.SourceFirstUs) / 1_000_000d)
                .ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            string duration = ((part.LastUs - part.FirstUs) / 1_000_000d)
                .ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            sections[i] = $"%{Encoding.UTF8.GetByteCount(path)}%{path},{position},{duration}";
        }
        return "edl://" + string.Join(';', sections);
    }

    /// <summary>Staged in the same directory, then atomically published using
    /// the normal collision-safe naming policy. Only a complete manifest is visible.</summary>
    internal string Publish(string directory, string stem, Func<string, string>? publishStaged = null)
    {
        Validate();
        Directory.CreateDirectory(directory);
        string staged = ClipNaming.ReserveStagingPath(directory, Extension);
        try
        {
            using (var stream = new FileStream(staged, FileMode.Create, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(flushToDisk: true);
            }
            if (new FileInfo(staged).Length > MaxBytes)
                throw new InvalidDataException("Shared clip metadata exceeds the size limit.");
            return publishStaged is null
                ? ClipNaming.Publish(staged, directory, stem, Extension)
                : publishStaged(staged);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }
}
