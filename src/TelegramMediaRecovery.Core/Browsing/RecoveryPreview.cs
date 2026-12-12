using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Browsing;

/// <summary>A temporary local media file. Close a media player before disposing the lease.</summary>
public sealed class RecoveryPreview : IDisposable
{
    private readonly RecoveryItem _item;
    private readonly byte[]? _contentSignature;
    private string? _contentHash;
    private readonly Action _release;
    private readonly Func<bool> _retainForExternalOpen;
    internal RecoveryPreview(string path, long size, long cachedBytes, RecoveryItem item, byte[]? contentSignature, Action release,
        Func<bool> retainForExternalOpen)
        => (Path, Size, CachedBytes, _item, _contentSignature, _release, _retainForExternalOpen) =
            (path, size, cachedBytes, item, contentSignature, release, retainForExternalOpen);
    public string Path { get; }
    /// <summary>Known extent used to assemble this temporary file.</summary>
    public long Size { get; }
    /// <summary>Verified source bytes present in this temporary file.</summary>
    public long CachedBytes { get; }
    /// <summary>Whether the preview exists at its expected size and represents the latest verified source bytes.</summary>
    public bool IsCurrent => _item.IsCurrentContent(Size, CachedBytes, _contentSignature, Volatile.Read(ref _contentHash))
        && IsFileAvailable;

    internal bool IsFileAvailable
    {
        get
        {
            try { return new FileInfo(Path).Length == Size; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Retains the path for an external player to open even if this preview is later released.</summary>
    /// <returns>Whether this preview is still available for handoff.</returns>
    public bool TryRetainForExternalOpen() => IsFileAvailable && _retainForExternalOpen();
    internal bool NeedsContentComparison(RecoveryItem item, StreamedFilePlan plan, byte[] signature) =>
        ReferenceEquals(item, _item) && Size == plan.FileSize && CachedBytes == plan.CachedBytes
        && !_contentSignature.AsSpan().SequenceEqual(signature);
    internal void RememberContentHash(CancellationToken token)
    {
        if (Volatile.Read(ref _contentHash) is null) { Volatile.Write(ref _contentHash, TryHashFile(Path, Size, token)); }
    }
    internal static string? TryHashFile(string path, long size, CancellationToken token)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.Length == size ? ContentDigest.Compute(file, token) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    public void Dispose() => _release();
}
