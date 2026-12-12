using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// Legacy MTProto key schedule used to unwrap the local key: four SHA1 digests
/// whose slices form the AES-256-IGE key and IV for a given <c>msgKey</c>.
/// </summary>
/// <remarks>
/// Reference: <c>Telegram/SourceFiles/mtproto/mtproto_auth_key.cpp</c> &rarr;
/// <c>MTP::AuthKey::prepareAES_oldmtp(key, msgKey, send = false)</c>:
/// <code>
/// sha1_a = SHA1( msgKey  | K[  8: 40] )
/// sha1_b = SHA1( K[40: 56] | msgKey | K[ 56: 72] )
/// sha1_c = SHA1( K[ 72:104] | msgKey )
/// sha1_d = SHA1( msgKey | K[104:136] )
/// aesKey = sha1_a[0:8] || sha1_b[8:20] || sha1_c[4:16]
/// aesIv  = sha1_a[8:20] || sha1_b[0:8] || sha1_c[16:20] || sha1_d[0:8]
/// </code>
/// </remarks>
public static class MtpAesKey
{
    internal const int MessageKeySize = 16;

    /// <summary>Minimum key length required by the schedule.</summary>
    public const int RequiredKeySize = 136;

    /// <summary>Derives the AES-256 key and the 32-byte IGE IV for one blob.</summary>
    public static (byte[] Key, byte[] Iv) Derive(ReadOnlySpan<byte> msgKey, ReadOnlySpan<byte> localKey)
    {
        if (msgKey.Length != MessageKeySize)
        {
            throw new ArgumentException($"The message key must be {MessageKeySize} bytes.", nameof(msgKey));
        }

        if (localKey.Length < RequiredKeySize)
        {
            throw new ArgumentException(
                $"prepareAES_oldmtp needs at least {RequiredKeySize} key bytes, got {localKey.Length}.",
                nameof(localKey));
        }

        const int HashSize = SHA1.HashSizeInBytes;
        Span<byte> input = stackalloc byte[MessageKeySize + 32];
        Span<byte> digests = stackalloc byte[4 * HashSize];
        var a = digests[..HashSize];
        var b = digests.Slice(HashSize, HashSize);
        var c = digests.Slice(2 * HashSize, HashSize);
        var d = digests[(3 * HashSize)..];
        try
        {
            msgKey.CopyTo(input);
            localKey.Slice(8, 32).CopyTo(input[16..]);
            SHA1.HashData(input, a);

            localKey.Slice(40, 16).CopyTo(input);
            msgKey.CopyTo(input[16..]);
            localKey.Slice(56, 16).CopyTo(input[32..]);
            SHA1.HashData(input, b);

            localKey.Slice(72, 32).CopyTo(input);
            msgKey.CopyTo(input[32..]);
            SHA1.HashData(input, c);

            msgKey.CopyTo(input);
            localKey.Slice(104, 32).CopyTo(input[16..]);
            SHA1.HashData(input, d);

            var key = new byte[AesIge.KeySize];
            var iv = new byte[AesIge.IvSize];
            a[..8].CopyTo(key);
            b[8..].CopyTo(key.AsSpan(8));
            c[4..16].CopyTo(key.AsSpan(20));
            a[8..].CopyTo(iv);
            b[..8].CopyTo(iv.AsSpan(12));
            c[16..].CopyTo(iv.AsSpan(20));
            d[..8].CopyTo(iv.AsSpan(24));
            return (key, iv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(digests);
        }
    }
}
