using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>The passcode wrapper parameters recorded by Telegram Desktop in a version-2 key trailer.</summary>
internal sealed record PasscodeWrap(uint Kind, uint Memory, uint Time, uint Parallel, byte[] Salt, byte[] Ciphertext)
{
    private const uint Argon2id = 1;
    private const uint Scrypt = 2;

    // Telegram bounds Argon2 by its memory, iterations and lanes, and scrypt by its working memory.
    private const ulong ScryptMemoryBlocks = 192 * 1024 * 1024 / 128;
    private const ulong ScryptWorkBlocks = ScryptMemoryBlocks * 16;

    public bool HasSupportedParameters => Kind switch
    {
        Argon2id => Parallel is >= 1 and <= 16 && Time is >= 1 and <= 64
            && Memory <= 262_144 && Memory >= 8 * Parallel,
        // For scrypt the same fields hold N, r and p. Bound total work as p can grow independently of N.
        Scrypt => Memory is > 1 and <= int.MaxValue && (Memory & (Memory - 1)) == 0 && Time > 0 && Parallel > 0
            && (Time > 1 || Memory < 65_536)
            && Time <= ScryptMemoryBlocks / ((ulong)Memory + Parallel + 2)
            && (ulong)Memory * Time <= ScryptWorkBlocks / Parallel,
        _ => false,
    };

    public byte[] DeriveKey(string passcode)
    {
        var password = Encoding.UTF8.GetBytes(passcode);
        try
        {
            if (Kind == Scrypt)
            {
                return SCrypt.Generate(password, Salt, (int)Memory, (int)Time, (int)Parallel, LocalKey.LegacyKeySize);
            }

            var generator = new Argon2BytesGenerator();
            generator.Init(new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithMemoryAsKB((int)Memory)
                .WithIterations((int)Time)
                .WithParallelism((int)Parallel)
                .WithSalt(Salt)
                .Build());
            var key = new byte[LocalKey.LegacyKeySize];
            generator.GenerateBytes(password, key);
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }
}
