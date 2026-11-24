using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Infrastructure.Diagnostics;

namespace LithicBackup.Services;

/// <summary>Showing a prompt that a run on another thread waits on (a blank disc, a disc to restore from).</summary>
internal static class ModelessPrompt
{
    /// <summary>The simulated burner <paramref name="burner"/> is, or stands in for; null for a real one.</summary>
    public static SimulatedDiscBurner? SimulatedOf(IDiscBurner burner) => burner switch
    {
        SwitchableDiscBurner { UseSimulated: true } switchable => switchable.Simulated,
        SimulatedDiscBurner sim => sim,
        _ => null,
    };

    /// <summary>
    /// Show the dialog <paramref name="make"/> makes (given how to answer) on the
    /// UI thread, modelessly, and wait for its answer. It is owned by the main
    /// window when that is shown (never by a task window, which closing would
    /// close it with), else stands alone with a taskbar button of its own.
    /// <paramref name="whileOpen"/>, given the dialog and a token cancelled once
    /// it is answered, runs meanwhile; the answer is not held up by it (a look
    /// in a drive spinning up can take seconds), and its token's source lives
    /// until it ends. The run's own cancel (<paramref name="ct"/>) closes the
    /// dialog, whose answer is then what closing it gives.
    /// </summary>
    public static async Task<TAnswer> AskAsync<TDialog, TAnswer>(
        Func<Action<TAnswer>, TDialog> make, Func<TDialog, CancellationToken, Task>? whileOpen, CancellationToken ct)
        where TDialog : Window
    {
        var answered = new TaskCompletionSource<TAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Application.Current.Dispatcher;
        TDialog? dialog = null;
        await dispatcher.InvokeAsync(() =>
        {
            dialog = make(answer => answered.TrySetResult(answer));
            if (Application.Current.MainWindow is { IsVisible: true } main)
                dialog.Owner = main;
            else
                dialog.ShowInTaskbar = true;
            dialog.Show();
            dialog.Activate();
        });

        var open = new CancellationTokenSource();
        var watching = whileOpen?.Invoke(dialog!, open.Token) ?? Task.CompletedTask;
        try
        {
            using (ct.Register(() => dispatcher.InvokeAsync(() => dialog?.Close())))
                return await answered.Task;
        }
        finally
        {
            open.Cancel();
            _ = watching.ContinueWith(ended =>
            {
                open.Dispose();
                if (ended.Exception is { } failed)
                    CrashLogger.Log(failed, "GUI: a prompt's look while it was open");
            }, TaskScheduler.Default);
        }
    }
}
