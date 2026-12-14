using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Containers;

/// <summary>
/// Reader and writer for the <c>TDF$</c> container used by the small
/// <c>tdata</c> bookkeeping files (<c>key_datas</c>, <c>settingss</c>,
/// <c>maps</c>, <c>configs</c>, ...).
/// </summary>
/// <remarks>
/// Layout (lib_storage <c>storage/details/storage_file_utilities.cpp</c> &rarr;
/// <c>ReadFile()</c> / <c>FileWriteDescriptor::finish()</c>):
/// <code>
/// [0:4]   "TDF$"
/// [4:8]   int32 LE   AppVersion
/// [8:-16] payload     (QDataStream, big-endian lengths)
/// [-16:]  MD5( payload || int32le(payloadLen) || int32le(version) || "TDF$" )
/// </code>
/// </remarks>
public sealed class TdfContainer
{
    /// <summary>The four magic bytes every container starts with.</summary>
    public static ReadOnlySpan<byte> Magic => "TDF$"u8;

    /// <summary>Length of the trailing MD5 signature.</summary>
    public const int SignatureSize = 16;

    private const int HeaderSize = 8;

    private TdfContainer(int version, byte[] payload)
    {
        Version = version;
        Payload = payload;
    }

    /// <summary>The application version the file was written by.</summary>
    public int Version { get; }

    /// <summary>A mutable snapshot of the QDataStream-serialised bytes verified when the file was read.</summary>
    public byte[] Payload { get; }

    /// <summary>Reads and validates a container from disk.</summary>
    /// <exception cref="InvalidDataException">Bad magic or bad MD5 signature.</exception>
    public static TdfContainer Read(string path)
    {
        using var stream = OpenRead(path);
        if (!TryReadHeader(stream, out var version, out var payloadLength))
        {
            throw new InvalidDataException($"Not a TDF$ container: {path}");
        }
        if (payloadLength > Array.MaxLength) { throw new InvalidDataException($"TDF$ container is too large: {path}"); }

        var payload = new byte[(int)payloadLength];
        stream.ReadExactly(payload);
        if (!VerifySignature(stream, version, payload.Length, payload))
        {
            throw new InvalidDataException($"Bad MD5 signature: {path}");
        }

        return new TdfContainer(version, payload);
    }

    internal static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static bool TryReadHeader(Stream stream, out int version, out long payloadLength)
    {
        version = 0;
        payloadLength = stream.Length - HeaderSize - SignatureSize;
        Span<byte> header = stackalloc byte[HeaderSize];
        if (payloadLength < 0 || stream.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) != HeaderSize
            || !header[..4].SequenceEqual(Magic)) { return false; }
        version = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        return true;
    }

    /// <summary>Serialises a payload into a container (used by the tests).</summary>
    public static byte[] Write(int version, ReadOnlySpan<byte> payload)
    {
        var result = new byte[HeaderSize + payload.Length + SignatureSize];
        Magic.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4, 4), version);
        payload.CopyTo(result.AsSpan(HeaderSize, payload.Length));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(payload);
        FinishSignature(hash, version, payload.Length, result.AsSpan(HeaderSize + payload.Length));
        return result;
    }

    // Continue from an already read payload prefix, verifying the same bytes without materializing the rest.
    internal static bool VerifySignature(Stream stream, int version, int payloadLength, ReadOnlySpan<byte> prefix,
        CancellationToken cancellationToken = default, Span<byte> suffix = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(prefix);
        var suffixStart = payloadLength - suffix.Length;
        if (suffixStart < prefix.Length) { prefix[suffixStart..].CopyTo(suffix); }
        var remaining = payloadLength - prefix.Length;
        if (remaining > 0)
        {
            var blockSize = Math.Min(remaining, 64 * 1024);
            var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
            try
            {
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var next = buffer.AsSpan(0, Math.Min(remaining, blockSize));
                    stream.ReadExactly(next);
                    hash.AppendData(next);
                    var suffixRemaining = Math.Min(remaining, suffix.Length);
                    var beforeSuffix = remaining - suffixRemaining;
                    if (beforeSuffix < next.Length)
                    {
                        next[beforeSuffix..].CopyTo(suffix[(suffix.Length - suffixRemaining)..]);
                    }
                    remaining -= next.Length;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        Span<byte> recorded = stackalloc byte[SignatureSize];
        Span<byte> expected = stackalloc byte[SignatureSize];
        stream.ReadExactly(recorded);
        cancellationToken.ThrowIfCancellationRequested();
        FinishSignature(hash, version, payloadLength, expected);
        return CryptographicOperations.FixedTimeEquals(recorded, expected);
    }

    private static void FinishSignature(IncrementalHash hash, int version, int payloadLength, Span<byte> destination)
    {
        Span<byte> suffix = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(suffix, payloadLength);
        BinaryPrimitives.WriteInt32LittleEndian(suffix[4..], version);
        Magic.CopyTo(suffix[8..]);
        hash.AppendData(suffix);
        hash.GetHashAndReset(destination);
    }
}
