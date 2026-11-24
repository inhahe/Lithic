using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// Writing a restored file to its destination failed (full, gone, refused): the
/// destination's doing, not the copy's, so no other copy would fare better.
/// </summary>
internal sealed class RestoreDestinationException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// How a restore puts a file at its name, the catalog's restore and the
/// catalog-free one alike: written beside it first, checked, and only then put
/// there, so a failed or damaged copy never replaces what is at the
/// destination, which may be the user's own file. Everything done at the
/// destination (its folder made, a stale temporary file cleared, every write,
/// flush and close, the file put in place) fails, when it fails, with a
/// <see cref="RestoreDestinationException"/>: told apart, once, from a copy
/// that cannot be read.
/// </summary>
internal static class RestoredFiles
{
    /// <summary>
    /// Whether <paramref name="ex"/>, thrown doing something at the destination,
    /// is the destination's failure: refused, full, gone, a name or a date it
    /// cannot take; the same for every copy, so no other copy would fare better.
    /// </summary>
    public static bool AtDestination(Exception ex) =>
        ex is (IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            and not RestoreDestinationException;

    /// <summary>The suffix of a restore's temporary file, beside its file's name.</summary>
    private const string PartSuffix = ".lithic-part";

    /// <summary>The suffix of a copy that failed its check, kept beside its file's name.</summary>
    private const string DamagedSuffix = ".lithic-damaged";

    /// <summary>
    /// Write a file's content with <paramref name="write"/> to a temporary file
    /// beside <paramref name="destPath"/> (it is given its path, and returns the
    /// hash of what it wrote), check it against <paramref name="hash"/>, and only
    /// then put it at <paramref name="destPath"/>, last written at
    /// <paramref name="lastWriteUtc"/> (see <see cref="MoveIntoPlaceIfRightAsync"/>);
    /// whether it could be dated so.
    /// </summary>
    public static async Task<bool> RestoreVerifiedAsync(
        string destPath, string hash, DateTime? lastWriteUtc, Func<string, Task<string>> write, CancellationToken ct)
    {
        string temp = PrepareDestination(destPath);
        try
        {
            string written = await write(temp);
            return await MoveIntoPlaceIfRightAsync(temp, destPath, hash, written, lastWriteUtc, ct);
        }
        finally
        {
            ClearTemporary(temp);
        }
    }

    /// <summary>
    /// Ready <paramref name="destPath"/>'s folder for a restored file, and clear
    /// a temporary file a killed restore left beside it (read-only, as a copy
    /// off a disc can be); returns the temporary file's path.
    /// </summary>
    public static string PrepareDestination(string destPath)
    {
        string temp = TemporaryPath(destPath);
        try
        {
            if (Path.GetDirectoryName(destPath) is { Length: > 0 } folder)
                Directory.CreateDirectory(folder);
            DeleteTemporary(temp);
        }
        catch (Exception ex) when (AtDestination(ex))
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
        return temp;
    }

    /// <summary>Remove a restore's temporary file, if it can be: its file is restored or not whether or not it goes now.</summary>
    public static void ClearTemporary(string temp)
    {
        try
        {
            DeleteTemporary(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Put the restored copy at <paramref name="temp"/> at
    /// <paramref name="destPath"/> if its content is <paramref name="hash"/> (the
    /// recorded hash; empty for none, which is not checked):
    /// <paramref name="writtenHash"/>, the hash taken as it was written, or, if
    /// null, read back. It is dated <paramref name="lastWriteUtc"/>, its source's
    /// last write (when known): a file restored where it was is then the file
    /// backed up, not one changed since, to the next backup. A date the
    /// destination cannot hold (before 1601; before 1980 on FAT) is no reason to
    /// lose content checked whole: the file goes in place undated, and this
    /// returns false (true when dated, or there is no date). A file already there
    /// is replaced in place (<see cref="File.Replace(string, string, string?, bool)"/>),
    /// keeping its creation time, its security and its other streams; read-only
    /// (as files earlier builds restored off a disc are), it is made writable
    /// first. A copy that is not the content backed up (a disc gone bad, a file of
    /// another disc's) throws, and never replaces the file at the destination;
    /// what was read is kept beside it as name.lithic-damaged, for what can be
    /// saved of it, a name the restore's own: restoring the file removes it.
    /// </summary>
    public static async Task<bool> MoveIntoPlaceIfRightAsync(
        string temp, string destPath, string hash, string? writtenHash, DateTime? lastWriteUtc, CancellationToken ct)
    {
        if (hash.Length > 0 && writtenHash is null)
        {
            // Read back off the destination, which may be what fails.
            try
            {
                writtenHash = await HashFileAsync(temp, ct);
            }
            catch (Exception ex) when (AtDestination(ex))
            {
                throw new RestoreDestinationException(ex.Message, ex);
            }
        }
        if (hash.Length > 0 && !string.Equals(writtenHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("its copy is not the content backed up (its hash differs)"
                + KeepDamaged(temp, destPath) + "; the file at the destination is left as it was.");
        }
        bool dated = true;
        if (lastWriteUtc is { } written && written != default)
        {
            try
            {
                File.SetLastWriteTimeUtc(temp, written);
            }
            catch (Exception ex) when (AtDestination(ex))
            {
                // A destination gone, not the date, fails in putting it in place.
                dated = false;
            }
        }
        try
        {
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
        catch (Exception ex) when (AtDestination(ex))
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
        // An earlier restore's damaged copy has no more use.
        ClearTemporary(destPath + DamagedSuffix);
        return dated;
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
        await using (var dest = DestinationStream.Open(temp, FileMode.CreateNew))
        {
            foreach (var open in sources)
            {
                ct.ThrowIfCancellationRequested();
                await using var source = open();
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    hash?.AppendData(buffer, 0, read);
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct);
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

/// <summary>
/// A restored file being written at its destination: every failure of the
/// file's (opened, written, sized, flushed, closed: a buffered write reaches the
/// disc only at a flush or the close) is a <see cref="RestoreDestinationException"/>.
/// </summary>
internal sealed class DestinationStream : Stream
{
    private readonly FileStream _file;

    private DestinationStream(FileStream file) => _file = file;

    /// <summary>The file at <paramref name="path"/>, opened <paramref name="mode"/> to be written.</summary>
    public static DestinationStream Open(string path, FileMode mode) =>
        Do(() => new DestinationStream(new FileStream(
            path, mode, FileAccess.Write, FileShare.Read, bufferSize: 1 << 20, useAsync: true)));

    private static T Do<T>(Func<T> act)
    {
        try
        {
            return act();
        }
        catch (Exception ex) when (RestoredFiles.AtDestination(ex))
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
    }

    private static void Do(Action act) => Do(() => { act(); return 0; });

    private static async Task DoAsync(Func<Task> act)
    {
        try
        {
            await act();
        }
        catch (Exception ex) when (RestoredFiles.AtDestination(ex))
        {
            throw new RestoreDestinationException(ex.Message, ex);
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _file.Length;
    public override long Position { get => _file.Position; set => _file.Position = value; }

    public override void Write(byte[] buffer, int offset, int count) => Do(() => _file.Write(buffer, offset, count));

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        await DoAsync(() => _file.WriteAsync(buffer, ct).AsTask());

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        DoAsync(() => _file.WriteAsync(buffer, offset, count, ct));

    public override void Flush() => Do(_file.Flush);
    public override Task FlushAsync(CancellationToken ct) => DoAsync(() => _file.FlushAsync(ct));
    public override long Seek(long offset, SeekOrigin origin) => _file.Seek(offset, origin);
    public override void SetLength(long value) => Do(() => _file.SetLength(value));
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Do(_file.Dispose);
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await DoAsync(() => _file.DisposeAsync().AsTask());
        await base.DisposeAsync();
    }
}
