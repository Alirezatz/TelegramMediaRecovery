namespace TelegramMediaRecovery.Core.Cache;

internal readonly record struct IndexedPlace(int Version, PlaceId Place, string? DirectoryPath);

/// <summary>
/// One live entry of a cache database, i.e. everything a <c>Store</c> record
/// tells us about a single cached value.
/// </summary>
/// <remarks>
/// Reference: lib_storage <c>storage/cache/storage_cache_database_object.cpp</c>
/// &rarr; <c>processRecordStoreGeneric()</c>, which builds
/// <c>Entry(place, tag, checksum, size, time)</c>.
/// </remarks>
public sealed class CacheEntry
{
    private List<IndexedPlace>? _alternateLocations;

    public CacheEntry(
        CacheKey key,
        PlaceId place,
        int size,
        uint checksum,
        byte tag,
        DateTimeOffset storeTime,
        DateTimeOffset estimatedLastUse,
        int version)
        : this(key, new IndexedPlace(version, place, null), size, checksum, tag, storeTime, estimatedLastUse)
    {
    }

    internal CacheEntry(
        CacheKey key,
        IndexedPlace location,
        int size,
        uint checksum,
        byte tag,
        DateTimeOffset storeTime,
        DateTimeOffset estimatedLastUse)
    {
        Key = key;
        Location = location;
        Size = size;
        Checksum = checksum;
        Tag = tag;
        StoreTime = storeTime;
        EstimatedLastUse = estimatedLastUse;
    }

    /// <summary>The key this value is stored under.</summary>
    public CacheKey Key { get; }

    /// <summary>Where the value's bytes live on disk.</summary>
    public PlaceId Place => Location.Place;

    internal IndexedPlace Location { get; }

    // An older index can reference the same logical bytes at a different physical location.
    internal IReadOnlyList<IndexedPlace> AlternateLocations => _alternateLocations is null ? Array.Empty<IndexedPlace>() : _alternateLocations;
    internal bool FromFallbackIndex { get; set; }

    internal (CacheKey Key, int Size, uint Checksum) ContentIdentity => (Key, Size, Checksum);

    internal void IncludeMatchingLocation(CacheEntry copy)
    {
        if (ContentIdentity != copy.ContentIdentity || Location == copy.Location) { return; }
        _alternateLocations ??= [];
        if (!_alternateLocations.Contains(copy.Location)) { _alternateLocations.Add(copy.Location); }
    }

    /// <summary>Logical value length in bytes (the file is padded to a 16-byte multiple).</summary>
    public int Size { get; }

    /// <summary><c>XXH32(value, 0)</c> of the logical value.</summary>
    public uint Checksum { get; }

    /// <summary>
    /// Category byte written by the client. Telegram's data_types.h defines
    /// 1 = image, 2 = sticker, 3 = voice message, 4 = video message, 5 = animation.
    /// Zero and unrecognized tags do not establish a role or a container format.
    /// </summary>
    public byte Tag { get; }

    /// <summary>Wall-clock time of the <c>Store</c> record that produced this entry.</summary>
    public DateTimeOffset StoreTime { get; }

    /// <summary>
    /// Best-effort wall-clock estimate of the last access, derived from the
    /// monotonic counter the binlog keeps in <c>StoreWithTime::time</c>.
    /// </summary>
    public DateTimeOffset EstimatedLastUse { get; }

    /// <summary>Cache version folder the entry was read from.</summary>
    public int Version => Location.Version;

    /// <inheritdoc />
    public override string ToString() =>
        $"{Key} place={Place.ToRelativePath()} size={Size} checksum={Checksum:X8}";
}
