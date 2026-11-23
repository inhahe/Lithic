using LithicBackup.Core.Interfaces;
using LithicBackup.Views;

namespace LithicBackup.Services;

/// <summary>Asking the user, for a run on another thread, to put a blank disc in the drive.</summary>
public static class BlankDiscPrompt
{
    /// <summary>
    /// A <see cref="BlankDiscRequest"/> that asks in a <see cref="BlankDiscDialog"/>
    /// on the UI thread (<see cref="ModelessPrompt.AskAsync"/>): OK once the disc
    /// is in, Cancel to stop the run; the run's own cancel closes it as Cancel.
    /// When <paramref name="burner"/> (the run's) is the simulated one, OK puts a
    /// blank disc in each of its drives, there being no disc for the user to
    /// insert.
    /// </summary>
    public static BlankDiscRequest Create(IDiscBurner burner) => async (label, discOfRun, discsInRun, reason, ct) =>
    {
        var simulated = ModelessPrompt.SimulatedOf(burner);
        string ask = $"Put a blank disc in the drive for {label}"
            + (discsInRun > 1 ? $" (disc {discOfRun} of {discsInRun} this run burns)" : "")
            + ", then press OK.";
        bool ok = await ModelessPrompt.AskAsync<BlankDiscDialog, bool>(answer =>
        {
            var dialog = new BlankDiscDialog(reason, ask, simulated is not null);
            dialog.Answered += answer;
            return dialog;
        }, whileOpen: null, ct);
        if (ok && simulated is not null)
            foreach (var recorderId in simulated.GetRecorderIds())
                simulated.InsertBlankDisc(recorderId);
        return ok;
    };
}
