using System.Security.Cryptography;
using System.Text;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// Turns a user passcode into the 256-byte "passcode key" that wraps the local key.
/// </summary>
/// <remarks>
/// The PBKDF2-based wrappers use two derivations:
/// <list type="bullet">
///   <item><description>
///     <b>Account key</b> &mdash; <c>CreateLocalKey()</c>, used by the original
///     account key layout and the open wrapper in extended key files:
///     <c>PBKDF2-HMAC-SHA512( password = SHA512(salt | passcode | salt),
///     salt = salt, iterations = 100000 or 1 when there is no passcode,
///     dkLen = 256 )</c>.
///   </description></item>
///   <item><description>
///     <b>Legacy</b> &mdash; <c>CreateLegacyLocalKey()</c>, used by the
///     pre-multi-account <c>tdata/&lt;md5-dir&gt;/maps</c> layout:
///     plain <c>PBKDF2-HMAC-SHA1(passcode, salt, 4000 or 4 iterations, dkLen = 256)</c>.
///   </description></item>
/// </list>
/// Reference: lib_storage <c>storage/details/storage_file_utilities.cpp</c>,
/// constants <c>LocalEncryptSaltSize = 32</c>, <c>kStrongIterationsCount = 100000</c>,
/// <c>LocalEncryptIterCount = 4000</c>, <c>LocalEncryptNoPwdIterCount = 4</c>.
/// </remarks>
public static class PasscodeKeyDerivation
{
    /// <summary>Length of the per-install salt.</summary>
    public const int SaltSize = 32;

    /// <summary>Iteration count used by the modern derivation.</summary>
    public const int StrongIterations = 100_000;

    /// <summary>Iteration count used by the legacy derivation when a passcode is set.</summary>
    public const int LegacyIterations = 4_000;

    /// <summary>Iteration count used by the legacy derivation when no passcode is set.</summary>
    public const int LegacyNoPasswordIterations = 4;

    /// <summary>Derives the modern passcode key.</summary>
    public static byte[] DeriveModern(string passcode, ReadOnlySpan<byte> salt)
    {
        ValidateSalt(salt);

        var password = Encoding.UTF8.GetBytes(passcode ?? string.Empty);
        Span<byte> inner = stackalloc byte[SHA512.HashSizeInBytes];
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            hash.AppendData(salt);
            hash.AppendData(password);
            hash.AppendData(salt);
            hash.GetHashAndReset(inner);
            var iterations = password.Length == 0 ? 1 : StrongIterations;
            return Rfc2898DeriveBytes.Pbkdf2(inner, salt, iterations, HashAlgorithmName.SHA512, LocalKey.LegacyKeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inner);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    /// <summary>Derives the legacy (pre-multi-account) passcode key.</summary>
    public static byte[] DeriveLegacy(string passcode, ReadOnlySpan<byte> salt)
    {
        ValidateSalt(salt);

        var password = Encoding.UTF8.GetBytes(passcode ?? string.Empty);
        try
        {
            var iterations = password.Length == 0 ? LegacyNoPasswordIterations : LegacyIterations;
            return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA1, LocalKey.LegacyKeySize);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static void ValidateSalt(ReadOnlySpan<byte> salt)
    {
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"Passcode salt must be {SaltSize} bytes, got {salt.Length}.", nameof(salt));
        }
    }
}
