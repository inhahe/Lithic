namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>
/// Removing a file Lithic made for its own use (a staged copy, an archive, a
/// temporary file), where failing to is no error: what is left goes with its
/// folder, or does no harm.
/// </summary>
public static class OwnFiles
{
    /// <summary>Delete the file at <paramref name="path"/> if it is there and can be.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);   // no error for a file that isn't there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
