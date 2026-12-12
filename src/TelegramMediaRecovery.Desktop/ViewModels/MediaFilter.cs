using TelegramMediaRecovery.Core;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

[Flags]
public enum MediaCategory { AllTypes = 0, Images = 1, Videos = 2, Stickers = 4, Audio = 8, Files = 16 }
public enum UsageChoice { Default, All, Main, Auxiliary, Avatar, Thumbnail, Sticker, Unknown }

internal readonly record struct MediaCriteria(MediaCategory Category, string Format, MediaMessageType MessageType, UsageChoice Usage,
    CacheState State, string Query, string MinimumSize, string MaximumSize, DateTime? DateFrom, DateTime? DateTo);

/// <summary>Parses UI choices once, then evaluates a typed, allocation-free predicate for every row.</summary>
internal sealed class MediaFilter
{
    private MediaCategory _category;
    private string _format = string.Empty;
    private MediaMessageType _messageType;
    private UsageChoice _usage;
    private CacheState _state;
    private string _query = string.Empty;
    private long _minimum;
    private long? _maximum;
    private DateTime? _from;
    private DateTime? _to;
    public string? ErrorKey { get; private set; }

    public void Update(MediaCriteria criteria)
    {
        _category = criteria.Category;
        _format = criteria.Format;
        _messageType = criteria.MessageType;
        _usage = criteria.Usage;
        _state = criteria.State;
        _query = criteria.Query.Trim();
        _minimum = 0;
        _maximum = null;
        _from = criteria.DateFrom?.Date;
        _to = criteria.DateTo?.Date;
        var validMin = string.IsNullOrWhiteSpace(criteria.MinimumSize)
            || ByteSize.TryParse(criteria.MinimumSize, out _minimum, ByteSize.Bound.Minimum) && _minimum >= 0;
        var validMax = true;
        if (!string.IsNullOrWhiteSpace(criteria.MaximumSize))
        {
            validMax = ByteSize.TryParse(criteria.MaximumSize, out var size) && size >= 0;
            if (validMax) { _maximum = size; }
        }
        ErrorKey = !validMin || !validMax ? "InvalidSize"
            : !ByteSize.IsValidRange(_minimum, _maximum) ? "InvalidSizeRange"
            : _from > _to ? "InvalidDateRange" : null;
    }

    public bool Matches(MediaItemViewModel item)
    {
        if (ErrorKey is not null || !MatchesCategoryAndUsage(item)
            || _format.Length > 0 && !item.Format.Extension.Equals(_format, StringComparison.OrdinalIgnoreCase)
            || _messageType != MediaMessageType.None && (item.CacheMessageType & _messageType) == 0
            || !MatchesState(item)) { return false; }
        if (item.Bytes < _minimum || item.Bytes > _maximum) { return false; }
        if ((_from.HasValue || _to.HasValue) && (item.LocalDate is not { } date || date < _from || date > _to)) { return false; }
        return _query.Length == 0 || item.SearchText.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    public bool MatchesCategoryAndUsage(MediaItemViewModel item)
    {
        if (_category != MediaCategory.AllTypes && (_category & item.Category) == 0) { return false; }
        var usage = item.UsageKind;
        return _usage switch
        {
            UsageChoice.Default => !item.Item.IsAuxiliary,
            UsageChoice.Main => usage is CacheUsage.Photo or CacheUsage.Document or CacheUsage.StreamedMedia,
            UsageChoice.Auxiliary => item.Item.IsAuxiliary,
            UsageChoice.Avatar => usage == CacheUsage.ProfilePhoto,
            UsageChoice.Thumbnail => usage is CacheUsage.DocumentThumbnail or CacheUsage.StickerSetThumbnail or CacheUsage.AudioAlbumCover,
            UsageChoice.Sticker => usage == CacheUsage.Sticker,
            UsageChoice.Unknown => usage == CacheUsage.Unknown,
            _ => true,
        };
    }

    public bool SkipPartialFiles => _state is CacheState.WithoutGaps or CacheState.Verified;
    public bool IsInExportScope(MediaItemViewModel item) => !SkipPartialFiles || MatchesState(item);

    private bool MatchesState(MediaItemViewModel item) => _state switch
    {
        CacheState.All => true,
        CacheState.WithoutGaps => !item.InspectionLimited && item.StateKind is (CacheState.Verified or CacheState.CompletenessUnknown),
        _ => item.StateKind == _state,
    };
}
