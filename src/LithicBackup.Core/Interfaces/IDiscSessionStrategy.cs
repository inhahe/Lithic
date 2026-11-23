namespace LithicBackup.Core.Interfaces;

/// <summary>
/// Decides whether a burn appends a session to the disc in the drive or needs a blank one.
/// </summary>
public interface IDiscSessionStrategy
{
    /// <summary>
    /// What a burn of <paramref name="bytesNeeded"/> to the drive
    /// <paramref name="recorderId"/> should do with the disc it holds: append only
    /// when the disc has room for all of it.
    /// </summary>
    Task<SessionDecision> DecideAsync(string recorderId, long bytesNeeded, CancellationToken ct = default);
}

public enum SessionAction
{
    /// <summary>Write a fresh disc: the one in the drive if it is blank, else one the user inserts.</summary>
    WriteNewDisc,

    /// <summary>Append a session to the multisession disc in the drive.</summary>
    AppendMultisession,
}

public class SessionDecision
{
    public SessionAction Action { get; init; }
    public string Reason { get; init; } = "";
}
