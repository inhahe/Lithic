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
    /// on the UI thread, over the app's active window: OK once the disc is in,
    /// Cancel to stop the run. When <paramref name="burner"/> (the run's) is the
    /// simulated one, OK puts a blank disc in each of its drives, there being no
    /// disc for the user to insert.
    /// </summary>
    public static BlankDiscRequest Create(IDiscBurner burner) => async (label, discOfRun, discsInRun, reason) =>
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
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                ?? Application.Current.MainWindow;
            var dialog = new BlankDiscDialog(reason, ask, simulated is not null);
            if (owner is not null && owner.IsVisible)
                dialog.Owner = owner;
            dialog.Answered += ok => answered.TrySetResult(ok);
            dialog.Show();
            dialog.Activate();
        });
        bool ok = await answered.Task;
        if (ok && simulated is not null)
            foreach (var recorderId in simulated.GetRecorderIds())
                simulated.InsertBlankDisc(recorderId);
        return ok;
    };
}
