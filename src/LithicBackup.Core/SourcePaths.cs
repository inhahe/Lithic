namespace LithicBackup.Core;

/// <summary>
/// How a source path is laid out below a backup's root: a disc's staged tree, a
/// directory backup's destination folder, a restore's destination. One mapping,
/// since a file comes back where it was stored only if backup and restore agree.
/// </summary>
public static class SourcePaths
{
    /// <summary>
    /// <paramref name="sourcePath"/> split into the folder it goes under (its
    /// drive letter, as given; "_" for a share or any other path) and the path
    /// below that folder. A share's server and share stay in the path below "_"
    /// (\\server\share\dir\f is under "_", server\share\dir\f): its rest alone is
    /// rooted, which Path.Combine takes for the whole path, and two shares' files
    /// would meet.
    /// </summary>
    public static (string Under, string Below) Split(string sourcePath)
    {
        if (sourcePath.Length >= 2 && sourcePath[1] == ':')
            return (sourcePath[0].ToString(), sourcePath[2..].TrimStart('\\', '/'));
        return ("_", sourcePath.TrimStart('\\', '/'));
    }
}
