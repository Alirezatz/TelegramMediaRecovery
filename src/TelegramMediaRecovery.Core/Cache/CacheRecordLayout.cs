using System.Buffers.Binary;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>
/// Native (x86-64, little-endian) memory layout of the wide-entry binlog record structs.
/// </summary>
/// <remarks>
/// These offsets describe the TDesktop-x64/lib_storage variant, whose
/// <c>EntrySize</c> is <c>std::array&lt;uint64, 3&gt;</c> (24 bytes).
/// Official Telegram Desktop uses <c>std::array&lt;uint8, 3&gt;</c> (3 bytes)
/// and 32/48-byte store records. <see cref="CacheBinlogReader"/> detects
/// both layouts; these public constants retain their original wide-layout meaning.
/// Sources: desktop-app/lib_storage and TDesktop-x64/lib_storage,
/// <c>storage/cache/storage_cache_types.h</c>: <c>Store</c>, <c>StoreWithTime</c>,
/// <c>Store::getSize()</c> / <c>Store::setSize()</c> in <c>storage_cache_types.cpp</c>.
/// The reader is <c>DatabaseObject::processRecordStoreGeneric()</c> in
/// <c>storage/cache/storage_cache_database_object.cpp</c>.
/// <code>
/// struct Store {                    // sizeof == 64
///     uint8      type;              // +0
///     uint8      tag;               // +1
///     // 6 bytes padding
///     EntrySize  size;              // +8   array&lt;uint64,3&gt; == 24 bytes
///     PlaceId    place;             // +32  array&lt;uint8,7&gt;
///     // 1 byte padding
///     uint32     checksum;          // +40
///     // 4 bytes padding
///     Key        key;               // +48  { uint64 high; uint64 low; }
/// };
///
/// struct StoreWithTime : Store {    // sizeof == 80
///     EstimatedTimePoint time;      // +64  { uint32 relative1, relative2, system; }
///     uint32 reserved;              // +76
/// };
///
/// struct MultiStore {               // sizeof(head) == 16
///     uint8 type; uint8 count[3]; uint32 reserved1, reserved2, reserved3;
/// } then count * Store(WithTime)
///
/// struct MultiRemove { ... }        // 16-byte head then count * Key
/// struct MultiAccess  { uint8 type; uint8 count[3]; EstimatedTimePoint time; }
///                                  // 16-byte head then count * Key
/// </code>
/// </remarks>
public static class CacheRecordLayout
{
    /// <summary>
    /// Official desktop-app/lib_storage <c>Store</c> field offsets from
    /// <c>storage/cache/storage_cache_types.h</c>, interpreted by
    /// <c>Store::getSize()</c> and <c>DatabaseObject::processRecordStoreGeneric()</c>.
    /// EntrySize is three adjacent bytes; StoreWithTime appends 16 bytes.
    /// </summary>
    internal static StoreFields FieldsFor(CacheRecordFormat format) =>
        format == CacheRecordFormat.WideEntrySize ? Wide : Compact;

    private static readonly StoreFields Wide = new(Store, 8, 8, 32, 40, 48);
    private static readonly StoreFields Compact = new(32, 2, 1, 5, 12, 16);

    internal readonly record struct StoreFields(int StoreSize, int SizeOffset, int SizeStride,
        int PlaceOffset, int ChecksumOffset, int KeyOffset)
    {
        public int RecordSize(bool trackEstimatedTime) => StoreSize + (trackEstimatedTime ? StoreTimeSize : 0);

        public int ReadSize(ReadOnlySpan<byte> record) => record[SizeOffset]
            | (record[SizeOffset + SizeStride] << 8) | (record[SizeOffset + 2 * SizeStride] << 16);

        // The wide layout puts each size byte in a uint64 with the high bytes cleared.
        public bool HasCanonicalSize(ReadOnlySpan<byte> record) => SizeStride == 1
            || (BinaryPrimitives.ReadUInt64LittleEndian(record[SizeOffset..]) <= byte.MaxValue
                && BinaryPrimitives.ReadUInt64LittleEndian(record[(SizeOffset + SizeStride)..]) <= byte.MaxValue
                && BinaryPrimitives.ReadUInt64LittleEndian(record[(SizeOffset + 2 * SizeStride)..]) <= byte.MaxValue);

        public ReadOnlySpan<byte> PlaceBytes(ReadOnlySpan<byte> record) => record.Slice(PlaceOffset, PlaceId.Size);
        public uint ReadChecksum(ReadOnlySpan<byte> record) => BinaryPrimitives.ReadUInt32LittleEndian(record[ChecksumOffset..]);
        public CacheKey ReadKey(ReadOnlySpan<byte> record) => PartKeyOf(record[KeyOffset..]);
        public (ulong Relative, uint SystemTime) ReadTime(ReadOnlySpan<byte> record) => ReadTimePoint(record[StoreSize..]);
    }

    /// <summary>Size of <c>Store</c>.</summary>
    public const int Store = 64;

    /// <summary>Size of <c>StoreWithTime</c>.</summary>
    public const int StoreWithTime = Store + StoreTimeSize;

    /// <summary>Size of the head of every <c>Multi*</c> record.</summary>
    public const int MultiHead = 16;

    /// <summary>Size of a <c>Key</c> part.</summary>
    public const int Key = 16;

    private const int TypeOffset = 0;
    private const int TagOffset = 1;
    private const int StoreTimeSize = 16;

    /// <summary>Maximum number of parts a <c>Multi*</c> record may declare (<c>kBundledRecordsLimit</c>).</summary>
    public const int MaxBundledRecords = 1 << 24;

    /// <summary>
    /// Default recovery limit for a cached value, including place files without an index.
    /// Store records encode their logical length in three bytes.
    /// </summary>
    public const int MaxEntrySize = 8 << 24;

    /// <summary>Reads the record type byte.</summary>
    public static CacheRecordType TypeOf(ReadOnlySpan<byte> record) => (CacheRecordType)record[TypeOffset];

    /// <summary>Reads the opaque tag byte.</summary>
    public static byte TagOf(ReadOnlySpan<byte> record) => record[TagOffset];

    /// <summary>
    /// Decodes <c>EntrySize</c> exactly as <c>Store::getSize()</c> does.
    /// </summary>
    /// <remarks>
    /// <c>ReadTo</c> fills <c>element[0..2]</c> with the successive bytes of the
    /// value, so each of the three <c>uint64</c> members only ever holds one
    /// meaningful byte, and <c>ReadFrom</c> folds them back together most
    /// significant-last: <c>(e2 &lt;&lt; 16) | (e1 &lt;&lt; 8) | e0</c>.
    /// </remarks>
    public static int EntrySizeOf(ReadOnlySpan<byte> record) => Wide.ReadSize(record);

    /// <summary>Reads the 7-byte place id.</summary>
    public static byte[] PlaceOf(ReadOnlySpan<byte> record) => Wide.PlaceBytes(record).ToArray();

    /// <summary>Reads <c>XXH32(value, 0)</c>.</summary>
    public static uint ChecksumOf(ReadOnlySpan<byte> record) => Wide.ReadChecksum(record);

    /// <summary>Reads the 16-byte key.</summary>
    public static CacheKey KeyOf(ReadOnlySpan<byte> record) => Wide.ReadKey(record);

    /// <summary>Reads the 16-byte key of a <c>Multi*</c> part.</summary>
    public static CacheKey PartKeyOf(ReadOnlySpan<byte> part) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(part),
        BinaryPrimitives.ReadUInt64LittleEndian(part[8..]));

    /// <summary>Reads the <c>RecordsCount</c> of a <c>Multi*</c> head.</summary>
    public static int MultiCountOf(ReadOnlySpan<byte> head) =>
        head[1] | (head[2] << 8) | (head[3] << 16);

    /// <summary>Reads <c>EstimatedTimePoint::getRelative()</c> from a <c>StoreWithTime</c>.</summary>
    public static ulong RelativeOf(ReadOnlySpan<byte> record) =>
        BinaryPrimitives.ReadUInt64LittleEndian(record[Store..]);

    /// <summary>Reads <c>EstimatedTimePoint::system</c> from a <c>StoreWithTime</c>.</summary>
    public static uint SystemTimeOf(ReadOnlySpan<byte> record) =>
        BinaryPrimitives.ReadUInt32LittleEndian(record[(Store + sizeof(ulong))..]);

    /// <summary>Reads the 12-byte <c>EstimatedTimePoint</c> of a <c>MultiAccess</c> head.</summary>
    public static (ulong Relative, uint SystemTime) MultiAccessTimeOf(ReadOnlySpan<byte> head) =>
        ReadTimePoint(head[4..]);

    private static (ulong Relative, uint SystemTime) ReadTimePoint(ReadOnlySpan<byte> bytes) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt32LittleEndian(bytes[sizeof(ulong)..]));
}
