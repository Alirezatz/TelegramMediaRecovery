using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// Unwraps one <c>[msgKey][AES-256-IGE ciphertext]</c> blob into its plaintext
/// payload.
/// </summary>
/// <remarks>
/// Reference: lib_storage <c>storage/details/storage_file_utilities.cpp</c> &rarr;
/// <c>DecryptLocal()</c>:
/// <list type="number">
///   <item><description>split off the 16-byte <c>msgKey</c>;</description></item>
///   <item><description>
///     derive AES key/IV with <c>MTP::AuthKey::prepareAES_oldmtp()</c>
///     (<see cref="MtpAesKey.Derive"/>);
///   </description></item>
///   <item><description>AES-256-IGE decrypt the remainder;</description></item>
///   <item><description>verify <c>SHA1(plaintext)[0..16] == msgKey</c>;</description></item>
///   <item><description>
///     the plaintext starts with a little-endian <c>uint32</c> total length
///     followed by the payload; the tail is random padding to 16 bytes.
///   </description></item>
/// </list>
/// </remarks>
public static class LocalBlobCipher
{
    /// <summary>Length of the SHA1-based message key prefix.</summary>
    public const int MsgKeySize = MtpAesKey.MessageKeySize;

    /// <summary>
    /// Raised when the wrapping key cannot verify the encrypted blob.
    /// </summary>
    public sealed class WrongPasscodeException : Exception
    {
        public WrongPasscodeException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Decrypts a blob and returns the payload without the length prefix.</summary>
    /// <exception cref="WrongPasscodeException">The passcode does not match.</exception>
    public static byte[] Decrypt(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> localKeyBytes)
    {
        if (blob.Length <= MsgKeySize || (blob.Length - MsgKeySize) % AesIge.BlockSize != 0)
        {
            throw new ArgumentException(
                $"An encrypted blob must be 16 + n*16 bytes, got {blob.Length}.",
                nameof(blob));
        }

        var msgKey = blob[..MsgKeySize];
        var plain = Transform(blob[MsgKeySize..], msgKey, localKeyBytes, decrypt: true);
        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        try
        {
            SHA1.HashData(plain, digest);
            if (!CryptographicOperations.FixedTimeEquals(digest[..MsgKeySize], msgKey))
            {
                throw new WrongPasscodeException(
                    "SHA1 message-key mismatch: wrong passcode, or the blob is corrupt.");
            }

            var declared = BinaryPrimitives.ReadUInt32LittleEndian(plain);
            var padding = plain.Length - declared;
            if (declared < sizeof(uint) || declared > plain.Length || padding >= AesIge.BlockSize)
            {
                throw new CryptographicException(
                    $"Decrypted blob has an implausible length field ({declared} of {plain.Length} bytes).");
            }
            return plain[sizeof(uint)..(int)declared];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    /// <summary>
    /// Produces a blob in the exact layout <c>DecryptLocal()</c> expects. Used by
    /// the tests and by the round-trip self check; the tool itself never writes.
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> localKeyBytes)
    {
        const int BlockMask = AesIge.BlockSize - 1;
        var declared = checked(payload.Length + sizeof(uint));
        var padded = checked(declared + BlockMask) & ~BlockMask;
        var plain = new byte[padded];
        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(plain, (uint)declared);
            payload.CopyTo(plain.AsSpan(sizeof(uint)));
            RandomNumberGenerator.Fill(plain.AsSpan(declared));

            SHA1.HashData(plain, digest);
            var msgKey = digest[..MsgKeySize];
            var ciphertext = Transform(plain, msgKey, localKeyBytes, decrypt: false);
            return [.. msgKey, .. ciphertext];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static byte[] Transform(ReadOnlySpan<byte> input, ReadOnlySpan<byte> msgKey, ReadOnlySpan<byte> localKey, bool decrypt)
    {
        var (key, iv) = MtpAesKey.Derive(msgKey, localKey);
        try { return decrypt ? AesIge.Decrypt(input, key, iv) : AesIge.Encrypt(input, key, iv); }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(iv);
        }
    }
}
