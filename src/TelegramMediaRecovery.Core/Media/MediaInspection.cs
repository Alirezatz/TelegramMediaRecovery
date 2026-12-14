namespace TelegramMediaRecovery.Core.Media;

internal readonly record struct MediaInspection(MediaFormat Format, long MinimumSize, bool InspectionLimited)
{
    public bool HasAdtsFrame => Format.Extension == "aac" && MinimumSize > 0;
    public bool IsProvisionalFormat { get; init; }
}

internal delegate int ReadMediaHeader(long offset, Span<byte> destination);

/// <summary>Serves the prefix directly and asks for additional verified bytes only when needed.</summary>
internal readonly ref struct MediaHeaderReader(ReadOnlySpan<byte> prefix, ReadMediaHeader? read)
{
    private readonly ReadOnlySpan<byte> _prefix = prefix;
    public ReadOnlySpan<byte> Prefix => _prefix;

    public int Read(long offset, scoped Span<byte> bytes)
    {
        var length = offset < _prefix.Length ? Math.Min(bytes.Length, _prefix.Length - (int)offset) : 0;
        if (length > 0) { _prefix.Slice((int)offset, length).CopyTo(bytes); }
        if (length == bytes.Length || read is null) { return length; }
        return length + read(offset + length, bytes[length..]);
    }
}
