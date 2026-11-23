using System.Runtime.InteropServices;
using System.Text.Json;
using QuickClip.Gallery;
using QuickClip.Library;
using QuickClip.Media;

namespace QuickClip.Recording;

internal sealed class ReplayOverlapService(LibraryIndex index, ReplaySegmentCatalog catalog)
{
    internal async Task<ReplayOverlap.Group[]> FindAsync(IEnumerable<string> paths, CancellationToken token)
    {
        var scope = paths.Where(path => SharedReplayManifest.IsManifest(path) && !SharedReplayManifest.IsCombinedPath(path))
            .ToHashSet(SavedRecordingFolders.Paths);
        if (scope.Count < 2) return [];
        var rows = await index.ReadGalleryAsync(null, null, token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var candidates = new List<ReplayOverlap.Candidate>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!scope.Contains(row.Path) || row.Details.IsHidden || row.Identity == null ||
                    ClipLibrary.IsMomentsPath(row.Path)) continue;
                var file = new MediaSource(row.Path, new(row.Stamp.Created.Ticks, row.Stamp.Modified.Ticks, row.Stamp.Length, row.Identity));
                try
                {
                    using var handle = file.OpenVerified();
                    var manifest = SharedReplayManifest.Read(LibraryFiles.StablePath(handle));
                    if (!manifest.IsCombined) candidates.Add(new(row, file, manifest));
                }
                catch (Exception ex) when (LibraryFiles.IsAccessError(ex) ||
                    ex is InvalidDataException or JsonException or ExportException) { }
            }
            // Only open the packet proofs for clips in an actual interval component.
            var possible = ReplayOverlap.Find(candidates).SelectMany(group => group.Clips).ToArray();
            var sealedSelections = catalog.VerifyUnionSelections(possible.Select(clip => clip.Manifest).ToArray(), token);
            return ReplayOverlap.Find(possible.Where(clip => sealedSelections.ContainsKey(clip.Manifest)));
        }, token).ConfigureAwait(false);
    }

    internal Task<Guid> CombineAsync(ReplayOverlap.Group selection, AppSettings settings, int limitSeconds, CancellationToken token) =>
        Task.Run(async () =>
        {
            var group = ReplayOverlap.Select(selection.Clips, limitSeconds);
            var first = group.Clips[0];
            var originals = group.Clips.Select(clip => clip.Media).ToArray();
            using var ownership = MediaOwnership.Current.TryReserveVisibility(originals) ??
                throw new LibraryConflictException("Close the selected clips and let any media jobs finish before combining.");
            var originalPaths = MediaSource.HoldVerifiedPaths(originals, token);
            using var originalReads = originalPaths.Reads;
            var sealedSelections = catalog.VerifyUnionSelections(group.Clips.Select(clip => clip.Manifest).ToArray(), token);
            var allSources = new List<ReplaySegmentCatalog.PacketSource>();
            foreach (var clip in group.Clips)
            {
                if (!sealedSelections.TryGetValue(clip.Manifest, out var registered) || clip.Manifest.IsCombined)
                    throw new LibraryConflictException("Original packet proof is missing or changed. Find overlapping clips again.");
                var playbackSources = clip.Manifest.ResolveSources(clip.Media.Path, settings);
                if (!playbackSources.Zip(registered).All(pair =>
                    pair.First.Stamp == pair.Second.Source.Media.Stamp &&
                    SavedRecordingFolders.Paths.Equals(pair.First.Path, pair.Second.Source.Media.Path)))
                    throw new LibraryConflictException("Original footage moved. Find overlapping clips again.");
                allSources.AddRange(registered);
            }
            var packetSources = allSources.DistinctBy(source => source.Source.Id).ToArray();
            if (packetSources.Length > SharedReplayManifest.MaxSlices)
                throw new SharedTimelinePlanner.SliceLimitException();

            var media = packetSources.Select(source => source.Source.Media).ToArray();
            var proofs = packetSources.Select(source => source.Proof).ToArray();
            var verified = MediaSource.HoldVerifiedPaths(media.Concat(proofs).ToArray(), token);
            using var verifiedReads = verified.Reads;
            var mediaPaths = verified.Paths[..media.Length];
            var proofPaths = verified.Paths[media.Length..];
            string sourceDirectory = Path.GetDirectoryName(media[0].Path)!;
            string poolRoot = FindPoolRoot(sourceDirectory);
            using var pinnedPool = LibraryFiles.OpenSafeDirectory(sourceDirectory);
            string stablePool = LibraryFiles.StablePath(pinnedPool);
            string resultFolder = Path.GetDirectoryName(first.Media.Path)!;
            using var pinnedFolder = LibraryFiles.OpenSafeDirectory(resultFolder);
            string stableFolder = LibraryFiles.StablePath(pinnedFolder);
            if (!SavedRecordingFolders.Paths.Equals(stablePool, Path.GetDirectoryName(mediaPaths[0])) ||
                !SavedRecordingFolders.Paths.Equals(stableFolder, Path.GetDirectoryName(originalPaths.Paths[0])) ||
                !ClipLibrary.IsSourcePoolPath(stablePool) ||
                ClipLibrary.IsMomentsPath(stablePool) || ClipLibrary.IsMomentsPath(stableFolder))
                throw new LibraryConflictException("The verified Gallery folder or original source pool changed.");

            var id = Guid.NewGuid();
            MediaSource playback = media[0];
            var original = first.Manifest.Slices[0];
            long sourceFirst = original.SourceFirstUs, sourceLast = original.SourceLastUs;
            string? staging = null;
            try
            {
                if (media.Length > 1)
                {
                    MediaProcessing.CheckFreeSpace(sourceDirectory, media.Sum(source => source.Stamp.Bytes));
                    staging = ClipNaming.ReserveStagingPath(stablePool, ".mp4");
                }
                long decodeStart = VerifyOrPack(mediaPaths, proofPaths, first.Manifest.Epoch,
                    group.FirstUs, group.LastUs, staging, token);
                if (staging != null)
                {
                    string name = $"union-{id:N}.mp4";
                    using var nativeWrite = new FileStream(staging, FileMode.Open, FileAccess.Write, FileShare.None);
                    nativeWrite.Flush(flushToDisk: true);
                    nativeWrite.Dispose();
                    File.Move(staging, Path.Combine(stablePool, name));
                    staging = null;
                    playback = MediaSource.Capture(Path.Combine(sourceDirectory, name));
                    using var packed = playback.OpenVerified();
                    if (!SavedRecordingFolders.Paths.Equals(LibraryFiles.StablePath(packed), Path.Combine(stablePool, name)))
                        throw new LibraryConflictException("The original pool changed while combining.");
                    sourceFirst = decodeStart;
                    sourceLast = group.LastUs;
                }
            }
            finally { if (staging != null) File.Delete(staging); }

            var stamp = playback.Stamp;
            var slice = new SharedReplayManifest.Slice(id, Path.GetRelativePath(poolRoot, playback.Path).Replace('\\', '/'),
                stamp.Identity ?? throw new ExportException("The playback media has no stable file identity."),
                stamp.Created, stamp.Modified, stamp.Bytes, sourceFirst, sourceLast,
                group.FirstUs, group.LastUs, original.Width, original.Height);
            var output = new SharedReplayManifest(SharedReplayManifest.CurrentVersion, id, first.Manifest.Session, first.Manifest.Epoch,
                first.Manifest.CapturedAt, first.Manifest.Game, group.FirstUs, group.LastUs, [slice]) { IsCombined = true };
            string resultName = SharedReplayManifest.CombinedPrefix + id.ToString("N") + SharedReplayManifest.Extension;
            string stablePath = Path.Combine(stableFolder, resultName);
            token.ThrowIfCancellationRequested();
            output.Publish(stableFolder, "", path =>
            {
                File.Move(path, stablePath);
                return stablePath;
            });
            var result = MediaSource.Capture(Path.Combine(resultFolder, resultName));
            using var resultRead = result.OpenVerified();
            if (!SavedRecordingFolders.Paths.Equals(LibraryFiles.StablePath(resultRead), stablePath))
                throw new LibraryConflictException("The Gallery folder changed while combining.");
            var audioMix = ClipDetailsStore.Read(new FileInfo(first.Media.Path), first.Manifest.Game, null).InitialAudioMix;
            if (audioMix is { Length: > 0 })
                ClipDetailsStore.TryWrite(result.Path, new(output.CapturedAt, output.Game) { InitialAudioMix = audioMix });
            return await index.PublishReplayUnionAsync(group, output, result, playback, token).ConfigureAwait(false);
        }, token);

    private static string FindPoolRoot(string directory)
    {
        for (string? folder = directory; folder != null; folder = Path.GetDirectoryName(folder))
            if (Path.GetFileName(folder).Equals(SharedReplayManifest.PoolFolder, StringComparison.OrdinalIgnoreCase))
                return Path.GetDirectoryName(folder)!;
        throw new InvalidDataException("The original source is outside the QuickClip pool.");
    }

    internal static long VerifyOrPack(string[] media, string[] proofs, long epoch, long firstUs, long lastUs,
        string? destination, CancellationToken token)
    {
        CaptureEngine.Initialize();
        var error = new char[1024];
        int status = qc_combine_shared_replay(media, proofs, media.Length, epoch, firstUs, lastUs, destination,
            out long decodeStart, () => token.IsCancellationRequested ? 1 : 0, error, error.Length);
        token.ThrowIfCancellationRequested();
        if (status == 0) throw new ExportException(new string(error).TrimEnd('\0'));
        return decodeStart;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Cancel();

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode)]
    private static extern int qc_combine_shared_replay(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] media,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] proofs,
        int count, long epoch, long fromUs, long toUs, string? destination, out long decodeStartUs, Cancel cancelled,
        [Out] char[] error, int errorLength);
}
