using System.Linq;
namespace LithicBackup.Core.Models;

/// <summary>
/// Represents a node in the source directory tree with tristate selection.
/// </summary>
public class SourceSelection
{
    // WITHDRAWN: a model-level tristate "repair" that promoted a partial
    // directory to fully-selected when every child it *listed* was selected.
    //
    // It shipped in 1.3.1 and had to be pulled the same day. The saved model
    // holds only the nodes the user has touched, so a partial parent's listed
    // children are NOT the complete set: C:\ was stored partial with 6 listed
    // children, all selected, while the volume has 64 subdirectories. Promoting
    // it to selected silently added all 64 to a backup set.
    //
    // The reasoning that justified it - "an unlisted child inherits its parent,
    // so every-listed-child-selected cannot conceal an exclusion" - is exactly
    // backwards under a partial parent, where unlisted children are excluded by
    // definition. Reconciling a tristate UPWARD from a partial list can only
    // ever over-select, and over-selecting a source is a data-volume and
    // privacy problem, not a cosmetic one.
    //
    // Anything attempted here again must only ever narrow a selection
    // (selected -> partial when a listed child is excluded), never widen it,
    // and must be tested against a node whose children are a strict subset of
    // what is on disk.

    /// <summary>Full path to this file or directory.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Whether this is a directory (true) or file (false).</summary>
    public bool IsDirectory { get; set; }

    /// <summary>
    /// Selection state: true = included, false = excluded, null = partially included
    /// (some children included, some not).
    /// </summary>
    public bool? IsSelected { get; set; }

    /// <summary>
    /// For directories: whether new subdirectories added in the future should be
    /// automatically included in backups.
    /// </summary>
    public bool AutoIncludeNewSubdirectories { get; set; } = true;

    /// <summary>
    /// Whether this directory node was expanded in the TreeView when the
    /// selection was last saved.  Persisted so the UI can restore the same
    /// expansion state instead of expanding every ancestor of a selected node.
    /// </summary>
    public bool IsExpanded { get; set; }

    /// <summary>Child nodes (subdirectories and files).</summary>
    public List<SourceSelection> Children { get; set; } = [];

    /// <summary>
    /// Collect the minimal set of directory paths that cover every selected
    /// file or directory in the tree. Used to scope file-system watchers (and
    /// change-relevance checks) to the directories the user actually selected,
    /// rather than watching whole drive roots.
    /// </summary>
    /// <remarks>
    /// Walks the tree by selection state:
    /// <list type="bullet">
    ///   <item><c>IsSelected == false</c> — skip the subtree entirely.</item>
    ///   <item><c>IsSelected == true</c> on a directory — add its path and stop
    ///         descending (the whole subtree is included). Unless it lists children
    ///         and auto-include-new is off: then it covers only those children
    ///         (<see cref="IncludesUnlistedDescendants"/>), and is descended like a
    ///         partial directory.</item>
    ///   <item><c>IsSelected == true</c> on a file — add its containing directory.</item>
    ///   <item><c>IsSelected == null</c> (partial) — descend into children. Unless
    ///         auto-include-new is on: then its unlisted descendants are in
    ///         (<see cref="IncludesUnlistedDescendants"/>), so it is added and not
    ///         descended. A watcher has to see the folders it would adopt, and a
    ///         set whose only entries on a drive are such a folder still needs that
    ///         drive's journal read.</item>
    /// </list>
    ///
    /// <para><b>Coarsening a selected file to its directory is lossy, and only
    /// appropriate for watching.</b> One ticked file at <c>D:\registrybackup.reg</c>
    /// yields the root <c>D:\</c>, and the minimal-root reduction below then drops
    /// EVERY other <c>D:\…</c> entry as "already covered" — so the result claims
    /// the whole drive is covered when almost none of it is. That is harmless for
    /// a file-system watcher (it just watches more than it needs) and wrong for
    /// anything asking "what does this selection actually cover".
    /// Use <see cref="CollectCoveredEntries"/> for that.</para>
    /// </remarks>
    public static List<string> CollectSelectedRoots(IEnumerable<SourceSelection> roots)
        => Collect(roots, forWatching: true);

    /// <summary>
    /// The entries this selection actually covers, with a selected FILE returned
    /// as the file itself rather than its directory.
    ///
    /// <para>This is what a coverage diff needs. <see cref="CollectSelectedRoots"/>
    /// coarsens a file to its parent, which made one stale ticked file at the root
    /// of a drive absorb every folder on it: comparing the before/after trees then
    /// produced NO added roots however many folders were ticked, and the
    /// "back up what you just added" prompt never appeared. A file path cannot
    /// swallow anything here, because nothing is prefixed by
    /// <c>"somefile.ext\"</c>.</para>
    /// </summary>
    public static List<string> CollectCoveredEntries(IEnumerable<SourceSelection> roots)
        => Collect(roots, forWatching: false);

    /// <param name="forWatching">True for <see cref="CollectSelectedRoots"/>: a
    /// selected file stands for its directory, and a partial folder that
    /// auto-includes new ones is a root of its own.</param>
    private static List<string> Collect(
        IEnumerable<SourceSelection> roots, bool forWatching)
    {
        var result = new List<string>();
        CollectSelectedRootsRecursive(roots, result, forWatching);

        // De-duplicate and drop any directory already covered by an ancestor in
        // the result (e.g. a watched file's parent that sits under a watched dir).
        var distinct = result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToList();

        var minimal = new List<string>();
        foreach (var path in distinct)
        {
            bool covered = minimal.Any(existing =>
            {
                var prefix = existing.TrimEnd('\\') + "\\";
                return path.Equals(existing, StringComparison.OrdinalIgnoreCase)
                       || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            });
            if (!covered)
                minimal.Add(path);
        }

        return minimal;
    }

    private static void CollectSelectedRootsRecursive(
        IEnumerable<SourceSelection> nodes, List<string> result,
        bool forWatching)
    {
        foreach (var node in nodes)
        {
            if (node.IsSelected == false)
                continue;

            // Ticked, but backing up only the children it lists (auto-include off):
            // the scanner treats it exactly like a partial folder, so collect it the
            // same way. Claiming the whole folder here made every folder ticked
            // beneath it look already covered - the "back up what you just added"
            // offer never came - and made the Worker watch all of it.
            if (node.IsSelected == true && node.IsDirectory && node.Children.Count > 0
                && !IncludesUnlistedDescendants(node))
            {
                CollectSelectedRootsRecursive(node.Children, result, forWatching);
                continue;
            }

            // Partial, but taking in anything new beneath it: for watching, the
            // whole folder (see CollectSelectedRoots).
            if (forWatching && node.IsSelected == null && IncludesUnlistedDescendants(node))
            {
                result.Add(node.Path);
                continue;
            }

            if (node.IsSelected == true)
            {
                if (node.IsDirectory)
                {
                    result.Add(node.Path);
                }
                else if (forWatching)
                {
                    var dir = System.IO.Path.GetDirectoryName(node.Path);
                    if (!string.IsNullOrEmpty(dir))
                        result.Add(dir);
                }
                else
                {
                    // The file itself: coarsening it to its parent would claim
                    // the whole parent is covered. See CollectCoveredEntries.
                    result.Add(node.Path);
                }

                // Fully-selected subtree — no need to descend further.
                continue;
            }

            // IsSelected == null → partially selected; descend into children.
            if (node.IsDirectory)
                CollectSelectedRootsRecursive(node.Children, result, forWatching);
        }
    }

    /// <summary>
    /// Determine whether an absolute file path would be included by this
    /// selection tree, mirroring the inclusion logic of the file scanner.
    /// Used by the continuous-backup path, which is handed changed paths
    /// directly (from the USN journal) and must apply the same selection
    /// semantics the scanner would, without enumerating the whole tree.
    /// </summary>
    /// <remarks>
    /// Mirrors <c>FileScanner.ScanNode</c>:
    /// <list type="bullet">
    ///   <item>A node with <c>IsSelected == false</c> excludes its whole subtree.</item>
    ///   <item>A file node is included unless explicitly deselected.</item>
    ///   <item>A directory follows explicit child selections; an unlisted
    ///         descendant is included per <see cref="IncludesUnlistedDescendants"/>
    ///         (auto-include-new applies to partially-selected directories too).</item>
    /// </list>
    /// Glob/extension exclusions are applied separately by the backup service.
    /// </remarks>
    public static bool IsPathIncluded(IEnumerable<SourceSelection> roots, string filePath)
    {
        foreach (var root in roots)
        {
            if (NodeContains(root, filePath))
                return EvaluateNode(root, filePath);
        }
        return false;
    }

    /// <summary>
    /// Whether a path is a node's own, or beneath it. Asked of every child at each
    /// level on the way to a path, so it allocates nothing.
    /// </summary>
    private static bool NodeContains(SourceSelection node, string filePath)
    {
        var folder = node.Path.AsSpan().TrimEnd('\\');
        return node.IsDirectory && filePath.Length > folder.Length
            ? filePath[folder.Length] == '\\'
              && filePath.AsSpan().StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            : string.Equals(node.Path, filePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the selection leaves out everything at and beneath a directory, so
    /// that a scan need not enter it. Decided on the safe side: no, when something
    /// beneath it is listed.
    /// </summary>
    public static bool LeavesOutDirectory(IReadOnlyList<SourceSelection> roots, string directory)
    {
        SourceSelection? above = null;   // the deepest node that contains it
        var level = roots;
        while (level.FirstOrDefault(n => n.IsDirectory && NodeContains(n, directory)) is { } node)
        {
            if (node.IsSelected == false)
                return true;
            if (string.Equals(node.Path.TrimEnd('\\'), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return false;
            above = node;
            level = node.Children;
        }
        // Not listed: it goes as its parent has what it does not list - unless the
        // tree lists something in it without listing it.
        var itself = new SourceSelection { Path = directory, IsDirectory = true };
        return !level.Any(n => NodeContains(itself, n.Path))
               && (above is null || !IncludesUnlistedDescendants(above));
    }

    /// <summary>
    /// Whether two selections are the same choices: the same entries, ticked the
    /// same way. In whatever order (the editor lists them as its tree does, the
    /// Worker adds a folder it pins at the end), and however the editor last showed
    /// them (<see cref="IsExpanded"/>).
    /// </summary>
    public static bool SameChoices(IReadOnlyList<SourceSelection> a, IReadOnlyList<SourceSelection> b)
    {
        if (a.Count != b.Count)
            return false;
        Dictionary<string, SourceSelection>? ofB = null;   // by path, once the order differs
        for (int i = 0; i < a.Count; i++)
        {
            var other = b[i];
            if (!string.Equals(a[i].Path, other.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (ofB is null)
                {
                    ofB = new(StringComparer.OrdinalIgnoreCase);
                    // A path listed twice: one of the two would go uncompared.
                    if (!b.All(n => ofB.TryAdd(n.Path, n))
                        || a.DistinctBy(n => n.Path, StringComparer.OrdinalIgnoreCase).Count() != a.Count)
                        return false;
                }
                if (!ofB.TryGetValue(a[i].Path, out other))
                    return false;
            }
            if (a[i].IsDirectory != other.IsDirectory
                || a[i].IsSelected != other.IsSelected
                || a[i].AutoIncludeNewSubdirectories != other.AutoIncludeNewSubdirectories
                || !SameChoices(a[i].Children, other.Children))
                return false;
        }
        return true;
    }

    private static bool EvaluateNode(SourceSelection node, string filePath)
    {
        if (node.IsSelected == false)
            return false;

        if (!node.IsDirectory)
            return string.Equals(node.Path, filePath, StringComparison.OrdinalIgnoreCase);

        // Directory node that contains filePath — follow the governing child.
        foreach (var child in node.Children)
        {
            if (NodeContains(child, filePath))
                return EvaluateNode(child, filePath);
        }

        // No explicit child governs filePath: it's an unlisted descendant.
        return IncludesUnlistedDescendants(node);
    }

    /// <summary>
    /// Whether a directory node backs up descendants that aren't explicitly listed
    /// among its children (newly-created folders/files, or entries the user never
    /// individually decided on). The single source of truth shared by the scanner
    /// (<c>FileScanner.ScanNode</c>), the continuous-backup predicate
    /// (<see cref="IsPathIncluded"/>), and orphan detection, so all three agree on
    /// what a partially-selected auto-include directory covers.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>Excluded (<c>IsSelected == false</c>) or a file node — never.</item>
    ///   <item>Fully selected with no child overrides — always (the whole subtree
    ///         is in, regardless of the auto-include flag).</item>
    ///   <item>Otherwise (fully selected with some overrides, or partially selected)
    ///         — only when <see cref="AutoIncludeNewSubdirectories"/> is on. This is
    ///         what makes "back up D:\ except these few folders, and auto-include
    ///         anything new" work on a partially-selected root.</item>
    /// </list>
    /// </remarks>
    public static bool IncludesUnlistedDescendants(SourceSelection node)
    {
        if (node.IsSelected == false || !node.IsDirectory)
            return false;

        if (node.IsSelected == true && node.Children.Count == 0)
            return true;

        return node.AutoIncludeNewSubdirectories;
    }

    /// <summary>
    /// Promote a directory that is currently included <em>only</em> via a
    /// parent's auto-include-new rule into an explicit, checked selection entry —
    /// exactly as if the user had ticked it themselves in the editor. Used by the
    /// continuous-backup worker when it discovers a newly-created folder under a
    /// partially-selected, auto-include-on parent, so the folder's membership
    /// becomes <em>persisted</em> and survives the user later turning auto-include
    /// off (a live-rule-only folder would silently drop out of scope at that point).
    /// </summary>
    /// <remarks>
    /// No-ops (returns <c>false</c>, leaving the tree untouched) when the directory
    /// is not covered by the tree at all, is already an explicit entry, or is
    /// already permanently covered by a fully-selected ancestor (a fully-selected
    /// childless directory means "the whole subtree is in" regardless of the
    /// auto-include flag, so nothing needs pinning). It only mutates the tree when
    /// the directory is a genuine unlisted auto-include descendant.
    ///
    /// Intermediate directories between the governing ancestor and the target are
    /// materialised as partial (<c>IsSelected == null</c>) nodes so their own
    /// unlisted descendants keep the same coverage they had via the rule; the
    /// target itself becomes <c>IsSelected == true</c>. Every created node inherits
    /// the governing ancestor's <see cref="AutoIncludeNewSubdirectories"/> value, so
    /// the freshly-pinned subtree behaves identically to the rule it replaces.
    /// </remarks>
    /// <param name="roots">The set's top-level selection nodes (mutated in place).</param>
    /// <param name="directoryPath">Absolute path of the directory to pin.</param>
    /// <returns><c>true</c> if the tree was modified and should be persisted.</returns>
    public static bool MaterializeDirectory(IReadOnlyList<SourceSelection> roots, string directoryPath)
    {
        foreach (var root in roots)
        {
            if (NodeContains(root, directoryPath))
                return MaterializeInNode(root, directoryPath);
        }
        return false;
    }

    private static bool MaterializeInNode(SourceSelection node, string directoryPath)
    {
        // The target is already an explicit node in the tree — nothing to add.
        if (string.Equals(node.Path, directoryPath, StringComparison.OrdinalIgnoreCase))
            return false;

        // Excluded subtree, or a file node that happens to prefix-match: not a
        // covered directory, so there is nothing to pin.
        if (node.IsSelected == false || !node.IsDirectory)
            return false;

        // Descend through the explicit child that governs the target, if any.
        foreach (var child in node.Children)
        {
            if (NodeContains(child, directoryPath))
                return MaterializeInNode(child, directoryPath);
        }

        // No explicit child governs the target: it is an unlisted descendant of
        // this node. If the whole subtree is already permanently included (a
        // fully-selected childless directory), or this node does not actually
        // cover unlisted descendants, there is nothing to pin.
        if (node.IsSelected == true && node.Children.Count == 0)
            return false;
        if (!node.AutoIncludeNewSubdirectories)
            return false;

        AddDescendantChain(node, directoryPath);
        return true;
    }

    /// <summary>
    /// Build the chain of explicit directory nodes from <paramref name="ancestor"/>
    /// down to <paramref name="directoryPath"/>, creating each missing intermediate
    /// directory as a partial node and the final target as a selected node. The
    /// caller guarantees no existing child of <paramref name="ancestor"/> governs
    /// the target, so the chain is built from scratch.
    /// </summary>
    private static void AddDescendantChain(SourceSelection ancestor, string directoryPath)
    {
        bool autoInclude = ancestor.AutoIncludeNewSubdirectories;

        var ancestorPath = ancestor.Path.TrimEnd('\\');
        var rest = directoryPath.Length > ancestorPath.Length
            ? directoryPath.Substring(ancestorPath.Length).Trim('\\')
            : string.Empty;
        var segments = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return;

        var current = ancestor;
        var accum = ancestorPath;
        for (int i = 0; i < segments.Length; i++)
        {
            accum = accum + "\\" + segments[i];
            bool isTarget = i == segments.Length - 1;

            var existing = current.Children.FirstOrDefault(c =>
                string.Equals(c.Path, accum, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                existing = new SourceSelection
                {
                    Path = accum,
                    IsDirectory = true,
                    // Intermediates stay partial (only the child on the path is
                    // decided); the target itself becomes an explicit inclusion.
                    IsSelected = isTarget ? true : null,
                    AutoIncludeNewSubdirectories = autoInclude,
                    Children = [],
                };
                current.Children.Add(existing);
            }
            else if (isTarget)
            {
                existing.IsSelected = true;
            }

            current = existing;
        }
    }

    /// <summary>
    /// Remove entries that lie inside folders the set excludes entirely and say no
    /// more than "included": pins <see cref="MaterializeDirectory"/> made for
    /// folders whose files can never be backed up, which a build creates by the
    /// thousand and every load of the set parses.
    /// </summary>
    /// <remarks>
    /// A node goes only when removing it changes what the tree includes for no
    /// path at all, now or after the exclusion rule is deleted: its parent
    /// includes unlisted descendants (<see cref="IncludesUnlistedDescendants"/>),
    /// and it and everything it lists include everything beneath them. An
    /// excluded entry, a folder that backs up only the children it lists, and
    /// anything under a parent that does not auto-include are choices, and stay;
    /// so does a folder left expanded in the editor, which records where the user
    /// looked. The one difference is the one pinning exists for: if the parent's
    /// auto-include is turned off later, these folders drop out with it.
    /// </remarks>
    /// <param name="roots">The set's top-level nodes, changed in place. A top-level
    /// node is never removed.</param>
    /// <param name="prunesDirectory">Whether every file beneath a directory is
    /// excluded, answered for that directory alone, as
    /// <c>DirectoryBackupService.BuildDirectoryPruneFilter</c> does. The walk tests
    /// each level itself.</param>
    /// <returns>How many nodes were removed, descendants included.</returns>
    public static int RemoveRedundantEntriesInExcludedFolders(
        IReadOnlyList<SourceSelection> roots, Func<string, bool> prunesDirectory)
        => RedundantEntries(roots, prunesDirectory, remove: true);

    /// <summary>
    /// How many nodes <see cref="RemoveRedundantEntriesInExcludedFolders"/> would
    /// remove, leaving the tree as it is.
    /// </summary>
    public static int CountRedundantEntriesInExcludedFolders(
        IReadOnlyList<SourceSelection> roots, Func<string, bool> prunesDirectory)
        => RedundantEntries(roots, prunesDirectory, remove: false);

    private static int RedundantEntries(
        IReadOnlyList<SourceSelection> roots, Func<string, bool> prunesDirectory, bool remove)
    {
        int found = 0;
        foreach (var root in roots)
        {
            if (!root.IsDirectory)
                continue;
            bool inside = IsInsidePrunedDirectory(root.Path, prunesDirectory);
            found += RedundantChildren(root, inside, prunesDirectory, remove);
        }
        return found;
    }

    private static int RedundantChildren(
        SourceSelection parent, bool parentInside, Func<string, bool> prunesDirectory, bool remove)
    {
        if (parent.Children.Count == 0)
            return 0;

        // Removing children cannot change this. It is false exactly where the
        // children matter to the parent: an excluded folder, a partial folder
        // without auto-include, and a ticked folder that backs up only the
        // children it lists.
        bool parentIncludesUnlisted = IncludesUnlistedDescendants(parent);

        int removed = 0;
        for (int i = parent.Children.Count - 1; i >= 0; i--)
        {
            var child = parent.Children[i];
            string childDirectory = child.IsDirectory
                ? child.Path
                : System.IO.Path.GetDirectoryName(child.Path) ?? child.Path;
            bool inside = parentInside
                          || IsInsidePrunedDirectory(childDirectory, prunesDirectory, stopBefore: parent.Path);

            if (inside && parentIncludesUnlisted && IncludesEverythingBeneath(child))
            {
                removed += CountNodes(child);
                if (remove)
                    parent.Children.RemoveAt(i);
            }
            else if (child.IsDirectory)
            {
                removed += RedundantChildren(child, inside, prunesDirectory, remove);
            }
        }
        return removed;
    }

    /// <summary>
    /// Whether a directory lies inside a subtree whose every file is excluded:
    /// <paramref name="prunesDirectory"/> holds for it or for a directory above it.
    /// A prune filter answers only for the directory it is handed (a
    /// <c>**/debug/**</c> rule prunes <c>…\debug</c>, not <c>…\debug\sub</c>),
    /// which a top-down scan needs; anything that meets a deep path directly,
    /// such as the Worker with a folder the journal reports as new, needs this.
    /// </summary>
    /// <param name="directory">An absolute directory path.</param>
    /// <param name="prunesDirectory">Whether every file beneath one directory is
    /// excluded, as <c>DirectoryBackupService.BuildDirectoryPruneFilter</c> answers.</param>
    /// <param name="stopBefore">A directory above <paramref name="directory"/> already
    /// known not to be inside a pruned subtree, where the walk stops; null walks to
    /// the volume root. Testing every level below it keeps the answer right for a
    /// tree that lists a node without its intermediate folders.</param>
    public static bool IsInsidePrunedDirectory(
        string directory, Func<string, bool> prunesDirectory, string? stopBefore = null)
    {
        for (string? dir = directory; !string.IsNullOrEmpty(dir); dir = System.IO.Path.GetDirectoryName(dir))
        {
            if (stopBefore is not null
                && string.Equals(dir.TrimEnd('\\'), stopBefore.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return false;
            if (prunesDirectory(dir))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a node and every node it lists include every path beneath them, and
    /// none is left expanded in the editor, so that, under a parent that includes
    /// unlisted descendants, the node records nothing the parent does not already say.
    /// </summary>
    private static bool IncludesEverythingBeneath(SourceSelection node)
    {
        if (!node.IsDirectory)
            return node.IsSelected == true;
        if (node.IsExpanded || !IncludesUnlistedDescendants(node))
            return false;
        foreach (var child in node.Children)
        {
            if (!IncludesEverythingBeneath(child))
                return false;
        }
        return true;
    }

    private static int CountNodes(SourceSelection node)
    {
        int count = 1;
        foreach (var child in node.Children)
            count += CountNodes(child);
        return count;
    }
}
