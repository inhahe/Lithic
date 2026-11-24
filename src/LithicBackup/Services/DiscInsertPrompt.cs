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
    /// goes on looking, every second or so, saying why a disc in a drive is not
    /// the one (<see cref="InsertDiscDialog.Looked"/>), until the disc is found
    /// or given as a folder (answered with), skipped (null), or the restore
    /// stopped, or cancelled, which closes it.
    /// </summary>
    public static DiscInsertRequest Create(IDiscBurner burner) => Create(burner, DiscIdentity.MountedDiscs);

    /// <summary><see cref="Create(IDiscBurner)"/>, the drives with a disc in being <paramref name="mounted"/>'s.</summary>
    internal static DiscInsertRequest Create(
        IDiscBurner burner, Func<IEnumerable<(string Root, string Label)>> mounted) => async (needed, ct) =>
    {
        var simulated = ModelessPrompt.SimulatedOf(burner);
        // A look that fails fails again every second or so: logged once.
        int logged = 0;
        void LogOnce(Exception ex)
        {
            if (Interlocked.Exchange(ref logged, 1) == 0)
                CrashLogger.Log(ex, $"GUI: looking for {needed.Label} in the drives");
        }
        var first = await DiscPrompting.TryFindAsync(needed, simulated, mounted, LogOnce);
        if (first.Root is { } found)
            return found;

        var (root, stop) = await ModelessPrompt.AskAsync<InsertDiscDialog, (string? Root, bool Stop)>(answer =>
        {
            var dialog = new InsertDiscDialog(needed, simulated is null
                ? "Looking for it in the drives…"
                : "Looking for it in the drives, and on the simulated burner's shelf…");
            if (first.Looked)
                dialog.Looked(first.Refused);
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
                var (there, refused, looked) = await DiscPrompting.TryFindAsync(needed, simulated, mounted, LogOnce);
                if (there is not null)
                {
                    await dialog.Dispatcher.InvokeAsync(() => dialog.Found(there));
                    return;
                }
                if (looked)
                    await dialog.Dispatcher.InvokeAsync(() => dialog.Looked(refused));
            }
        }
    };
}

/// <summary>Telling whether a drive, or a folder, holds the disc a restore asks for.</summary>
internal static class DiscPrompting
{
    /// <summary>
    /// <see cref="Find"/>, off the UI thread, and whether it looked: one that
    /// fails (a drive that cannot be read mid-way, say) is given to
    /// <paramref name="failed"/> and finds, and says, nothing, the disc then
    /// looked for again or asked for.
    /// </summary>
    public static Task<(string? Root, string? Refused, bool Looked)> TryFindAsync(DiscNeeded needed,
        SimulatedDiscBurner? simulated, Func<IEnumerable<(string Root, string Label)>> mounted, Action<Exception> failed) =>
        Task.Run<(string?, string?, bool)>(() =>
        {
            try
            {
                var (root, refused) = Find(needed, simulated, mounted);
                return (root, refused, true);
            }
            catch (Exception ex)
            {
                failed(ex);
                return (null, null, false);
            }
        });

    /// <summary>
    /// The root of the disc <paramref name="needed"/> asks for: a drive's of
    /// <paramref name="mounted"/> (the optical drives with a disc in) that holds
    /// it, or, with <paramref name="simulated"/>, a simulated disc's on its
    /// shelf; else null, with why the first disc in a drive that could be taken
    /// for it (<see cref="DiscIdentity.CouldBeTakenFor"/>) is not it (null for
    /// none: another disc of any other kind is no news).
    /// </summary>
    public static (string? Root, string? Refused) Find(
        DiscNeeded needed, SimulatedDiscBurner? simulated, Func<IEnumerable<(string Root, string Label)>> mounted)
    {
        string? refused = null;
        foreach (var (root, volumeLabel) in mounted())
        {
            if (DiscIdentity.Holds(needed.PhysicalDiscId, needed.Label, needed.Samples, root, volumeLabel,
                    out var identity) is not { } why)
                return (root, null);
            if (refused is null && DiscIdentity.CouldBeTakenFor(needed.PhysicalDiscId, needed.Label, identity, volumeLabel))
                refused = why;
        }
        return (simulated?.GetAllDiscPaths().FirstOrDefault(root => Holds(needed, root, volumeLabel: null) is null), refused);
    }

    /// <summary>
    /// Null if the disc, or folder, at <paramref name="root"/> is the one
    /// <paramref name="needed"/> asks for, else why not: the restore's own rule
    /// (<see cref="DiscIdentity.Holds"/>), <paramref name="volumeLabel"/> a
    /// drive's (null for a folder).
    /// </summary>
    public static string? Holds(DiscNeeded needed, string root, string? volumeLabel) =>
        DiscIdentity.Holds(needed.PhysicalDiscId, needed.Label, needed.Samples, root, volumeLabel);
}
