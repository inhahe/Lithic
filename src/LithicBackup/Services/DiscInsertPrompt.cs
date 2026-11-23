using System.IO;
using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;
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
    /// <see cref="InsertDiscDialog"/> on the UI thread, and goes on looking,
    /// every second or so, until the disc is found or given as a folder (answered
    /// with), skipped (null), or the restore stopped, or cancelled, which closes
    /// it. The dialog is owned by the main window when that is shown (never by a
    /// task window, which closing would close it with), else stands alone with a
    /// taskbar button of its own.
    /// </summary>
    public static DiscInsertRequest Create(IDiscBurner burner) => async (needed, ct) =>
    {
        var simulated = burner switch
        {
            SwitchableDiscBurner { UseSimulated: true } switchable => switchable.Simulated,
            SimulatedDiscBurner sim => sim,
            _ => null,
        };
        if (await Task.Run(() => DiscPrompting.Find(needed, simulated), ct) is { } found)
            return found;

        var answered = new TaskCompletionSource<(string? Root, bool Stop)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Application.Current.Dispatcher;
        InsertDiscDialog? dialog = null;
        await dispatcher.InvokeAsync(() =>
        {
            dialog = new InsertDiscDialog(needed, simulated is null
                ? "Looking for it in the drives…"
                : "Looking for it in the drives, and on the simulated burner's shelf…");
            if (Application.Current.MainWindow is { IsVisible: true } main)
                dialog.Owner = main;
            else
                dialog.ShowInTaskbar = true;
            dialog.Answered += (root, stop) => answered.TrySetResult((root, stop));
            dialog.Show();
            dialog.Activate();
        });

        using var looking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = LookAsync();
        (string? Root, bool Stop) answer;
        try
        {
            using (ct.Register(() => dispatcher.InvokeAsync(() => dialog?.Close())))
                answer = await answered.Task;
        }
        finally
        {
            looking.Cancel();
        }
        ct.ThrowIfCancellationRequested();
        if (answer.Stop)
            throw new OperationCanceledException("The restore was stopped.");
        return answer.Root;

        async Task LookAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), looking.Token);
                    if (await Task.Run(() => DiscPrompting.Find(needed, simulated), looking.Token) is { } root)
                    {
                        await dispatcher.InvokeAsync(() => dialog?.Found(root));
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    };
}

/// <summary>Telling whether a drive, or a folder, holds the disc a restore asks for.</summary>
internal static class DiscPrompting
{
    /// <summary>
    /// The root of the disc <paramref name="needed"/> asks for: an optical
    /// drive's that holds it, or, with <paramref name="simulated"/>, a simulated
    /// disc's on its shelf (each session a folder of its own there, so one that
    /// holds the file the restore reads, when it names one); null when none does.
    /// </summary>
    public static string? Find(DiscNeeded needed, SimulatedDiscBurner? simulated)
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            string label;
            try
            {
                if (drive.DriveType != DriveType.CDRom || !drive.IsReady)
                    continue;
                label = drive.VolumeLabel;
            }
            catch (IOException)
            {
                continue;
            }
            string root = drive.RootDirectory.FullName;
            if (Holds(needed, root, label) is null)
                return root;
        }
        if (simulated is not null)
        {
            foreach (string root in simulated.GetAllDiscPaths())
            {
                if (Holds(needed, root, label: null) is null
                    && (needed.AFile is null || File.Exists(Path.Combine(root, needed.AFile))))
                    return root;
            }
        }
        return null;
    }

    /// <summary>
    /// Null if the disc, or folder, at <paramref name="root"/> is the one
    /// <paramref name="needed"/> asks for, else why not. Its identity file names
    /// that disc; or, with none (a folder its files were copied to without it, a
    /// simulated disc's later session, a disc burned before discs carried one),
    /// it holds the file the restore reads off it, or, with none to name, has the
    /// disc's label (<paramref name="label"/>, a drive's; null for a folder).
    /// </summary>
    public static string? Holds(DiscNeeded needed, string root, string? label)
    {
        if (DiscIdentity.ReadAt(root) is { } named)
            return string.Equals(named.Disc, needed.PhysicalDiscId, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"{root} holds another disc, not {needed.Label} (every set's discs are numbered from Disc-001).";
        if (needed.AFile is { } file)
            return File.Exists(Path.Combine(root, file))
                ? null
                : $"{root} does not hold {needed.Label}'s files: there is no {file} in it.";
        return label is not null && string.Equals(label, needed.Label, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{root} is not {needed.Label}.";
    }
}
