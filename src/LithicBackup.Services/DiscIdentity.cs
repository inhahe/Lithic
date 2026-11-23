using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// The file each disc's first session carries at its root, naming the set the
/// disc belongs to and the disc itself: how a run tells a disc of its set in the
/// drive, to append to, from any other, and which of the set's records are
/// sessions of one physical disc.
/// </summary>
internal static class DiscIdentity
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

    /// <summary>
    /// Whether the disc at <paramref name="root"/> may be the one
    /// <paramref name="physicalDiscId"/> names: its identity file names that
    /// disc, or there is no identity to go by (a record from before discs
    /// carried one, a disc or folder without the file). One naming another disc
    /// is not it, whatever its label: every set's first disc is Disc-001, and the
    /// same path on another disc holds other content.
    /// </summary>
    public static bool MayBe(string? physicalDiscId, string root) =>
        physicalDiscId is not { Length: > 0 }
        || ReadAt(root) is not { } named
        || string.Equals(named.Disc, physicalDiscId, StringComparison.OrdinalIgnoreCase);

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
