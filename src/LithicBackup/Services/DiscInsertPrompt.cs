using System.IO;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Infrastructure.Diagnostics;
using LithicBackup.Views;

namespace LithicBackup.Services;

/// <summary>Asking the user, for a restore on another thread, to put in a disc it needs.</summary>
public static class DiscInsertPrompt
{
    /// <summary>
    /// A <see cref="DiscInsertRequest"/> that looks for the disc
    /// (<see cref="DiscPrompting.Find"/>): in the optical drives, and on the
    /// simulated burner's shelf when <paramref name="burner"/> (the app's) is the
    /// simulated one, there being no disc to put in. Not found, it asks in an
    /// <see cref="InsertDiscDialog"/> (<see cref="ModelessPrompt.AskAsync"/>), and
    /// goes on looking, every second or so, until the disc is found or given as a
    /// folder (answered with), skipped (null), or the restore stopped, or
    /// cancelled, which closes it.
    /// </summary>
    public static DiscInsertRequest Create(IDiscBurner burner) => async (needed, ct) =>
    {
        var simulated = ModelessPrompt.SimulatedOf(burner);
        if (await DiscPrompting.TryFindAsync(needed, simulated) is { } found)
            return found;

        var (root, stop) = await ModelessPrompt.AskAsync<InsertDiscDialog, (string? Root, bool Stop)>(answer =>
        {
            var dialog = new InsertDiscDialog(needed, simulated is null
                ? "Looking for it in the drives…"
                : "Looking for it in the drives, and on the simulated burner's shelf…");
            dialog.Answered += (given, stopped) => answer((given, stopped));
            return dialog;
        }, LookAsync, ct);
        ct.ThrowIfCancellationRequested();
        if (stop)
            throw new OperationCanceledException("The restore was stopped.");
        return root;

        async Task LookAsync(InsertDiscDialog dialog, CancellationToken open)
        {
            while (!open.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), open);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (await DiscPrompting.TryFindAsync(needed, simulated) is { } there)
                {
                    await dialog.Dispatcher.InvokeAsync(() => dialog.Found(there));
                    return;
                }
            }
        }
    };
}

/// <summary>Telling whether a drive, or a folder, holds the disc a restore asks for.</summary>
internal static class DiscPrompting
{
    /// <summary>
    /// <see cref="Find"/>, off the UI thread; a look that fails (a drive that
    /// cannot be read mid-way, say) is logged and finds nothing, the disc then
    /// looked for again or asked for.
    /// </summary>
    public static Task<string?> TryFindAsync(DiscNeeded needed, SimulatedDiscBurner? simulated) => Task.Run(() =>
    {
        try
        {
            return Find(needed, simulated);
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, $"GUI: looking for {needed.Label} in the drives");
            return null;
        }
    });

    /// <summary>
    /// The root of the disc <paramref name="needed"/> asks for: an optical
    /// drive's that holds it, or, with <paramref name="simulated"/>, a simulated
    /// disc's on its shelf (each session a folder of its own there, so one that
    /// holds the file the restore reads, when it names one); null when none does.
    /// </summary>
    public static string? Find(DiscNeeded needed, SimulatedDiscBurner? simulated)
    {
        foreach (var (root, volumeLabel) in DiscIdentity.MountedDiscs())
        {
            if (Holds(needed, root, volumeLabel) is null)
                return root;
        }
        if (simulated is not null)
        {
            foreach (string root in simulated.GetAllDiscPaths())
            {
                if (Holds(needed, root, volumeLabel: null) is null
                    && (needed.AFile is null || File.Exists(Path.Combine(root, needed.AFile))))
                    return root;
            }
        }
        return null;
    }

    /// <summary>
    /// Null if the disc, or folder, at <paramref name="root"/> is the one
    /// <paramref name="needed"/> asks for, else why not: the restore's own rule
    /// (<see cref="DiscIdentity.Holds"/>), <paramref name="volumeLabel"/> a
    /// drive's (null for a folder).
    /// </summary>
    public static string? Holds(DiscNeeded needed, string root, string? volumeLabel) =>
        DiscIdentity.Holds(needed.PhysicalDiscId, needed.Label, needed.AFile, root, volumeLabel);
}
