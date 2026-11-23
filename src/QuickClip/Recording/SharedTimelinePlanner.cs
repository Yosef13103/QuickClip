namespace QuickClip.Recording;

/// <summary>
/// Plans a virtual clip over already verified, immutable source segments.
/// Never assumes that adjacent stream packets can be losslessly concatenated,
/// nor invents media for unrecorded gaps. All times are session-relative µs.
/// </summary>
internal static class SharedTimelinePlanner
{
    internal readonly record struct Range(long FirstUs, long LastUs)
    {
        public long DurationUs => LastUs - FirstUs;
    }

    internal sealed record Piece(Guid SourceId, long FromUs, long ToUs);
    internal sealed class SliceLimitException() : IOException("Too many source slices for one shared clip.");
    internal sealed record Plan(IReadOnlyList<Piece> Reused,
        IReadOnlyList<Range> Missing, long FromUs, long ToUs)
    {
        internal bool Complete => Missing.Count == 0;
    }

    internal static Plan Build(long fromUs, long toUs,
        IEnumerable<ReplaySegmentCatalog.Source> known, long requiredSourceId)
    {
        if (fromUs < 0 || toUs <= fromUs || requiredSourceId <= 0)
            throw new ArgumentOutOfRangeException(nameof(fromUs), "Invalid replay time/source.");
        var sources = known
            .Where(source => source.Id != Guid.Empty &&
                source.FirstSourceId == requiredSourceId &&
                source.LastSourceId == requiredSourceId &&
                source.LastUs > source.FirstUs)
            .OrderBy(source => source.FirstUs).ThenByDescending(source => source.LastUs)
            .ToArray();
        var reused = new List<Piece>();
        var missing = new List<Range>();
        long cursor = fromUs;
        while (cursor < toUs)
        {
            // A missing interval also needs a slice. Bound the work before
            // persisting any new sources for this request.
            if (reused.Count + missing.Count >= SharedReplayManifest.MaxSlices)
                throw new SliceLimitException();
            ReplaySegmentCatalog.Source? best = null;
            foreach (var source in sources)
            {
                if (source.FirstUs > cursor) break;
                if (source.LastUs > cursor && (best == null || source.LastUs > best.LastUs))
                    best = source;
            }

            if (best != null)
            {
                long end = Math.Min(best.LastUs, toUs);
                reused.Add(new(best.Id, cursor, end));
                cursor = end;
                continue;
            }

            long next = toUs;
            foreach (var source in sources)
                if (source.FirstUs > cursor) next = Math.Min(next, source.FirstUs);
            if (next <= cursor)
                throw new InvalidDataException("Shared replay planner cannot advance.");
            missing.Add(new(cursor, next));
            cursor = next;
        }

        return new(reused, missing, fromUs, toUs);
    }

    internal static ReplaySegmentCatalog.Part[] Stitch(Plan plan,
        IEnumerable<ReplaySegmentCatalog.Source> available, long sourceId)
    {
        var complete = Build(plan.FromUs, plan.ToUs, available, sourceId);
        if (!complete.Complete)
            throw new InvalidDataException("A source is missing from this clip; no empty or black frames are fabricated.");
        var parts = complete.Reused
            .Select(p => new ReplaySegmentCatalog.Part(p.SourceId, p.FromUs, p.ToUs))
            .ToArray();
        return parts;
    }
}
