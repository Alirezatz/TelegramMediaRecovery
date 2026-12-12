using System.Buffers.Binary;

namespace TelegramMediaRecovery.Core.Containers;

/// <summary>
/// Minimal reader for the big-endian primitives of Qt's <c>QDataStream</c>, which
/// is what the <c>TDF$</c> containers are serialised with.
/// </summary>
/// <remarks>
/// Telegram Desktop never switches <c>QDataStream</c> out of its default
/// big-endian byte order, so every length prefix is a big-endian
/// <c>quint32</c>. A length of <c>0xFFFFFFFF</c> encodes a null
/// <c>QByteArray</c> and reads back as an empty one.
/// <para>
/// Reference: lib_storage <c>storage/details/storage_file_utilities.cpp</c>
/// &rarr; <c>ReadFile()</c> / <c>EncryptedDescriptor</c>.
/// </para>
/// </remarks>
public ref struct QtDataStreamReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public QtDataStreamReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    /// <summary>Current read cursor.</summary>
    public int Position => _position;

    /// <summary>Number of bytes still available.</summary>
    public int Remaining => _data.Length - _position;

    /// <summary>Reads one length-prefixed <c>QByteArray</c> and returns a copy.</summary>
    public byte[] ReadByteArray() => ReadByteArraySpan().ToArray();

    /// <summary>Reads a slice of the input. A truncated array leaves the cursor at the length prefix.</summary>
    internal ReadOnlySpan<byte> ReadByteArraySpan()
    {
        var length = PeekUInt32("QByteArray length prefix");
        var start = _position + sizeof(uint);
        if (length == uint.MaxValue)
        {
            _position = start;
            return ReadOnlySpan<byte>.Empty;
        }

        var available = _data.Length - start;
        if (length > available)
        {
            throw new InvalidDataException(
                $"Truncated QByteArray: header says {length} bytes, {available} available.");
        }

        _position = start + (int)length;
        return _data.Slice(start, (int)length);
    }

    /// <summary>Reads a big-endian <c>quint32</c>.</summary>
    public uint ReadUInt32() => ReadUInt32("quint32");

    /// <summary>Reads a big-endian <c>qint32</c>.</summary>
    public int ReadInt32() => unchecked((int)ReadUInt32("qint32"));

    private uint ReadUInt32(string field)
    {
        var value = PeekUInt32(field);
        _position += sizeof(uint);
        return value;
    }

    private uint PeekUInt32(string field)
    {
        if (Remaining < sizeof(uint))
        {
            throw new InvalidDataException($"Truncated {field}.");
        }
        return BinaryPrimitives.ReadUInt32BigEndian(_data[_position..]);
    }
}
