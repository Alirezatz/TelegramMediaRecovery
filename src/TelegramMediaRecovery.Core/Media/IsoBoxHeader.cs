using System.Buffers.Binary;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>The full atom header width and the declared end, if the atom has a finite size.</summary>
internal readonly record struct IsoBoxHeader(int Length, long? End)
{
    public const int MinimumLength = 8;
    public const int MaximumLength = 32;
    private const int LargeSizeLength = 8;
    public const int UserTypeLength = 16;

    public enum Status { Incomplete, Invalid, Complete }

    public static Status Read(ReadOnlySpan<byte> bytes, long offset, long limit, out IsoBoxHeader header)
    {
        header = default;
        var remaining = limit - offset;
        if (remaining < MinimumLength) { return Status.Invalid; }
        if (bytes.Length < MinimumLength) { return Status.Incomplete; }

        ulong size = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var extended = size == 1;
        var length = MinimumLength + (extended ? LargeSizeLength : 0) + (IsUuid(bytes.Slice(4, 4)) ? UserTypeLength : 0);
        if (remaining < length) { return Status.Invalid; }
        header = new(length, null);

        if (extended)
        {
            // The large size precedes the UUID user type in the ISO box syntax.
            if (bytes.Length < MinimumLength + LargeSizeLength) { return Status.Incomplete; }
            size = BinaryPrimitives.ReadUInt64BigEndian(bytes[MinimumLength..]);
        }

        if (size != 0 || extended)
        {
            if (size < (ulong)length || size > (ulong)remaining) { return Status.Invalid; }
            header = new(length, offset + (long)size);
        }
        return bytes.Length < length ? Status.Incomplete : Status.Complete;
    }

    public static bool IsUuid(ReadOnlySpan<byte> type) => type.SequenceEqual("uuid"u8);
}
