using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Crypto;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>
/// Turns the decrypted bytes of a binlog into the set of live cache entries.
/// </summary>
/// <remarks>
/// Playback semantics follow lib_storage
/// <c>storage/cache/storage_cache_database_object.cpp</c> &rarr;
/// <c>readBinlog()</c>:
/// <list type="bullet">
///   <item><description><c>Store</c>/<c>MultiStore</c> insert or replace an entry;</description></item>
///   <item><description><c>MultiRemove</c> erases keys;</description></item>
///   <item><description><c>MultiAccess</c> only refreshes the access clock.</description></item>
/// </list>
/// Reading stops at the first record whose framing does not make sense, exactly
/// like <c>BinlogWrapper::readRecord()</c>, so a half-written tail (the app was
/// killed mid-append) costs us the tail but never the whole file.
/// <para>
/// Timestamps: <c>StoreWithTime::time</c> is an <c>EstimatedTimePoint</c>, i.e. a
/// monotonic counter (<c>relative</c>) plus the wall clock reading at the moment
/// the counter had that value (<c>system</c>). Store and access events carry
/// their own wall time. Compaction emits MultiStore entries with one shared
/// wall time and each key's original relative last use.
/// </para>
/// </remarks>
public static class CacheBinlogReader
{
    private static readonly DateTimeOffset UnixEpoch = DateTimeOffset.FromUnixTimeSeconds(0);

    /// <summary>Parses a decrypted binlog payload.</summary>
    /// <param name="payload">Bytes returned by <c>TdefFile.ReadAll()</c>.</param>
    /// <param name="version">Cache version folder, recorded on every entry.</param>
    /// <param name="maxEntrySize">
    /// Values larger than this are counted as rejected. The default is the
    /// shared recovery limit in <see cref="CacheRecordLayout.MaxEntrySize"/>.
    /// </param>
    public static BinlogParseResult Parse(
        ReadOnlySpan<byte> payload,
        int version,
        int maxEntrySize = CacheRecordLayout.MaxEntrySize,
        CacheRecordFormat format = CacheRecordFormat.Auto) =>
        Parse(payload, version, maxEntrySize, format, CancellationToken.None);

    /// <summary>Replays decrypted records and materializes their live entries with cancellation.</summary>
    public static BinlogParseResult Parse(ReadOnlySpan<byte> payload, int version, int maxEntrySize,
        CacheRecordFormat format, CancellationToken cancellationToken) =>
        Parse(payload, version, maxEntrySize, format, cancellationToken, directoryPath: null);

    private static BinlogParseResult Parse(ReadOnlySpan<byte> payload, int version, int maxEntrySize,
        CacheRecordFormat format, CancellationToken cancellationToken, string? directoryPath)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var header = CacheBasicHeader.Parse(payload);
        if (header.Format != CacheBasicHeader.SupportedFormat)
        {
            throw new InvalidDataException($"Unsupported cache binlog format {header.Format}.");
        }

        var firstFormat = format == CacheRecordFormat.Auto ? CacheRecordFormat.TelegramDesktop : format;
        var scanner = new BinlogScanner(payload, header.TrackEstimatedTime, version, maxEntrySize, firstFormat, cancellationToken);
        scanner.Run();
        if (format == CacheRecordFormat.Auto)
        {
            var wide = new BinlogScanner(payload, header.TrackEstimatedTime, version, maxEntrySize,
                CacheRecordFormat.WideEntrySize, cancellationToken);
            wide.Run();
            var progress = wide.Progress.CompareTo(scanner.Progress);
            if (progress > 0) { return wide.BuildResult(header, directoryPath); }
            if (progress == 0) { scanner.ResolveRejectedStore(wide); }
        }
        return scanner.BuildResult(header, directoryPath);
    }

    /// <summary>Reads a binlog straight off disk, decrypting it with the local key.</summary>
    public static BinlogParseResult ReadFile(
        string path,
        LocalKey key,
        int version,
        int maxEntrySize = CacheRecordLayout.MaxEntrySize) =>
        ReadFile(path, key, version, maxEntrySize, CancellationToken.None);

    /// <summary>Reads, decrypts and replays a binlog, observing cancellation within a single generation.</summary>
    public static BinlogParseResult ReadFile(string path, LocalKey key, int version, int maxEntrySize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        using var file = TdefFile.OpenIndex(fullPath, key);
        var result = Parse(file.ReadAll(cancellationToken), version, maxEntrySize, CacheRecordFormat.Auto,
            cancellationToken, Path.GetDirectoryName(fullPath));
        result.IncompleteTailBytes = file.IncompleteTailBytes;
        return result;
    }

    internal ref struct BinlogScanner
    {
        private readonly ReadOnlySpan<byte> _payload;
        private readonly int _partSize;
        private readonly int _version;
        private readonly int _maxEntrySize;
        private readonly CacheRecordFormat _format;
        private readonly bool _trackEstimatedTime;
        private readonly CacheRecordLayout.StoreFields _fields;
        private readonly CancellationToken _cancellationToken;

        private readonly Dictionary<CacheKey, PendingEntry> _entries;

        private CompactionClock? _compactionClock;
        private int _offset;
        private int _records;
        private int _stores;
        private int _multiStores;
        private int _multiRemoves;
        private int _multiAccesses;
        private int _rejected;
        private int _validPartsInStoppedBundle;
        private StoreRejection? _rejectedStore;

        public (int Offset, int ValidParts) Progress => (_offset, _validPartsInStoppedBundle);

        public BinlogScanner(
            ReadOnlySpan<byte> payload,
            bool trackEstimatedTime,
            int version,
            int maxEntrySize,
            CacheRecordFormat format,
            CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _payload = payload;
            _format = format;
            _trackEstimatedTime = trackEstimatedTime;
            _fields = CacheRecordLayout.FieldsFor(format);
            _partSize = _fields.RecordSize(trackEstimatedTime);
            _version = version;
            _maxEntrySize = maxEntrySize;
            _entries = [];
            _offset = CacheBasicHeader.Size;
        }

        public void Run()
        {
            while (_payload.Length - _offset >= CacheRecordLayout.MultiHead)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                switch (CacheRecordLayout.TypeOf(_payload[_offset..]))
                {
                    case CacheRecordType.Store:
                        {
                            if (_payload.Length - _offset < _partSize)
                            {
                                return;
                            }

                            if (!TryApplyStore(_offset, bundled: false)) { return; }
                            _stores++;
                            _records++;
                            _offset += _partSize;
                            break;
                        }

                    case CacheRecordType.MultiStore:
                        {
                            var count = CacheRecordLayout.MultiCountOf(_payload[_offset..]);
                            if (count is <= 0 or > CacheRecordLayout.MaxBundledRecords)
                            {
                                _rejected++;
                                return;
                            }

                            var available = Math.Min(count, (_payload.Length - _offset - CacheRecordLayout.MultiHead) / _partSize);
                            for (var i = 0; i < available; i++)
                            {
                                _cancellationToken.ThrowIfCancellationRequested();
                                var partOffset = _offset + CacheRecordLayout.MultiHead + (i * _partSize);
                                if (!TryApplyStore(partOffset, bundled: true))
                                {
                                    _validPartsInStoppedBundle = i;
                                    return;
                                }
                            }
                            if (available != count)
                            {
                                _rejected++;
                                _validPartsInStoppedBundle = available;
                                return;
                            }

                            _multiStores++;
                            _records++;
                            _offset += CacheRecordLayout.MultiHead + (count * _partSize);
                            break;
                        }

                    case CacheRecordType.MultiRemove:
                        {
                            var count = CacheRecordLayout.MultiCountOf(_payload[_offset..]);
                            if (!Fits(count, CacheRecordLayout.Key))
                            {
                                _rejected++;
                                return;
                            }

                            _compactionClock = null;
                            for (var i = 0; i < count; i++)
                            {
                                _cancellationToken.ThrowIfCancellationRequested();
                                _entries.Remove(ReadPartKey(_offset, i));
                            }

                            _multiRemoves++;
                            _records++;
                            _offset += CacheRecordLayout.MultiHead + (count * CacheRecordLayout.Key);
                            break;
                        }

                    case CacheRecordType.MultiAccess when _trackEstimatedTime:
                        {
                            var count = CacheRecordLayout.MultiCountOf(_payload[_offset..]);
                            // The client can write a clock update without any keys.
                            if (count > 0 && !Fits(count, CacheRecordLayout.Key))
                            {
                                return;
                            }

                            var (_, systemTime) = CacheRecordLayout.MultiAccessTimeOf(_payload[_offset..]);
                            _compactionClock = null;

                            for (var i = 0; i < count; i++)
                            {
                                _cancellationToken.ThrowIfCancellationRequested();
                                if (_entries.TryGetValue(ReadPartKey(_offset, i), out var entry))
                                {
                                    entry.LastAccessSystem = systemTime;
                                }
                            }

                            _multiAccesses++;
                            _records++;
                            _offset += CacheRecordLayout.MultiHead + (count * CacheRecordLayout.Key);
                            break;
                        }

                    default:
                        return;
                }
            }
        }

        // An invalid first wide Store ties the compact scan, which reads padding as
        // a zero size. Keep compact replay precedence, but use the credible place
        // and field for the rejection so orphan recovery cannot bypass validation.
        public void ResolveRejectedStore(in BinlogScanner wide)
        {
            if (_rejectedStore is not { HasPlausibleSize: false } compact || wide._rejectedStore is not { } alternate
                || compact.Offset != alternate.Offset) { return; }
            if (alternate.HasPlausibleSize || compact.Place == PlaceId.Empty && alternate.Place != PlaceId.Empty)
            {
                _rejectedStore = alternate;
            }
        }

        public BinlogParseResult BuildResult(CacheBasicHeader header, string? directoryPath = null)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var finished = new Dictionary<CacheKey, CacheEntry>(_entries.Count);
            foreach (var (key, pending) in _entries)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var storeTime = FromUnix(pending.StoreSystem);
                var lastUse = FromUnix(pending.LastAccessSystem
                    ?? pending.Compaction?.Estimate(pending.LastAccessRelative, header.SystemTime) ?? 0);

                finished[key] = new CacheEntry(
                    key, new IndexedPlace(_version, pending.Place, directoryPath),
                    pending.Size, pending.Checksum, pending.Tag, storeTime, lastUse);
            }

            _cancellationToken.ThrowIfCancellationRequested();
            return new BinlogParseResult(
                header,
                finished,
                _payload.Length,
                _records,
                _stores,
                _multiStores,
                _multiRemoves,
                _multiAccesses,
                _rejected,
                Math.Min(_offset, _payload.Length),
                _format)
            {
                RejectedStore = _rejectedStore,
            };
        }

        private CacheKey ReadPartKey(int headOffset, int index) => CacheRecordLayout.PartKeyOf(
            _payload.Slice(
                headOffset + CacheRecordLayout.MultiHead + (index * CacheRecordLayout.Key),
                CacheRecordLayout.Key));

        // Each part of a MultiStore is a complete Store, including its own type byte.
        // Validate it before changing the shared clock or replacing a previous entry.
        private bool TryApplyStore(int offset, bool bundled)
        {
            var record = _payload.Slice(offset, _partSize);
            var type = CacheRecordLayout.TypeOf(record);
            var size = _fields.ReadSize(record);
            var key = _fields.ReadKey(record);
            var place = new PlaceId(_fields.PlaceBytes(record));
            var canonicalSize = _fields.HasCanonicalSize(record);
            string? invalidField = null;
            if (type != CacheRecordType.Store) { invalidField = $"Store.type=0x{(byte)type:X2}"; }
            else if (!canonicalSize) { invalidField = "Store.size[i]>0xFF"; }
            else if (size == 0 || size > _maxEntrySize) { invalidField = $"Store.size={size}"; }
            else if (!key.IsValid) { invalidField = "Store.key=0"; }

            if (invalidField is not null)
            {
                _rejectedStore = new(place, offset, invalidField, canonicalSize && size > 0);
                _rejected++;
                return false;
            }

            var (relative, systemTime) = _trackEstimatedTime ? _fields.ReadTime(record) : default;
            if (bundled && systemTime != 0)
            {
                if (_compactionClock?.WallTime != systemTime) { _compactionClock = new(systemTime); }
                _compactionClock.NewestUse = Math.Max(_compactionClock.NewestUse, relative);
            }
            else
            {
                if (!bundled && _compactionClock is { } clock && clock.WallTime == systemTime && clock.NewestUse == relative)
                {
                    clock.NewestUseHasWallTime = true;
                }
                _compactionClock = null;
            }

            _entries[key] = new PendingEntry
            {
                Place = place,
                Size = size,
                Checksum = _fields.ReadChecksum(record),
                Tag = CacheRecordLayout.TagOf(record),
                StoreSystem = systemTime,
                LastAccessSystem = bundled && _trackEstimatedTime ? null : systemTime,
                LastAccessRelative = relative,
                Compaction = _compactionClock,
            };
            return true;
        }

        // Compacted stores share a wall-clock reading and retain their separate last-use counters.
        private sealed class CompactionClock(uint wallTime)
        {
            public uint WallTime { get; } = wallTime;
            public ulong NewestUse { get; set; }
            public bool NewestUseHasWallTime { get; set; }

            public long Estimate(ulong relative, uint origin)
            {
                if (NewestUseHasWallTime && relative == NewestUse) { return WallTime; }
                // The native monotonic clock starts at the header's Unix timestamp.
                // The latest surviving key can pre-date compaction when newer keys were removed.
                var wall = origin > 0 && NewestUse >= origin ? Math.Min(NewestUse, WallTime) : WallTime;
                return (long)(wall - Math.Min(wall, NewestUse - relative));
            }
        }

        private bool Fits(int count, int partSize)
        {
            if (count <= 0 || count > CacheRecordLayout.MaxBundledRecords)
            {
                return false;
            }

            var total = (long)CacheRecordLayout.MultiHead + ((long)count * partSize);
            return total <= _payload.Length - _offset;
        }

        private static DateTimeOffset FromUnix(long seconds) =>
            seconds == 0 ? UnixEpoch : DateTimeOffset.FromUnixTimeSeconds(seconds);

        private sealed class PendingEntry
        {
            public PlaceId Place { get; init; }

            public int Size { get; init; }

            public uint Checksum { get; init; }

            public byte Tag { get; init; }

            public uint StoreSystem { get; init; }

            public uint? LastAccessSystem { get; set; }

            public ulong LastAccessRelative { get; init; }

            public CompactionClock? Compaction { get; init; }
        }
    }
}
