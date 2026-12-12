using System.Buffers;
using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core;

/// <summary>SHA-256 of the exact output bytes, including any zero-filled gaps.</summary>
internal static class ContentDigest
{
    public static string Compute(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Compute(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = stream.Read(buffer);
                token.ThrowIfCancellationRequested();
                if (read == 0) { return Convert.ToHexStringLower(hash.GetHashAndReset()); }
                hash.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
