using System.Windows;

namespace LithicBackup.Views;

/// <summary>
/// Asks for a blank disc in the drive. Shown modelessly, like
/// <see cref="FailureDialog"/>, so one run waiting for a disc never blocks the
/// other sets' panels. <see cref="Answered"/> says whether the disc is in (OK)
/// or the run is to stop (Cancel, or the window closed).
/// </summary>
public partial class BlankDiscDialog : Window
{
    private bool _answered;

    /// <param name="reason">Why the disc in the drive will not do.</param>
    /// <param name="ask">What to insert, naming the disc.</param>
    /// <param name="simulated">Whether OK inserts a simulated disc, there being no drive to put one in.</param>
    public BlankDiscDialog(string reason, string ask, bool simulated)
    {
        InitializeComponent();
        ReasonText.Text = reason;
        AskText.Text = ask;
        if (simulated)
            SimulatedText.Visibility = Visibility.Visible;
        Closed += (_, _) => Answer(false);
    }

    /// <summary>Raised exactly once: true for OK, false for Cancel or the window closed.</summary>
    public event Action<bool>? Answered;

    private void Answer(bool ok)
    {
        if (_answered)
            return;
        _answered = true;
        Answered?.Invoke(ok);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Answer(true);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Answer(false);
        Close();
    }
}
