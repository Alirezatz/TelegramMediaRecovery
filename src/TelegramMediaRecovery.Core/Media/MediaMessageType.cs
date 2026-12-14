namespace TelegramMediaRecovery.Core.Media;

/// <summary>Message types identified by cache metadata.</summary>
[Flags]
public enum MediaMessageType
{
    None = 0,
    VoiceMessage = 1,
    RoundVideo = 2,
    Animation = 4,
}

internal static class MediaMessageTypes
{
    public static MediaMessageType FromCacheTag(CacheUsage usage, MediaFormat format, byte tag)
    {
        // Telegram Desktop DocumentData::cacheTag(). A video thumbnail can also carry tag 5.
        if (usage != CacheUsage.Document) { return MediaMessageType.None; }
        return tag switch
        {
            3 when format.Kind == MediaKind.Audio => MediaMessageType.VoiceMessage,
            4 when format.Kind == MediaKind.Video => MediaMessageType.RoundVideo,
            5 when format.Kind == MediaKind.Video || format.Kind == MediaKind.Image && format.Extension == "gif" => MediaMessageType.Animation,
            _ => MediaMessageType.None,
        };
    }
}
