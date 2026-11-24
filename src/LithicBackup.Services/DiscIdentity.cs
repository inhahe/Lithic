using LithicBackup.Core;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// The file each disc's first session carries at its root, naming the set the
/// disc belongs to and the disc itself: how a run tells a disc of its set in the
/// drive, to append to, from any other, and which of the set's records are
/// sessions of one physical disc.
/// </summary>
public static class DiscIdentity
{
    public const string FileName = "LithicBackup-Disc.id";

    /// <summary>The name on a disc whose file system takes 8.3 names only (ISO 9660).</summary>
    public const string ShortFileName = "LBDISC.ID";

    /// <summary>The identity file's name on a disc of <paramref name="filesystemType"/>.</summary>
    public static string FileNameFor(FilesystemType filesystemType) =>
        filesystemType == FilesystemType.ISO9660 ? ShortFileName : FileName;

    private const string Header = "LithicBackup disc";

    /// <summary>A new physical disc's identity.</summary>
    public static string NewDisc() => Guid.NewGuid().ToString("N");

    /// <summary>The file's text, for the disc <paramref name="disc"/> of the set <paramref name="set"/>.</summary>
    public static string Text(string set, string disc) => $"{Header}\nset {set}\ndisc {disc}\n";

    /// <summary>
    /// The set and disc named by the identity file at the root of the disc (or
    /// copy of one) at <paramref name="root"/>; null when there is none, or it
    /// cannot be read.
    /// </summary>
    public static (string Set, string Disc)? ReadAt(string root)
    {
        foreach (string name in new[] { FileName, ShortFileName })
        {
            try
            {
                string path = Path.Combine(root, name);
                if (File.Exists(path))
                    return Parse(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="root"/> has an identity file, read or not; true when that cannot be told.</summary>
    private static bool HasIdentityFile(string root)
    {
        try
        {
            return File.Exists(Path.Combine(root, FileName)) || File.Exists(Path.Combine(root, ShortFileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Why the disc, or folder, at <paramref name="root"/> is not the disc
    /// <paramref name="physicalDiscId"/> names (null: a disc burned before discs
    /// carried an identity), labelled <paramref name="label"/>, by its identity;
    /// null when its identity does not say it is not. An identity file there
    /// naming another disc says so, whatever its label: every set's first disc
    /// is Disc-001, and the same path on another disc holds other content. A
    /// drive (<paramref name="isDrive"/>) with none says so when the disc
    /// carries one; a folder need not, its files copied without it, and one
    /// there that cannot be read says nothing (a disc going bad is still the
    /// disc, to be read or tested).
    /// </summary>
    public static string? RefusedByIdentity(string? physicalDiscId, string label, string root, bool isDrive)
    {
        if (ReadAt(root) is { } named)
            return string.Equals(named.Disc, physicalDiscId, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"{root} holds another disc, not {label} (every set's discs are numbered from Disc-001).";
        return isDrive && physicalDiscId is { Length: > 0 } && !HasIdentityFile(root)
            ? $"{root} is not {label}: {label} carries an identity file, and the disc there has none."
            : null;
    }

    /// <summary>The most of a disc's files <see cref="Holds"/> looks for.</summary>
    public const int Samples = 16;

    /// <summary>
    /// Null if the disc, or folder, at <paramref name="root"/> holds what a
    /// restore reads off the disc <paramref name="physicalDiscId"/> names,
    /// labelled <paramref name="label"/> (the one the disc carries: a
    /// multisession disc's first session's), else why not: its identity does
    /// not refuse it (<see cref="RefusedByIdentity"/>; a drive is one with
    /// <paramref name="volumeLabel"/> given), and some of
    /// <paramref name="samples"/>, paths the restore reads off it (the first
    /// <see cref="Samples"/>), are there; one missing alone fails alone, but a
    /// folder with none of them is a copy of another session, as a simulated
    /// disc's later sessions are folders of their own. With no identity there
    /// and no paths to look for, a drive's volume label must name the label
    /// (<see cref="DiscVolumeName.Names"/>); a folder is taken for it.
    /// </summary>
    public static string? Holds(
        string? physicalDiscId, string label, IReadOnlyList<string> samples, string root, string? volumeLabel)
    {
        if (RefusedByIdentity(physicalDiscId, label, root, isDrive: volumeLabel is not null) is { } refused)
            return refused;
        if (samples.Count > 0)
            return samples.Take(Samples).Any(path => File.Exists(Path.Combine(root, path)))
                ? null
                : $"{root} does not hold {label}'s files: there is no {samples[0]} in it.";
        return volumeLabel is null || ReadAt(root) is not null || DiscVolumeName.Names(volumeLabel, label)
            ? null
            : $"{root} is not {label}.";
    }

    /// <summary>
    /// The volume label of the optical drive <paramref name="root"/> is the root
    /// of, with a disc in (empty when it cannot be read); null for any other
    /// folder. What <see cref="Holds"/> is told of a root given, so a disc in a
    /// drive is held to a drive's rule however its root came.
    /// </summary>
    public static string? VolumeLabelOf(string root)
    {
        try
        {
            string full = Path.GetFullPath(root);
            if (Path.GetPathRoot(full) is not { Length: > 0 } driveRoot
                || !string.Equals(full.TrimEnd('\\', '/'), driveRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return null;
            var drive = new DriveInfo(driveRoot);
            if (drive.DriveType != DriveType.CDRom || !drive.IsReady)
                return null;
            try
            {
                return drive.VolumeLabel;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return "";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// The optical drives with a disc in, each its root and volume label (empty
    /// for one that cannot be read: the disc may be told by its files all the
    /// same); a drive that cannot be asked whether it holds a disc is passed over.
    /// </summary>
    public static List<(string Root, string Label)> MountedDiscs()
    {
        var mounted = new List<(string, string)>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.CDRom || !drive.IsReady)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            string label;
            try
            {
                label = drive.VolumeLabel;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                label = "";
            }
            mounted.Add((drive.RootDirectory.FullName, label));
        }
        return mounted;
    }

    /// <summary>The set and disc an identity file's text names; null for no text, or text that is not one.</summary>
    public static (string Set, string Disc)? Parse(string? text)
    {
        if (text is null)
            return null;
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 3 || lines[0] != Header)
            return null;
        string? set = null, disc = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("set ", StringComparison.Ordinal))
                set = line[4..];
            else if (line.StartsWith("disc ", StringComparison.Ordinal))
                disc = line[5..];
        }
        return set is { Length: > 0 } && disc is { Length: > 0 } ? (set, disc) : null;
    }
}
