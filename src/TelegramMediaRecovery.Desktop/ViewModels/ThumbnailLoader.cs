using System.Windows.Media.Imaging;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Two decode workers, a bounded visible-first queue and an LRU of frozen thumbnails. UI-thread owned.</summary>
internal sealed class ThumbnailLoader
{
    internal sealed record VideoCover(BitmapSource? Image, IReadOnlyList<(RecoveryItem Item, long Revision)> Sources)
    {
        public bool IsCurrent => Sources.All(source => source.Revision == source.Item.PreviewContentRevision);
    }
    private sealed record Thumbnail(MediaFormat Format, BitmapSource? Image, long Revision, VideoCover? Cover = null)
    {
        public bool IsCurrent(MediaItemViewModel row) => Format == row.Format
            && (Cover?.IsCurrent ?? Revision == row.Item.PreviewContentRevision);
    }
    private sealed record CachedThumbnail(Thumbnail Thumbnail, LinkedListNode<string> Node);

    private sealed class Request(MediaItemViewModel item, RecoverySession session, CancellationToken token, int generation)
    {
        public MediaItemViewModel Item { get; } = item;
        public RecoverySession Session { get; } = session;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        public int Generation { get; } = generation;
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Request>? Node { get; set; }
    }
    private readonly Dictionary<string, CachedThumbnail> _cache = [];
    private readonly LinkedList<string> _lru = [];
    private readonly Dictionary<string, Request> _requests = [];
    private readonly LinkedList<Request> _queue = [];
    private readonly HashSet<Request> _running = [];
    private int _workers;
    private int _generation;

    public Task EnsureAsync(MediaItemViewModel item, RecoverySession session, CancellationToken token)
    {
        if (token.IsCancellationRequested) { return Task.CompletedTask; }
        if (item.Format.Kind is not (MediaKind.Image or MediaKind.Animation)
            && (item.Format.Kind != MediaKind.Video || item.Item.VideoThumbnails.Count == 0))
        {
            return Task.CompletedTask;
        }
        if (_cache.TryGetValue(item.Item.Id, out var cached))
        {
            if (cached.Thumbnail.IsCurrent(item))
            {
                _lru.Remove(cached.Node); _lru.AddFirst(cached.Node);
                item.SetThumbnail(cached.Thumbnail.Image!);
                return Task.CompletedTask;
            }
            Invalidate(item);
        }
        if (item.Thumbnail is not null) { return Task.CompletedTask; }
        if (_requests.TryGetValue(item.Item.Id, out var existing) && !existing.Cancellation.IsCancellationRequested) { return existing.Ready.Task; }
        var request = new Request(item, session, token, _generation);
        request.Node = _queue.AddFirst(request);
        _requests[item.Item.Id] = request;
        if (_queue.Count > 64) { Release(_queue.Last!.Value.Item); }
        StartWorkers();
        return request.Ready.Task;
    }

    public void Release(MediaItemViewModel item)
    {
        if (!_requests.TryGetValue(item.Item.Id, out var request) || !ReferenceEquals(request.Item, item)) { return; }
        request.Cancellation.Cancel();
        if (request.Node is not null)
        {
            _queue.Remove(request.Node);
            _requests.Remove(item.Item.Id);
            request.Cancellation.Dispose();
            request.Ready.TrySetResult(true);
        }
    }

    private void StartWorkers()
    {
        while (_workers < 2 && _queue.Count > 0) { _workers++; _ = WorkAsync(); }
    }

    private async Task WorkAsync()
    {
        var request = _queue.First!.Value;
        _queue.RemoveFirst(); request.Node = null; _running.Add(request);
        var token = request.Cancellation.Token;
        try
        {
            var item = request.Item.Item;
            Thumbnail thumbnail;
            do
            {
                var format = request.Item.Format;
                if (format.Kind == MediaKind.Video)
                {
                    var cover = await ReadCurrentCoverAsync(request.Session, item, 104, token);
                    thumbnail = new Thumbnail(format, cover.Image, 0, cover);
                }
                else
                {
                    thumbnail = await Task.Run(() => ReadImage(request.Session, item, format, token), token);
                }
                if (token.IsCancellationRequested || request.Generation != _generation) { return; }
            }
            while (!thumbnail.IsCurrent(request.Item));
            if (thumbnail.Image is not { } image) { return; }
            if (_cache.Remove(item.Id, out var previous)) { _lru.Remove(previous.Node); }
            _cache[item.Id] = new CachedThumbnail(thumbnail, _lru.AddFirst(item.Id));
            while (_cache.Count > 180) { _cache.Remove(_lru.Last!.Value); _lru.RemoveLast(); }
            request.Item.SetThumbnail(image);
        }
        catch (Exception ex) when (PreviewErrors.IsExpected(ex)) { }
        finally
        {
            if (_requests.TryGetValue(request.Item.Item.Id, out var current) && current == request) { _requests.Remove(request.Item.Item.Id); }
            _running.Remove(request);
            request.Cancellation.Dispose(); request.Ready.TrySetResult(true);
            _workers--; StartWorkers();
        }
    }

    private static Thumbnail ReadImage(RecoverySession session, RecoveryItem item, MediaFormat format, CancellationToken token)
    {
        var revision = item.PreviewContentRevision;
        BitmapSource? image = null;
        try
        {
            var bytes = session.ReadPreviewBytes(item, out revision, token);
            image = PreviewRenderer.Decode(bytes, format.Extension, 104, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && PreviewErrors.IsExpected(ex)) { }
        return new Thumbnail(format, image, revision);
    }

    internal static async Task<VideoCover> ReadCurrentCoverAsync(RecoverySession session, RecoveryItem item, int maximum, CancellationToken token)
    {
        VideoCover cover;
        do { cover = await Task.Run(() => ReadVideoCover(session, item, maximum, token), token); }
        while (!cover.IsCurrent);
        return cover;
    }

    private static VideoCover ReadVideoCover(RecoverySession session, RecoveryItem item, int maximum, CancellationToken token)
    {
        var sources = new List<(RecoveryItem Item, long Revision)>();
        foreach (var cover in item.VideoThumbnails)
        {
            token.ThrowIfCancellationRequested();
            var revision = cover.PreviewContentRevision;
            BitmapSource? image = null;
            try
            {
                var bytes = session.ReadPreviewBytes(cover, out revision, token);
                image = PreviewRenderer.Decode(bytes, cover.Format.Extension, maximum, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && PreviewErrors.IsExpected(ex)) { }
            sources.Add((cover, revision));
            if (image is not null) { return new VideoCover(image, sources); }
        }
        return new VideoCover(null, sources);
    }

    public bool Invalidate(MediaItemViewModel item)
    {
        if (_cache.TryGetValue(item.Item.Id, out var existing) && existing.Thumbnail.IsCurrent(item)) { return false; }
        Release(item);
        if (_cache.Remove(item.Item.Id, out var cached)) { _lru.Remove(cached.Node); }
        item.ClearThumbnail();
        return true;
    }

    public void CancelPending()
    {
        _generation++;
        foreach (var request in _requests.Values.ToArray())
        {
            request.Cancellation.Cancel();
            if (request.Node is not null) { request.Cancellation.Dispose(); request.Ready.TrySetResult(true); }
        }
        _queue.Clear();
        _requests.Clear();
    }

    public void Reset()
    {
        CancelPending();
        _cache.Clear();
        _lru.Clear();
    }
    public async Task StopAsync() { Reset(); await Task.WhenAll(_running.Select(r => r.Ready.Task)); }
}
