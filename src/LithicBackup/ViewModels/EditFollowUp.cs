using LithicBackup.Core.Models;

namespace LithicBackup.ViewModels;

/// <summary>
/// What a saved edit of a set leaves to be offered on its backup: the copies of
/// folders it dropped to remove, the files of folders it added to back up, and the
/// earlier versions its retention settings no longer keep to remove. Offered as the
/// editor closes, or, when other work holds the set then, by a link on its row once
/// that is over (<see cref="BackupSetRowViewModel.FollowUp"/>).
/// </summary>
/// <param name="Before">The set's selection as it was before the edit.</param>
/// <param name="ChangedPaths">The entries whose ticks the edit changed, as the editor recorded them.</param>
/// <param name="RetentionBefore">The retention settings before it, as <c>MainViewModel.RetentionSignature</c> gives them.</param>
internal sealed record EditFollowUp(
    IReadOnlyList<SourceSelection> Before,
    IReadOnlyCollection<string> ChangedPaths,
    string RetentionBefore)
{
    /// <summary>
    /// This edit and an earlier one still to be offered, as one: from before the
    /// earlier to what is saved after this.
    /// </summary>
    public EditFollowUp Since(EditFollowUp? earlier) => earlier is null
        ? this
        : new EditFollowUp(earlier.Before,
            earlier.ChangedPaths.Union(ChangedPaths, StringComparer.OrdinalIgnoreCase).ToList(),
            earlier.RetentionBefore);
}
