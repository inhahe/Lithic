namespace LithicBackup.Core.Interfaces;

/// <summary>
/// Handles zipping files for disc storage (incompatible paths or user preference).
/// </summary>
public interface IZipHandler
{
    /// <summary>
    /// Create a zip archive containing the specified file, stored under a
    /// disc-filesystem-compatible name. The archive filename is chosen to
    /// avoid collisions with existing files in <paramref name="outputDirectory"/>.
    /// The file is read as other source files are (it may be let go to its
    /// program and read again); a failed zip leaves no archive behind.
    /// </summary>
    Task<ZippedFile> ZipFileAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken ct = default);

    /// <summary>
    /// Check whether a file's path is compatible with the target disc filesystem.
    /// </summary>
    bool IsPathCompatible(string filePath, Models.FilesystemType filesystemType);
}

/// <summary>
/// A file zipped by <see cref="IZipHandler.ZipFileAsync"/>: the archive's full
/// path, and the lowercase-hex SHA-256 and size of the content zipped into it.
/// </summary>
public sealed record ZippedFile(string ZipPath, string ContentHash, long ContentSize);
