using System.Security.Cryptography;

namespace OneArr.Infrastructure.Files;

/// <summary>
/// Bounded sampled hash for exact-duplicate detection: SHA-256 over the file size plus three
/// fixed-size samples (head, middle, tail). Reads at most <see cref="SampleBytes"/> x 3 bytes
/// however large the file is, so hashing a 40 GB remux costs the same as hashing a trailer.
/// Two files with the same size and the same sampled hash are treated as exact duplicates;
/// a full-content hash is deliberately not computed. The size is hashed in so a truncated
/// copy can never collide with the original.
/// </summary>
public static class SampledHash
{
    public const int SampleBytes = 64 * 1024;

    /// <summary>Computes the sampled hash, or null when the file cannot be read (missing, locked
    /// against shared reads, shrank mid-read). Callers treat null as "not proven exact", never
    /// as a match.</summary>
    public static string? Compute(string path)
    {
        try
        {
            // Shared read: a seeding client holding the file open is never blocked.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, SampleBytes, FileOptions.RandomAccess);
            var length = stream.Length;
            using var sha = SHA256.Create();
            var sizeBytes = BitConverter.GetBytes(length);
            sha.TransformBlock(sizeBytes, 0, sizeBytes.Length, null, 0);
            var buffer = new byte[SampleBytes];
            foreach (var offset in SampleOffsets(length))
            {
                stream.Position = offset;
                var wanted = (int)Math.Min(SampleBytes, length - offset);
                var read = 0;
                while (read < wanted)
                {
                    var n = stream.Read(buffer, read, wanted - read);
                    if (n == 0) return null; // shrank under us: not a trustworthy hash
                    read += n;
                }
                sha.TransformBlock(buffer, 0, wanted, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Head, middle and tail sample offsets. Small files sample once from the start;
    /// overlapping samples are harmless because both sides compute them identically.</summary>
    public static IReadOnlyList<long> SampleOffsets(long length)
    {
        if (length <= SampleBytes) return [0];
        var middle = Math.Max(0, length / 2 - SampleBytes / 2);
        var tail = length - SampleBytes;
        return [0, middle, tail];
    }
}
