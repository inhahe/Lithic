using System.IO;
using System.Windows;
using LithicBackup.Core.Interfaces;
using LithicBackup.Services;

namespace LithicBackup.Views;

/// <summary>
/// Asks for a disc a restore needs, while the disc is looked for (see
/// <see cref="DiscInsertPrompt"/>). Shown modelessly, like
/// <see cref="BlankDiscDialog"/>, so a restore waiting for a disc never blocks
/// the rest of the app. <see cref="Answered"/> says how it ended: the disc's
/// root (found, or a folder given), null to skip the disc (Skip, or the window
/// closed), or that the restore is to stop.
/// </summary>
public partial class InsertDiscDialog : Window
{
    private readonly DiscNeeded _needed;
    private bool _answered;

    /// <param name="needed">The disc asked for.</param>
    /// <param name="looking">Where it is looked for, said while it is.</param>
    public InsertDiscDialog(DiscNeeded needed, string looking)
    {
        InitializeComponent();
        _needed = needed;
        AskText.Text = $"Put {needed.Label} in a drive: {needed.Files:N0} of this restore's "
            + $"file{(needed.Files == 1 ? " is" : "s are")} on it.";
        StatusText.Text = looking;
        if (needed.Problem is { } problem)
        {
            ShowProblem(problem);
            _givenProblem = true;
        }
        Closed += (_, _) => Answer(null, stop: false);
    }

    /// <summary>Raised exactly once: the disc's root, or null to skip it; with stop, the restore is to stop.</summary>
    public event Action<string?, bool>? Answered;

    /// <summary>The disc was found at <paramref name="root"/>: answer with it, unless answered already (skipped meanwhile).</summary>
    public void Found(string root)
    {
        if (_answered)
            return;
        Answer(root, stop: false);
        Close();
    }

    /// <summary>
    /// Take <paramref name="folder"/>, given as the disc's: answered with, unless
    /// it does not hold it (<see cref="DiscPrompting.Holds"/>: another disc's,
    /// or not enough of the paths the restore reads off it), which is said.
    /// </summary>
    internal void UseFolder(string folder)
    {
        if (DiscPrompting.Holds(_needed, folder, DiscIdentity.VolumeLabelOf(folder)) is { } why)
        {
            ShowProblem(why);
            _givenProblem = true;
            return;
        }
        Answer(folder, stop: false);
        Close();
    }

    // Whether the problem said is with what was given (a folder, or an answer
    // the restore found wrong): kept until a look has something to say of the
    // drives.
    private bool _givenProblem;

    /// <summary>
    /// What the latest look in the drives saw: why the disc in one is not the
    /// one asked for (said in place of what was), or nothing to say (a problem
    /// said of the drives, then past, is no longer said).
    /// </summary>
    public void Looked(string? refused)
    {
        if (_answered)
            return;
        if (refused is not null)
        {
            ShowProblem(refused);
            _givenProblem = false;
        }
        else if (!_givenProblem)
        {
            ProblemText.Text = "";
            ProblemText.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowProblem(string problem)
    {
        ProblemText.Text = problem;
        ProblemText.Visibility = Visibility.Visible;
    }

    private void Answer(string? root, bool stop)
    {
        if (_answered)
            return;
        _answered = true;
        Answered?.Invoke(root, stop);
    }

    private void OnUseFolder(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = $"The folder {_needed.Label}'s files are in",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && Directory.Exists(dialog.SelectedPath))
            UseFolder(dialog.SelectedPath);
    }

    internal void OnSkip(object sender, RoutedEventArgs e)
    {
        Answer(null, stop: false);
        Close();
    }

    internal void OnStop(object sender, RoutedEventArgs e)
    {
        Answer(null, stop: true);
        Close();
    }
}
