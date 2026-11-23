using System.Windows;
using LithicBackup.Core.Interfaces;

namespace LithicBackup.Services;

/// <summary>Asking the user, for a run on another thread, to put a blank disc in the drive.</summary>
public static class BlankDiscPrompt
{
    /// <summary>
    /// A <see cref="BlankDiscRequest"/> that asks in a message box on the UI
    /// thread: OK once the disc is in, Cancel to stop the run.
    /// </summary>
    public static BlankDiscRequest Create() => (discNumber, discsInRun, reason) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
            MessageBox.Show(
                Application.Current.MainWindow!,
                $"{reason}\n\nPut a blank disc in the drive for disc {discNumber}"
                + (discsInRun > 1 ? $" of {discsInRun}" : "") + ", then press OK.",
                "Blank disc needed",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information) == MessageBoxResult.OK).Task;
}
