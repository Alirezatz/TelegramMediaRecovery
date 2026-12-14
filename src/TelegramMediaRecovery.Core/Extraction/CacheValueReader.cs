using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Crypto;

namespace TelegramMediaRecovery.Core.Extraction;

internal readonly record struct RawCacheValue(byte[]? Bytes, long? Size, DateTimeOffset Date, SkipReason? Failure);

/// <summary>The selected read error and the place that produced it travel together into the report.</summary>
internal readonly record struct CacheReadFailure(SkipReason Reason, PlaceId? Place = null)
{
    public CacheReadFailure PreferAvailable(CacheReadFailure other) =>
        Reason == SkipReason.PlaceFileMissing && other.Reason != SkipReason.PlaceFileMissing ? other : this;
}

/// <summary>
/// Resolves a cache entry to its decrypted bytes, trying every known cache
/// version folder and verifying the XXH32 checksum before handing data back.
/// </summary>
/// <remarks>
/// The client only ever writes into the version folder named by the
/// <c>version</c> marker, but older folders survive after a compaction, and a
/// place id from a stale binlog can still point at a file that was never
/// overwritten. Trying each folder and checking the checksum turns "probably
/// right" into "provably right", which matters because the alternative is writing
/// 80 000 files of noise.
/// </remarks>
public sealed class CacheValueReader(
    LocalKey key,
    IReadOnlyList<string> versionDirectories,
    Action<string>? log = null)
{
    private static readonly ArrayPool<byte> Buffers = ArrayPool<byte>.Create(16 * 1024 * 1024, 2);
    private readonly LocalKey _key = key;
    private readonly (string Path, int? Version)[] _directories = versionDirectories
        .Select(path => (Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), CacheVersionStore.NumberFromDirectory(path)))
        .ToArray();
    private readonly Action<string>? _log = log;
    private readonly ConcurrentDictionary<string, (DateTime Modified, ILookup<string, string> Names)> _backupNames = new(StringComparer.Ordinal);
    private readonly Lazy<LiveLookup?>? _liveLookup;
    private readonly ConditionalWeakTable<CacheEntry, VerifiedLocation>? _verifiedLocations;

    // A preview or export can outlive the generation list captured by the scan.
    // Share the refresh across a single read operation and keep the fast path for verified copies.
    internal CacheValueReader(CacheDatabase database, IReadOnlyList<string> versionDirectories,
        IEnumerable<CacheEntry> selectedEntries, ConditionalWeakTable<CacheEntry, VerifiedLocation> verifiedLocations,
        CancellationToken token)
        : this(database.LocalKey, versionDirectories)
    {
        _liveLookup = new(() => ReadCurrentGenerations(database, selectedEntries, token));
        _verifiedLocations = verifiedLocations;
    }

    internal sealed record VerifiedLocation((string Path, int? Version) Directory, PlaceId Place);
    private sealed record LiveLookup(CacheValueReader Reader, Dictionary<(CacheKey, int, uint), CacheEntry> Entries);

    private static LiveLookup? ReadCurrentGenerations(CacheDatabase database, IEnumerable<CacheEntry> selectedEntries, CancellationToken token)
    {
        var generations = CacheVersionStore.SelectGenerations(database.Path, includeOldVersions: true, warn: null, token);
        if (generations.Count == 0) { return null; }

        var entries = CacheIndexReader.ReadMatchingEntries(generations, database.LocalKey, selectedEntries, token);
        return new(new CacheValueReader(database.LocalKey, generations.Select(generation => generation.Path).ToArray()), entries);
    }

    /// <summary>Number of lookups that needed a different generation or indexed location.</summary>
    private int _fallbackHits;
    public int FallbackHits => _fallbackHits;

    /// <summary>Number of place files that could not be found at all.</summary>
    private int _missingFiles;
    public int MissingFiles => _missingFiles;

    /// <summary>Number of place files that existed but failed the checksum.</summary>
    private int _checksumFailures;
    public int ChecksumFailures => _checksumFailures;

    /// <summary>Number of place files that did not open with our local key.</summary>
    private int _wrongKeyFiles;
    public int WrongKeyFiles => _wrongKeyFiles;

    /// <summary>
    /// Reads the value of <paramref name="entry"/> and verifies its checksum.
    /// </summary>
    public ReadOnlyMemory<byte>? Read(CacheEntry entry)
    {
        using var value = Open(entry);
        if (value is null) { return null; }
        return value.Memory.ToArray();
    }

    /// <summary>Verifies a value in pooled memory. Dispose before reading another large value.</summary>
    public CacheValueLease? Open(CacheEntry entry, CancellationToken cancellationToken = default) =>
        Open(entry, cancellationToken, out _);

    internal CacheValueLease? Open(CacheEntry entry, CancellationToken cancellationToken, out CacheReadFailure failure)
    {
        var value = OpenIndexed(entry, cancellationToken, out failure);
        return value ?? (_verifiedLocations is { } locations ? OpenLive(entry, locations, cancellationToken, ref failure) : null);
    }

    private CacheValueLease? OpenLive(CacheEntry entry, ConditionalWeakTable<CacheEntry, VerifiedLocation> locations,
        CancellationToken cancellationToken, ref CacheReadFailure failure)
    {
        CacheValueLease? value;
        if (locations.TryGetValue(entry, out var location))
        {
            value = OpenLocation(entry, location.Directory, location.Place, cancellationToken, out var rememberedFailure);
            if (value is not null) { return value; }
            // The index can forget a relocation before a temporarily unavailable copy becomes readable again.
            failure = failure.PreferAvailable(new(rememberedFailure, location.Place));
        }
        if (_liveLookup?.Value is not { } live) { return null; }

        // A new index can relocate this key, but its replacement must have the scanned size and checksum.
        if (live.Entries.TryGetValue(entry.ContentIdentity, out var current))
        {
            value = live.Reader.OpenIndexed(current, cancellationToken, out var relocatedFailure, Remember);
            if (value is not null) { return value; }
            failure = failure.PreferAvailable(relocatedFailure);
        }

        // The verified place can rotate to another generation after its index entry disappears.
        // It remains a candidate only for the originally scanned size and checksum.
        value = live.Reader.OpenIndexed(entry, cancellationToken, out var freshFailure, Remember, location?.Place);
        if (value is null) { failure = failure.PreferAvailable(freshFailure); }
        return value;

        void Remember(VerifiedLocation verified) => locations.AddOrUpdate(entry, verified);
    }

    // If no version verifies, report the first available copy's failure in version search order.
    private CacheValueLease? OpenIndexed(CacheEntry entry, CancellationToken cancellationToken, out CacheReadFailure failure,
        Action<VerifiedLocation>? onVerified = null, PlaceId? rememberedPlace = null)
    {
        failure = new(SkipReason.PlaceFileUnreadable, entry.Place);
        if (entry.Size <= 0)
        {
            return null;
        }

        CacheReadFailure? firstFailure = null;
        var failureOrder = (Directory: int.MaxValue, Place: int.MaxValue);
        var primaryPath = entry.Place.ToRelativePath();
        var alternate = entry.AlternateLocations;
        var indexedDirectory = FindIndexedDirectory(entry.Location);
        HashSet<(int Directory, PlaceId Place)>? attempted = alternate.Count == 0 ? null : [];

        // Test concrete index locations before looking for copies moved to other directories.
        if (indexedDirectory >= 0 && TryLocation(indexedDirectory, entry.Place) is { } indexed) { return indexed; }
        foreach (var location in alternate)
        {
            var directory = FindIndexedDirectory(location);
            if (directory >= 0 && TryLocation(directory, location.Place) is { } copy) { return copy; }
        }
        for (var directory = 0; directory < _directories.Length; directory++)
        {
            if (directory != indexedDirectory && TryLocation(directory, entry.Place) is { } primary) { return primary; }
            foreach (var location in alternate)
            {
                if (TryLocation(directory, location.Place) is { } copy) { return copy; }
            }
            if (rememberedPlace is { } known && known != entry.Place && TryLocation(directory, known) is { } moved) { return moved; }
        }

        failure = firstFailure ?? new(SkipReason.PlaceFileMissing, entry.Place);
        if (failure.Reason == SkipReason.PlaceFileMissing) { Interlocked.Increment(ref _missingFiles); }
        return null;

        CacheValueLease? TryLocation(int directoryIndex, PlaceId place)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempted is not null && !attempted.Add((directoryIndex, place))) { return null; }
            var directory = _directories[directoryIndex];
            var isPrimary = place.Equals(entry.Place);
            var value = OpenLocation(entry, directory, place, cancellationToken, out var reason, isPrimary ? primaryPath : null);
            if (value is not null)
            {
                onVerified?.Invoke(new VerifiedLocation(directory, place));
            }
            else if (reason != SkipReason.PlaceFileMissing)
            {
                RecordFailure(reason);
            }
            return value;

            void RecordFailure(SkipReason reason)
            {
                if (directoryIndex > failureOrder.Directory) { return; }
                var placeRank = 0;
                if (!isPrimary)
                {
                    // A physical place can appear in several index generations. Its first
                    // logical position wins regardless of which indexed probe found it.
                    foreach (var location in alternate)
                    {
                        placeRank++;
                        if (location.Place.Equals(place)) { break; }
                    }
                }
                var order = (directoryIndex, placeRank);
                if (order.CompareTo(failureOrder) >= 0) { return; }
                failureOrder = order;
                firstFailure = new(reason, place);
            }
        }
    }

    private int FindIndexedDirectory(IndexedPlace location)
    {
        for (var index = 0; index < _directories.Length; index++)
        {
            var (path, version) = _directories[index];
            if (location.DirectoryPath is { } indexedPath ? path == indexedPath : version == location.Version) { return index; }
        }
        return -1;
    }

    private CacheValueLease? OpenLocation(CacheEntry entry, (string Path, int? Version) directory, PlaceId place,
        CancellationToken token, out SkipReason failure, string? relativePath = null)
    {
        token.ThrowIfCancellationRequested();
        relativePath ??= place.ToRelativePath();
        var path = Path.Combine(directory.Path, relativePath);
        var value = OpenFile(path, entry, directory, place, token, out failure);
        if (value is not null || !relativePath.AsSpan().ContainsAnyInRange('A', 'F')) { return value; }

        // The client uses uppercase hex. A backup can preserve the ID with different spelling
        // on a case-sensitive volume. Every candidate still passes through the indexed reader.
        try
        {
            var buckets = BackupNames(directory.Path, directories: true, token);
            foreach (var bucket in buckets[relativePath[..2]])
            {
                foreach (var alternate in BackupNames(bucket, directories: false, token)[relativePath[3..]])
                {
                    token.ThrowIfCancellationRequested();
                    value = OpenFile(alternate, entry, directory, place, token, out var reason);
                    if (value is not null) { failure = reason; return value; }
                    if (failure == SkipReason.PlaceFileMissing) { failure = reason; }
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _log?.Invoke(error.Message); }
        return null;
    }

    private ILookup<string, string> BackupNames(string directory, bool directories, CancellationToken token)
    {
        var modified = Directory.GetLastWriteTimeUtc(directory);
        if (_backupNames.TryGetValue(directory, out var snapshot) && snapshot.Modified == modified) { return snapshot.Names; }
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        var entries = directories ? Directory.EnumerateDirectories(directory, "*", options) : Directory.EnumerateFiles(directory, "*", options);
        var length = directories ? 2 : 2 * (PlaceId.Size - 1);
        // In a canonical bucket the uppercase file has already been tried directly.
        var includeUppercase = directories || Path.GetFileName(directory).AsSpan().ContainsAnyInRange('a', 'f');
        var variants = new List<string>();
        foreach (var path in entries)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length == length && (includeUppercase || name.AsSpan().ContainsAnyInRange('a', 'f'))) { variants.Add(path); }
        }
        var names = variants.ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        _backupNames[directory] = (modified, names);
        return names;
    }

    private CacheValueLease? OpenFile(string path, CacheEntry entry, (string Path, int? Version) directory,
        PlaceId place, CancellationToken token, out SkipReason failure)
    {
        failure = SkipReason.PlaceFileUnreadable;
        try
        {
            using var file = TdefFile.Open(path, _key);
            if (file.PayloadSize < entry.Size)
            {
                _log?.Invoke($"{Path.GetFileName(path)} is shorter than its binlog entry.");
                return null;
            }

            var value = ReadVerified(file, entry, directory.Version, place, token);
            if (value is null)
            {
                failure = SkipReason.ChecksumMismatch;
                Interlocked.Increment(ref _checksumFailures);
            }
            else if (directory.Version != entry.Version || place != entry.Place
                || (entry.Location.DirectoryPath is { } indexedPath && directory.Path != indexedPath))
            {
                Interlocked.Increment(ref _fallbackHits);
            }
            return value;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            failure = SkipReason.PlaceFileMissing;
        }
        catch (WrongKeyException)
        {
            failure = SkipReason.WrongLocalKey;
            Interlocked.Increment(ref _wrongKeyFiles);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            _log?.Invoke($"{Path.GetFileName(path)} could not be decrypted: {error.Message}");
        }
        return null;
    }

    private static CacheValueLease? ReadVerified(TdefFile file, CacheEntry entry, int? version, PlaceId place, CancellationToken cancellationToken)
    {
        var buffer = Buffers.Rent(entry.Size);
        var transferred = false;
        try
        {
            var memory = buffer.AsMemory(0, entry.Size);
            file.Read(0, memory.Span, cancellationToken);
            if (XxHash32.Compute(memory.Span) != entry.Checksum) { return null; }
            var lease = new CacheValueLease(memory, () => Buffers.Return(buffer, clearArray: true),
                version, place);
            transferred = true;
            return lease;
        }
        finally
        {
            if (!transferred) { Buffers.Return(buffer, clearArray: true); }
        }
    }

    /// <summary>Reads an arbitrary place file without checksum verification.</summary>
    /// <remarks>
    /// Used by the orphan scan: a file that no binlog mentions has no checksum to
    /// check, so only the TDEF header hash (inside <c>TdefFile.Open</c>) proves the
    /// bytes are ours.
    /// </remarks>
    public byte[]? TryReadRaw(string path, int maximumSize) =>
        ReadRaw(path, maximumSize, long.MaxValue, CancellationToken.None, readPayload: true, recognizeOrphan: false)?.Bytes;

    internal RawCacheValue? ReadOrphan(string path, int maximumSize, CancellationToken token, bool readPayload) =>
        ReadRaw(path, maximumSize, maximumSize, token, readPayload, recognizeOrphan: true);

    private RawCacheValue? ReadRaw(string path, int readLimit, long maximumFileSize, CancellationToken cancellationToken,
        bool readPayload, bool recognizeOrphan)
    {
        long? observedSize = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var file = recognizeOrphan ? TdefFile.OpenOrphan(path, _key) : TdefFile.Open(path, _key);
            if (file is null) { return null; }
            var size = file.PayloadSize;
            observedSize = size;
            if (size > maximumFileSize) { return new(null, size, default, SkipReason.TooLarge); }
            var length = (int)Math.Min(size, readLimit);
            if (length <= 0) { return new(null, size, default, SkipReason.PlaceFileUnreadable); }
            if (!readPayload) { return new(null, size, default, null); }
            var value = new byte[length];
            file.Read(0, value.AsSpan(), cancellationToken);
            return new(value, size, file.LastWriteTime(), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(null, observedSize, default, SkipReason.PlaceFileMissing);
        }
        catch (Containers.WrongKeyException)
        {
            Interlocked.Increment(ref _wrongKeyFiles);
            return new(null, observedSize, default, SkipReason.WrongLocalKey);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                       or CryptographicException)
        {
            _log?.Invoke($"{Path.GetFileName(path)} could not be decrypted: {ex.Message}");
            return new(null, observedSize, default, SkipReason.PlaceFileUnreadable);
        }
    }
}
