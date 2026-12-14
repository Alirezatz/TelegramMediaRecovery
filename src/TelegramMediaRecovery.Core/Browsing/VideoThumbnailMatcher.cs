using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Browsing;

internal static class VideoThumbnailMatcher
{
    internal static void Match(IReadOnlyList<RecoveryItem> items, CancellationToken cancellationToken)
    {
        var thumbnails = items.Where(item => item.Usage == CacheUsage.DocumentThumbnail && item.Format.Kind == MediaKind.Image)
            .ToLookup(item => (item.Account, DocumentId: item.Key.Low));

        foreach (var video in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (video.Format.Kind != MediaKind.Video || !TryGetDocumentLocation(video, out var documentId, out var dataCenter)) { continue; }

            var matches = thumbnails[(video.Account, documentId)];
            if (dataCenter is { } dc)
            {
                matches = matches.Where(item => GetDataCenter(item) == dc);
            }
            else if (matches.Select(GetDataCenter).Distinct().Skip(1).Any())
            {
                continue;
            }
            video.VideoThumbnails = matches.OrderByDescending(item => item.Size).ToArray();
        }
    }

    private static ulong GetDataCenter(RecoveryItem item) => item.Key.High & 0xFFUL;

    private static bool TryGetDocumentLocation(RecoveryItem video, out ulong documentId, out ulong? dataCenter)
    {
        documentId = 0;
        dataCenter = null;
        var key = video.Key;
        if (video.IsStream)
        {
            // StorageFileLocation::bigFileBaseCacheKey splits the document ID across both halves.
            // Its current document encoding has no usable data center field and reserves nine slice bits.
            if ((key.High >> 16) != 1 || (key.Low & 0xFE00UL) != 0) { return false; }
            documentId = ((key.High & 0xFFFFUL) << 48) | (key.Low >> 16);
        }
        else
        {
            var dc = GetDataCenter(video);
            if ((key.High >> 8) != 1 || dc == 0) { return false; }
            documentId = key.Low;
            dataCenter = dc;
        }
        return documentId != 0;
    }
}
