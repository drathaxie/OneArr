using System.Security.Cryptography;
using System.Text;

namespace OneArr.Infrastructure.Security;

/// <summary>
/// Passphrase encryption for a full backup archive (the mode that includes secrets).
/// The whole zip is encrypted as one blob: PBKDF2-HMAC-SHA256 (600,000 iterations,
/// the OWASP recommendation) derives an AES-256-GCM key from the passphrase and a
/// random salt, so a stolen archive reveals neither the database nor the manifest,
/// and a wrong passphrase or a tampered byte fails the GCM tag check instead of
/// producing a partial restore. Layout: magic | salt(16) | nonce(12) | tag(16) | ciphertext.
/// The passphrase itself is never stored anywhere; without it the archive is unrecoverable.
/// </summary>
public static class BackupArchiveCrypto
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ONEARRBK1");
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int Iterations = 600_000;
    public const int MinimumPassphraseLength = 12;

    public static bool IsEncryptedArchive(ReadOnlySpan<byte> header) =>
        header.Length >= Magic.Length && header[..Magic.Length].SequenceEqual(Magic);

    public static byte[] Encrypt(byte[] plainZip, string passphrase)
    {
        if (passphrase.Length < MinimumPassphraseLength)
            throw new ArgumentException($"Backup passphrase must be at least {MinimumPassphraseLength} characters");
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var ciphertext = new byte[plainZip.Length];
            var tag = new byte[TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Encrypt(nonce, plainZip, ciphertext, tag, Magic);
            return Magic.Concat(salt).Concat(nonce).Concat(tag).Concat(ciphertext).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Throws ArgumentException on a wrong passphrase or a damaged archive; never returns partial data.</summary>
    public static byte[] Decrypt(byte[] archive, string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("This backup is passphrase-encrypted. Enter its passphrase to restore it.");
        if (!IsEncryptedArchive(archive) || archive.Length < Magic.Length + SaltBytes + NonceBytes + TagBytes)
            throw new ArgumentException("This file is not a valid encrypted OneArr backup");
        var offset = Magic.Length;
        var salt = archive.AsSpan(offset, SaltBytes).ToArray(); offset += SaltBytes;
        var nonce = archive.AsSpan(offset, NonceBytes).ToArray(); offset += NonceBytes;
        var tag = archive.AsSpan(offset, TagBytes).ToArray(); offset += TagBytes;
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var plain = new byte[archive.Length - offset];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Decrypt(nonce, archive.AsSpan(offset), tag, plain, Magic);
            return plain;
        }
        catch (CryptographicException)
        {
            throw new ArgumentException("The passphrase is wrong, or the backup file is damaged. Nothing was changed.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
