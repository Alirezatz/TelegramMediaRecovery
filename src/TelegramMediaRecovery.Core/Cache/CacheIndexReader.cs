using System.Security.Cryptography;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>One shared index replay policy for browsing and CLI recovery. The current generation wins.</summary>
public static class CacheIndexReader
{
    public static CacheIndexSnapshot Read(CacheDatabase database, LocalKey key, bool includeOldVersions = true,
        int maxEntrySize = CacheRecordLayout.MaxEntrySize, CancellationToken cancellationToken = default) =>
        Read(database, key, UiText.English, includeOldVersions, maxEntrySize, cancellationToken);

    internal static CacheIndexSnapshot Read(CacheDatabase database, LocalKey key, UiText text, bool includeOldVersions = true,
        int maxEntrySize = CacheRecordLayout.MaxEntrySize, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var warnings = new List<string>();
        var versions = CacheVersionStore.SelectGenerations(database.Path, includeOldVersions, warnings.Add, cancellationToken, text);
        return ReadSelectedGenerations(versions, key, text, includeOldVersions, maxEntrySize, warnings, cancellationToken);
    }

    private static CacheIndexSnapshot ReadSelectedGenerations(IReadOnlyList<CacheVersionStore.Generation> versions,
        LocalKey key, UiText text, bool includeFallback, int maxEntrySize, List<string> warnings, CancellationToken cancellationToken)
    {
        var byKey = new Dictionary<CacheKey, CacheEntry>();
        var merged = new List<CacheEntry>();
        var indexedPlaces = new HashSet<PlaceId>();
        var records = 0;
        var liveCount = 0;
        var olderCount = 0;
        var trackTime = false;
        var hasReadableIndex = false;
        foreach (var replay in ReplaySelectedIndexes(versions, key, maxEntrySize, includeFallback, cancellationToken,
            warning => warnings.Add(warning.Render(text))))
        {
            var parsed = replay.Index;
            if (replay.IsPrimary)
            {
                hasReadableIndex |= parsed.HasReadableIndex;
                records += parsed.RecordsRead;
                if (replay.GenerationIndex == 0) { liveCount = parsed.Entries.Count; trackTime = parsed.Header.TrackEstimatedTime; }
            }

            if (parsed.RejectedStore is { } rejected) { indexedPlaces.Add(rejected.Place); }
            foreach (var (entryKey, entry) in parsed.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                indexedPlaces.Add(entry.Place);
                if (byKey.TryGetValue(entryKey, out var current)) { current.IncludeMatchingLocation(entry); }
                else if (replay.CanAddEntries)
                {
                    entry.FromFallbackIndex = !replay.IsPrimary;
                    byKey.Add(entryKey, entry);
                    merged.Add(entry);
                    if (replay.GenerationIndex != 0) { olderCount++; }
                }
            }
        }
        if (versions.All(v => v.BinlogPath is null)) { warnings.Add(text["CacheIndexMissing"]); }
        cancellationToken.ThrowIfCancellationRequested();
        return new CacheIndexSnapshot(merged, versions.Select(v => v.Path).ToArray(),
            versions.Count > 0 && versions[0].BinlogPath is not null ? versions[0].Number : -1, trackTime, records, liveCount, warnings)
        {
            HasReadableIndex = hasReadableIndex,
            IndexedPlaces = indexedPlaces,
            OlderVersionEntryCount = olderCount,
        };
    }

    internal static Dictionary<(CacheKey Key, int Size, uint Checksum), CacheEntry> ReadMatchingEntries(
        IReadOnlyList<CacheVersionStore.Generation> versions, LocalKey key, IEnumerable<CacheEntry> selectedEntries,
        CancellationToken cancellationToken)
    {
        var wanted = new HashSet<(CacheKey, int, uint)>();
        foreach (var entry in selectedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            wanted.Add(entry.ContentIdentity);
        }

        // Match selected content before merging. A replacement at the same key can
        // coexist with a surviving copy of the value selected by the caller.
        var entries = new Dictionary<(CacheKey Key, int Size, uint Checksum), CacheEntry>();
        foreach (var replay in ReplaySelectedIndexes(versions, key, CacheRecordLayout.MaxEntrySize,
            includeFallback: true, cancellationToken))
        {
            foreach (var entry in replay.Index.Entries.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var identity = entry.ContentIdentity;
                if (!wanted.Contains(identity)) { continue; }
                if (entries.TryGetValue(identity, out var current)) { current.IncludeMatchingLocation(entry); }
                else { entries.Add(identity, entry); }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return entries;
    }

    private readonly record struct IndexReplay(int GenerationIndex, BinlogParseResult Index, bool IsPrimary, bool CanAddEntries);

    private static IEnumerable<IndexReplay> ReplaySelectedIndexes(IReadOnlyList<CacheVersionStore.Generation> versions,
        LocalKey key, int maxEntrySize, bool includeFallback, CancellationToken cancellationToken, Action<UiMessage>? warn = null)
    {
        var companions = new List<IndexReplay>();
        for (var index = 0; index < versions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var version = versions[index];
            if (version.BinlogPath is null) { continue; }
            var replay = ReplayGeneration(version, key, maxEntrySize, cancellationToken, warn, reportFallback: includeFallback);
            if (replay is null) { continue; }
            if (replay.Companion is { } companion)
            {
                companions.Add(new(index, companion, IsPrimary: false, CanAddEntries: includeFallback && replay.Primary.Truncated));
            }
            yield return new(index, replay.Primary, IsPrimary: true, CanAddEntries: true);
        }

        // A companion can supply a matching copy after the primary indexes establish precedence.
        foreach (var companion in companions) { yield return companion; }
    }

    /// <summary>Replays the completed compaction or its regular companion. Keeps a usable prefix if both copies are damaged.</summary>
    public static BinlogParseResult? ReadGeneration(CacheVersionStore.Generation version, LocalKey key, int maxEntrySize,
        CancellationToken cancellationToken, Action<UiMessage>? warn = null) =>
        ReplayGeneration(version, key, maxEntrySize, cancellationToken, warn)?.Primary;

    internal sealed record GenerationReplay(BinlogParseResult Primary, BinlogParseResult? Companion = null);

    internal static GenerationReplay? ReplayGeneration(CacheVersionStore.Generation version, LocalKey key, int maxEntrySize,
        CancellationToken cancellationToken, Action<UiMessage>? warn = null, bool reportFallback = false)
    {
        BinlogParseResult? primary = null;
        foreach (var path in CacheVersionStore.EnumerateIndexPaths(version.Path, version.BinlogPath, cancellationToken))
        {
            var name = Path.GetFileName(path);
            // A complete binlog-ready defines the live keys. Its optional companion still
            // identifies matching copies and occupied places, but need not be readable.
            var report = primary is { Truncated: false } ? null : warn;
            BinlogParseResult parsed;
            try
            {
                parsed = CacheBinlogReader.ReadFile(path, key, version.Number, maxEntrySize, cancellationToken);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or WrongKeyException or UnauthorizedAccessException or CryptographicException)
            {
                report?.Invoke(new UiMessage("CacheIndexReadError", version.Number, name, error.Message));
                continue;
            }

            if (parsed.Truncated)
            {
                var source = parsed.RejectedStore is { } rejected ? $"{name} [{rejected.Field} @{rejected.Offset}]" : name;
                report?.Invoke(new UiMessage("CacheIndexStopped", version.Number, source, parsed.StoppedAtOffset,
                    (long)parsed.PayloadLength + parsed.IncompleteTailBytes, parsed.RejectedRecords));
            }
            if (primary is null) { primary = parsed; continue; }
            if (primary.Truncated && (!parsed.Truncated || !primary.HasReadableIndex && parsed.HasReadableIndex))
            {
                return new(parsed, primary);
            }
            if (primary.Truncated && reportFallback && parsed.Entries.Count > 0)
            {
                warn?.Invoke(new UiMessage("CacheIndexFallback", version.Number, name, parsed.Entries.Count));
            }
            return new(primary, parsed);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return primary is null ? null : new(primary);
    }
}

public sealed record CacheIndexSnapshot(IReadOnlyList<CacheEntry> Entries, IReadOnlyList<string> VersionDirectories,
    int LiveVersion, bool TrackEstimatedTime, int RecordsRead, int LiveEntryCount, IReadOnlyList<string> Warnings)
{
    internal bool HasReadableIndex { get; init; }
    internal int OlderVersionEntryCount { get; init; }

    /// <summary>Places reserved by surviving entries and fully framed rejected Stores, before merging keys.</summary>
    public IReadOnlySet<PlaceId> IndexedPlaces { get; init; } = System.Collections.Frozen.FrozenSet<PlaceId>.Empty;
}
