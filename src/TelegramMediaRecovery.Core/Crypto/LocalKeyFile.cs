using System.Security.Cryptography;
using TelegramMediaRecovery.Core.Containers;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>One verified TDF key file and the information needed to unlock its local key.</summary>
internal sealed class LocalKeyFile
{
    private const int KeyWrapOverhead = LocalBlobCipher.MsgKeySize + AesIge.BlockSize;
    private const int MaxTrailerLength = 64 * 1024;
    private const uint TrailerMagic = 0x4B443200;
    private const uint TrailerVersion = 2;
    private enum Layout { LegacyMap, AccountKey, AccountKeyWithTrailer }

    private readonly Layout _layout;
    private readonly byte[] _salt;
    private readonly byte[] _openWrap;
    private readonly PasscodeWrap? _passcodeWrap;

    private LocalKeyFile(Layout layout, byte[] salt, byte[] openWrap, PasscodeWrap? passcodeWrap)
    {
        _layout = layout;
        _salt = salt;
        _openWrap = openWrap;
        _passcodeWrap = passcodeWrap;
    }

    public bool HasCommittedPasscodeWrap => _passcodeWrap is not null;

    public static LocalKeyFile Read(string path, bool legacy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = TdfContainer.OpenRead(path);
        if (!TdfContainer.TryReadHeader(stream, out var version, out var payloadLength) || payloadLength > int.MaxValue)
        {
            throw new InvalidDataException($"Not a supported TDF$ container: {path}");
        }

        // Keep only the wrapped key fields and the length of the unused info/map array.
        const int PrefixLength = 3 * sizeof(uint) + PasscodeKeyDerivation.SaltSize + LocalKey.LegacyKeySize + KeyWrapOverhead;
        Span<byte> prefix = stackalloc byte[(int)Math.Min(payloadLength, PrefixLength)];
        stream.ReadExactly(prefix);
        var reader = new QtDataStreamReader(prefix);
        var salt = reader.ReadByteArray();
        var openWrap = reader.ReadByteArray();
        var metadataLength = reader.ReadUInt32();
        var metadataEnd = (long)reader.Position + (metadataLength == uint.MaxValue ? 0 : metadataLength);
        var trailerLength = legacy ? 0 : payloadLength - metadataEnd;
        // Hash the complete payload while retaining only the bounded trailer.
        if (salt.Length != PasscodeKeyDerivation.SaltSize || metadataEnd > payloadLength || trailerLength > MaxTrailerLength
            || !IsWrappedKey(openWrap) && (openWrap.Length != 0 || trailerLength == 0))
        {
            throw new InvalidDataException($"Invalid wrapped key fields: {path}");
        }

        var trailer = new byte[(int)trailerLength];
        if (!TdfContainer.VerifySignature(stream, version, (int)payloadLength, prefix, cancellationToken, trailer))
        {
            throw new InvalidDataException($"Bad MD5 signature: {path}");
        }
        var passcodeWrap = trailer.Length == 0 ? null : ReadPasscodeWrap(trailer);
        if (openWrap.Length == 0 && passcodeWrap is null)
        {
            throw new InvalidDataException($"No committed local key wrapper: {path}");
        }

        var layout = legacy ? Layout.LegacyMap : trailer.Length == 0 ? Layout.AccountKey : Layout.AccountKeyWithTrailer;
        return new LocalKeyFile(layout, salt, openWrap, passcodeWrap);
    }

    public LocalKey Unlock(string passcode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var usePasscodeWrap = _layout == Layout.AccountKeyWithTrailer && passcode.Length != 0;
        var passcodeWrap = usePasscodeWrap ? _passcodeWrap : null;
        var keyBlob = usePasscodeWrap ? passcodeWrap?.Ciphertext : _openWrap;
        if (keyBlob is null || keyBlob.Length == 0) { throw new LocalBlobCipher.WrongPasscodeException("No matching key wrapper."); }

        var passcodeKey = passcodeWrap?.DeriveKey(passcode)
            ?? (_layout == Layout.LegacyMap ? PasscodeKeyDerivation.DeriveLegacy(passcode, _salt)
                : PasscodeKeyDerivation.DeriveModern(passcode, _salt));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plaintextKey = LocalBlobCipher.Decrypt(keyBlob, passcodeKey);
            try { return new LocalKey(plaintextKey); }
            finally { CryptographicOperations.ZeroMemory(plaintextKey); }
        }
        finally { CryptographicOperations.ZeroMemory(passcodeKey); }
    }

    private static bool IsWrappedKey(byte[] key) =>
        key.Length is LocalKey.LegacyKeySize + KeyWrapOverhead or LocalKey.ShortKeySize + KeyWrapOverhead;

    private static PasscodeWrap? ReadPasscodeWrap(ReadOnlySpan<byte> trailer)
    {
        var outer = new QtDataStreamReader(trailer);
        var fields = new QtDataStreamReader(outer.ReadByteArraySpan());
        if (outer.Remaining != 0 || fields.ReadUInt32() != TrailerMagic || fields.ReadUInt32() != TrailerVersion)
        {
            throw new InvalidDataException("Unsupported local key trailer.");
        }
        var committed = fields.ReadUInt32();
        var count = fields.ReadUInt32();
        if (count > 2) { throw new InvalidDataException("Invalid local key wrapper count."); }
        PasscodeWrap? result = null;
        uint? previous = null;
        for (var index = 0; index < count; index++)
        {
            var kind = fields.ReadUInt32();
            var generation = fields.ReadUInt32();
            var wrap = new PasscodeWrap(kind, fields.ReadUInt32(), fields.ReadUInt32(), fields.ReadUInt32(),
                fields.ReadByteArray(), fields.ReadByteArray());
            if (generation == previous || wrap.Salt.Length < 8 || !IsWrappedKey(wrap.Ciphertext) || !wrap.HasSupportedParameters)
            {
                throw new InvalidDataException("Invalid local passcode wrapper or unsupported derivation cost.");
            }
            if (generation == committed) { result = wrap; }
            previous = generation;
        }
        if (fields.Remaining != 0) { throw new InvalidDataException("Invalid local key trailer length."); }
        return result;
    }
}
