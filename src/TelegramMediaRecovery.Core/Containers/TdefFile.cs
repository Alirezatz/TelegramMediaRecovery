using System.Security.Cryptography;
using TelegramMediaRecovery.Core.Crypto;

namespace TelegramMediaRecovery.Core.Containers;

/// <summary>
/// Raised when a TDEF file does not belong to the local key we hold, i.e. its
/// header SHA256 check failed.
/// </summary>
public sealed class WrongKeyException : Exception
{
    public WrongKeyException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Streaming reader for the encrypted TDEF container that holds every cache value
/// and every binlog of a <c>tdata</c> folder.
/// </summary>
/// <remarks>
/// Layout, from lib_storage <c>storage/storage_encrypted_file.cpp</c> &rarr;
/// <c>File::readHeader()</c>:
/// <code>
/// [0:4]     "TDEF"          (this is also the base::FileLock::kSkipBytes region)
/// [4:68]    salt, 64 bytes, stored in clear
/// [68:116]  encrypted header: uint8 format | 24 reserved bits | uint32 reserved
///                            | uint64 appVersion | 32-byte SHA256 checksum
///                            (48 bytes = 3 CTR blocks)
/// [116:..]  encrypted payload, CTR counter continuing from block 3
/// </code>
/// The header checksum is <c>SHA256(localKey || salt || format || reserved ||
/// appVersion)</c>. The reader checks the checksum and the format byte before reading the payload.
/// <para>
/// The payload length on disk is always rounded up to a 16-byte multiple; the
/// surplus bytes are random padding added by <c>File::writeWithPadding()</c>.
/// </para>
/// <para>Perform reads sequentially on each instance because they share a file cursor.</para>
/// </remarks>
public sealed class TdefFile : IDisposable
{
    private const int MagicSize = 4;
    private const int SaltSize = StorageEncryptionKey.SaltSize;
    private const int HeaderFieldsSize = 16;
    private const int HeaderRestSize = HeaderFieldsSize + SHA256.HashSizeInBytes;
    private const long PayloadOffset = MagicSize + SaltSize + HeaderRestSize;
    private const long HeaderBlocks = HeaderRestSize / AesCtrCipher.BlockSize;
    private const byte SupportedFormat = 0;
    private const int LockViolation = unchecked((int)0x80070021); // HRESULT_FROM_WIN32(ERROR_LOCK_VIOLATION)

    private readonly FileStream _stream;
    private readonly byte[] _ctrKey;
    private readonly byte[] _baseIv;
    private bool _disposed;

    private TdefFile(FileStream stream, byte[] ctrKey, byte[] baseIv, long payloadSize)
    {
        _stream = stream;
        _ctrKey = ctrKey;
        _baseIv = baseIv;
        PayloadSize = payloadSize;
    }

    /// <summary>Path of the opened file.</summary>
    public string Path => _stream.Name;

    /// <summary>
    /// True when reading the magic encountered a Windows byte-range lock.
    /// The reader still validated the encrypted header.
    /// </summary>
    public bool IsLocked { get; private init; }

    /// <summary>Length of the readable stored payload, including padding in its last complete block.</summary>
    public long PayloadSize { get; }

    internal int IncompleteTailBytes { get; private init; }

    /// <summary>An unindexed value can end anywhere in its final 16-byte storage block.</summary>
    internal static long MinimumUnpaddedLength(long physicalSize) =>
        physicalSize >= AesCtrCipher.BlockSize ? physicalSize - (AesCtrCipher.BlockSize - 1) : 0;

    internal DateTimeOffset LastWriteTime()
    {
        try { return File.GetLastWriteTimeUtc(_stream.SafeFileHandle); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }

    /// <summary>
    /// Opens a TDEF file and validates its header against <paramref name="key"/>.
    /// </summary>
    /// <exception cref="WrongKeyException">The local key does not open this file.</exception>
    public static TdefFile Open(string path, LocalKey key) => Open(OpenForReading(path), key, path);

    /// <summary>Index replay can use the intact blocks before an interrupted append.</summary>
    internal static TdefFile OpenIndex(string path, LocalKey key) =>
        OpenVerified(OpenForReading(path), key, path, allowIncompleteTail: true)!;

    /// <summary>Recognizes and validates a possible orphan through the same file handle.</summary>
    internal static TdefFile? OpenOrphan(string path, LocalKey key) =>
        OpenVerified(OpenForReading(path), key, path, ignoreNonContainer: true);

    private static FileStream OpenForReading(string path) =>
        new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.RandomAccess);

    internal static TdefFile Open(FileStream stream, LocalKey key, string path) =>
        OpenVerified(stream, key, path)!;

    private static TdefFile? OpenVerified(FileStream stream, LocalKey key, string path,
        bool allowIncompleteTail = false, bool ignoreNonContainer = false)
    {
        byte[]? ctrKey = null;
        byte[]? baseIv = null;
        try
        {
            var locked = false;
            var hasMagic = false;
            Span<byte> magic = stackalloc byte[MagicSize];
            try
            {
                hasMagic = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == magic.Length
                    && magic.SequenceEqual("TDEF"u8);
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && error.HResult == LockViolation)
            {
                // The four magic bytes are locked by a live client; the rest is
                // readable, so carry on without the check.
                locked = true;
            }
            if (!locked && !hasMagic)
            {
                if (!ignoreNonContainer) { throw new InvalidDataException($"Missing TDEF magic: {path}"); }
                stream.Dispose();
                return null;
            }

            Span<byte> salt = stackalloc byte[SaltSize];
            stream.Seek(MagicSize, SeekOrigin.Begin);
            stream.ReadExactly(salt);

            Span<byte> header = stackalloc byte[HeaderRestSize];
            stream.ReadExactly(header);

            var crypto = new StorageEncryptionKey(key);
            ctrKey = crypto.DeriveCtrKey(salt);
            baseIv = crypto.DeriveCtrIv(salt);
            using (var cipher = new AesCtrCipher(ctrKey, baseIv)) { cipher.Transform(header); }

            if (!VerifyHeaderChecksum(key.Span, salt, header))
            {
                throw new WrongKeyException(
                    $"TDEF header checksum mismatch: {path} was not written with this local key.");
            }
            if (header[0] != SupportedFormat)
            {
                throw new InvalidDataException($"Unsupported TDEF format {header[0]}: {path}");
            }

            var payloadSize = stream.Length - PayloadOffset;
            var incompleteTail = (int)(payloadSize % AesCtrCipher.BlockSize);
            if (payloadSize < 0 || (!allowIncompleteTail && incompleteTail != 0))
            {
                throw new InvalidDataException(
                    $"TDEF payload of {path} is {payloadSize} bytes, which is not block aligned.");
            }

            return new TdefFile(stream, ctrKey, baseIv, payloadSize - incompleteTail)
            {
                IsLocked = locked,
                IncompleteTailBytes = incompleteTail,
            };
        }
        catch
        {
            CryptographicOperations.ZeroMemory(ctrKey.AsSpan());
            CryptographicOperations.ZeroMemory(baseIv.AsSpan());
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads the stored payload into memory, including padding.</summary>
    public byte[] ReadAll() => ReadAll(CancellationToken.None);

    /// <summary>Reads the stored payload with cancellation between bounded batches.</summary>
    public byte[] ReadAll(CancellationToken cancellationToken) => ReadAllocated(0, PayloadSize, cancellationToken);

    /// <summary>
    /// Reads up to <paramref name="length"/> stored payload bytes starting at
    /// <paramref name="offset"/>, stopping at the end of the readable payload.
    /// </summary>
    public byte[] Read(long offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        var start = Math.Min(offset, PayloadSize);
        return ReadAllocated(start, Math.Min(length, PayloadSize - start), CancellationToken.None);
    }

    /// <summary>Fills the destination from the given byte offset. The entire range must fit in the stored payload.</summary>
    public void Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || offset > PayloadSize - destination.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset),
                $"Range {offset}+{destination.Length} exceeds the {PayloadSize}-byte payload.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (destination.IsEmpty) { return; }

        const int BlockSize = AesCtrCipher.BlockSize;
        var prefix = (int)(offset % BlockSize);
        var firstLength = prefix == 0 ? 0 : Math.Min(destination.Length, BlockSize - prefix);
        Span<byte> firstBlock = stackalloc byte[prefix + firstLength];
        var remaining = destination[firstLength..];
        var blockIndex = HeaderBlocks + offset / BlockSize;
        try
        {
            _stream.Seek(PayloadOffset + offset - prefix, SeekOrigin.Begin);
            ReadCiphertext(firstBlock, cancellationToken);
            ReadCiphertext(remaining, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            using var cipher = new AesCtrCipher(_ctrKey, _baseIv);
            if (!firstBlock.IsEmpty)
            {
                cipher.Transform(firstBlock, blockIndex, cancellationToken);
                firstBlock[prefix..].CopyTo(destination);
                blockIndex++;
            }
            cipher.Transform(remaining, blockIndex, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally { CryptographicOperations.ZeroMemory(firstBlock); }
    }

    /// <summary>Fills the array from the given byte offset. The entire range must fit in the stored payload.</summary>
    public void Read(long offset, byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Read(offset, destination.AsSpan());
    }

    private byte[] ReadAllocated(long offset, long length, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (length > Array.MaxLength)
        {
            throw new InvalidDataException($"Requested TDEF range is too large for one array: {Path}");
        }
        byte[] result = length == 0 ? [] : new byte[(int)length];
        Read(offset, result.AsSpan(), cancellationToken);
        return result;
    }

    private void ReadCiphertext(Span<byte> destination, CancellationToken cancellationToken)
    {
        const int BatchSize = 256 * 1024;
        while (!destination.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(destination.Length, BatchSize);
            _stream.ReadExactly(destination[..count]);
            destination = destination[count..];
        }
    }

    private static bool VerifyHeaderChecksum(ReadOnlySpan<byte> key, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> header)
    {
        Span<byte> buffer = stackalloc byte[LocalKey.LegacyKeySize + SaltSize + HeaderFieldsSize];
        var input = buffer[..(key.Length + salt.Length + HeaderFieldsSize)];
        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            key.CopyTo(input);
            salt.CopyTo(input[key.Length..]);
            header[..HeaderFieldsSize].CopyTo(input[(key.Length + salt.Length)..]);
            SHA256.HashData(input, expected);
            return CryptographicOperations.FixedTimeEquals(header[HeaderFieldsSize..], expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(expected);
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
        CryptographicOperations.ZeroMemory(_ctrKey);
        CryptographicOperations.ZeroMemory(_baseIv);
        _stream.Dispose();
    }
}
