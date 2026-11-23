using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// Decides whether a burn appends a session to the disc in the drive or needs a
/// blank one. Nothing is ever erased: a full disc, rewritable or not, holds a
/// backup the catalog may still restore from.
/// </summary>
public class DiscSessionStrategy : IDiscSessionStrategy
{
    private readonly IDiscBurner _burner;

    public DiscSessionStrategy(IDiscBurner burner)
    {
        _burner = burner;
    }

    public async Task<SessionDecision> DecideAsync(string recorderId, long bytesNeeded, CancellationToken ct = default)
    {
        var media = await _burner.GetMediaInfoAsync(recorderId, ct);

        if (media.IsBlank)
        {
            return new SessionDecision
            {
                Action = SessionAction.WriteNewDisc,
                Reason = "Disc is blank.",
            };
        }

        if (media.FreeSpaceBytes >= bytesNeeded && media.FreeSpaceBytes > 0
            && await _burner.CanMultisessionAsync(recorderId, ct))
        {
            return new SessionDecision
            {
                Action = SessionAction.AppendMultisession,
                Reason = $"Disc has {media.FreeSpaceBytes:N0} bytes free and supports multisession.",
            };
        }

        return new SessionDecision
        {
            Action = SessionAction.WriteNewDisc,
            Reason = media.FreeSpaceBytes > 0
                ? $"Disc has {media.FreeSpaceBytes:N0} bytes free, too few for {bytesNeeded:N0}; insert a blank disc."
                : "Disc is full or closed; insert a blank disc.",
        };
    }
}
