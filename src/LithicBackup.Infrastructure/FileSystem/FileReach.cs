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
/// the answer is read from why the file could not be opened.
/// </summary>
public static class FileReach
{
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;

    /// <summary>
    /// Whether <paramref name="folder"/> is there to read. Opened to tell: a mount
    /// folder or a junction is still listed when the drive it leads to is away.
    /// </summary>
    public static bool IsInReach(string folder)
    {
        using var opened = DurableFlush.OpenForAttributes(folder);
        return IsOpen(opened);
    }

    /// <summary>Whether the file at <paramref name="path"/> is there.</summary>
    /// <param name="root">
    /// The folder everything is kept under, which nobody deletes: when it is not
    /// there, its drive is away.
    /// </param>
    /// <param name="outOfReach">
    /// For <see cref="FilePresence.Unknown"/>, the folder nothing under which is in
    /// reach: <paramref name="root"/>, or a link inside it that leads to a drive
    /// that is away. Null when it is only this file.
    /// </param>
    public static FilePresence Look(string path, string root, out string? outOfReach)
    {
        outOfReach = null;
        int error;
        using (var file = DurableFlush.OpenForAttributes(path))
        {
            if (!file.IsInvalid)
                return FilePresence.There;
            error = Marshal.GetLastWin32Error();
        }
        if (error == ERROR_FILE_NOT_FOUND)
            return FilePresence.Gone;   // its folder said so

        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (error == ERROR_PATH_NOT_FOUND)
        {
            // Its folder is not there either. That is gone too if the one above it
            // says so, or the next above that; held open meanwhile, so that its
            // drive cannot have gone or come back between the two questions.
            for (string? missing = Path.GetDirectoryName(Path.GetFullPath(path));
                 missing is not null && missing.Length > root.Length;
                 missing = Path.GetDirectoryName(missing))
            {
                using var above = DurableFlush.OpenForAttributes(Path.GetDirectoryName(missing)!);
                if (Directory.Exists(missing))
                {
                    outOfReach = missing;   // a link that leads nowhere now, or it has just come back
                    return FilePresence.Unknown;
                }
                if (IsOpen(above))
                    return FilePresence.Gone;
            }
            outOfReach = root;
        }
        else if (!IsInReach(root))
        {
            outOfReach = root;
        }
        return FilePresence.Unknown;
    }

    /// <summary>Whether <paramref name="path"/> is inside <paramref name="folder"/>, both full paths.</summary>
    public static bool IsUnder(string path, string folder)
    {
        string prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + '\\';
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether what was opened answers now, not only when it was opened.</summary>
    private static bool IsOpen(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
        => !handle.IsInvalid && DurableFlush.GetFileInformationByHandle(handle, out _);
}
