using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// How a restore puts a file at its name, the catalog's restore and the
/// catalog-free one alike: written beside it first, checked, and only then put
/// there, so a failed or damaged copy never replaces what is at the
/// destination, which may be the user's own file.
/// </summary>
/// <summary>
/// Writing a restored file to its destination failed (full, gone, refused): the
/// destination's doing, not the copy's, so no other copy would fare better.
/// </summary>
internal sealed class RestoreDestinationException(string message, Exception inner) : IOException(message, inner);

internal static class RestoredFiles
{
    /// <summary>The suffix of a restore's temporary file, beside its file's name.</summary>
    private const string PartSuffix = ".lithic-part";

    /// <summary>The suffix of a copy that failed its check, kept beside its file's name.</summary>
    private const string DamagedSuffix = ".lithic-damaged";

    /// <summary>
    /// Write a file's content with <paramref name="write"/> to a temporary file
    /// beside <paramref name="destPath"/> (it is given its path, and returns the
    /// hash of what it wrote), check it against <paramref name="hash"/>, and only
    /// then put it at <paramref name="destPath"/>, last written at
    /// <paramref name="lastWriteUtc"/> (see <see cref="MoveIntoPlaceIfRightAsync"/>).
    /// A temporary file a killed restore left is written over.
    /// </summary>
    public static async Task RestoreVerifiedAsync(
        string destPath, string hash, DateTime? lastWriteUtc, Func<string, Task<string>> write, CancellationToken ct)
    {
        string temp = TemporaryPath(destPath);
        try
        {
            try
            {
                DeleteTemporary(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new RestoreDestinationException(ex.Message, ex);
            }
            string written = await write(temp);
            await MoveIntoPlaceIfRightAsync(temp, destPath, hash, written, lastWriteUtc, ct);
        }
        finally
        {
            DeleteTemporary(temp);
        }
    }

    /// <summary>
    /// Put the restored copy at <paramref name="temp"/> at
    /// <paramref name="destPath"/> if its content is <paramref name="hash"/> (the
    /// recorded hash; empty for none, which is not checked):
    /// <paramref name="writtenHash"/>, the hash taken as it was written, or, if
    /// null, read back. It is dated <paramref name="lastWriteUtc"/>, its source's
    /// last write (when known): a file restored where it was is then the file
    /// backed up, not one changed since, to the next backup. A file already there
    /// is replaced in place (<see cref="File.Replace(string, string, string?, bool)"/>),
    /// keeping its creation time, its security and its other streams; read-only
    /// (as files earlier builds restored off a disc are), it is made writable
    /// first. A copy that is not the content backed up (a disc gone bad, a file of
    /// another disc's) throws, and never replaces the file at the destination;
    /// what was read is kept beside it as name.lithic-damaged, for what can be
    /// saved of it, a name the restore's own: restoring the file removes it.
    /// </summary>
    public static async Task MoveIntoPlaceIfRightAsync(
        string temp, string destPath, string hash, string? writtenHash, DateTime? lastWriteUtc, CancellationToken ct)
    {
        if (hash.Length > 0
            && !string.Equals(writtenHash ?? await HashFileAsync(temp, ct), hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("its copy is not the content backed up (its hash differs)"
                + KeepDamaged(temp, destPath) + "; the file at the destination is left as it was.");
        }
        try
        {
            if (lastWriteUtc is { } written && written != default)
                File.SetLastWriteTimeUtc(temp, written);
            if (File.Exists(destPath))
            {
                var attributes = File.GetAttributes(destPath);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(destPath, attributes & ~FileAttributes.ReadOnly);
                File.Replace(temp, destPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, destPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
        // An earlier restore's damaged copy has no more use; the file is restored
        // whether or not it can go now (open in an editor, say).
        try
        {
            DeleteTemporary(destPath + DamagedSuffix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Keep the damaged copy at <paramref name="temp"/> as
    /// <paramref name="destPath"/>.lithic-damaged, a name the restore's own (one an
    /// earlier restore kept is written over); what to add to the error saying so.
    /// </summary>
    private static string KeepDamaged(string temp, string destPath)
    {
        string damaged = destPath + DamagedSuffix;
        if (Path.GetFileName(damaged).Length > 255)
            return "";
        try
        {
            DeleteTemporary(damaged);
            File.Move(temp, damaged);
            return $"; what was read is kept as {Path.GetFileName(damaged)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>
    /// The temporary file a restore of <paramref name="destPath"/> writes first:
    /// its name with .lithic-part, which says whose it is, or for a name too long
    /// to take that, a short name drawn from it (one per name, so a set's split
    /// files, which have theirs at once, have one each, and a killed restore's is
    /// found and written over by the next).
    /// </summary>
    public static string TemporaryPath(string destPath)
    {
        string name = Path.GetFileName(destPath);
        if (name.Length + PartSuffix.Length <= 255)
            return destPath + PartSuffix;
        string drawn = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..16];
        return Path.Combine(Path.GetDirectoryName(destPath) ?? "", $"{PartSuffix}-{drawn.ToLowerInvariant()}");
    }

    /// <summary>Delete a restore's temporary file, if there, read-only as a copy off a disc can be.</summary>
    public static void DeleteTemporary(string temp)
    {
        if (!File.Exists(temp))
            return;
        File.SetAttributes(temp, FileAttributes.Normal);
        File.Delete(temp);
    }

    /// <summary>A file opened to be read through, shared with other readers.</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 20, useAsync: true);

    /// <summary>The SHA-256 of the file at <paramref name="path"/>, in lower-case hex.</summary>
    public static Task<string> HashFileAsync(string path, CancellationToken ct) =>
        HashStreamsAsync([() => OpenRead(path)], ct);

    /// <summary>The SHA-256 of the file at <paramref name="path"/>, in lower-case hex, read where async cannot be.</summary>
    public static string HashFile(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    /// <summary>The SHA-256 of what <paramref name="sources"/> open, in turn, in lower-case hex.</summary>
    public static async Task<string> HashStreamsAsync(IEnumerable<Func<Stream>> sources, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        foreach (var open in sources)
        {
            ct.ThrowIfCancellationRequested();
            await using var source = open();
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
                hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Write what <paramref name="sources"/> open, in turn, to a new file at
    /// <paramref name="temp"/> (a fresh file: a copy off a disc does not come out
    /// read-only), hashing it as it goes unless <paramref name="hashIt"/> is false
    /// (nothing to check it against); returns the hash, or "" unhashed.
    /// </summary>
    public static async Task<string> WriteHashingAsync(
        string temp, IEnumerable<Func<Stream>> sources, CancellationToken ct, bool hashIt = true)
    {
        using var hash = hashIt ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var buffer = new byte[1 << 20];
        FileStream dest;
        try
        {
            dest = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
        await using (dest)
        {
            foreach (var open in sources)
            {
                ct.ThrowIfCancellationRequested();
                await using var source = open();
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    hash?.AppendData(buffer, 0, read);
                    try
                    {
                        await dest.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    catch (IOException ex)
                    {
                        throw new RestoreDestinationException(ex.Message, ex);
                    }
                }
            }
        }
        return hash is null ? "" : Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>The .dedup manifest at <paramref name="manifestPath"/>.</summary>
    public static async Task<DedupManifest> ReadDedupManifestAsync(string manifestPath, CancellationToken ct) =>
        JsonSerializer.Deserialize<DedupManifest>(await File.ReadAllTextAsync(manifestPath, ct))
            ?? throw new InvalidOperationException($"Failed to parse dedup manifest: {manifestPath}");

    /// <summary>
    /// Reassemble the file <paramref name="manifest"/> describes from the block
    /// store at <paramref name="blockStoreDir"/> to <paramref name="destPath"/>;
    /// returns the hash of what was written.
    /// </summary>
    public static Task<string> ReassembleDedupAsync(
        DedupManifest manifest, string blockStoreDir, string destPath, CancellationToken ct) =>
        WriteHashingAsync(destPath, manifest.BlockHashes.Select(blockHash => (Func<Stream>)(() =>
        {
            string blockPath = Path.Combine(blockStoreDir, blockHash + ".blk");
            return File.Exists(blockPath)
                ? OpenRead(blockPath)
                : throw new FileNotFoundException($"Missing block in store: {blockHash}.blk", blockPath);
        })), ct);
}
