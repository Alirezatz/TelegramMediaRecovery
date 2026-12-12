using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>Reads the slices of one stream and retains the source failure if none can be recovered.</summary>
internal sealed class StreamSliceReader(CacheValueReader reader, CancellationToken token, int maximumEntrySize = int.MaxValue)
{
    private CacheReadFailure? _failure;

    public CacheReadFailure Failure => _failure ?? new(SkipReason.MissingFragments);
    public CacheReadFailure? HeaderFailure { get; private set; }

    public CacheValueLease? Open(CacheEntry entry)
    {
        var failure = new CacheReadFailure(SkipReason.TooLarge, entry.Place);
        var value = entry.Size > maximumEntrySize ? null : reader.Open(entry, token, out failure);
        if (value is null)
        {
            _failure = _failure?.PreferAvailable(failure) ?? failure;
            if (entry.Key == StreamedFilePlanner.BaseKey(entry.Key)) { HeaderFailure = failure; }
        }
        return value;
    }
}
