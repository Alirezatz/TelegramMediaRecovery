namespace TelegramMediaRecovery.Core.Media;

internal interface IStreamExtent<TRange> where TRange : struct, IStreamExtent<TRange>
{
    long Offset { get; }
    long End { get; }
    // Preserve the original extent when overlaps split an accepted range.
    long OriginOffset { get; }
    int OriginLength { get; }
    TRange Slice(long start, long end);
}

/// <summary>Merges ranges in output order. Earlier origins win, with longer ranges winning at the same origin.</summary>
internal sealed class StreamExtentMap<TRange> where TRange : struct, IStreamExtent<TRange>
{
    private readonly List<TRange> _ranges = [];
    public IReadOnlyList<TRange> Ranges => _ranges;

    public void Add(TRange part, Func<TRange, TRange>? accept = null)
    {
        if (part.End <= part.Offset) { return; }
        if (_ranges.Count == 0 || _ranges[^1].End <= part.Offset)
        {
            _ranges.Add(Accept(part.Offset, part.End));
            return;
        }
        var first = FirstOverlapping(part.Offset);
        var last = first;
        var replacements = new List<TRange>();
        var cursor = part.Offset;

        TRange Accept(long start, long end)
        {
            var range = part.Slice(start, end);
            return accept is null ? range : accept(range);
        }

        void AddThrough(long end)
        {
            if (end <= cursor) { return; }
            replacements.Add(Accept(cursor, end));
            cursor = end;
        }

        while (last < _ranges.Count && _ranges[last].Offset < part.End)
        {
            var previous = _ranges[last++];
            if (previous.OriginOffset < part.OriginOffset
                || (previous.OriginOffset == part.OriginOffset && previous.OriginLength >= part.OriginLength))
            {
                // Losing bytes must not split a winning range or alter its content signature.
                AddThrough(previous.Offset);
                replacements.Add(previous);
                cursor = previous.End;
                continue;
            }
            if (previous.Offset < part.Offset) { replacements.Add(previous.Slice(previous.Offset, part.Offset)); }
            if (previous.End > part.End)
            {
                AddThrough(part.End);
                replacements.Add(previous.Slice(part.End, previous.End));
            }
        }
        AddThrough(part.End);
        _ranges.RemoveRange(first, last - first);
        _ranges.InsertRange(first, replacements);
    }

    public int FirstOverlapping(long offset)
    {
        var first = 0;
        var upper = _ranges.Count;
        while (first < upper)
        {
            var middle = (first + upper) / 2;
            if (_ranges[middle].End <= offset) { first = middle + 1; } else { upper = middle; }
        }
        return first;
    }

    public bool Covers(long start, long end)
    {
        for (var i = FirstOverlapping(start); i < _ranges.Count && _ranges[i].Offset <= start; i++)
        {
            start = _ranges[i].End;
            if (start >= end) { return true; }
        }
        return false;
    }
}
