namespace TelegramMediaRecovery.Core.Cache;

/// <summary>Decrypted cache bytes valid until disposal. Callers must not retain the memory after releasing the lease.</summary>
public sealed class CacheValueLease : IDisposable
{
    private Action? _release;
    private readonly PlaceId? _sourcePlace;
    internal CacheValueLease(ReadOnlyMemory<byte> memory, Action? release = null, int? sourceVersion = null, PlaceId? sourcePlace = null) =>
        (Memory, _release, SourceVersion, _sourcePlace) = (memory, release, sourceVersion, sourcePlace);
    public ReadOnlyMemory<byte> Memory { get; }
    /// <summary>Physical cache generation containing the verified bytes, when known.</summary>
    public int? SourceVersion { get; }
    internal CacheValueSource SourceOf(CacheEntry entry) => new(entry, SourceVersion ?? entry.Version, _sourcePlace ?? entry.Place);
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>Current index metadata and the physical location that supplied matching bytes.</summary>
internal readonly record struct CacheValueSource(CacheEntry Entry, int Version, PlaceId Place);
