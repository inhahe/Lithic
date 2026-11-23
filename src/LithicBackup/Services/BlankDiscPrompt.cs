using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;

namespace LithicBackup.Services;

/// <summary>Asking the user, for a run on another thread, to put a blank disc in the drive.</summary>
public static class BlankDiscPrompt
{
    /// <summary>
    /// A <see cref="BlankDiscRequest"/> that asks in a message box on the UI
    /// thread: OK once the disc is in, Cancel to stop the run. When
    /// <paramref name="burner"/> (the run's) is the simulated one, OK puts a blank
    /// disc in each of its drives, there being no disc for the user to insert.
    /// </summary>
    public static BlankDiscRequest Create(IDiscBurner burner) => async (discNumber, discsInRun, reason) =>
    {
        var simulated = burner switch
        {
            SwitchableDiscBurner { UseSimulated: true } switchable => switchable.Simulated,
            SimulatedDiscBurner sim => sim,
            _ => null,
        };
        string message = $"{reason}\n\nPut a blank disc in the drive for disc {discNumber}"
            + (discsInRun > 1 ? $" of {discsInRun}" : "") + ", then press OK."
            + (simulated is not null ? "\n\n(Simulated burner: OK inserts a blank simulated disc.)" : "");
        bool ok = await Application.Current.Dispatcher.InvokeAsync(() =>
            MessageBox.Show(
                Application.Current.MainWindow!,
                message,
                "Blank disc needed",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information) == MessageBoxResult.OK).Task;
        if (ok && simulated is not null)
            foreach (var recorderId in simulated.GetRecorderIds())
                simulated.InsertBlankDisc(recorderId);
        return ok;
    };
}
