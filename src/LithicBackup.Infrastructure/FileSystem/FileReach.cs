using System.Runtime.InteropServices;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>What <see cref="FileReach.Look"/> can tell of a file.</summary>
public enum FilePresence
{
    There,

    /// <summary>It is not there, in a folder that is: it was deleted, or moved.</summary>
    Gone,

    /// <summary>It may be there still, out of reach: its drive is away, or it may not be opened.</summary>
    Unknown,
}

/// <summary>
/// Tells a file that is gone from one on a drive that is away, for whoever is
/// about to record that it is gone. <see cref="File.Exists"/> says no to both, and
/// asking about its folder next leaves a moment for the drive to come back in, so
/// the answer is read from why the file could not be opened. One serves for one
/// pass over the files under a folder: what it finds out of reach it does not ask
/// about again.
/// </summary>
/// <remarks>
/// A link inside the folder that leads to a drive by its letter, when another drive
/// has that letter now, is followed to that one: which drive it was made for is
/// recorded nowhere.
/// </remarks>
public sealed class FileReach
{
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;

    private readonly string _root;
    private readonly List<string> _away = [];

    /// <param name="root">
    /// The folder everything is kept under, which nobody deletes: when it is not
    /// there, its drive is away.
    /// </param>
    public FileReach(string root) => _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    /// <summary>
    /// The folders found out of reach, with all that is under them: the root, or a
    /// link inside it that leads to a drive that is away.
    /// </summary>
    public IReadOnlyList<string> Away => _away;

    /// <summary>
    /// Whether <paramref name="folder"/> is there to read. Opened to tell: a mount
    /// folder or a junction is still listed when the drive it leads to is away.
    /// </summary>
    public static bool IsInReach(string folder)
    {
        using var opened = DurableFlush.OpenForAttributes(folder);
        return DurableFlush.Answers(opened);
    }

    /// <summary>Whether <paramref name="path"/>, a full path, is under a folder found out of reach. Asks nothing.</summary>
    public bool IsKnownAway(string path) => _away.Any(folder => path.StartsWith(
        Path.EndsInDirectorySeparator(folder) ? folder : folder + '\\', StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the file at <paramref name="path"/>, a full path under the root, is there.</summary>
    public FilePresence Look(string path)
    {
        if (IsKnownAway(path))
            return FilePresence.Unknown;
        int error;
        using (var file = DurableFlush.OpenForAttributes(path))
        {
            if (!file.IsInvalid)
                return FilePresence.There;
            error = Marshal.GetLastWin32Error();
        }
        if (error == ERROR_FILE_NOT_FOUND)
            return FilePresence.Gone;   // its folder said so

        // Up to the first folder that answers. If that does not list the one below
        // it, the file went with its folder. It is held open while it is asked, so
        // that its drive cannot have gone or come back in between.
        string? shut = null;
        for (string? folder = Path.GetDirectoryName(path);
             folder is not null && folder.Length >= _root.Length;
             folder = Path.GetDirectoryName(folder))
        {
            using var opened = DurableFlush.OpenForAttributes(folder);
            bool listed = shut is not null && Directory.Exists(shut);
            if (!DurableFlush.Answers(opened))
            {
                shut = folder;
                continue;
            }
            if (shut is not null && !listed && error == ERROR_PATH_NOT_FOUND)
                return FilePresence.Gone;
            break;
        }
        // None shut: it is only this file.
        if (shut is not null)
            _away.Add(shut);
        return FilePresence.Unknown;
    }
}
