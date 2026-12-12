using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Owns preview requests, playback frames and temporary-file leases independently of catalog state.</summary>
internal sealed class PreviewController(Dispatcher dispatcher) : ObservableObject, IDisposable
{
    private sealed record Selection(RecoverySession Session, MediaItemViewModel Row, CancellationToken Source);
    private sealed record MaterializedMedia(Selection Selection, RecoveryPreview File);

    private sealed class Request(CancellationToken source)
    {
        private readonly SemaphoreSlim _resume = new(0, 1);
        private int _playing;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(source);
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long? ImageContentRevision { get; set; }
        public bool Completed { get; set; }
        public bool IsPlaying => Volatile.Read(ref _playing) != 0;

        public void Cancel() { if (!Completed) { Cancellation.Cancel(); } }

        public void SetPlaying(bool playing)
        {
            Volatile.Write(ref _playing, playing ? 1 : 0);
            if (playing && _resume.CurrentCount == 0) { _resume.Release(); }
        }

        public async Task WaitForPlaybackAsync(CancellationToken token)
        {
            while (!IsPlaying) { await _resume.WaitAsync(token).ConfigureAwait(false); }
        }
    }
    private readonly HashSet<Task> _tasks = [];
    private readonly SemaphoreSlim _worker = new(1);
    private readonly SemaphoreSlim _coverWorker = new(1);
    private Request? _current;
    private Selection? _selection;
    private Selection? _deferredMedia;
    private Task? _mediaPreparation;
    private MaterializedMedia? _media;
    private ThumbnailLoader.VideoCover? _cover;
    private CancellationTokenSource? _coverRefresh;
    private BitmapSource? _image;
    private Uri? _uri;
    private UiMessage _message;
    private bool _canPlayAnimation;
    private bool _isAnimationPlaying;
    private bool _animationRequested;
    private bool _playbackSuspended;
    public BitmapSource? Image { get => _image; private set => Set(ref _image, value); }
    public Uri? Uri { get => _uri; private set => Set(ref _uri, value); }
    public bool HasDeferredMedia => _deferredMedia is not null;
    public bool Failed { get; private set; }
    public UiMessage Message { get => _message; set => Set(ref _message, value); }
    public bool CanPlayAnimation { get => _canPlayAnimation; private set => Set(ref _canPlayAnimation, value); }
    public bool IsAnimationPlaying { get => _isAnimationPlaying; private set => Set(ref _isAnimationPlaying, value); }
    public event Action? Changing;

    public Task ShowAsync(RecoverySession session, MediaItemViewModel item, CancellationToken source, bool retainImage = false)
    {
        if (!ReferenceEquals(_selection?.Session, session) || !ReferenceEquals(_selection?.Row, item))
        {
            _animationRequested = false;
        }
        ClearRender(retainImage);
        _selection = new Selection(session, item, source);
        return StartRequest(_selection, loadMediaFile: false);
    }

    public async Task<Uri?> PrepareMediaAsync()
    {
        if (Uri is not null || _deferredMedia is not { } selection) { return Uri; }
        if (_mediaPreparation is not { IsCompleted: false })
        {
            _mediaPreparation = StartRequest(selection, loadMediaFile: true);
        }
        var preparation = _mediaPreparation;
        await preparation;
        return ReferenceEquals(_mediaPreparation, preparation) && ReferenceEquals(_deferredMedia, selection) ? Uri : null;
    }

    public bool TryRetainForExternalOpen(Uri uri) => Uri == uri && _media?.File.TryRetainForExternalOpen() == true;

    // The read serving Play or Open can itself reveal that a provisional video is audio.
    // Keep that request through the catalog update, whether it has published its file yet or not.
    public bool TryKeepRequestedMedia(MediaItemViewModel row)
    {
        if (row.Format.Kind is not (MediaKind.Audio or MediaKind.Video) || !ReferenceEquals(_deferredMedia?.Row, row)
            || _mediaPreparation is null || (_mediaPreparation.IsCompleted && _media?.File.IsCurrent != true)) { return false; }
        if (row.Format.Kind == MediaKind.Audio)
        {
            ClearVideoCover();
            Image = null;
        }
        return true;
    }

    // Cancelling and draining clears the preview while the grid can keep its selected row.
    public bool CanRetry(MediaItemViewModel row) => _selection is null
        || (ReferenceEquals(_selection.Row, row)
            && (_current is null || _current.Ready.Task.IsCompleted)
            && (Failed || row.StateKind is CacheState.Gaps or CacheState.Unavailable || _media?.File.IsCurrent == false));

    public bool ImageNeedsRefresh(long contentRevision) =>
        _current?.ImageContentRevision is { } observed && observed != contentRevision;

    public bool InvalidateUnreadableImage(MediaItemViewModel row)
    {
        if (!ReferenceEquals(_selection?.Row, row) || Image is null || row.Format.Kind is not (MediaKind.Image or MediaKind.Animation))
        {
            return false;
        }
        ClearRender(retainImage: false);
        ReportFailure(new("CacheEntryUnavailable"));
        return true;
    }

    public void ReportFailure(UiMessage message)
    {
        Failed = true;
        Message = message;
    }

    public void InvalidateStaleMedia(MediaItemViewModel row)
    {
        if (_media is not { } media || !ReferenceEquals(media.Selection.Row, row) || media.File.IsCurrent) { return; }
        Changing?.Invoke();
        _media = null;
        _mediaPreparation = null;
        Set(ref _deferredMedia, media.Selection, nameof(HasDeferredMedia));
        Uri = null;
        media.File.Dispose();
        Message = default;
    }

    private Task StartRequest(Selection selection, bool loadMediaFile)
    {
        var request = new Request(selection.Source);
        _current = request;
        Failed = false;
        Message = new("LoadingPreview");
        Track(RunAsync(request, selection, Image, loadMediaFile));
        return request.Ready.Task;
    }

    private void Track(Task task)
    {
        _tasks.Add(task);
        _ = ObserveAsync(task);
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task; }
        finally { _tasks.Remove(task); }
    }

    private bool IsCurrent(Request request) => ReferenceEquals(_current, request) && !request.Cancellation.IsCancellationRequested;

    private async Task RunAsync(Request request, Selection selection, BitmapSource? retainedImage, bool loadMediaFile)
    {
        var (session, row, _) = selection;
        var item = row.Item;
        var format = row.Format;
        var token = request.Cancellation.Token;
        var entered = false;
        try
        {
            await _worker.WaitAsync(token);
            entered = true;
            if (format.Kind is MediaKind.Image or MediaKind.Animation)
            {
                await ShowImageAsync(request, selection, format);
            }
            else if (format.Kind is MediaKind.Video or MediaKind.Audio)
            {
                if (!loadMediaFile && format.Kind == MediaKind.Video && item.VideoThumbnails.Count > 0)
                {
                    await ShowVideoCoverAsync(request, selection);
                    if (!IsCurrent(request) || HasDeferredMedia) { return; }
                }
                if (!loadMediaFile) { Image = null; }
                await ShowMediaFileAsync(request, selection);
            }
            else
            {
                if (row.StateKind is CacheState.Gaps or CacheState.Unavailable)
                {
                    await Task.Run(() => session.Revalidate(item, token), token);
                    if (!IsCurrent(request)) { return; }
                }
                Message = new("NoEmbeddedPreview");
            }
        }
        catch (Exception ex) when (PreviewErrors.IsExpected(ex))
        {
            if (IsCurrent(request))
            {
                if (!loadMediaFile && ReferenceEquals(Image, retainedImage)) { Image = null; }
                CanPlayAnimation = false;
                IsAnimationPlaying = false;
                ReportFailure(new("PreviewUnavailable", ex));
            }
        }
        finally
        {
            if (entered) { _worker.Release(); }
            request.Completed = true;
            request.Ready.TrySetResult(true);
            request.Cancellation.Dispose();
        }
    }

    private async Task ShowMediaFileAsync(Request request, Selection selection)
    {
        var item = selection.Row.Item;
        var token = request.Cancellation.Token;
        while (IsCurrent(request))
        {
            var revision = item.PreviewContentRevision;
            RecoveryPreview lease;
            try { lease = await Task.Run(() => selection.Session.CreatePreview(item, out revision, token), token); }
            catch (Exception ex) when (PreviewErrors.IsExpected(ex) && IsCurrent(request) && revision != item.PreviewContentRevision)
            {
                // A newer read has superseded this preview failure.
                continue;
            }
            if (!IsCurrent(request)) { lease.Dispose(); return; }
            if (lease.IsCurrent)
            {
                _media = new MaterializedMedia(selection, lease);
                Message = default;
                Uri = new Uri(lease.Path);
                return;
            }
            // A newer source observation warrants rebuilding. A lost temporary file
            // needs an explicit retry so repeated cleanup cannot keep this worker busy.
            var lostFile = !lease.IsFileAvailable;
            lease.Dispose();
            if (lostFile)
            {
                ReportFailure(new("PreviewFileUnavailable"));
                return;
            }
        }
    }

    private async Task ShowVideoCoverAsync(Request request, Selection selection)
    {
        var (session, row, _) = selection;
        var token = request.Cancellation.Token;
        var cover = await ThumbnailLoader.ReadCurrentCoverAsync(session, row.Item, 1440, token);
        if (!IsCurrent(request)) { return; }
        // Returning to Files closes the preview in narrow windows. The row survives until the next scan.
        var retry = row.HasPreviewedVideo;
        row.HasPreviewedVideo = true;
        _cover = cover;
        if (cover.Image is null) { return; }
        Image = cover.Image;
        try
        {
            // Keep the first cover display cheap. A retry can verify a returning tail without assembling a video.
            if (row.StateKind == CacheState.Unavailable || retry && row.StateKind == CacheState.Gaps)
            {
                await Task.Run(() => session.Revalidate(row.Item, token), token);
            }
            if (IsCurrent(request)) { Message = default; }
        }
        finally
        {
            // Keep Play and external-open available even after a failed retry.
            if (IsCurrent(request)) { Set(ref _deferredMedia, selection, nameof(HasDeferredMedia)); }
        }
    }

    private async Task ShowImageAsync(Request request, Selection selection, MediaFormat format)
    {
        var item = selection.Row.Item;
        var token = request.Cancellation.Token;
        while (IsCurrent(request))
        {
            var revision = item.PreviewContentRevision;
            try
            {
                var bytes = await Task.Run(() => selection.Session.ReadPreviewBytes(item, out revision, token), token);
                if (!IsCurrent(request)) { return; }
                request.ImageContentRevision = revision;
                if (revision != item.PreviewContentRevision) { continue; }
                if (format.Extension == "tgs")
                {
                    if (await AnimateAsync(request, item, bytes, revision)) { return; }
                    continue;
                }
                var bitmap = await Task.Run(() => PreviewRenderer.Decode(bytes, format.Extension, 1440, token), token);
                if (!IsCurrent(request)) { return; }
                if (revision != item.PreviewContentRevision) { continue; }
                Image = bitmap;
                Message = default;
                return;
            }
            catch (Exception ex) when (PreviewErrors.IsExpected(ex) && IsCurrent(request) && revision != item.PreviewContentRevision)
            {
                // Read and decode failures are tied to the same revision as an image.
            }
        }
    }

    private Task<bool> AnimateAsync(Request request, RecoveryItem item, byte[] bytes, long revision) => Task.Run(async () =>
    {
        var token = request.Cancellation.Token;
        using var animation = new StickerPreview(bytes);
        var playbackTime = TimeSpan.Zero;
        var interval = TimeSpan.FromMilliseconds(50);
        WriteableBitmap? image = null;

        if (!await PublishFrameAsync(0, poster: true).ConfigureAwait(false)) { return false; }
        while (!token.IsCancellationRequested)
        {
            await request.WaitForPlaybackAsync(token).ConfigureAwait(false);
            var started = Stopwatch.GetTimestamp();
            var position = (playbackTime.TotalSeconds % animation.Duration) / animation.Duration;
            await PublishFrameAsync(position, poster: false).ConfigureAwait(false);
            var remaining = interval - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero) { await Task.Delay(remaining, token).ConfigureAwait(false); }
            if (request.IsPlaying) { playbackTime += Stopwatch.GetElapsedTime(started); }
        }
        return true;

        async Task<bool> PublishFrameAsync(double position, bool poster)
        {
            var bitmap = animation.Render(position, 480);
            return await dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent(request) || (poster ? revision != item.PreviewContentRevision : !request.IsPlaying)) { return false; }
                image ??= new WriteableBitmap(bitmap.Width, bitmap.Height, 96, 96, PixelFormats.Pbgra32, null);
                image.WritePixels(new Int32Rect(0, 0, bitmap.Width, bitmap.Height), bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
                Image = image;
                if (poster)
                {
                    Message = default;
                    CanPlayAnimation = true;
                    IsAnimationPlaying = _animationRequested;
                    UpdatePlayback();
                    request.Ready.TrySetResult(true);
                }
                return true;
            }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
        }
    });

    public void ToggleAnimation()
    {
        if (!CanPlayAnimation) { return; }
        _animationRequested = !_animationRequested;
        IsAnimationPlaying = _animationRequested;
        UpdatePlayback();
    }

    public void SetPlaybackSuspended(bool suspended)
    {
        _playbackSuspended = suspended;
        UpdatePlayback();
    }

    private void UpdatePlayback() => _current?.SetPlaying(IsAnimationPlaying && !_playbackSuspended);

    public void RefreshVideoCover(MediaItemViewModel row)
    {
        if (_selection is not { } selection || !ReferenceEquals(selection.Row, row) || row.Format.Kind != MediaKind.Video
            || _cover is not { IsCurrent: false } || _coverRefresh is not null) { return; }
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(selection.Source);
        _coverRefresh = refresh;
        Track(RefreshCoverAsync(selection, refresh));
    }

    private async Task RefreshCoverAsync(Selection selection, CancellationTokenSource refresh)
    {
        try
        {
            // One background refresh can run beside the active preview, even if a cancelled decode takes time to finish.
            await _coverWorker.WaitAsync(refresh.Token);
            try
            {
                var cover = await ThumbnailLoader.ReadCurrentCoverAsync(selection.Session, selection.Row.Item, 1440, refresh.Token);
                if (!ReferenceEquals(selection, _selection) || refresh.IsCancellationRequested) { return; }
                _cover = cover;
                Image = cover.Image;
            }
            finally { _coverWorker.Release(); }
        }
        catch (Exception ex) when (PreviewErrors.IsExpected(ex)) { }
        finally
        {
            if (ReferenceEquals(refresh, _coverRefresh)) { _coverRefresh = null; }
            refresh.Dispose();
        }
    }

    public void Clear()
    {
        _selection = null;
        _animationRequested = false;
        ClearRender(retainImage: false);
    }

    private void ClearVideoCover()
    {
        _coverRefresh?.Cancel();
        _coverRefresh = null;
        _cover = null;
    }

    private void ClearRender(bool retainImage)
    {
        _current?.Cancel();
        _current = null;
        ClearVideoCover();
        _mediaPreparation = null;
        Failed = false;
        CanPlayAnimation = false;
        IsAnimationPlaying = false;
        Changing?.Invoke();
        Set(ref _deferredMedia, null, nameof(HasDeferredMedia));
        Uri = null;
        if (!retainImage) { Image = null; }
        _media?.File.Dispose();
        _media = null;
        Message = default;
    }
    public async Task StopAsync() { Clear(); await Task.WhenAll(_tasks.ToArray()); }
    public void Dispose() => Clear();
}

internal static class PreviewErrors
{
    public static bool IsExpected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or DllNotFoundException or TypeInitializationException
        or System.Security.Cryptography.CryptographicException or OperationCanceledException or ObjectDisposedException;
}
