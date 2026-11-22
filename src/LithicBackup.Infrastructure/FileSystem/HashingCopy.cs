using System.Security.Cryptography;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>Copying a stream while hashing what is copied.</summary>
public static class HashingCopy
{
    /// <summary>
    /// Copy <paramref name="source"/> to <paramref name="destination"/> from where
    /// each stands, and return the lowercase-hex SHA-256 of the bytes copied and
    /// their number: what the destination now holds.
    /// </summary>
    public static async Task<(string Hash, long Size)> CopyAsync(
        Stream source, Stream destination, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            size += read;
        }
        return (Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), size);
    }
}
