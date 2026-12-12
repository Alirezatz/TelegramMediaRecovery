namespace TelegramMediaRecovery.Core.Media;

/// <summary>Follows declared AAC frame boundaries, starting after a verified first ADTS header.</summary>
internal sealed class AdtsFrameChain(long firstFrameEnd)
{
    public const int HeaderLength = 7;
    public long FirstFrameEnd { get; } = firstFrameEnd;
    public long ReadThrough { get; private set; } = firstFrameEnd;
    private long _nextFrame = firstFrameEnd;
    private readonly byte[] _pending = new byte[HeaderLength - 1];
    private int _pendingLength;
    private bool _stopped;

    public static bool HasSync(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xff && (bytes[1] & 0xf6) == 0xf0;

    public static int FrameLength(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < HeaderLength || !HasSync(frame) || ((frame[2] >> 2) & 0xf) >= 13) { return 0; }
        var length = ((frame[3] & 3) << 11) | (frame[4] << 3) | (frame[5] >> 5);
        var headerLength = (frame[1] & 1) != 0 ? HeaderLength : HeaderLength + 2;
        return length > headerLength ? length : 0;
    }

    // One sequential pass over the winning bytes. Carry only an incomplete header across
    // windows or cache slices. Never search the payload for another sync word after a break.
    public long Advance(MediaHeaderReader reader)
    {
        if (_stopped) { return _nextFrame; }
        Span<byte> window = stackalloc byte[16 * 1024];
        while (true)
        {
            var start = ReadThrough - _pendingLength;
            _pending.AsSpan(0, _pendingLength).CopyTo(window);
            var count = reader.Read(ReadThrough, window[_pendingLength..]);
            ReadThrough += count;
            while (_nextFrame + HeaderLength <= ReadThrough)
            {
                var length = FrameLength(window[(int)(_nextFrame - start)..]);
                if (length == 0)
                {
                    _stopped = true;
                    return _nextFrame;
                }
                _nextFrame += length;
            }
            _pendingLength = (int)Math.Max(0, ReadThrough - _nextFrame);
            if (_pendingLength > 0) { window.Slice((int)(_nextFrame - start), _pendingLength).CopyTo(_pending); }
            if (ReadThrough - start < window.Length) { return _nextFrame; }
        }
    }
}
