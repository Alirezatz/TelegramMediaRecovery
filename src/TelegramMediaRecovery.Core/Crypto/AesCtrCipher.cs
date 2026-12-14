using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// AES-256 counter mode (CTR) built on the raw AES block primitive.
/// </summary>
/// <remarks>
/// <para>
/// .NET exposes no CTR mode: <see cref="CipherMode"/> only has CBC, ECB, OFB, CFB
/// and CTS. CTR is nonetheless exactly what lib_storage uses for every TDEF
/// payload, via OpenSSL's <c>CRYPTO_ctr128_encrypt</c>
/// (<c>storage/storage_encryption.cpp</c> &rarr; <c>CtrState::process()</c>).
/// </para>
/// <para>
/// The trick that keeps this fast is that an ECB transform <em>ignores the IV
/// entirely</em>, which turns it into a raw AES block function. Encrypting an
/// incrementing 128-bit big-endian counter block therefore produces the keystream,
/// exactly like CTR mode requires &mdash; and byte 15 is the least significant
/// byte, which is the same wrap-around behaviour as OpenSSL.
/// </para>
/// </remarks>
public sealed class AesCtrCipher : IDisposable
{
    /// <summary>AES block size, and the counter granularity.</summary>
    public const int BlockSize = 16;

    private readonly ICryptoTransform _block;
    private readonly Aes _aes;
    private readonly byte[] _initialIv = new byte[BlockSize];
    private readonly byte[] _counter = new byte[BlockSize];
    private readonly byte[] _keystream = new byte[BlockSize];
    private long _defaultBlockIndex;
    private bool _disposed;

    /// <summary>Creates a CTR cipher whose counter starts at <paramref name="iv"/>.</summary>
    public AesCtrCipher(byte[] key, ReadOnlySpan<byte> iv)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (iv.Length != BlockSize)
        {
            throw new ArgumentException($"The CTR counter block must be {BlockSize} bytes.", nameof(iv));
        }

        _aes = Aes.Create();
        try
        {
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _aes.SetKey(key);
            // Encrypt the counters in both directions to produce the same keystream.
            _block = _aes.CreateEncryptor();
        }
        catch
        {
            _aes.Dispose();
            throw;
        }
        iv.CopyTo(_initialIv);
    }

    /// <summary>
    /// Applies the keystream in place. An omitted offset uses the starting block set by
    /// <see cref="SetCounter"/>, or block zero when no starting block was set.
    /// </summary>
    public void Transform(Span<byte> buffer, long? firstBlockIndex = null, CancellationToken cancellationToken = default) =>
        Transform(buffer, firstBlockIndex ?? _defaultBlockIndex, cancellationToken);

    /// <summary>
    /// Applies the keystream to <paramref name="buffer"/> in place, starting at
    /// block <paramref name="firstBlockIndex"/>.
    /// </summary>
    public void Transform(Span<byte> buffer, long firstBlockIndex, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
        {
            return;
        }

        WriteCounter(_initialIv, firstBlockIndex, _counter);
        if (buffer.Length < 256)
        {
            for (var offset = 0; offset < buffer.Length; offset += BlockSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _block.TransformBlock(_counter, 0, BlockSize, _keystream, 0);
                IncrementCounter(_counter);
                Xor(buffer.Slice(offset, Math.Min(BlockSize, buffer.Length - offset)), _keystream);
            }
            return;
        }
        const int BatchSize = 64 * 1024;
        var counters = ArrayPool<byte>.Shared.Rent(BatchSize);
        var keystream = ArrayPool<byte>.Shared.Rent(BatchSize);
        try
        {
            for (var offset = 0; offset < buffer.Length; offset += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = Math.Min(BatchSize, buffer.Length - offset);
                var padded = (chunk + BlockSize - 1) & ~(BlockSize - 1);
                for (var index = 0; index < padded; index += BlockSize)
                {
                    _counter.CopyTo(counters, index);
                    IncrementCounter(_counter);
                }
                _block.TransformBlock(counters, 0, padded, keystream, 0);
                Xor(buffer.Slice(offset, chunk), keystream);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(counters, clearArray: true);
            ArrayPool<byte>.Shared.Return(keystream, clearArray: true);
        }
    }

    private static void Xor(Span<byte> destination, ReadOnlySpan<byte> keystream)
    {
        var index = 0;
        for (; index <= destination.Length - Vector<byte>.Count; index += Vector<byte>.Count)
        {
            (new Vector<byte>(destination[index..]) ^ new Vector<byte>(keystream[index..])).CopyTo(destination[index..]);
        }
        for (; index < destination.Length; index++) { destination[index] ^= keystream[index]; }
    }

    /// <summary>
    /// Sets the starting block used when a later transform omits its block offset.
    /// Each call still starts relative to the original IV.
    /// </summary>
    public void SetCounter(long firstBlockIndex) => _defaultBlockIndex = firstBlockIndex;

    /// <summary>
    /// Returns a new counter after a big-endian 128-bit addition, matching
    /// <c>CtrState::incrementedIv()</c>.
    /// </summary>
    public static byte[] AddBlockIndex(byte[] counter, long blockIndex)
    {
        ArgumentNullException.ThrowIfNull(counter);
        if (counter.Length != BlockSize)
        {
            throw new ArgumentException($"The CTR counter block must be {BlockSize} bytes.", nameof(counter));
        }

        var result = new byte[BlockSize];
        WriteCounter(counter, blockIndex, result);
        return result;
    }

    internal static void WriteCounter(ReadOnlySpan<byte> initial, long blockIndex, Span<byte> destination)
    {
        var value = BinaryPrimitives.ReadUInt128BigEndian(initial);
        BinaryPrimitives.WriteUInt128BigEndian(destination, unchecked(value + (UInt128)blockIndex));
    }

    /// <summary>One-shot helper: decrypts (or encrypts) a block-aligned buffer.</summary>
    public static void Transform(byte[] key, ReadOnlySpan<byte> iv, byte[] buffer, long firstBlockIndex = 0)
    {
        using var cipher = new AesCtrCipher(key, iv);
        cipher.Transform(buffer, firstBlockIndex);
    }

    private static void IncrementCounter(Span<byte> counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
            {
                break;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_initialIv);
        CryptographicOperations.ZeroMemory(_counter);
        CryptographicOperations.ZeroMemory(_keystream);
        _block.Dispose();
        _aes.Dispose();
    }
}
