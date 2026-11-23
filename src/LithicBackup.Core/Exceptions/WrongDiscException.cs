namespace LithicBackup.Core.Exceptions;

/// <summary>
/// The disc given for one of a set's discs is another disc: its identity file
/// names another (every set's discs are numbered from Disc-001, so one with the
/// same label can be another set's). Nothing on it is the wanted disc's.
/// </summary>
public class WrongDiscException(string label)
    : Exception($"The disc given as '{label}' is another disc: its identity file names another (every set's "
        + $"discs are numbered from Disc-001, so another set's can have the same label). Insert this set's "
        + $"'{label}' and try again.")
{
    /// <summary>The label of the disc that was wanted.</summary>
    public string Label { get; } = label;
}
