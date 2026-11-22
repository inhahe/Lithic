using System.IO.Compression;
using System.Security.Cryptography;
using LithicBackup.Core;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>
/// Zips files for disc storage — either because their names/paths are
/// incompatible with the disc filesystem, or because the user wants all
/// files zipped.
/// </summary>
public class ZipHandler : IZipHandler
{
    public async Task<ZippedFile> ZipFileAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken ct = default)
    {
        string zipName = GenerateZipFilename(sourceFilePath, outputDirectory);
        string zipPath = Path.Combine(outputDirectory, zipName);

        try
        {
            // Begun afresh each time the read is let go (SourceFile.ReadAsync).
            var (hash, size) = await SourceFile.ReadAsync(sourceFilePath, SourceFileSharing.Unchanging, async source =>
            {
                await using var zipStream = new FileStream(
                    zipPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
                var entry = archive.CreateEntry(Path.GetFileName(sourceFilePath), CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                return await HashingCopy.CopyAsync(source, entryStream, ct);
            }, ct);
            return new ZippedFile(zipPath, hash, size);
        }
        catch
        {
            try { File.Delete(zipPath); } catch { /* best effort */ }
            throw;
        }
    }

    public bool IsPathCompatible(string filePath, FilesystemType filesystemType)
        => PathCompatibility.CheckCompatibility(filePath, filesystemType) is null;

    /// <summary>
    /// Generate a collision-safe zip filename based on the source file's hash.
    /// </summary>
    private static string GenerateZipFilename(string sourceFilePath, string directory)
    {
        // Use a truncated hash of the full source path to generate a unique name.
        var pathBytes = System.Text.Encoding.UTF8.GetBytes(sourceFilePath);
        var hash = SHA256.HashData(pathBytes);
        string hashHex = Convert.ToHexString(hash)[..12].ToLowerInvariant();
        string zipName = $"{hashHex}.zip";

        return EnsureUniqueFilename(zipName, directory);
    }

    private static string EnsureUniqueFilename(string filename, string directory)
    {
        if (!File.Exists(Path.Combine(directory, filename)))
            return filename;

        string baseName = Path.GetFileNameWithoutExtension(filename);
        string ext = Path.GetExtension(filename);
        int counter = 2;
        string candidate;

        do
        {
            candidate = $"{baseName}_{counter}{ext}";
            counter++;
        } while (File.Exists(Path.Combine(directory, candidate)));

        return candidate;
    }
}
