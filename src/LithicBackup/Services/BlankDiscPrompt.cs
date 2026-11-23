using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Views;

namespace LithicBackup.Services;

/// <summary>Asking the user, for a run on another thread, to put a blank disc in the drive.</summary>
public static class BlankDiscPrompt
{
    /// <summary>
    /// A <see cref="BlankDiscRequest"/> that asks in a <see cref="BlankDiscDialog"/>
    /// on the UI thread: OK once the disc is in, Cancel to stop the run; the run's
    /// own cancel closes it as Cancel. It is owned by the main window when that
    /// is shown (never by a task window, which closing would close it with and
    /// stop the run), else stands alone with a taskbar button of its own. When
    /// <paramref name="burner"/> (the run's) is the simulated one, OK puts a blank
    /// disc in each of its drives, there being no disc for the user to insert.
    /// </summary>
    public static BlankDiscRequest Create(IDiscBurner burner) => async (label, discOfRun, discsInRun, reason, ct) =>
    {
        var simulated = burner switch
        {
            SwitchableDiscBurner { UseSimulated: true } switchable => switchable.Simulated,
            SimulatedDiscBurner sim => sim,
            _ => null,
        };
        string ask = $"Put a blank disc in the drive for {label}"
            + (discsInRun > 1 ? $" (disc {discOfRun} of {discsInRun} this run burns)" : "")
            + ", then press OK.";

        var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Application.Current.Dispatcher;
        BlankDiscDialog? dialog = null;
        await dispatcher.InvokeAsync(() =>
        {
            dialog = new BlankDiscDialog(reason, ask, simulated is not null);
            if (Application.Current.MainWindow is { IsVisible: true } main)
                dialog.Owner = main;
            else
                dialog.ShowInTaskbar = true;
            dialog.Answered += ok => answered.TrySetResult(ok);
            dialog.Show();
            dialog.Activate();
        });
        bool ok;
        using (ct.Register(() => dispatcher.InvokeAsync(() => dialog?.Close())))
            ok = await answered.Task;
        if (ok && simulated is not null)
            foreach (var recorderId in simulated.GetRecorderIds())
                simulated.InsertBlankDisc(recorderId);
        return ok;
    };
}
