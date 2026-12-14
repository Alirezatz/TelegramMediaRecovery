using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using TelegramMediaRecovery.Core;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

public sealed class MediaItemViewModel(RecoveryItem item, UiText? text = null) : ObservableObject
{
    private UiText _text = text ?? UiText.English;
    private bool _isChecked;
    private RecoveryObservation? _observation;
    private WeakReference<BitmapSource>? _thumbnail;
    public RecoveryItem Item { get; } = item;
    internal MediaFormat Format => _observation?.Format ?? Item.Format;
    internal CacheUsage UsageKind => _observation?.Usage ?? Item.Usage;
    internal MediaMessageType CacheMessageType => _observation?.CacheMessageType ?? Item.CacheMessageType;
    internal MediaCategory Category { get; private set; } = GetCategory(item.Format, item.Usage);
    public string Name { get; private set; } = item.Name;
    public long Bytes => _observation?.Size ?? Item.Size;
    public string Size => ByteSize.Format(Bytes);
    public string PreviewSize => Item.IsStream ? _text.Format("KnownSizeValue", Size) : Size;
    internal long CachedBytes => _observation?.CachedBytes ?? Item.CachedBytes;
    internal long ContentRevision => _observation?.ContentRevision ?? 0;
    private long MinimumExpectedSize => _observation?.MinimumExpectedSize ?? Item.MinimumExpectedSize;
    private bool TailLayoutUncertain => _observation?.TailLayoutUncertain ?? Item.TailLayoutUncertain;
    internal bool InspectionLimited => _observation?.InspectionLimited ?? Item.InspectionLimited;
    public string CachedSize => ByteSize.Format(CachedBytes);
    private double KnownSpanFraction => MinimumExpectedSize > 0 ? Math.Clamp((double)CachedBytes / MinimumExpectedSize, 0, 1) : 0;
    public double KnownSpanCoverage => 100 * KnownSpanFraction;
    public string KnownSpanPercent => HasGaps ? CacheCoverage.Format(KnownSpanFraction) : string.Empty;
    public DateTimeOffset Date => _observation?.Date ?? Item.Date;
    internal DateTimeOffset? CacheDate => _observation is { } state ? state.CacheDate : Item.CacheDate;
    public DateTime? LocalDate { get; private set; } = item.CacheDate?.LocalDateTime.Date;
    public string DateLabel => CacheDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.GetCultureInfo(_text.LanguageTag))
        ?? _text["UnknownDate"];
    public string Kind => _text[KindKey(Format.Kind)];
    public string BrowseTitle => UsageKind is CacheUsage.Photo or CacheUsage.Document or CacheUsage.StreamedMedia or CacheUsage.Unknown ? Kind : Usage;
    public string Extension => Format.Extension.ToUpperInvariant();
    public string Source => $"{Item.Account} · {_text[Item.IsStream ? "StreamingCache" : "MediaCache"]}";
    public string Usage => _text[UsageKey(UsageKind)];
    public string UsageDescription => _text[UsageKind switch
    {
        CacheUsage.ProfilePhoto => "UsageAvatarDetails",
        CacheUsage.DocumentThumbnail => "UsageDocumentThumbnailDetails",
        CacheUsage.StickerSetThumbnail => "UsageStickerThumbnailDetails",
        CacheUsage.AudioAlbumCover => "UsageAlbumCoverDetails",
        CacheUsage.Sticker => "UsageStickerDetails",
        CacheUsage.Photo => "UsagePhotoDetails",
        CacheUsage.Document => "UsageDocumentDetails",
        CacheUsage.StreamedMedia => "UsageStreamDetails",
        _ => "UsageUnknownDetails",
    }];
    public string State => _text[CacheStateText.KeyFor(StateKind)];
    public bool HasGaps => Item.IsStream && CachedBytes > 0 && CachedBytes < MinimumExpectedSize;
    public CacheState StateKind => CachedBytes == 0 ? CacheState.Unavailable : HasGaps ? CacheState.Gaps
        : Item.IsStream ? CacheState.CompletenessUnknown : CacheState.Verified;
    public string CheckAutomationName => _text.Format("CheckFileAutomation", Name);
    public string OpenPreviewLabel => _text.Format("OpenItemPreview", Name);
    public string KnownSpanText => HasGaps ? _text.Format("KnownSpanCoverage", CachedSize, ByteSize.Format(MinimumExpectedSize))
        : _text.Format("CachedByteCount", CachedSize);
    public string StreamStatus => _text[StateKind == CacheState.Unavailable ? "CacheUnavailable"
        : InspectionLimited ? "StreamInspectionIncomplete" : TailLayoutUncertain ? "StreamTailUncertain" : "StreamCompletenessUnknown"];
    public string StreamLengthNote => _text[InspectionLimited ? "StreamInspectionIncomplete"
        : TailLayoutUncertain && HasGaps ? "StreamTailUncertain" : "OriginalLengthUnknown"];
    internal string SearchText { get; private set; } = CreateSearchText(item.Id, item.Name, item.Format, item.Usage);
    public string Icon => Format.Kind switch
    {
        MediaKind.Image => "\uEB9F",
        MediaKind.Video => "\uE714",
        MediaKind.Audio => "\uE8D6",
        MediaKind.Animation => "\uE768",
        _ => "\uE8A5",
    };
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }
    internal bool HasPreviewedVideo { get; set; }
    public BitmapSource? Thumbnail => _thumbnail is not null && _thumbnail.TryGetTarget(out var bitmap) ? bitmap : null;
    public void SetThumbnail(BitmapSource bitmap)
    {
        _thumbnail = new WeakReference<BitmapSource>(bitmap);
        Raise(nameof(Thumbnail));
    }
    internal void ClearThumbnail() { _thumbnail = null; Raise(nameof(Thumbnail)); }

    internal bool ApplyObservation(RecoveryObservation observation)
    {
        if (_observation?.Revision >= observation.Revision) { return false; }
        var descriptionChanged = Format != observation.Format || UsageKind != observation.Usage;
        var dateChanged = Date != observation.Date;
        var changed = descriptionChanged || dateChanged || CacheMessageType != observation.CacheMessageType
            || Bytes != observation.Size || CachedBytes != observation.CachedBytes
            || MinimumExpectedSize != observation.MinimumExpectedSize || TailLayoutUncertain != observation.TailLayoutUncertain
            || InspectionLimited != observation.InspectionLimited;
        _observation = observation;
        if (!changed) { return false; }
        if (descriptionChanged)
        {
            Name = Path.ChangeExtension(Item.Name, Format.Extension);
            Category = GetCategory(Format, UsageKind);
            SearchText = CreateSearchText(Item.Id, Name, Format, UsageKind);
            Raise(nameof(Name));
            Raise(nameof(Extension));
            Raise(nameof(Kind));
            Raise(nameof(BrowseTitle));
            Raise(nameof(Usage));
            Raise(nameof(UsageDescription));
            Raise(nameof(Icon));
            Raise(nameof(CheckAutomationName));
            Raise(nameof(OpenPreviewLabel));
        }
        if (dateChanged)
        {
            LocalDate = CacheDate?.LocalDateTime.Date;
            Raise(nameof(Date));
            Raise(nameof(LocalDate));
            Raise(nameof(DateLabel));
        }
        Raise(nameof(HasGaps));
        Raise(nameof(StateKind));
        Raise(nameof(State));
        Raise(nameof(Bytes));
        Raise(nameof(Size));
        Raise(nameof(PreviewSize));
        Raise(nameof(CachedSize));
        Raise(nameof(KnownSpanCoverage));
        Raise(nameof(KnownSpanPercent));
        Raise(nameof(KnownSpanText));
        Raise(nameof(StreamStatus));
        Raise(nameof(StreamLengthNote));
        return true;
    }

    internal void SetLanguage(UiText text)
    {
        _text = text;
        Raise(nameof(DateLabel));
        Raise(nameof(Kind));
        Raise(nameof(BrowseTitle));
        Raise(nameof(PreviewSize));
        Raise(nameof(Source));
        Raise(nameof(Usage));
        Raise(nameof(UsageDescription));
        Raise(nameof(State));
        Raise(nameof(CheckAutomationName));
        Raise(nameof(OpenPreviewLabel));
        Raise(nameof(KnownSpanText));
        Raise(nameof(StreamStatus));
        Raise(nameof(StreamLengthNote));
    }

    private static string CreateSearchText(string id, string name, MediaFormat format, CacheUsage cacheUsage)
    {
        var kind = KindKey(format.Kind);
        var usage = UsageKey(cacheUsage);
        var english = UiText.English;
        var chinese = UiText.SimplifiedChinese;
        return $"{name} {format.Extension} {id} {english[kind]} {english[usage]} {chinese[kind]} {chinese[usage]}";
    }

    public static string KindName(MediaKind kind) => UiText.English[KindKey(kind)];
    public static string UsageName(CacheUsage usage) => UiText.English[UsageKey(usage)];

    private static MediaCategory GetCategory(MediaFormat format, CacheUsage usage) => usage == CacheUsage.Sticker
        ? MediaCategory.Stickers
        : format.Kind switch
        {
            MediaKind.Image => MediaCategory.Images,
            MediaKind.Video => MediaCategory.Videos,
            MediaKind.Animation => MediaCategory.Stickers,
            MediaKind.Audio => MediaCategory.Audio,
            _ => MediaCategory.Files,
        };

    private static string KindKey(MediaKind kind) => kind switch
    {
        MediaKind.Image => "Images",
        MediaKind.Video => "Videos",
        MediaKind.Audio => "Audio",
        MediaKind.Animation => "AnimatedStickers",
        _ => "Documents",
    };
    private static string UsageKey(CacheUsage usage) => usage switch
    {
        CacheUsage.Photo or CacheUsage.Document or CacheUsage.StreamedMedia => "MediaFiles",
        CacheUsage.ProfilePhoto => "Avatars",
        CacheUsage.DocumentThumbnail or CacheUsage.StickerSetThumbnail or CacheUsage.AudioAlbumCover => "ThumbnailsCovers",
        CacheUsage.Sticker => "StickersEmoji",
        _ => "UnknownUsage",
    };
}
