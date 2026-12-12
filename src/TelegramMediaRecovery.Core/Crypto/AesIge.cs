using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// AES-256 in Infinite Garble Extension (IGE) mode, built on raw ECB blocks.
/// </summary>
/// <remarks>
/// IGE exists in exactly one step of the pipeline: unwrapping the local key out of
/// <c>key_datas</c> / <c>map</c>. .NET has no IGE mode, so it is implemented here
/// the way OpenSSL's <c>AES_ige_encrypt</c> does it, with a 32-byte IV holding two
/// registers (<c>iv0</c> = mirrored previous block, <c>iv1</c> = chained previous
/// block):
/// <code>
/// decrypt: out[i] = D( in[i] ^ iv1 ) ^ iv0 ;  iv0 = in[i]  ; iv1 = out[i]
/// encrypt: out[i] = E( in[i] ^ iv0 ) ^ iv1 ;  iv0 = out[i] ; iv1 = in[i]
/// </code>
/// Reference: lib_storage <c>storage/details/storage_file_utilities.cpp</c> &rarr;
/// <c>DecryptLocal()</c>, which calls <c>MTP::aesIgeDecryptRaw()</c>
/// (<c>Telegram/SourceFiles/mtproto/mtproto_auth_key.cpp</c>). Only tiny blobs go
/// through here, so the per-block <c>TransformBlock</c> overhead does not matter.
/// </remarks>
public static class AesIge
{
    internal const int KeySize = 32;

    /// <summary>IGE needs two 16-byte registers, i.e. a 32-byte IV.</summary>
    public const int IvSize = 32;

    /// <summary>AES block size.</summary>
    public const int BlockSize = 16;

    /// <summary>Decrypts a payload whose length is a multiple of 16.</summary>
    public static byte[] Decrypt(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv) =>
        Process(ciphertext, key, iv, decrypt: true);

    /// <summary>Encrypts a payload whose length is a multiple of 16.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv) =>
        Process(plaintext, key, iv, decrypt: false);

    private static byte[] Process(
        ReadOnlySpan<byte> input,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> iv,
        bool decrypt)
    {
        if (iv.Length != IvSize)
        {
            throw new ArgumentException($"IGE needs a {IvSize}-byte IV, got {iv.Length}.", nameof(iv));
        }

        if (input.Length % BlockSize != 0)
        {
            throw new ArgumentException(
                $"IGE operates on whole blocks; length {input.Length} is not a multiple of {BlockSize}.",
                nameof(input));
        }

        if (key.Length != KeySize)
        {
            throw new ArgumentException($"AES-256-IGE needs a {KeySize}-byte key, got {key.Length}.", nameof(key));
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.SetKey(key);
        using var block = decrypt ? aes.CreateDecryptor() : aes.CreateEncryptor();

        var chained = new byte[BlockSize];
        var transformed = new byte[BlockSize];
        var output = new byte[input.Length];
        Span<byte> registers = stackalloc byte[IvSize];
        iv.CopyTo(registers);
        // The IV stores the previous ciphertext first and the previous plaintext second.
        var previousInput = decrypt ? registers[..BlockSize] : registers[BlockSize..];
        var previousOutput = decrypt ? registers[BlockSize..] : registers[..BlockSize];
        try
        {
            for (var offset = 0; offset < input.Length; offset += BlockSize)
            {
                var current = input.Slice(offset, BlockSize);
                var destination = output.AsSpan(offset, BlockSize);
                Xor(current, previousOutput, chained);
                block.TransformBlock(chained, 0, BlockSize, transformed, 0);
                Xor(transformed, previousInput, destination);
                current.CopyTo(previousInput);
                destination.CopyTo(previousOutput);
            }
            return output;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(output);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(registers);
            CryptographicOperations.ZeroMemory(chained);
            CryptographicOperations.ZeroMemory(transformed);
        }
    }

    private static void Xor(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> destination)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = (byte)(left[i] ^ right[i]);
        }
    }
}
