using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Browsing;

/// <summary>Shared by items in one scan. Reference identity distinguishes sessions as well as rescans.</summary>
internal sealed class ScanIdentity(long sequence)
{
    public long Sequence { get; } = sequence;
}

/// <summary>Metadata obtained from the cache values that verified during the scan.</summary>
internal sealed record ScannedMedia(CacheValueSource FirstSource, int Fragments, DateTimeOffset LatestUse, MediaFormat Format,
    long Size, long CachedBytes, bool HasGaps, bool HasHeader)
{
    public long MinimumExpectedSize { get; init; } = Size;
    public bool TailLayoutUncertain { get; init; }
    public bool InspectionLimited { get; init; }
    public CacheEntry? ConfirmedRawTail { get; init; }
    public VerifiedStreamExtent? VerifiedExtent { get; init; }
}

/// <summary>Reads a candidate catalog without changing the session's active selection.</summary>
internal static class CatalogScanner
{
    private sealed record ScanContext(CacheDatabase Database, IReadOnlyList<string> Directories,
        IReadOnlyList<IReadOnlyList<CacheEntry>> Groups);

    public static RecoveryCatalog Scan(CacheSource source, ScanIdentity identity, IProgress<RecoveryProgress>? progress,
        CancellationToken cancellationToken, UiLanguage warningLanguage)
    {
        var discovery = source.Discover([], [], cancellationToken);
        var text = UiText.For(warningLanguage);
        var databases = discovery.Databases;
        if (databases.Count == 0)
        {
            if (discovery.LockedProfile is { } locked) { throw locked; }
            throw ScanFailure(discovery.Warnings.Count == 0 ? "NoCacheDatabases" : "NoUsableCacheProfiles");
        }
        var found = new List<RecoveryItem>();
        var warnings = discovery.Warnings.Select(warning => warning.Render(text)).ToList();
        var unreadable = 0;
        var unknown = 0;
        var contexts = new List<ScanContext>(databases.Count);
        var hasReadableIndex = false;
        foreach (var database in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = CacheIndexReader.Read(database, database.LocalKey, text, cancellationToken: cancellationToken);
            hasReadableIndex |= snapshot.HasReadableIndex;
            warnings.AddRange(snapshot.Warnings.Select(w => $"{database}: {w}"));
            var groups = database.IsMediaCache
                ? StreamedFilePlanner.GroupByFile(snapshot.Entries).Select(g => (IReadOnlyList<CacheEntry>)g.ToArray()).ToList()
                : snapshot.Entries.OrderBy(e => e.Key).Select(e => (IReadOnlyList<CacheEntry>)new[] { e }).ToList();
            contexts.Add(new ScanContext(database, snapshot.VersionDirectories, groups));
        }
        if (!hasReadableIndex)
        {
            if (discovery.LockedProfile is { } locked) { throw locked; }
            throw ScanFailure("UnreadableIndexes");
        }

        var total = contexts.Sum(context => context.Groups.Count);
        var processed = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        foreach (var (database, directories, groups) in contexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = new CacheValueReader(database.LocalKey, directories);
            var batchSize = progress is null ? groups.Count : Math.Min(32, groups.Count);
            var candidates = new ScannedMedia?[batchSize];
            for (var start = 0; start < groups.Count;)
            {
                var count = Math.Min(batchSize, groups.Count - start);
                Parallel.For(0, count, options, offset =>
                    candidates[offset] = Identify(database, groups[start + offset], reader, cancellationToken));

                // Commit and report in source order, once all workers in this batch have finished.
                for (var offset = 0; offset < count; offset++)
                {
                    if (candidates[offset] is not { } candidate) { unreadable++; continue; }
                    if (candidate.Format == MediaFormat.Binary) { unknown++; continue; }
                    found.Add(new RecoveryItem(identity, database, directories, groups[start + offset], candidate, found.Count + 1));
                }
                start += count;
                processed += count;
                progress?.Report(new RecoveryProgress(database.ToString(), processed, total, found.Count));
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        VideoThumbnailMatcher.Match(found, cancellationToken);
        return new RecoveryCatalog(found, databases.Count, unreadable, unknown, warnings);

        InvalidDataException ScanFailure(string key) => text.InvalidData(key, discovery.Warnings);
    }

    private static ScannedMedia? Identify(CacheDatabase database, IReadOnlyList<CacheEntry> group, CacheValueReader reader,
        CancellationToken token)
    {
        if (!database.IsMediaCache)
        {
            var entry = group[0];
            using var value = reader.Open(entry, token);
            return value is null ? null : new ScannedMedia(value.SourceOf(entry), 1, entry.EstimatedLastUse,
                MediaSniffer.Detect(value.Memory.Span), value.Memory.Length, value.Memory.Length, false, true);
        }

        var plan = StreamedFilePlanner.BuildVerifiedPlan(group, entry => reader.Open(entry, token), cancellationToken: token);
        if (plan.CachedBytes == 0) { return null; }
        return new ScannedMedia(plan.FirstSource, plan.Fragments.Count, plan.LatestUse, plan.Format,
            plan.FileSize, plan.CachedBytes, plan.HasGaps, plan.HasHeader)
        {
            MinimumExpectedSize = plan.MinimumExpectedSize,
            TailLayoutUncertain = plan.TailLayoutUncertain,
            InspectionLimited = plan.InspectionLimited,
            ConfirmedRawTail = plan.ConfirmedRawTail,
            VerifiedExtent = plan.VerifiedExtent,
        };
    }
}
