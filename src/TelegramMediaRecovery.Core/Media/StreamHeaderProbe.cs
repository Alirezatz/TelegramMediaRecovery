using TelegramMediaRecovery.Core.Cache;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>Reads verified media headers across fragments, staged ranges and the retained header map.</summary>
internal sealed class StreamHeaderProbe(StreamExtentMap<StreamedPart> extents, StreamedFilePlanner.ReadWrittenRange? readWritten,
    CancellationToken cancellationToken) : IDisposable
{
    private const int PrefixLimit = StreamExtentEvidence.PrefixLimit;
    private const int MaximumSamples = IsoMediaProbe.MaximumHeaderSamples;
    private byte[] _head = [];
    // Overlays update only the affected bytes, even if other parts of the sample are no longer readable.
    private Dictionary<long, byte[]>? _samples;
    private AdtsFrameChain? _audio;
    private MediaFormat? _extendedHeaderFormat;
    private (SliceFragment Fragment, CacheValueLease Lease)? _header;

    public bool TryKeepHeader(SliceFragment fragment, CacheValueLease lease)
    {
        if (_header is not null) { return false; }
        _header = (fragment, lease);
        return true;
    }

    public void Dispose() => _header?.Lease.Dispose();

    public ReadOnlyMemory<byte> Prefix
    {
        get
        {
            long length = 0;
            foreach (var range in extents.Ranges)
            {
                if (range.Offset != length) { break; }
                length = Math.Min(range.End, PrefixLimit);
                if (length == PrefixLimit) { break; }
            }
            return _head.AsMemory(0, (int)length);
        }
    }

    public MediaInspection Inspect(SliceFragment? current = null, ReadOnlyMemory<byte> currentBytes = default)
    {
        SliceFragment? opened = null;
        CacheValueLease? lease = null;
        var unavailable = false;
        try
        {
            var prefix = Prefix.Span;
            var result = MediaSniffer.InspectStream(prefix, ReadHeader, extents.Covers, _extendedHeaderFormat);
            if (result.HasAdtsFrame)
            {
                if (_audio?.FirstFrameEnd != result.MinimumSize) { _audio = new(result.MinimumSize); }
                result = result with { MinimumSize = _audio.Advance(new(prefix, ReadFrames)) };
            }
            return unavailable ? result with { InspectionLimited = true } : result;
        }
        finally { lease?.Dispose(); }

        int ReadHeader(long offset, Span<byte> destination) => ReadBytes(offset, destination, remember: true);
        int ReadFrames(long offset, Span<byte> destination) => ReadBytes(offset, destination, remember: false);

        int ReadBytes(long offset, Span<byte> destination, bool remember)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = offset;
            var sample = remember ? _samples?.GetValueOrDefault(start) : null;
            var read = Math.Min(sample?.Length ?? 0, destination.Length);
            if (read > 0) { sample.AsSpan(0, read).CopyTo(destination); }
            if (read == destination.Length) { return read; }
            offset += read;
            for (var i = extents.FirstOverlapping(offset); i < extents.Ranges.Count && read < destination.Length; i++)
            {
                var part = extents.Ranges[i];
                if (offset < part.Offset) { break; }
                var length = (int)Math.Min(part.End - offset, destination.Length - read);
                var target = destination.Slice(read, length);
                var valueOffset = part.ValueOffset + (int)(offset - part.Offset);
                var available = part.Fragment == current ? currentBytes
                    : _header is { } retained && part.Fragment == retained.Fragment ? retained.Lease.Memory : default;
                if (offset + length <= PrefixLimit)
                {
                    _head.AsSpan((int)offset, length).CopyTo(target);
                }
                else if (!available.IsEmpty)
                {
                    available.Span.Slice(valueOffset, length).CopyTo(target);
                }
                else if (!part.IsStaged || readWritten?.Invoke(offset, target) != true)
                {
                    if (part.Fragment != opened)
                    {
                        lease?.Dispose();
                        opened = part.Fragment;
                        lease = opened.TryOpen();
                    }
                    // A previously verified range outside the sample budget can disappear
                    // mid-scan. A failed reread does not establish the end of the stream.
                    if (lease is null) { unavailable = true; break; }
                    lease.Memory.Span.Slice(valueOffset, length).CopyTo(target);
                }
                offset += length;
                read += length;
            }
            if (remember && read > (sample?.Length ?? 0))
            {
                _samples ??= [];
                if (sample is not null || _samples.Count < MaximumSamples) { _samples[start] = destination[..read].ToArray(); }
            }
            return read;
        }
    }

    public void Include(StreamedPart part, ReadOnlySpan<byte> bytes)
    {
        // An overlap can replace an already inspected frame header and change every later boundary.
        if (_audio is not null && part.Offset < _audio.ReadThrough) { _audio = null; }
        if (_samples is not null)
        {
            foreach (var (start, sample) in _samples)
            {
                var overlapStart = Math.Max(start, part.Offset);
                var overlapEnd = Math.Min(start + sample.Length, part.End);
                if (overlapStart >= overlapEnd) { continue; }
                bytes.Slice((int)(overlapStart - part.Offset), (int)(overlapEnd - overlapStart))
                    .CopyTo(sample.AsSpan((int)(overlapStart - start)));
            }
        }
        if (part.Offset >= PrefixLimit) { return; }
        var offset = (int)part.Offset;
        var length = Math.Min(bytes.Length, PrefixLimit - offset);
        var end = offset + length;
        if (end > _head.Length) { Array.Resize(ref _head, Math.Min(PrefixLimit, Math.Max(end, _head.Length * 2))); }
        bytes[..length].CopyTo(_head.AsSpan(offset));
        // A contiguous value can also identify gzip members whose optional fields exceed the retained prefix.
        if (offset == 0) { _extendedHeaderFormat = bytes.Length > PrefixLimit ? MediaSniffer.DetectVariableHeader(bytes) : null; }
    }
}
