using LithicBackup.Core.Models;

namespace LithicBackup.Core;

/// <summary>
/// The volume name a disc is burned with, which a drive shows as its label: the
/// disc's label in the characters every file system takes in one (Disc-001 is
/// DISC_001). IMAPI takes at most 15 characters: for ISO 9660 (which a Joliet
/// disc also carries) A to Z, 0 to 9 and _; for UDF lower case and '.' too.
/// </summary>
public static class DiscVolumeName
{
    /// <summary>The most characters a volume name may have.</summary>
    public const int MaxLength = 15;

    /// <summary>
    /// The volume name for a disc labelled <paramref name="label"/> (an appended
    /// session's disc keeps its first session's): upper case, every character
    /// ISO 9660 does not take an underscore, cut to <see cref="MaxLength"/>.
    /// </summary>
    public static string For(string label)
    {
        var name = new char[Math.Min(label.Length, MaxLength)];
        for (int i = 0; i < name.Length; i++)
        {
            char c = char.ToUpperInvariant(label[i]);
            name[i] = c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? c : '_';
        }
        return new string(name);
    }

    /// <summary>
    /// Whether <paramref name="volumeLabel"/>, a drive's, is that of a disc
    /// labelled <paramref name="label"/>: its volume name, or the label itself (a
    /// disc named by another program).
    /// </summary>
    public static bool Names(string? volumeLabel, string label) =>
        !string.IsNullOrEmpty(volumeLabel)
        && (string.Equals(volumeLabel, For(label), StringComparison.OrdinalIgnoreCase)
            || string.Equals(volumeLabel, label, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why <paramref name="name"/> is not a volume name a disc of
    /// <paramref name="filesystem"/> takes, or null when it is one.
    /// </summary>
    public static string? Invalid(string name, FilesystemType filesystem)
    {
        if (name.Length is 0 or > MaxLength)
            return $"the volume name \"{name}\" is not 1 to {MaxLength} characters long";
        bool udf = filesystem == FilesystemType.UDF;
        foreach (char c in name)
        {
            bool takes = c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'
                || (udf && c is (>= 'a' and <= 'z') or '.');
            if (!takes)
                return $"the volume name \"{name}\" has '{c}', which a {filesystem} disc's does not take";
        }
        return null;
    }
}
