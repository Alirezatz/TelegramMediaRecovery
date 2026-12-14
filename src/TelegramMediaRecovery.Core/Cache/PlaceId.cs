using System.Buffers;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>
/// The 7-byte identifier that decides where a value is stored on disk.
/// </summary>
/// <remarks>
/// Reference: lib_storage <c>storage/cache/storage_cache_types.h</c>
/// (<c>using PlaceId = std::array&lt;uint8, 7&gt;;</c>) and
/// <c>storage/cache/storage_cache_database_object.cpp</c> &rarr;
/// <c>PlaceFromId()</c>. Each byte is written <b>low nibble first</b> and a
/// directory separator is inserted after the first byte, producing the familiar
/// two-character bucket directories (<c>00</c>..<c>FF</c>) inside a cache
/// version folder.
/// </remarks>
public readonly struct PlaceId : IEquatable<PlaceId>
{
    /// <summary>Number of bytes in a place id.</summary>
    public const int Size = 7;

    private readonly byte[]? _bytes;

    public PlaceId(byte[] bytes) : this((bytes ?? throw new ArgumentNullException(nameof(bytes))).AsSpan())
    {
    }

    internal PlaceId(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new ArgumentException($"A place id is exactly {Size} bytes.", nameof(bytes));
        }

        _bytes = bytes.ToArray();
    }

    private static readonly byte[] Zero = new byte[Size];

    /// <summary>Raw bytes of the place id.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes ?? Zero;

    /// <summary>All-zero (never stored) place id.</summary>
    public static PlaceId Empty => default;

    /// <summary>
    /// Renders the relative on-disk path, e.g. <c>21/EDBDA9F65F91</c>.
    /// </summary>
    public string ToRelativePath()
    {
        Span<char> buffer = stackalloc char[Size * 2 + 1];
        var span = Bytes;
        var length = 0;

        for (var i = 0; i < Size; i++)
        {
            buffer[length++] = HexDigit(span[i] & 0x0F);
            buffer[length++] = HexDigit(span[i] >> 4);
            if (i == 0)
            {
                buffer[length++] = '/';
            }
        }

        return new string(buffer[..length]);
    }

    /// <summary>Formats the place id as a single hex string (no separator).</summary>
    public string ToHex() => Convert.ToHexString(Bytes);

    /// <summary>Parses the form produced by <see cref="ToHex"/>.</summary>
    public static PlaceId FromHex(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        if (hex.Length != Size * 2)
        {
            throw new ArgumentException($"Expected {Size * 2} hex characters.", nameof(hex));
        }

        Span<byte> bytes = stackalloc byte[Size];
        if (!TryDecodeHex(hex, bytes))
        {
            throw new FormatException("A place id must contain only hexadecimal digits.");
        }

        return new PlaceId(bytes);
    }

    private static char HexDigit(int nibble) => (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));

    internal static bool IsBucketName(ReadOnlySpan<char> name) =>
        name.Length == 2 && char.IsAsciiHexDigit(name[0]) && char.IsAsciiHexDigit(name[1]);

    internal static bool TryParseRelativePath(ReadOnlySpan<char> path, out PlaceId place)
    {
        place = default;
        if (path.Length != Size * 2 + 1 || path[2] != '/') { return false; }
        Span<char> hex = stackalloc char[2 * Size];
        for (var i = 0; i < Size; i++)
        {
            var digit = i == 0 ? 0 : 2 * i + 1;
            hex[2 * i] = path[digit + 1];
            hex[2 * i + 1] = path[digit];
        }
        Span<byte> bytes = stackalloc byte[Size];
        if (!TryDecodeHex(hex, bytes)) { return false; }
        place = new(bytes);
        return true;
    }

    private static bool TryDecodeHex(ReadOnlySpan<char> hex, Span<byte> bytes) =>
        Convert.FromHexString(hex, bytes, out _, out _) == OperationStatus.Done;

    /// <inheritdoc />
    public bool Equals(PlaceId other) => Bytes.SequenceEqual(other.Bytes);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PlaceId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(Bytes);
        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString() => ToHex();

    /// <summary>Value equality.</summary>
    public static bool operator ==(PlaceId left, PlaceId right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(PlaceId left, PlaceId right) => !left.Equals(right);
}
