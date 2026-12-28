using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using LithicBackup.Core;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Services;

namespace LithicBackup.ViewModels;

/// <summary>
/// Shows directories in a backup set that are no longer covered by the
/// current source roots — either because the user removed them or because
/// the directory was deleted from disk.  Also auto-detects files matching
/// configured exclusion patterns and excess file versions that no longer
/// fit the retention tier rules.  Supports scanning for additional files
/// that match user-typed exclusion patterns so the user can purge them
/// from the catalog.
/// </summary>
public class OrphanedDirectoriesViewModel : ViewModelBase, IConfirmClose, IDisposable
{
    private readonly ICatalogRepository _catalog;
    private readonly BackupSet _backupSet;
    /// <summary>Destination directory for physical deletion. Null when the backup set has no target configured.</summary>
    private readonly string? _targetDir;

    /// <summary>
    /// Whether <see cref="_targetDir"/> was reachable at the last check.  This
    /// is CACHED rather than tested on demand because it is read from command
    /// CanExecute predicates, which WPF re-evaluates on every
    /// <c>CommandManager.RequerySuggested</c> — testing the filesystem there
    /// would put disk I/O (and, for a disconnected network target, a multi-second
    /// stall) on the UI thread many times a second.  Refreshed by
    /// <see cref="RefreshDestinationAvailability"/> at the start of every action
    /// that needs the destination, which is the moment the answer has to be right.
    /// </summary>
    private bool _destinationAvailable;

    /// <summary>Category cards per row; see <see cref="CategoryColumns"/>.</summary>
    private int _categoryColumns = 3;
    private bool _isLoading;
    private bool _isPurging;

    /// <summary>
    /// Cancellation for the running purge.  Lives for exactly one
    /// <see cref="PurgeSelected"/> call and is disposed in its finally.
    /// </summary>
    private CancellationTokenSource? _purgeCts;
    private bool _isScanningDestination;
    private string _summaryText = "Loading...";
    private string _exclusionPatterns = "";
    private string _destinationScanStatusText = "";
    private CleanupSortColumn _sortColumn = CleanupSortColumn.Name;
    private bool _sortAscending = true;

    /// <summary>Cached active files from the catalog, loaded once during init.</summary>
    private List<FileRecord>? _activeFiles;

    private string _purgeStatusText = "";
    private string _lastCleanupResultText = "";

    /// <summary>Catalog-vs-destination reconcile (flip stale filerefs, prune missing rows).</summary>
    private readonly CatalogReconcileService _reconcile;
    private bool _isReconciling;
    private string _reconcileStatusText = "";
    /// <summary>Dry-run result awaiting the user's "Apply" confirmation. Null until Analyze runs.</summary>
    private ReconcileReport? _reconcileReport;

    public event Action? DoneRequested;

    /// <summary>
    /// Holds the set's row in the main window while a purge runs, and shows its
    /// progress there; null outside the app (tests).
    /// </summary>
    public RowWorkHooks? RowWork { get; init; }

    /// <summary>
    /// When the catalog scan and the destination scan whose results are showing
    /// began. A purge leaves alone every file backed up since the earlier of
    /// the two (see the purge's re-check).
    /// </summary>
    private DateTime? _catalogScanStartedUtc;
    private DateTime? _destinationScanStartedUtc;

    /// <summary>
    /// Cancelled when the window has closed (<see cref="Dispose"/>). The scans stop
    /// with it - nobody will see their result, and their catalog reads hold the
    /// set's gate while they run. A purge has its own token and carries on.
    /// </summary>
    private readonly CancellationTokenSource _closed = new();

    /// <summary>
    /// The window showing this has closed: stop the catalog and destination scans.
    /// A purge carries on, as <see cref="ConfirmClose"/> told the user.
    /// </summary>
    public void Dispose() => _closed.Cancel();

    /// <summary>
    /// Closing mid-purge does not stop it, so say so first; it carries on, with
    /// its progress and result on the set's row in the main window.
    /// </summary>
    public bool ConfirmClose(bool canCancel)
    {
        if (!IsPurging || !canCancel)
            return true;
        var answer = System.Windows.MessageBox.Show(
            "The cleanup is still running.\n\n"
            + "If you close this window it carries on in the background, with its progress and "
            + "its result on the set's row in the main window. Close it anyway?",
            "Cleanup",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question,
            System.Windows.MessageBoxResult.No);
        return answer == System.Windows.MessageBoxResult.Yes;
    }

    public OrphanedDirectoriesViewModel(ICatalogRepository catalog, BackupSet backupSet)
    {
        _catalog = catalog;
        _backupSet = backupSet;
        _targetDir = backupSet.JobOptions?.BackupRoot();
        _reconcile = new CatalogReconcileService(catalog);
        RefreshDestinationAvailability();

        try
        {
            int saved = UserSettings.Load().CleanupCategoryColumns;
            _categoryColumns = saved < 1 ? 1 : (saved > 3 ? 3 : saved);
        }
        catch
        {
            // Keep the default of three.
        }

        Items = [];
        Categories = [];

        // Drive HasCategories off the collection itself rather than notifying at
        // each mutation site. There are two independent ones — the catalog scan
        // builds its categories off-thread and assigns them straight onto the
        // collection, while the purge and edit paths go through
        // RebuildCategories — and the scan is the one that matters most here, so
        // a per-site notification that missed it would leave the layout control
        // hidden exactly when results appeared. A third such path would be easy
        // to add and easy to forget; this cannot miss one.
        Categories.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCategories));
        // One operation at a time (IsBusy): each of these either writes the
        // catalog and the destination (Clean Selected, Apply) or reads them to
        // produce a list that the writers act on, and they all walk the same
        // drive: Clean Selected during Apply, or a scan during either, would act
        // on a list that is being changed under it.
        PurgeSelectedCommand = new RelayCommand(
            _ => PurgeSelected(),
            _ => !IsBusy && Categories.Any(c => c.HasCheckedItems));
        // Enabled only while a purge is actually running, and only once — a
        // second press has nothing left to do and the disabled button is the
        // feedback that the first one registered.
        CancelPurgeCommand = new RelayCommand(
            _ => CancelPurge(),
            _ => IsPurging && _purgeCts is { IsCancellationRequested: false });
        ScanCatalogCommand = new RelayCommand(
            _ => { if (!IsBusy) _ = LoadAsync(); },
            _ => !IsBusy);
        ScanExcludedCommand = new RelayCommand(
            _ => { if (!IsBusy) _ = ScanForExcludedAsync(); },
            _ => !IsBusy);
        ScanDestinationCommand = new RelayCommand(
            _ => { if (!IsBusy) _ = ScanDestinationAsync(); },
            _ => !IsBusy && _destinationAvailable);
        SortByNameCommand = new RelayCommand(_ => ToggleSort(CleanupSortColumn.Name));
        SortByFilesCommand = new RelayCommand(_ => ToggleSort(CleanupSortColumn.Files));
        SortBySizeCommand = new RelayCommand(_ => ToggleSort(CleanupSortColumn.Size));
        ReconcileAnalyzeCommand = new RelayCommand(
            _ => { if (!IsBusy) _ = ReconcileAnalyzeAsync(); },
            _ => !IsBusy && _destinationAvailable);
        ReconcileApplyCommand = new RelayCommand(
            _ => { if (!IsBusy) _ = ReconcileApplyAsync(); },
            _ => !IsBusy && _destinationAvailable && _reconcileReport?.HasChanges == true);
        CloseCommand = new RelayCommand(_ => DoneRequested?.Invoke());

        // The catalog classification (read every record + group/classify into
        // the removed/deleted/excluded/excess-version categories) is a
        // synchronous multi-second SQLite scan on large sets.  It is NOT needed
        // when the user only wants to scan the destination filesystem or
        // reconcile, so it is now an explicit action (ScanCatalogCommand)
        // rather than an automatic load on open.  Destination scan and reconcile
        // load whatever catalog data they need themselves; the manual
        // exclusion-pattern scan lazily runs the catalog load first.
        SummaryText = "Click \u201CScan catalog\u201D to classify catalog records "
            + "(removed from sources, deleted from disk, configured exclusions, "
            + "excess versions). You can also scan the destination filesystem or "
            + "reconcile below without scanning the catalog first.";
    }

    // ------------------------------------------------------------------
    // Sort state
    // ------------------------------------------------------------------

    /// <summary>Current sort column for all category trees.  Defaults to Name ascending.</summary>
    public CleanupSortColumn SortColumn => _sortColumn;

    /// <summary>True for ascending, false for descending.</summary>
    public bool SortAscending => _sortAscending;

    public string NameSortIndicator =>
        _sortColumn == CleanupSortColumn.Name ? (_sortAscending ? " ▲" : " ▼") : "";

    public string FilesSortIndicator =>
        _sortColumn == CleanupSortColumn.Files ? (_sortAscending ? " ▲" : " ▼") : "";

    public string SizeSortIndicator =>
        _sortColumn == CleanupSortColumn.Size ? (_sortAscending ? " ▲" : " ▼") : "";

    /// <summary>
    /// Toggle sort: clicking the current column flips direction; clicking
    /// a different column switches to that column with a sensible default
    /// direction (ascending for name, descending for size/files since
    /// largest-first is more useful in a cleanup view).
    /// </summary>
    private void ToggleSort(CleanupSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = column;
            _sortAscending = column == CleanupSortColumn.Name;
        }
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        OnPropertyChanged(nameof(NameSortIndicator));
        OnPropertyChanged(nameof(FilesSortIndicator));
        OnPropertyChanged(nameof(SizeSortIndicator));

        foreach (var category in Categories)
            category.ApplySort(_sortColumn, _sortAscending);
    }

    /// <summary>
    /// Flat list of every <see cref="OrphanedDirectoryItem"/> across all
    /// categories. The view binds to <see cref="Categories"/> for display;
    /// this collection backs the purge logic so it can iterate items
    /// without walking the tree.
    /// </summary>
    public ObservableCollection<OrphanedDirectoryItem> Items { get; }

    /// <summary>
    /// One category per <see cref="OrphanedReason"/>. Each category contains
    /// a tree of <see cref="OrphanedNodeViewModel"/>s built from its items.
    /// </summary>
    public ObservableCollection<OrphanedCategoryViewModel> Categories { get; }

    /// <summary>
    /// Whether any results are on screen. Gates the "Categories per row" control,
    /// which arranges the category cards and so has nothing to act on until there
    /// are some — it used to be visible (and at the top of the page) before the
    /// first scan had produced anything.
    /// </summary>
    public bool HasCategories => Categories.Count > 0;

    /// <summary>
    /// Whether one of the window's operations is running: a scan, a reconcile,
    /// or a cleanup. Every action waits for it (see the constructor).
    /// </summary>
    public bool IsBusy => IsLoading || IsScanningDestination || IsReconciling || IsPurging;

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsPurging
    {
        get => _isPurging;
        set
        {
            if (SetProperty(ref _isPurging, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// True while the optional destination-filesystem walk is in flight.
    /// Used to disable the scan button and to keep the load cursor up.
    /// </summary>
    public bool IsScanningDestination
    {
        get => _isScanningDestination;
        set
        {
            if (SetProperty(ref _isScanningDestination, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// Category cards per row (1-3). Persisted, because it is a working
    /// preference rather than a per-scan choice: someone cleaning a deep tree
    /// wants the wide layout every time they open Cleanup, not once.
    ///
    /// <para>Three fits the most categories on screen, but gives each card a
    /// third of the window; with the tree indenting 19px per level, a deep path
    /// is squeezed out of the name column entirely. One column trades seeing
    /// several categories at once for being able to read the paths.</para>
    /// </summary>
    public int CategoryColumns
    {
        get => _categoryColumns;
        set
        {
            int clamped = value < 1 ? 1 : (value > 3 ? 3 : value);
            if (!SetProperty(ref _categoryColumns, clamped))
                return;

            OnPropertyChanged(nameof(IsOneColumn));
            OnPropertyChanged(nameof(IsTwoColumn));
            OnPropertyChanged(nameof(IsThreeColumn));
            try
            {
                var settings = UserSettings.Load();
                settings.CleanupCategoryColumns = clamped;
                settings.Save();
            }
            catch
            {
                // A preference that cannot be saved is not worth failing over.
            }
        }
    }

    /// <summary>Radio-style bindings for the 1 / 2 / 3 selector.</summary>
    public bool IsOneColumn
    {
        get => _categoryColumns == 1;
        set { if (value) CategoryColumns = 1; }
    }

    /// <inheritdoc cref="IsOneColumn"/>
    public bool IsTwoColumn
    {
        get => _categoryColumns == 2;
        set { if (value) CategoryColumns = 2; }
    }

    /// <inheritdoc cref="IsOneColumn"/>
    public bool IsThreeColumn
    {
        get => _categoryColumns == 3;
        set { if (value) CategoryColumns = 3; }
    }

    /// <summary>
    /// True when the backup set has a target directory AND that directory is
    /// currently reachable, so destination scanning is possible.
    /// </summary>
    public bool CanScanDestination => _destinationAvailable;

    /// <summary>
    /// True when the set has a destination CONFIGURED, regardless of whether it
    /// is reachable. Drives the visibility of the destination-dependent cards:
    /// they must stay on screen (and simply not work) when the drive is
    /// unplugged, rather than vanishing and leaving the user to wonder where the
    /// destination scan went.
    /// </summary>
    public bool HasDestination => _targetDir is not null;

    /// <summary>
    /// True when the set has a destination configured but it isn't reachable —
    /// the removable drive is unplugged, the network share is down, or the drive
    /// letter has changed. Drives the warning banner.
    /// </summary>
    public bool IsDestinationUnavailable => _targetDir is not null && !_destinationAvailable;

    /// <summary>
    /// Whether the backup folder is missing while the folder above it is there;
    /// see <see cref="RefreshDestinationAvailability"/>.
    /// </summary>
    private bool _backupFolderMissing;

    /// <summary>Banner text: why the backup folder cannot be used.</summary>
    public string DestinationUnavailableText => _folderCheckError is { } error
        ? $"Could not check the backup folder {_targetDir} ({error})  —  nothing can be deleted from the "
          + "backup or scanned there until it can be."
        : _sharedWith is { } partner
        ? $"\"{partner}\" backs up to the same folder, {_targetDir}  —  either set could delete the "
          + "other's backed-up files, so nothing can be deleted from the backup or scanned there. "
          + BackupFolderOwners.SharedAdvice(partner)
        : _recordsElsewhere is { } elsewhere
        ? $"Some of this set's backed-up files are recorded in {elsewhere}, not in its backup folder " +
          $"{_targetDir}  —  nothing can be deleted from the backup or scanned there until that is sorted " +
          "out. " + RecordsElsewhere.Advice(elsewhere, _targetDir!)
        : _backupFolderMissing
        ? $"The backup folder {_targetDir} does not exist: nothing has been backed up there yet, or it " +
          "was moved or deleted. Nothing can be deleted from the backup or scanned there until it exists."
        : $"Destination not connected: {_targetDir}  —  nothing can be deleted from the " +
          "backup and the destination cannot be scanned until it is available.";

    /// <summary>
    /// A folder other than the backup folder that live records of the set were
    /// written to (<see cref="ICatalogRepository.FindLiveRecordsOutsideAsync"/>),
    /// or null. While there is one, the backup folder is treated as unusable: a
    /// purge working there would retire those records without deleting their
    /// files, and its destination scan would not see them.
    /// </summary>
    private string? _recordsElsewhere;

    /// <summary>
    /// Another set whose backup folder this set's is (saved before that was
    /// refused; see <see cref="BackupFolderOwners"/>), or null. While there is
    /// one, the backup folder is treated as unusable: either set's purges can
    /// delete the other's files, and the destination scan lists them all as
    /// untracked.
    /// </summary>
    private string? _sharedWith;

    /// <summary>
    /// Whether the backup folder cannot be used for a reason of its own rather
    /// than an unconnected drive: records elsewhere, a partner, or no folder yet.
    /// </summary>
    private bool HasFolderProblem => _folderCheckError is not null || _recordsElsewhere is not null
                                     || _sharedWith is not null || _backupFolderMissing;

    /// <summary>
    /// Why the last <see cref="RefreshFolderChecksAsync"/> could not check the
    /// folder, or null. Unknown is not "all clear": the folder is unusable meanwhile.
    /// </summary>
    private string? _folderCheckError;

    /// <summary>
    /// Re-ask where the set's live records are and whether another set shares its
    /// folder; see <see cref="_recordsElsewhere"/> and <see cref="_sharedWith"/>.
    /// </summary>
    private async Task RefreshFolderChecksAsync()
    {
        if (_targetDir is null)
            return;
        try
        {
            _sharedWith = _backupSet.JobOptions is { } options
                ? await BackupFolderOwners.FindOtherAsync(_catalog, _backupSet.Id, options)
                : null;
            _recordsElsewhere = await _catalog.FindLiveRecordsOutsideAsync(_backupSet.Id, _targetDir);
            _folderCheckError = null;
        }
        catch (Exception ex)
        {
            // Nothing from before stands, and the folder stays unusable until a
            // check succeeds.
            _sharedWith = null;
            _recordsElsewhere = null;
            _folderCheckError = ex.Message;
        }
        RefreshDestinationAvailability();
        // The banner's text depends on it even when availability stays the same.
        OnPropertyChanged(nameof(DestinationUnavailableText));
    }

    /// <summary>
    /// Re-test whether the destination is reachable and republish the properties
    /// that depend on it.
    ///
    /// Called at the start of every action that needs the destination rather
    /// than from a property getter, because the answer can change while the
    /// dialog is open (this is a removable drive) and because a getter is the
    /// wrong place for I/O — see <see cref="_destinationAvailable"/>.
    ///
    /// <para><b>Why this exists at all:</b> the destination used to be treated
    /// as present whenever the backup set merely had one CONFIGURED, since
    /// <c>_targetDir</c> is just the saved path string. With the drive
    /// unplugged, a purge would mark catalog rows deleted, then find
    /// <c>File.Exists</c> false for every one of them, delete nothing, count
    /// zero failures, and report success. That is worse than doing nothing: the
    /// rows are now deleted rows, so the catalog-side categories (which only
    /// classify ACTIVE files) will never list those files again, and the only
    /// thing that can still find them is the destination scan's
    /// "catalog-deleted" category.</para>
    /// </summary>
    private void RefreshDestinationAvailability()
    {
        bool reachable = Services.DestinationFilePurger.IsAvailable(_targetDir);
        bool available = reachable && _folderCheckError is null && _recordsElsewhere is null && _sharedWith is null;
        // The drive is there, but not the backup folder: with "Create subdirectory"
        // before the first backup has made it, or a folder moved or deleted.
        bool folderMissing = !reachable && _targetDir is not null
            && Path.GetDirectoryName(_targetDir.TrimEnd('\\')) is { } above && Directory.Exists(above);

        if (available == _destinationAvailable && folderMissing == _backupFolderMissing)
            return;

        _destinationAvailable = available;
        _backupFolderMissing = folderMissing;
        OnPropertyChanged(nameof(CanScanDestination));
        OnPropertyChanged(nameof(IsDestinationUnavailable));
        OnPropertyChanged(nameof(DestinationUnavailableText));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// Live progress text shown next to the "Scan destination filesystem"
    /// button while the walk is running.
    /// </summary>
    public string DestinationScanStatusText
    {
        get => _destinationScanStatusText;
        set => SetProperty(ref _destinationScanStatusText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        set => SetProperty(ref _summaryText, value);
    }

    /// <summary>
    /// Comma-separated exclusion patterns. Files in the catalog matching these
    /// patterns are shown as candidates for purging.
    /// </summary>
    public string ExclusionPatterns
    {
        get => _exclusionPatterns;
        set => SetProperty(ref _exclusionPatterns, value);
    }

    /// <summary>
    /// Header checkbox — tristate aggregate spanning every category.
    /// </summary>
    public bool? IsAllSelected
    {
        get
        {
            if (Categories.Count == 0) return false;
            bool allTrue = Categories.All(c => c.IsAllChecked == true);
            bool allFalse = Categories.All(c => c.IsAllChecked == false);
            if (allTrue) return true;
            if (allFalse) return false;
            return null;
        }
        set
        {
            bool? target = value ?? true;
            foreach (var category in Categories)
                category.IsAllChecked = target;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Live progress text shown during purge (e.g. "Purging 3/12: D:\Photos\Old").
    /// </summary>
    public string PurgeStatusText
    {
        get => _purgeStatusText;
        set => SetProperty(ref _purgeStatusText, value);
    }

    /// <summary>
    /// Persistent summary of the last cleanup operation.  Unlike
    /// <see cref="SummaryText"/>, this is only set when a purge finishes and
    /// is never overwritten by other actions (loading, scanning, etc.) — so
    /// the user can still see what happened even if they were away when the
    /// purge finished.
    /// </summary>
    public string LastCleanupResultText
    {
        get => _lastCleanupResultText;
        set
        {
            if (SetProperty(ref _lastCleanupResultText, value))
                OnPropertyChanged(nameof(HasLastCleanupResult));
        }
    }

    public bool HasLastCleanupResult => !string.IsNullOrEmpty(_lastCleanupResultText);

    /// <summary>True while a reconcile analysis or apply is running.</summary>
    public bool IsReconciling
    {
        get => _isReconciling;
        set
        {
            if (SetProperty(ref _isReconciling, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// Live status / dry-run summary for the catalog reconcile tool. Shows the
    /// pending flip/prune counts after Analyze, then progress during Apply.
    /// </summary>
    public string ReconcileStatusText
    {
        get => _reconcileStatusText;
        set => SetProperty(ref _reconcileStatusText, value);
    }

    /// <summary>
    /// True once <see cref="ReconcileAnalyzeAsync"/> has produced a dry-run
    /// report with pending changes. The Apply button is hidden until then, so
    /// it only appears after Analyze surfaces something to apply (mirroring the
    /// other cards, whose action buttons/results appear only after a scan).
    /// </summary>
    public bool CanApplyReconcile => _reconcileReport?.HasChanges == true;

    /// <summary>Assigns the reconcile report and notifies the Apply button's
    /// enabled/visible state.</summary>
    private void SetReconcileReport(ReconcileReport? report)
    {
        _reconcileReport = report;
        OnPropertyChanged(nameof(CanApplyReconcile));
    }

    public ICommand PurgeSelectedCommand { get; }
    public ICommand CancelPurgeCommand { get; }
    public ICommand ScanCatalogCommand { get; }
    public ICommand ScanExcludedCommand { get; }
    public ICommand ScanDestinationCommand { get; }
    public ICommand SortByNameCommand { get; }
    public ICommand SortByFilesCommand { get; }
    public ICommand SortBySizeCommand { get; }
    public ICommand ReconcileAnalyzeCommand { get; }
    public ICommand ReconcileApplyCommand { get; }
    public ICommand CloseCommand { get; }

    // ------------------------------------------------------------------

    private async Task LoadAsync()
    {
        IsLoading = true;
        // So the banner says, before anything else, when the backup folder cannot be used.
        await RefreshFolderChecksAsync();
        // Taken before the catalog is read - a purge leaves alone anything written
        // since - and kept, with the files read, only once this scan's results
        // replace the listed ones: the purge acts on what is listed.
        var startedUtc = DateTime.UtcNow;
        var listedFiles = _activeFiles;
        SummaryText = "Loading catalogue...";

        // A DispatcherTimer polls a thread-safe progress counter at the shared
        // ProgressCadence.IntervalMs cadence so the user gets live feedback without
        // cross-thread marshaling per file/row. Started BEFORE the catalog read
        // so the (multi-second, synchronous) load also shows a running count.
        var progress = new ClassifyProgress();
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(ProgressCadence.IntervalMs),
        };
        timer.Tick += (_, _) => SummaryText = FormatProgress(progress.Snapshot());
        timer.Start();

        try
        {
            // Do the whole load + classify off the UI thread. The catalog read is
            // a SYNCHRONOUS SQLite scan (ExecuteReader + row loop); for a large set
            // it blocks its thread for many seconds, so running it on the awaiting
            // UI thread would freeze the window. Task.Run keeps the UI responsive,
            // rowProgress drives a live record count during the read, and the
            // classification + tree construction (also heavy for hundreds of
            // thousands of files) continues off-thread. Only the final
            // Categories.Add / Items.Add marshal back to the UI.
            (List<OrphanedDirectoryItem> AllItems,
             List<OrphanedCategoryViewModel> Categories) classified;
            try
            {
                classified = await Task.Run(async () =>
                {
                    progress.SetPhase("Loading catalog from database", 0);
                    var rowProgress = new SyncProgress<int>(progress.SetDone);
                    // Tombstones are excluded in SQL and the unused columns are
                    // never selected, so there is no second filtering pass and no
                    // moment where both the full list and the active list are
                    // alive at once.
                    _activeFiles = (await _catalog.GetActiveFilesForClassificationAsync(
                            _backupSet.Id, _closed.Token, rowProgress))
                        .ToList();

                    return await ClassifyAndBuildAsync(progress, _closed.Token);
                });
            }
            finally
            {
                timer.Stop();
            }

            // ---- UI thread from here on ----
            Items.Clear();
            foreach (var item in classified.AllItems)
            {
                item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsAllSelected));
                Items.Add(item);
            }

            // Detach old category notifications.
            foreach (var oldCat in Categories)
                oldCat.PropertyChanged -= OnCategorySelectionChanged;
            Categories.Clear();

            foreach (var cat in classified.Categories)
            {
                cat.PropertyChanged += OnCategorySelectionChanged;
                Categories.Add(cat);
            }

            _catalogScanStartedUtc = startedUtc;
            UpdateSummaryText();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window closed mid-scan: nothing to show, and no one to show it to.
            _activeFiles = listedFiles;
        }
        catch (Exception ex)
        {
            _activeFiles = listedFiles;
            SummaryText = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Heavy classification + tree-building pass.  Returns a flat
    /// <see cref="OrphanedDirectoryItem"/> list and a pre-built list of
    /// <see cref="OrphanedCategoryViewModel"/>s.  Safe to call off the UI
    /// thread: it only constructs view-model objects, never adds them to
    /// the bound <see cref="Items"/> / <see cref="Categories"/> collections.
    /// </summary>
    private async Task<(List<OrphanedDirectoryItem> AllItems,
             List<OrphanedCategoryViewModel> Categories)>
        ClassifyAndBuildAsync(ClassifyProgress progress, CancellationToken ct)
    {
        // Each phase starts by checking the token: a closed window's scan stops
        // at the next phase rather than classifying everything for nobody.
        void Phase(string name, int total)
        {
            ct.ThrowIfCancellationRequested();
            progress.SetPhase(name, total);
        }

        int totalFiles = _activeFiles!.Count;

        // Fresh volume probes each pass: a drive can be plugged in between scans.
        _rootAvailability.Clear();

        Phase("Grouping files by directory", totalFiles);

        // Group files by parent directory.
        //
        // The obvious key selector, Path.GetDirectoryName(f.SourcePath), allocates
        // a fresh string for EVERY row - 2.79M of them on a real set - of which
        // only ~354,000 are distinct. The rest are immediate garbage, and at ~212
        // bytes each that is roughly half a gigabyte of pointless churn during the
        // single most allocation-heavy moment of the scan.
        //
        // The span overload computes the directory without allocating, so a string
        // is only materialised when the directory actually changes. Rows arrive
        // ordered by SourcePath, so identical directories are consecutive and one
        // cached value catches nearly all of them. Correctness does NOT depend on
        // that ordering - GroupBy still uses the comparer - only the saving does.
        string lastDir = string.Empty;
        var dirGroups = _activeFiles!
            .GroupBy(f =>
                {
                    var span = Path.GetDirectoryName(f.SourcePath.AsSpan());
                    if (span.IsEmpty)
                        return f.SourcePath;
                    if (!span.Equals(lastDir.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        lastDir = span.ToString();
                    return lastDir;
                },
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        progress.SetDone(totalFiles);

        // ----------------------------------------------------------------
        // Classification precedence (strongest reason wins):
        //   1. RemovedFromSources       (parent dir lies outside every source root)
        //   2. MatchesConfiguredExclusion (file path matches an exclusion filter)
        //   3. DeletedFromDisk          (the source file is gone: either its directory
        //                                no longer exists, or the directory is still there
        //                                but the file itself has been moved or deleted)
        //   4. ExcessVersion            (extra versions beyond retention tier limits)
        //
        // A file that matches multiple reasons appears under the strongest
        // one — e.g. a file whose source dir has been removed from the
        // selection must not be reported as ExcessVersion.
        // ----------------------------------------------------------------

        // --- Phase 1: RemovedFromSources ---
        Phase("Finding orphaned directories", totalFiles);
        var removedDirs = new List<OrphanedDirectoryItem>();
        foreach (var group in dirGroups)
        {
            string dir = group.Key;
            bool inSources = IsDirectoryInSources(dir);
            int groupCount = group.Count();
            if (!inSources)
            {
                // Dedupe by SourcePath so retention versions of a single
                // source file collapse to one displayed row.  Each
                // FileRecord (version) still gets purged via DiscFilePaths.
                var byPath = group
                    .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                removedDirs.Add(new OrphanedDirectoryItem
                {
                    DirectoryPath = dir,
                    Reason = OrphanedReason.RemovedFromSources,
                    FileCount = byPath.Count,
                    TotalSizeBytes = group.Sum(f => f.SizeBytes),
                    // The exact paths this item is offering, so the purge marks
                    // THESE rows and not everything sharing the directory prefix.
                    MatchingSourcePaths = byPath.Select(g => g.Key).ToList(),
                    Files = byPath
                        .Select(g => new OrphanedFileInfo(
                            Path.GetFileName(g.Key), g.Key, g.Sum(f => f.SizeBytes)))
                        .ToList(),
                    DiscFilePaths = _targetDir is null ? null
                        : group.Select(f => f.DiscPath.Replace('/', '\\')).ToList(),
                });
            }
            progress.Bump(groupCount);
        }

        // Keep every removed directory as its own item (no collapsing into the
        // highest ancestor).  Collapsing merged all descendant files into one
        // flat Files list on the top ancestor, so BuildTree could only render a
        // single node with every file dumped in as a flat list — losing the
        // directory hierarchy that all the other categories show.  With one item
        // per directory, BuildTree nests files under their real subdirectories.
        // Purge coverage is unchanged: checking a parent node cascades to all
        // descendant items, and each item still carries its own DiscFilePaths.
        var collapsedRemoved = removedDirs;

        // --- Phase 2: MatchesConfiguredExclusion ---
        Phase("Detecting excluded files", totalFiles);
        var excludedItems = DetectExcludedFiles(collapsedRemoved, progress);

        // --- Phase 3: DeletedFromDisk ---
        var excludedPaths = new HashSet<string>(
            excludedItems
                .Where(i => i.MatchingSourcePaths is not null)
                .SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);

        // Fast lookup of removed-dir prefixes for the skip check.
        var collapsedRemovedPaths = new DirectoryPrefixSet(
            collapsedRemoved.Select(r => r.DirectoryPath));

        Phase("Checking deleted files and directories", totalFiles);
        var deletedDirs = new List<OrphanedDirectoryItem>();
        _unavailableRoots.Clear();
        _rootAvailability.Clear();

        // Narrow to the groups phases 1-2 have not already claimed, so the
        // expensive probe below runs over as few directories as possible.
        var candidates = new List<IGrouping<string, FileRecord>>();
        foreach (var group in dirGroups)
        {
            string dir = group.Key;
            int groupCount = group.Count();
            if (collapsedRemovedPaths.ContainsPathUnder(dir)
                || !IsDirectoryInSources(dir)
                // UNREACHABLE IS NOT DELETED. A drive that is merely unplugged
                // answers "missing" for every path on it, so without this an
                // unmounted source volume would present its ENTIRE contents as
                // deleted-from-disk, and cleaning that would delete live backups
                // of files that still exist. Each root is probed once - serially,
                // before the parallel pass, so the bookkeeping needs no locking -
                // and an unavailable one is skipped wholesale and reported to the
                // user. Same rule CacheMaintenance already applies to its sweep;
                // see design.md.
                || !IsRootAvailable(dir))
            {
                progress.Bump(groupCount);
                continue;
            }
            candidates.Add(group);
        }

        // Probe each surviving directory and classify it IN THE SAME PASS,
        // concurrently, one directory per work item.
        //
        // Three things forced this shape, and all three are easy to undo by
        // accident:
        //
        // 1. MEMORY. Probing everything first into a dictionary of
        //    directory -> set-of-filenames keeps every name of every candidate
        //    directory alive at once, purely so a second loop can read them
        //    back. On a 2.6M-file catalog that dictionary is the single largest
        //    allocation in the scan. Classifying immediately lets each name set
        //    die with its iteration, so peak memory is set by the 16 in-flight
        //    directories rather than by all ~139,000 of them.
        //
        // 2. REPORTING. The classify half used to run after the counter had
        //    already been bumped to its maximum, with no phase of its own and no
        //    bumps, so the UI sat on a finished-looking "(N of N)" for minutes
        //    while real work continued. It read as a hang, and was reported as
        //    one. Fusing gives every file exactly one bump at the moment it is
        //    actually checked.
        //
        // 3. LOCALITY. The per-file fallback below (File.Exists, for names not
        //    in the listing) must stay INSIDE the directory's work item. Hoisting
        //    those calls into a flat parallel pool would scatter 16 threads at
        //    random across the volume; keeping them here means each thread walks
        //    one directory whose index it has just read, so the metadata it needs
        //    is already in cache. Measured live during a real scan: 1,829
        //    metadata ops/s against only 76 physical read ops/s, i.e. ~96% of the
        //    checks never reach the platter at all. That is why this parallelizes
        //    well even though D: is a spinning disk - the cost is per-call
        //    overhead (syscall, filter drivers, path parsing) on the calling
        //    thread, not head movement. For the few that do miss cache, SATA NCQ
        //    reorders a 16-deep queue into a shorter sweep than 16 serial
        //    requests would produce, so concurrency does not thrash the head.
        //
        // Sixteen at a time is CacheMaintenance's measured figure for this same
        // kind of work (235 probes/s against 21 single-threaded); 32 bought ~20%
        // more while making the drive unresponsive to everything else.
        //
        // Reading the NAMES costs almost nothing on top of the open - measured
        // 64.0 ms against 58.6 ms for a bare Directory.Exists, i.e. +9% - which
        // is what makes per-file detection affordable at all. And it is needed,
        // because a directory that still exists says NOTHING about the files that
        // used to be in it: move a folder's contents elsewhere and leave the
        // folder (or one remaining subfolder) behind, and every one of those
        // files keeps an ACTIVE catalog row. The destination scan skips them as
        // properly tracked, and this phase used to skip them too because it asked
        // only Directory.Exists, so their backups sat on the destination reported
        // by no category at all. Measured on a real set: 174 files / 4.8 GB
        // stranded in a single folder that way.
        int candidateFiles = candidates.Sum(g => g.Count());
        Phase("Confirming deleted files", candidateFiles);

        // Results are written by index, not appended, so the output order stays
        // identical run to run despite the work completing out of order.
        var classified = new OrphanedDirectoryItem?[candidates.Count];

        System.Threading.Tasks.Parallel.For(
            0, candidates.Count,
            new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = DirectoryProbeParallelism,
                // The longest phase (minutes of probing on a large set): it stops
                // with the window, not at the next phase.
                CancellationToken = ct,
            },
            i =>
            {
                var group = candidates[i];
                string dir = group.Key;

                var probe = ProbeDirectory(dir);
                if (probe.Skip)
                {
                    progress.Bump(group.Count());
                    return;
                }
                var presentNames = probe.PresentNames;

                var remaining = new List<FileRecord>();
                foreach (var f in group)
                {
                    // Report before the check, not after, so a path that blocks
                    // is the one left on screen rather than the one before it.
                    progress.SetCurrent(f.SourcePath);
                    if (!excludedPaths.Contains(f.SourcePath)
                        && IsSourceGone(f.SourcePath, presentNames))
                    {
                        remaining.Add(f);
                    }
                    progress.Bump();
                }

                if (remaining.Count == 0)
                    return;

                // Dedupe by SourcePath so retention versions collapse to one row.
                var remainingByPath = remaining
                    .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                classified[i] = new OrphanedDirectoryItem
                {
                    DirectoryPath = dir,
                    Reason = OrphanedReason.DeletedFromDisk,
                    FileCount = remainingByPath.Count,
                    TotalSizeBytes = remaining.Sum(f => f.SizeBytes),
                    // CRITICAL. This item can now be a directory that still
                    // EXISTS, holding a mixture of files that are gone and files
                    // that are not, so the purge must mark exactly the gone ones.
                    // Marking by directory prefix instead tombstoned the entire
                    // subtree: on a real set that turned 79,364 genuinely-missing
                    // files into 1,203,628 tombstoned rows, because one missing
                    // file under a high-level directory condemned everything
                    // beneath it.
                    MatchingSourcePaths = remainingByPath.Select(g => g.Key).ToList(),
                    Files = remainingByPath
                        .Select(g => new OrphanedFileInfo(
                            Path.GetFileName(g.Key), g.Key, g.Sum(f => f.SizeBytes)))
                        .ToList(),
                    DiscFilePaths = _targetDir is null ? null
                        : remaining.Select(f => f.DiscPath.Replace('/', '\\')).ToList(),
                };
            });

        progress.SetCurrent(null);
        foreach (var item in classified)
        {
            if (item is not null)
                deletedDirs.Add(item);
        }

        // --- Phase 4: ExcessVersion ---
        Phase("Detecting excess versions", totalFiles);
        var phase1And3 = collapsedRemoved.Concat(deletedDirs).ToList();
        var excessItems = await DetectExcessVersionsAsync(phase1And3, excludedItems, progress, ct);

        // --- Phase 5: CatalogDuplicate ---
        // Distinct from ExcessVersion: these are stray catalog rows for
        // CURRENT-location files (e.g. left over from a non-idempotent
        // re-seed).  They share a SourcePath with a survivor but don't
        // correspond to any real "_prev" copy on disk.
        Phase("Detecting catalog duplicates", totalFiles);
        var duplicateItems = DetectCatalogDuplicates(phase1And3, excludedItems, progress);

        // Build the flat item list.
        var allItems = collapsedRemoved
            .Concat(excludedItems)
            .Concat(deletedDirs)
            .Concat(excessItems)
            .Concat(duplicateItems)
            .OrderBy(i => i.DirectoryPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Build per-reason trees as view-model objects (still off the UI
        // thread).  Categories will be added to the bound collection on the
        // UI thread by the caller.
        Phase("Building directory trees", allItems.Count);
        var categories = new List<OrphanedCategoryViewModel>();
        foreach (var group in allItems.GroupBy(i => i.Reason).OrderBy(g => (int)g.Key))
        {
            var groupItems = group.ToList();
            if (groupItems.Count == 0) continue;
            var rootNodes = BuildTree(groupItems, progress);
            categories.Add(new OrphanedCategoryViewModel(group.Key, rootNodes));
        }

        return (allItems, categories);
    }

    // ------------------------------------------------------------------
    // Category tree assembly
    // ------------------------------------------------------------------

    /// <summary>
    /// Rebuild <see cref="Categories"/> from the current <see cref="Items"/>.
    /// Items are grouped by <see cref="OrphanedDirectoryItem.Reason"/>, and
    /// each group is turned into a tree based on the items' directory paths.
    /// Single-child interior chains are collapsed for readability.
    /// </summary>
    private void RebuildCategories()
    {
        // Detach old category notifications so old categories don't keep
        // raising IsAllSelected changes after they're discarded.
        foreach (var oldCat in Categories)
            oldCat.PropertyChanged -= OnCategorySelectionChanged;

        Categories.Clear();

        var groups = Items
            .GroupBy(i => i.Reason)
            .OrderBy(g => (int)g.Key);

        foreach (var group in groups)
        {
            var groupItems = group.ToList();
            if (groupItems.Count == 0) continue;

            var rootNodes = BuildTree(groupItems);
            var cat = new OrphanedCategoryViewModel(group.Key, rootNodes);
            cat.PropertyChanged += OnCategorySelectionChanged;
            // Apply the current sort to the newly-built tree so a re-scan
            // after the user changed sort doesn't revert to alphabetical.
            cat.ApplySort(_sortColumn, _sortAscending);
            Categories.Add(cat);
        }
    }

    private void OnCategorySelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OrphanedCategoryViewModel.IsAllChecked))
            OnPropertyChanged(nameof(IsAllSelected));
    }

    /// <summary>
    /// Build a hierarchical tree from a flat list of directory items.
    /// Each item's <see cref="OrphanedDirectoryItem.DirectoryPath"/> determines
    /// its position in the tree.
    /// </summary>
    private static ObservableCollection<OrphanedNodeViewModel> BuildTree(
        List<OrphanedDirectoryItem> items,
        ClassifyProgress? progress = null)
    {
        // Root sentinel — its children become the top-level nodes.
        var root = new OrphanedNodeViewModel("", "", isDirectory: true);

        foreach (var item in items.OrderBy(i => i.DirectoryPath, StringComparer.OrdinalIgnoreCase))
        {
            progress?.Bump();
            string[] parts = SplitPath(item.DirectoryPath);
            if (parts.Length == 0) continue;

            var current = root;
            for (int i = 0; i < parts.Length; i++)
            {
                bool isLast = i == parts.Length - 1;
                // Only match directory children — file leaves added below
                // share the parent's child collection, and we must not treat
                // a file named "Bar" as if it were the directory "Bar".
                var existing = current.Children
                    .FirstOrDefault(c => c.IsDirectory
                        && string.Equals(c.Name, parts[i], StringComparison.OrdinalIgnoreCase));

                if (existing is null)
                {
                    string segmentPath = string.Join('\\', parts.Take(i + 1));
                    existing = new OrphanedNodeViewModel(
                        parts[i],
                        segmentPath,
                        isDirectory: true,
                        parent: current,
                        item: isLast ? item : null)
                    { Depth = i };
                    current.Children.Add(existing);
                }
                else if (isLast && existing.Item is null)
                {
                    // Same directory was created earlier as an interior node;
                    // upgrade it to a leaf by attaching the item.  We can't
                    // mutate Item (it's get-only), so swap the node in place
                    // with a new leaf that adopts the existing children.
                    var replacement = new OrphanedNodeViewModel(
                        existing.Name, existing.FullPath, isDirectory: true,
                        parent: current, item: item)
                    { Depth = existing.Depth };
                    foreach (var c in existing.Children)
                    {
                        c.Parent = replacement;
                        replacement.Children.Add(c);
                    }
                    int idx = current.Children.IndexOf(existing);
                    current.Children[idx] = replacement;
                    existing = replacement;
                }

                // Propagate file count / size up the tree.
                if (isLast)
                {
                    existing.FileCount += item.FileCount;
                    existing.SizeBytes += item.TotalSizeBytes;
                    var ancestor = existing.Parent;
                    while (ancestor is not null && ancestor != root)
                    {
                        ancestor.FileCount += item.FileCount;
                        ancestor.SizeBytes += item.TotalSizeBytes;
                        ancestor = ancestor.Parent;
                    }

                    // Add per-file leaf rows under this directory so the user
                    // can see exactly which files would be purged - and untick
                    // the ones to keep: the purge takes only the ticked rows
                    // (GetCheckedSelections), so a part-ticked directory is
                    // purged only in part.
                    if (item.Files is not null)
                    {
                        // Annotation is a secondary key: several versions of one
                        // file share a name, and their annotations' timestamps
                        // order them. The dates are written yyyy-MM-dd HH:mm, so
                        // ordering them as text is chronological.
                        foreach (var file in item.Files
                            .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(f => f.Annotation, StringComparer.OrdinalIgnoreCase))
                        {
                            var fileNode = new OrphanedNodeViewModel(
                                file.DisplayName, file.Path,
                                isDirectory: false, parent: existing)
                            {
                                File = file,
                                Annotation = file.Annotation,
                                Depth = existing.Depth + 1,
                                FileCount = 1,
                                SizeBytes = file.Size,
                            };
                            existing.Children.Add(fileNode);
                        }
                    }
                }

                current = existing;
            }
        }

        // NOTE: We intentionally don't collapse single-child interior chains
        // here (e.g. "mIRC → backups" into "mIRC\backups").  Users prefer to
        // see the real directory hierarchy expanded out one segment at a time
        // so they can read paths the same way they appear on disk.
        root.SettleCheckState();
        return root.Children;
    }

    /// <summary>
    /// Split an absolute path into segments, keeping the drive letter as
    /// its own segment so "D:\foo\bar" becomes ["D:", "foo", "bar"].
    /// </summary>
    private static string[] SplitPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return [];
        return path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
    }

    // ------------------------------------------------------------------
    // Phase 2: Configured exclusion detection
    // ------------------------------------------------------------------

    /// <summary>
    /// Detect files in the catalog that the backup would no longer store — both
    /// the set's configured exclusions (global excluded extensions + tier sets
    /// with 0 tiers) and the app's unconditional hard exclusions (its own data
    /// directory, NTFS volume metadata such as <c>$Extend</c>).
    /// </summary>
    /// <remarks>
    /// Calls <see cref="DirectoryBackupService.BuildExclusionFilter(IReadOnlyList{string}, IReadOnlyList{VersionTierSet})"/>
    /// directly. This used to be a hand-written copy of that logic and had
    /// drifted: it only ever applied the user's own patterns, so files the app
    /// hard-excludes were invisible here — which is precisely the case that
    /// matters, since a hard-excluded path (like anything under <c>C:\$Extend</c>)
    /// cannot be seen in the source treeview either, leaving the user no way at
    /// all to find its leftover destination copies. Now this dialog is the place
    /// they surface.
    /// </remarks>
    private List<OrphanedDirectoryItem> DetectExcludedFiles(
        List<OrphanedDirectoryItem> orphanedDirs,
        ClassifyProgress? progress = null)
    {
        if (_activeFiles is null) return [];

        var jobOptions = _backupSet.JobOptions;
        if (jobOptions is null) return [];

        var exclusionFilter = DirectoryBackupService.BuildExclusionFilter(
            jobOptions.ExcludedExtensions, jobOptions.TierSets);
        if (exclusionFilter is null)
            return [];

        // Build list of orphaned directory paths to skip (files there are
        // already covered by orphaned directory items). IsPathUnderRoot
        // handles separator boundaries correctly.
        var orphanedDirPaths = new DirectoryPrefixSet(
            orphanedDirs.Select(i => i.DirectoryPath));

        var excluded = _activeFiles
            .Where(f =>
            {
                progress?.Bump();
                if (orphanedDirPaths.ContainsPathUnder(f.SourcePath))
                    return false;

                return exclusionFilter(f.SourcePath);
            })
            .ToList();

        if (excluded.Count == 0)
            return [];

        // Group by parent directory.
        var results = new List<OrphanedDirectoryItem>();
        var dirGroups = excluded
            .GroupBy(f => Path.GetDirectoryName(f.SourcePath) ?? f.SourcePath,
                     StringComparer.OrdinalIgnoreCase);

        foreach (var group in dirGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Dedupe by SourcePath so retention versions collapse to one row.
            var byPath = group
                .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            results.Add(new OrphanedDirectoryItem
            {
                DirectoryPath = group.Key,
                Reason = OrphanedReason.MatchesConfiguredExclusion,
                FileCount = byPath.Count,
                TotalSizeBytes = group.Sum(f => f.SizeBytes),
                MatchingSourcePaths = group.Select(f => f.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Files = byPath
                    .Select(g => new OrphanedFileInfo(
                        Path.GetFileName(g.Key), g.Key, g.Sum(f => f.SizeBytes)))
                    .ToList(),
                DiscFilePaths = _targetDir is null ? null
                    : group.Select(f => f.DiscPath.Replace('/', '\\')).ToList(),
            });
        }

        return results;
    }

    // ------------------------------------------------------------------
    // Phase 3: Excess version detection
    // ------------------------------------------------------------------

    /// <summary>
    /// Earlier versions the set's retention settings no longer keep
    /// (<see cref="VersionRetentionService.FindVersionsNotKept"/>), among the
    /// active files no earlier category has offered, grouped by folder.
    /// </summary>
    private async Task<List<OrphanedDirectoryItem>> DetectExcessVersionsAsync(
        List<OrphanedDirectoryItem> orphanedDirs,
        List<OrphanedDirectoryItem> excludedItems,
        ClassifyProgress? progress,
        CancellationToken ct)
    {
        if (_activeFiles is null) return [];

        var jobOptions = _backupSet.JobOptions;
        if (jobOptions is null) return [];

        // Files in orphaned dirs or matched by an exclusion are offered there.
        var alreadyOffered = AlreadyOfferedFilter(orphanedDirs);
        var excludedPaths = new HashSet<string>(
            excludedItems
                .Where(i => i.MatchingSourcePaths is not null)
                .SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);

        // Only an earlier version can be excess, and they are a small minority of
        // rows: filter to them before anything else looks at a path.
        var eligible = _activeFiles.Where(f =>
        {
            progress?.Bump();
            return HistoryPaths.IsPreviousVersion(f.DiscPath)
                && !alreadyOffered(f.SourcePath)
                && !excludedPaths.Contains(f.SourcePath);
        });

        var excessRecords = VersionRetentionService.FindVersionsNotKept(eligible, jobOptions, DateTime.UtcNow);

        // Never delete the last plain copy of content a surviving .fileref still
        // resolves to by hash: that reference would become unrestorable. The
        // engine's retention pass promotes such a reference before deleting; this
        // purge cannot (it runs no copy), so the copy is simply kept and not
        // listed. Needed for tiered retention too, but it became pressing when a
        // tier set that keeps nothing made the newest earlier version, the
        // likeliest anchor, deletable.
        if (excessRecords.Count > 0)
        {
            var needed = await _catalog.GetNeededContentCopiesAsync(
                _backupSet.Id, excessRecords.Select(r => r.Id).ToList(), ct: ct);
            if (needed.Count > 0)
                excessRecords.RemoveAll(r => needed.Contains(r.Id));
        }

        if (excessRecords.Count == 0)
            return [];

        // Group excess records by parent directory.
        var results = new List<OrphanedDirectoryItem>();
        var dirGroups = excessRecords
            .GroupBy(f => Path.GetDirectoryName(f.SourcePath) ?? f.SourcePath,
                     StringComparer.OrdinalIgnoreCase);

        foreach (var group in dirGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var records = group.ToList();
            results.Add(new OrphanedDirectoryItem
            {
                DirectoryPath = group.Key,
                Reason = OrphanedReason.ExcessVersion,
                FileCount = records.Count,
                TotalSizeBytes = records.Sum(f => f.SizeBytes),
                ExcessVersionRecords = records,
                // Tag each row with its backup timestamp so the user can
                // tell otherwise-identical filenames apart when several
                // older versions of the same file are listed together.
                Files = records
                    .OrderBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(r => r.BackedUpUtc)
                    .Select(r => new OrphanedFileInfo(
                        Path.GetFileName(r.SourcePath),
                        r.SourcePath,
                        r.SizeBytes,
                        $"(backed up {r.BackedUpUtc.ToLocalTime():yyyy-MM-dd HH:mm})")
                    { RecordId = r.Id })
                    .ToList(),
                DiscFilePaths = _targetDir is null ? null
                    : records.Select(r => r.DiscPath.Replace('/', '\\')).ToList(),
            });
        }

        return results;
    }

    /// <summary>
    /// Whether a source path is already offered by one of
    /// <paramref name="items"/> (the removed-from-sources and deleted-from-disk
    /// categories): one of the files an item lists, or - for an item without a
    /// list - anything under its directory.
    /// </summary>
    /// <remarks>
    /// Not the item's directory: a deleted-from-disk item can be a folder that
    /// still exists, holding one missing file among many that are present, and
    /// testing the directory would hide the present files from the later phases
    /// (no excess version, catalog duplicate or exclusion-pattern match could be
    /// shown for a file beside one deleted sibling).
    /// </remarks>
    private static Func<string, bool> AlreadyOfferedFilter(IReadOnlyCollection<OrphanedDirectoryItem> items)
    {
        var paths = new HashSet<string>(
            items.Where(i => i.MatchingSourcePaths is not null).SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);
        var unlisted = items.Where(i => i.MatchingSourcePaths is null).Select(i => i.DirectoryPath).ToList();
        if (unlisted.Count == 0)
            return paths.Contains;
        var dirs = new DirectoryPrefixSet(unlisted);
        return p => paths.Contains(p) || dirs.ContainsPathUnder(p);
    }

    /// <summary>
    /// Of the excess-version records a purge is about to delete, the ones that
    /// must be kept because a surviving <c>.fileref</c> needs their bytes -
    /// judged against everything the purge deletes, every ticked category
    /// included. Rows of path-based categories are identified through
    /// <see cref="_activeFiles"/> (every active row of each listed path, or of
    /// every path under a directory for an item without a list), exactly the
    /// rows the purge tombstones. Only excess versions can be held back: when
    /// content's last copies are all in other categories, nothing here keeps
    /// them (see known-issues.md).
    /// </summary>
    private async Task<HashSet<long>> RecheckNeededCopiesAsync(
        IReadOnlyList<(OrphanedReason Reason, string DirectoryPath,
            List<string>? MatchingSourcePaths, List<FileRecord>? ExcessVersionRecords)> items,
        int backupSetId, CancellationToken ct)
    {
        var excessIds = items
            .Where(i => i.Reason == OrphanedReason.ExcessVersion && i.ExcessVersionRecords is not null)
            .SelectMany(i => i.ExcessVersionRecords!)
            .Select(r => r.Id)
            .ToList();
        var deleting = new HashSet<long>(excessIds);
        // A catalog duplicate is never kept: its twin, at the same path, stays.
        var duplicates = new HashSet<long>(items
            .Where(i => i.Reason == OrphanedReason.CatalogDuplicate && i.ExcessVersionRecords is not null)
            .SelectMany(i => i.ExcessVersionRecords!)
            .Select(r => r.Id));
        deleting.UnionWith(duplicates);

        static bool ByPath(OrphanedReason r) => r is not (OrphanedReason.ExcessVersion
            or OrphanedReason.CatalogDuplicate or OrphanedReason.UntrackedFile or OrphanedReason.CatalogDeleted);
        var paths = new HashSet<string>(
            items.Where(i => ByPath(i.Reason) && i.MatchingSourcePaths is not null)
                 .SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);
        if (_activeFiles is not null && paths.Count > 0)
        {
            foreach (var f in _activeFiles)
                if (paths.Contains(f.SourcePath))
                    deleting.Add(f.Id);
        }

        if (deleting.Count == 0)
            return [];

        // Keep an excess version where one will do - it is history, while a file
        // in a category purged by path is one the user wants gone - and any other
        // record where none will: a file deleted from disk can hold the last copy
        // of content another file's .fileref still needs. Only excess versions
        // were considered, so a purge without one checked nothing at all.
        var kept = excessIds.Count == 0
            ? []
            : await _catalog.GetNeededContentCopiesAsync(backupSetId, deleting.ToList(), excessIds, ct);
        // A kept copy survives, so content it covers needs no second one.
        var rest = deleting.Where(id => !kept.Contains(id)).ToList();
        var keepable = rest.Where(id => !duplicates.Contains(id)).ToList();
        if (keepable.Count > 0)
            kept.UnionWith(await _catalog.GetNeededContentCopiesAsync(backupSetId, rest, keepable, ct));
        return kept;
    }

    // ------------------------------------------------------------------
    // Phase 5: Catalog-duplicate detection
    // ------------------------------------------------------------------

    /// <summary>
    /// Detect FileRecords that share a SourcePath with another non-deleted
    /// FileRecord while both point at the CURRENT disc location (i.e.
    /// neither is in a "_prev" subtree).  This is a catalog anomaly — the
    /// destination only holds one physical copy at the current path, so the
    /// extra rows are dead weight that confuse retention logic and inflate
    /// counts.  The most common cause is running "Seed from existing
    /// backup" more than once on the same destination before
    /// <see cref="DirectoryBackupService.SeedFromExistingDirectoryAsync"/>
    /// became idempotent.
    ///
    /// For each affected SourcePath the newest BackedUpUtc record is kept;
    /// older "current"-pointing copies are returned as cleanup candidates.
    /// Physical-file deletion is intentionally skipped because every
    /// duplicate row points at the same on-disk file as the survivor.
    /// </summary>
    private List<OrphanedDirectoryItem> DetectCatalogDuplicates(
        List<OrphanedDirectoryItem> orphanedDirs,
        List<OrphanedDirectoryItem> excludedItems,
        ClassifyProgress? progress = null)
    {
        if (_activeFiles is null) return [];

        var alreadyOffered = AlreadyOfferedFilter(orphanedDirs);
        var excludedPaths = new HashSet<string>(
            excludedItems
                .Where(i => i.MatchingSourcePaths is not null)
                .SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);

        // Restrict to records that point at a CURRENT location and aren't
        // already claimed by an earlier phase.
        var eligibleCurrent = _activeFiles
            .Where(f =>
            {
                progress?.Bump();
                if (HistoryPaths.IsPreviousVersion(f.DiscPath)) return false;
                if (alreadyOffered(f.SourcePath))
                    return false;
                if (excludedPaths.Contains(f.SourcePath)) return false;
                return true;
            })
            .ToList();

        var duplicates = new List<FileRecord>();
        var groupedByPath = eligibleCurrent
            .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groupedByPath)
        {
            var rows = group
                .OrderByDescending(f => f.BackedUpUtc)
                .ToList();
            if (rows.Count <= 1) continue;
            // Keep newest BackedUpUtc, mark the rest as duplicates.
            for (int i = 1; i < rows.Count; i++)
                duplicates.Add(rows[i]);
        }

        if (duplicates.Count == 0) return [];

        var results = new List<OrphanedDirectoryItem>();
        var dirGroups = duplicates
            .GroupBy(f => Path.GetDirectoryName(f.SourcePath) ?? f.SourcePath,
                     StringComparer.OrdinalIgnoreCase);

        foreach (var group in dirGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var records = group.ToList();
            results.Add(new OrphanedDirectoryItem
            {
                DirectoryPath = group.Key,
                Reason = OrphanedReason.CatalogDuplicate,
                FileCount = records.Count,
                TotalSizeBytes = records.Sum(f => f.SizeBytes),
                ExcessVersionRecords = records,
                Files = records
                    .OrderBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(r => r.BackedUpUtc)
                    .Select(r => new OrphanedFileInfo(
                        Path.GetFileName(r.SourcePath),
                        r.SourcePath,
                        r.SizeBytes,
                        $"(seeded {r.BackedUpUtc.ToLocalTime():yyyy-MM-dd HH:mm})")
                    { RecordId = r.Id })
                    .ToList(),
                // Intentionally NULL: every duplicate points at the same
                // physical file as the surviving record.  Deleting the file
                // would orphan the survivor.  Only the extra catalog rows
                // need to be removed.
                DiscFilePaths = null,
            });
        }

        return results;
    }

    // ------------------------------------------------------------------
    // Manual exclusion scan
    // ------------------------------------------------------------------

    /// <summary>
    /// Scan the catalog for files matching the exclusion patterns and add them
    /// to the list as purgeable items.
    /// </summary>
    private async Task ScanForExcludedAsync()
    {
        // The manual exclusion scan filters the catalog's active records, so it
        // needs the catalog loaded.  With the catalog scan now on-demand, load
        // it here if the user jumped straight to this without scanning first.
        if (_activeFiles is null)
            await LoadAsync();
        if (_activeFiles is null)
            return;

        // Remove previous manual exclusion-pattern items (keep auto-detected ones).
        bool removedAny = false;
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].Reason == OrphanedReason.MatchesExclusionPattern)
            {
                Items.RemoveAt(i);
                removedAny = true;
            }
        }

        var patterns = ParsePatterns(ExclusionPatterns);
        if (patterns.Count == 0)
        {
            if (removedAny) RebuildCategories();
            UpdateSummaryText();
            return;
        }

        var filter = GlobMatcher.CreateFilter(patterns);
        if (filter is null)
        {
            if (removedAny) RebuildCategories();
            UpdateSummaryText();
            return;
        }

        IsLoading = true;
        SummaryText = "Scanning for excluded files...";

        try
        {
            // Build set of directories already shown as orphaned so we don't
            // double-count files. DirectoryPrefixSet answers "is this file inside
            // any of them" — a List here would bind .Contains to exact string
            // equality, which compiles and silently means something else.
            var orphanedDirPaths = AlreadyOfferedFilter(Items
                .Where(i => i.Reason is OrphanedReason.RemovedFromSources or OrphanedReason.DeletedFromDisk)
                .ToList());

            // Also skip files already flagged by auto-detected exclusions.
            var alreadyFlaggedPaths = new HashSet<string>(
                Items
                    .Where(i => i.Reason == OrphanedReason.MatchesConfiguredExclusion && i.MatchingSourcePaths is not null)
                    .SelectMany(i => i.MatchingSourcePaths!),
                StringComparer.OrdinalIgnoreCase);

            // Run the filter on a background thread — could be thousands of files.
            var excluded = await Task.Run(() =>
            {
                return _activeFiles
                    .Where(f =>
                    {
                        // Skip files already covered by an orphaned directory.
                        if (orphanedDirPaths(f.SourcePath))
                            return false;

                        // Skip files already covered by auto-detected exclusions.
                        if (alreadyFlaggedPaths.Contains(f.SourcePath))
                            return false;

                        return filter(f.SourcePath);
                    })
                    .ToList();
            });

            if (excluded.Count == 0)
            {
                if (removedAny) RebuildCategories();
                UpdateSummaryText();
                return;
            }

            // Group by parent directory.
            var dirGroups = excluded
                .GroupBy(f => Path.GetDirectoryName(f.SourcePath) ?? f.SourcePath,
                         StringComparer.OrdinalIgnoreCase);

            foreach (var group in dirGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                // Dedupe by SourcePath so retention versions collapse to one row.
                var byPath = group
                    .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var item = new OrphanedDirectoryItem
                {
                    DirectoryPath = group.Key,
                    Reason = OrphanedReason.MatchesExclusionPattern,
                    FileCount = byPath.Count,
                    TotalSizeBytes = group.Sum(f => f.SizeBytes),
                    MatchingSourcePaths = group.Select(f => f.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    Files = byPath
                        .Select(g => new OrphanedFileInfo(
                            Path.GetFileName(g.Key), g.Key, g.Sum(f => f.SizeBytes)))
                        .ToList(),
                    DiscFilePaths = _targetDir is null ? null
                        : group.Select(f => f.DiscPath.Replace('/', '\\')).ToList(),
                };
                item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsAllSelected));
                Items.Add(item);
            }

            RebuildCategories();
            UpdateSummaryText();
        }
        catch (Exception ex)
        {
            SummaryText = $"Scan failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ------------------------------------------------------------------
    // Destination filesystem scan
    // ------------------------------------------------------------------

    /// <summary>
    /// Walk the backup destination directory and surface two extra categories
    /// that the catalog-only classification can't discover:
    ///   • <see cref="OrphanedReason.UntrackedFile"/> — files present in the
    ///     destination but absent from the catalog.
    ///   • <see cref="OrphanedReason.CatalogDeleted"/> — files whose catalog
    ///     records are all <see cref="FileRecord.IsDeleted"/> = true but
    ///     which are still physically on disk.
    /// Removes any prior results from these two categories before re-running,
    /// so a second scan replaces (not duplicates) the prior findings.
    /// </summary>
    private async Task ScanDestinationAsync()
    {
        if (_targetDir is null)
            return;

        // The busy flag goes up before anything is awaited, so that no other
        // action can start in between (every command tests IsBusy). It also gives
        // immediate feedback: it greys the Scan button and shows a wait cursor
        // through the initialization below - clearing a potentially large Items
        // collection and loading every catalog record - which runs on the UI
        // thread and can take a few seconds before the background walk starts.
        IsScanningDestination = true;
        DestinationScanStatusText = "Scanning destination directory...";
        bool removedAny = false;
        try
        {
            // The destination walk loads its own catalog snapshot (below), so it
            // does not depend on the on-demand catalog classification having run -
            // only on the set's backup folder being there and holding its records.
            // Checking here as well as in CanExecute matters because the drive can
            // be unplugged while the dialog sits open; without it the walk would get
            // as far as throwing DirectoryNotFoundException and report the failure
            // as if it were an unexpected error rather than a disconnected drive.
            await RefreshFolderChecksAsync();
            if (!_destinationAvailable)
            {
                DestinationScanStatusText = !HasFolderProblem
                    ? $"Destination not connected: {_targetDir} — connect it and scan again."
                    : DestinationUnavailableText;
                return;
            }

            // Other sets' backup folders inside this one: their files are in no
            // catalog this scan reads, and would all be listed as untracked.
            // Whatever the drive letter, as everywhere a folder is matched: a set
            // stores the letter its drive had at its own last run. Wrongly
            // matching a folder on another drive only skips it, offering nothing.
            var otherSetsInside = new List<string>();
            string root = JobOptions.FolderWithoutDrive(_targetDir);
            foreach (var other in await _catalog.GetAllBackupSetOptionsAsync())
            {
                if (other.Id != _backupSet.Id
                    && other.JobOptions?.BackupRoot() is { } otherRoot
                    && JobOptions.FolderWithoutDrive(otherRoot) is var inner
                    && inner.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    otherSetsInside.Add(inner[(root.Length + 1)..]);
            }

            // Before the catalog snapshot is taken: a purge leaves alone anything written since.
            _destinationScanStartedUtc = DateTime.UtcNow;

            // Yield at Background priority so WPF actually renders the disabled
            // button before the work below starts.
            await Dispatcher.Yield(DispatcherPriority.Background);

            // Remove any prior destination-only items so re-scanning replaces
            // (not duplicates) previous findings.
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (Items[i].Reason is OrphanedReason.UntrackedFile or OrphanedReason.CatalogDeleted)
                {
                    Items.RemoveAt(i);
                    removedAny = true;
                }
            }

            string targetDir = _targetDir;
            var progress = new Progress<string>(msg => DestinationScanStatusText = msg);
            int setId = _backupSet.Id;

            // Do the WHOLE catalog load + lookup build + destination walk off the
            // UI thread. The catalog read is a SYNCHRONOUS SQLite scan
            // (ExecuteReader + row loop) whose awaited lock completes
            // synchronously when uncontended — so `ConfigureAwait(false)` never
            // actually hops threads and, for a large set, the load and the
            // dictionary build would run on (and freeze) the UI thread. Offload
            // all three phases; only the final Items.Add marshals back.
            var (untracked, catalogDeleted, directoriesSkipped, filesScanned) = await Task.Run(async () =>
            {
                // Pull a lightweight (DiscPath, IsDeleted, SourcePath) row per
                // catalog record — INCLUDING deleted ones so we can detect the
                // CatalogDeleted category (_activeFiles excludes them by design).
                // This dedicated query skips the full 14-column record hydration
                // and, crucially, the ORDER BY sort of the general "get all
                // files" call: the sort returned no rows (so no progress) until
                // the entire set was materialised, which made a large set look
                // frozen for many minutes before the walk began. The unsorted
                // streaming read advances the counter from the first batch.
                var loadProgress = new Progress<int>(
                    n => DestinationScanStatusText = $"Loading catalog: {n:N0} records\u2026");

                // Aggregate as the rows arrive rather than materialising them.
                // The walk needs one bit per disc path (is anything still
                // active?) and, only for paths where everything is deleted, one
                // source path for display - so a list of records per path, on top
                // of a list of every row, costs about as much again as the answer.
                // Measured on a 2,810,190-row set: 1,751 MB the old way, 754 MB
                // this way, with identical verdicts on all 2,803,380 paths.
                // Keyed by a 128-bit hash of the path rather than the path
                // itself: the strings are the whole cost at this scale, and
                // Services.DiscPathKey documents why hashing cannot cause a
                // wrongful deletion here (a collision can only make a file look
                // MORE tracked, never less).
                var discPathLookup = new Dictionary<UInt128, Services.DestPathState>();

                await _catalog.ForEachDiscPathEntryAsync(
                    setId,
                    (discPath, isDeleted, sourcePath) =>
                    {
                        // DiscPathKey normalises separators and case itself, so
                        // no per-row string is built here either.
                        var normalised = Services.DiscPathKey.From(discPath);
                        discPathLookup.TryGetValue(normalised, out var current);

                        if (!isDeleted)
                        {
                            // An active record settles the question, and drops
                            // the source path we were holding for display: it is
                            // only ever shown when nothing active remains. This
                            // is where most of the memory goes - the vast
                            // majority of paths are active.
                            discPathLookup[normalised] = new Services.DestPathState(true, null);
                        }
                        else if (!current.HasActive && current.SourcePathWhenAllDeleted is null)
                        {
                            // First deleted record for a path not yet claimed by
                            // an active one: keep its source path in case none
                            // ever arrives.
                            discPathLookup[normalised] = new Services.DestPathState(false, sourcePath);
                        }
                        // Otherwise the path is already answered; store nothing.
                    },
                    _closed.Token,
                    loadProgress).ConfigureAwait(false);

                // The walk is parallel, enumerates each directory once, and
                // builds no string for a file that is already tracked. See
                // Services\DestinationWalker.cs — and tools\dest_walk_test,
                // which pins its verdicts against the original sequential walk,
                // because this is what Cleanup offers to delete.
                return Services.DestinationWalker.Walk(
                    targetDir, discPathLookup, TryReconstructSourcePath, progress, ct: _closed.Token,
                    skipFolders: otherSetsInside);
            });

            // ---- UI thread from here on ----
            void AddCategory(OrphanedReason reason, List<(string DiscRel, long Size, string? SourcePath)> hits)
            {
                if (hits.Count == 0) return;

                // Group by parent directory in disc-relative space so the
                // tree shows "C\Users\foo\file.txt" rather than a flat list.
                var dirGroups = hits.GroupBy(
                    h => Path.GetDirectoryName(h.DiscRel) ?? "",
                    StringComparer.OrdinalIgnoreCase);

                foreach (var group in dirGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var hitList = group.ToList();
                    // DirectoryPath here lives in disc-relative space (e.g.
                    // "C\Users\foo").  That's a different "path space" from
                    // the source-absolute paths in the catalog-side
                    // categories, but BuildTree builds one tree per
                    // category so there's no cross-category mixing.
                    string dirKey = string.IsNullOrEmpty(group.Key) ? "(root)" : group.Key;
                    var item = new OrphanedDirectoryItem
                    {
                        DirectoryPath = dirKey,
                        Reason = reason,
                        FileCount = hitList.Count,
                        TotalSizeBytes = hitList.Sum(h => h.Size),
                        Files = hitList
                            .OrderBy(h => h.DiscRel, StringComparer.OrdinalIgnoreCase)
                            .Select(h => new OrphanedFileInfo(
                                Path.GetFileName(h.DiscRel),
                                // Prefer the reconstructed/known source path
                                // for the tooltip; fall back to the disc
                                // path so the user always sees something
                                // meaningful.
                                h.SourcePath ?? h.DiscRel,
                                h.Size)
                            { DiscRel = h.DiscRel })
                            .ToList(),
                        DiscFilePaths = hitList.Select(h => h.DiscRel).ToList(),
                    };
                    item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsAllSelected));
                    Items.Add(item);
                }
            }

            AddCategory(OrphanedReason.UntrackedFile, untracked);
            AddCategory(OrphanedReason.CatalogDeleted, catalogDeleted);

            RebuildCategories();
            UpdateSummaryText();

            int newCount = untracked.Count + catalogDeleted.Count;
            string skippedSuffix = directoriesSkipped > 0
                ? $", {directoriesSkipped:N0} inaccessible directories skipped"
                : "";
            DestinationScanStatusText = newCount == 0
                ? $"Destination scan complete — examined {filesScanned:N0} files, no extras found{skippedSuffix}."
                : $"Destination scan complete — examined {filesScanned:N0} files, found {untracked.Count:N0} untracked + {catalogDeleted.Count:N0} catalog-deleted{skippedSuffix}.";
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window closed mid-scan.
        }
        catch (Exception ex)
        {
            DestinationScanStatusText = $"Scan failed: {ex.Message}";
            if (removedAny) RebuildCategories();
        }
        finally
        {
            IsScanningDestination = false;
        }
    }

    /// <summary>
    /// Whether a catalogued source file is really gone, given the set of file
    /// names its directory was found to contain (<c>null</c> when the directory
    /// itself is gone).
    ///
    /// <para>A name missing from the directory listing is CONFIRMED with a direct
    /// <see cref="File.Exists"/> before the file is reported. The name test is
    /// what makes the scan affordable — one directory read instead of a stat per
    /// catalogued file — but it compares two strings that reached us by different
    /// routes: the listing comes from the live directory, while the catalog path
    /// may have been recorded from a USN journal record. Any disagreement in form
    /// (an 8.3 short name, a differently normalised Unicode name) would read as
    /// "missing" and put a perfectly good backup on the deletion list. The
    /// confirming stat costs one call per file ALREADY believed missing, on a
    /// directory the probe just warmed, and it removes that entire class of false
    /// positive. A directory that is itself gone needs no confirmation.</para>
    /// </summary>
    private static bool IsSourceGone(string sourcePath, HashSet<string>? presentNames)
    {
        if (presentNames is null)
            return true;    // the whole directory is gone

        if (presentNames.Contains(Path.GetFileName(sourcePath)))
            return false;

        try
        {
            return !File.Exists(sourcePath);
        }
        catch
        {
            // Cannot tell: treat as present, because the cost of being wrong in
            // that direction is one uncleaned file, and in the other direction is
            // a deleted backup.
            return false;
        }
    }

    /// <summary>
    /// How many directories to probe at once in the deleted-file check. Matches
    /// the value CacheMaintenance measured for the same kind of work (cold NTFS
    /// metadata lookups): 16 gave 235 probes/s against 21 single-threaded, and 32
    /// bought only ~20% more while making the drive unresponsive to everything
    /// else.
    /// </summary>
    private const int DirectoryProbeParallelism = 16;

    /// <summary>
    /// How many source paths the purge marks deleted per catalog call. This is a
    /// PROGRESS-GRANULARITY knob, not a performance one: the work is identical
    /// either way, but a single directory can carry hundreds of thousands of
    /// paths, and reporting only between directories is what made the purge sit
    /// on one unchanging count for days. 512 keeps the reporting gap far below
    /// the 500 ms throttle while adding one statement prepare per chunk.
    /// </summary>
    private const int PurgePathChunkSize = 512;

    /// <summary>
    /// One directory's probe result.
    /// <list type="bullet">
    /// <item><c>Skip</c> - the directory could not be read, so nothing about it
    /// can be proven and none of its files may be offered for deletion.</item>
    /// <item><c>PresentNames == null</c> (and not skipped) - the directory itself
    /// is gone, so every catalogued file under it is gone with it.</item>
    /// <item>otherwise - the file names that ARE present, to test each catalogued
    /// file against.</item>
    /// </list>
    /// </summary>
    private readonly record struct DirProbe(bool Skip, HashSet<string>? PresentNames);

    /// <summary>
    /// Read one directory's file names, or classify it as gone/unreadable.
    /// Static and self-contained so it is safe to call from many threads at once.
    /// </summary>
    private static DirProbe ProbeDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return new DirProbe(false, null);

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(dir))
                names.Add(Path.GetFileName(file));
            return new DirProbe(false, names);
        }
        catch
        {
            // Permission denied, a reparse point that will not open, a share that
            // dropped mid-walk. We cannot prove anything here is missing, and an
            // unverifiable claim must never become an offer to delete a backup.
            return new DirProbe(true, null);
        }
    }

    /// <summary>
    /// Per-root availability results for one classification pass, so each volume
    /// is probed once rather than once per directory. Keyed by path root
    /// (e.g. <c>D:\</c>).
    /// </summary>
    private readonly Dictionary<string, bool> _rootAvailability =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Roots found unavailable during the last pass, for reporting.</summary>
    private readonly List<string> _unavailableRoots = [];

    /// <summary>
    /// Whether the volume <paramref name="path"/> lives on is currently
    /// reachable. An unreachable root must never be classified: every path on it
    /// answers "missing", so an unplugged source drive would otherwise present
    /// its whole contents as deleted-from-disk, and cleaning that would delete
    /// live backups.
    /// </summary>
    private bool IsRootAvailable(string path)
    {
        string root;
        try
        {
            root = Path.GetPathRoot(path) ?? "";
        }
        catch
        {
            return false;
        }
        if (root.Length == 0)
            return false;

        if (_rootAvailability.TryGetValue(root, out bool known))
            return known;

        bool available;
        try
        {
            available = Directory.Exists(root);
        }
        catch
        {
            available = false;
        }

        _rootAvailability[root] = available;
        if (!available)
            _unavailableRoots.Add(root);
        return available;
    }

    /// <summary>
    /// What the destination walk needs to know about one disc path, ALREADY
    /// AGGREGATED across every catalog row that mentions it.
    ///
    /// <para>Holding the rows themselves would mean a <c>List</c> object per
    /// path plus a source-path string per row, for a question that reduces to a
    /// single bit for all but a handful of paths. <c>SourcePathWhenAllDeleted</c>
    /// is null whenever <c>HasActive</c> is true, so the strings for the
    /// overwhelming majority of paths become garbage as soon as they are read.
    /// See <c>ICatalogRepository.ForEachDiscPathEntryAsync</c> for the numbers.</para>
    /// </summary>
    /// <param name="HasActive">
    /// True if any record for this disc path is still active, meaning the file on
    /// disk is properly tracked and the walk should skip it.
    /// </param>
    /// <param name="SourcePathWhenAllDeleted">
    /// Source path to show for a file whose records are ALL deleted; null when
    /// <paramref name="HasActive"/> is true.
    /// </param>
    /// <summary>
    /// Best-effort source-path reconstruction from a disc-relative path.
    /// Examples:
    ///   <c>C\Users\foo\file.txt</c> → <c>C:\Users\foo\file.txt</c>
    ///   <c>C_prev\Users\foo\file.txt.v3</c> → <c>C:\Users\foo\file.txt</c>
    /// Used purely for tooltip display so the user can guess where a
    /// destination file came from; returning <c>null</c> just falls back to
    /// showing the disc-relative path.
    /// </summary>
    private static string? TryReconstructSourcePath(string discRelativePath)
    {
        if (discRelativePath.Length < 2) return null;

        string first = discRelativePath.Split('\\', '/')[0];

        string drivePrefix;
        if (first.Length == 1 && char.IsLetter(first[0]))
        {
            drivePrefix = first;
        }
        else if (first.Length > 1 && first.EndsWith("_prev", StringComparison.OrdinalIgnoreCase)
                 && char.IsLetter(first[0]))
        {
            drivePrefix = first[0].ToString();
        }
        else
        {
            return null;
        }

        if (discRelativePath.Length <= first.Length + 1) return null;
        string afterDrive = discRelativePath[(first.Length + 1)..];

        if (first.EndsWith("_prev", StringComparison.OrdinalIgnoreCase))
        {
            afterDrive = StripBackupSuffixes(afterDrive);
        }
        else
        {
            if (afterDrive.EndsWith(".dedup", StringComparison.OrdinalIgnoreCase))
                afterDrive = afterDrive[..^6];
            else if (afterDrive.EndsWith(".fileref", StringComparison.OrdinalIgnoreCase))
                afterDrive = afterDrive[..^8];
        }

        return drivePrefix + @":\" + afterDrive;
    }

    private static string StripBackupSuffixes(string path)
    {
        if (path.EndsWith(".dedup", StringComparison.OrdinalIgnoreCase))
            path = path[..^6];
        else if (path.EndsWith(".fileref", StringComparison.OrdinalIgnoreCase))
            path = path[..^8];

        int lastDot = path.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < path.Length - 1
            && path[lastDot + 1] == 'v'
            && int.TryParse(path[(lastDot + 2)..], out _))
        {
            path = path[..lastDot];
        }

        return path;
    }

    // ------------------------------------------------------------------
    // Purge
    // ------------------------------------------------------------------

    /// <summary>
    /// Ask the running purge to stop.  What that costs depends on which half it
    /// is in, and the two are deliberately different:
    ///
    /// <para><b>Catalog phase</b> — everything happens inside one transaction,
    /// so cancelling throws out of the loop, <c>tx.Complete()</c> is never
    /// reached and the whole thing rolls back. Nothing changed, and nothing on
    /// the destination was touched: physical deletion has not started yet.</para>
    ///
    /// <para><b>Deletion phase</b> — the catalog has already committed, so this
    /// cannot undo anything. It stops where it stands; files not yet deleted
    /// keep their tombstoned rows and reappear under "catalog-deleted files" on
    /// the next destination scan. The summary says so rather than reporting a
    /// clean result.</para>
    ///
    /// <para>Before this existed the only way out of a long purge was to close
    /// the application — which did roll the transaction back, but discarded the
    /// work with no way to say "stop" and keep what had been done. A real
    /// cleanup ran for two days that way.</para>
    /// </summary>
    private void CancelPurge()
    {
        if (_purgeCts is not { IsCancellationRequested: false }) return;
        _purgeCts.Cancel();
        // Say it immediately: cancellation lands on the next per-path check, and
        // on a slow catalog that can still be a moment away. A button that grays
        // out with no other change reads as "did that do anything?".
        PurgeStatusText = "Cancelling...";
        SummaryText = "Cancelling...";
    }

    /// <summary>
    /// The source path each stored file of these items belongs to, for the
    /// source-side categories (a row there is a source path, and its stored
    /// files - current copy and versions - are in the item's DiscFilePaths with
    /// nothing to say whose they are). One pass over the scan's records, and
    /// only when some item is part-ticked.
    /// </summary>
    private Dictionary<string, string> SourcePathsByDiscPath(IEnumerable<OrphanedDirectoryItem> items)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<string>(
            items.Where(i => i.ExcessVersionRecords is null && i.MatchingSourcePaths is not null)
                 .SelectMany(i => i.MatchingSourcePaths!),
            StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0 || _activeFiles is null)
            return map;
        foreach (var f in _activeFiles)
            if (sources.Contains(f.SourcePath))
                map.TryAdd(f.DiscPath.Replace('/', '\\'), f.SourcePath);
        return map;
    }

    /// <summary>
    /// The part of <paramref name="item"/> that <paramref name="rows"/> (some
    /// of its file rows) stand for: their source paths, records or stored
    /// files, and nothing else. A stored file that cannot be attributed to a
    /// row is in no part, so it is never deleted on a row's behalf.
    /// </summary>
    private static OrphanedDirectoryItem Restrict(
        OrphanedDirectoryItem item, IReadOnlyCollection<OrphanedFileInfo> rows,
        IReadOnlyDictionary<string, string> sourceByDisc)
    {
        List<string>? matching = item.MatchingSourcePaths;
        List<FileRecord>? records = item.ExcessVersionRecords;
        List<string>? discs = item.DiscFilePaths;

        if (records is not null)
        {
            var ids = rows.Select(r => r.RecordId).OfType<long>().ToHashSet();
            records = records.Where(r => ids.Contains(r.Id)).ToList();
            if (discs is not null)
            {
                var keep = records.Select(r => r.DiscPath.Replace('/', '\\'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                discs = discs.Where(keep.Contains).ToList();
            }
            if (matching is not null)
            {
                var paths = records.Select(r => r.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                matching = matching.Where(paths.Contains).ToList();
            }
        }
        else if (matching is not null)
        {
            var paths = rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            matching = matching.Where(paths.Contains).ToList();
            discs = discs?.Where(d => sourceByDisc.TryGetValue(d, out var src) && paths.Contains(src)).ToList();
        }
        else if (item.Reason is OrphanedReason.UntrackedFile or OrphanedReason.CatalogDeleted)
        {
            var keep = rows.Select(r => r.DiscRel).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            discs = discs?.Where(keep.Contains).ToList();
        }
        else
        {
            // A catalog-side item without a path list would be purged by
            // directory prefix, the whole of it, which no part of it may be.
            // Nothing in it can be told apart, so its parts purge nothing.
            matching = [];
            discs = discs is null ? null : [];
        }

        return new OrphanedDirectoryItem
        {
            DirectoryPath = item.DirectoryPath,
            Reason = item.Reason,
            FileCount = rows.Count,
            TotalSizeBytes = rows.Sum(r => r.Size),
            MatchingSourcePaths = matching,
            ExcessVersionRecords = records,
            Files = [.. rows],
            DiscFilePaths = discs,
            IsSelected = item.IsSelected,
        };
    }

    private async void PurgeSelected()
    {
        // What is ticked, per item: all of it, or all but the file rows the user
        // unticked (see OrphanedNodeViewModel.GetCheckedSelections).
        var selections = Categories
            .SelectMany(c => c.GetCheckedSelections())
            .DistinctBy(s => s.Item)
            .ToList();
        if (selections.Count == 0 || IsBusy) return;

        // Not while the set is backing up (or seeding) in the main window: the
        // backup is writing exactly the catalog rows and files this would delete.
        if (RowWork?.DescribeBusy() is { } busy)
        {
            string msg = $"This set is {busy} right now, so it was not cleaned. Clean it up when that has finished.";
            SummaryText = msg;
            System.Windows.MessageBox.Show(msg, "Cleanup",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        // Refuse outright if the set has a destination that isn't reachable.
        //
        // Cleaning is two halves — mark the catalog rows deleted, then delete the
        // backed-up files — and only the first half can run without the drive.
        // Doing that half alone is strictly worse than doing nothing: not one byte
        // is freed, and because every catalog-side category classifies only ACTIVE
        // files, the rows it just tombstoned drop out of the catalog scan forever.
        // The files would then be findable only through the destination scan's
        // "catalog-deleted" category, which is not where anyone would think to look
        // for them. Previously this ran silently: _targetDir is only the CONFIGURED
        // path, so with the drive unplugged the purge marked the rows, found
        // File.Exists false for every path, counted zero deletions AND zero
        // failures, and reported plain success.
        //
        // Busy before the check is awaited: a second click on Purge meanwhile
        // would otherwise pass the IsBusy test above and purge the same items twice.
        IsPurging = true;
        await RefreshFolderChecksAsync();
        if (IsDestinationUnavailable)
        {
            IsPurging = false;
            string msg = _folderCheckError is null && _sharedWith is null && _recordsElsewhere is { } elsewhere
                ? $"Some of this set's backed-up files are recorded in {elsewhere}, not in its backup " +
                  $"folder ({_targetDir}), so nothing was cleaned: the cleanup would retire their records " +
                  "without deleting their files."
                : HasFolderProblem
                ? DestinationUnavailableText
                : $"Destination not connected ({_targetDir}) — nothing was cleaned. " +
                  "Connect the drive and run the cleanup again; marking the catalog " +
                  "without deleting the backed-up files would free no space and would " +
                  "hide those files from the catalog scan.";
            SummaryText = msg;
            LastCleanupResultText = $"Last cleanup at {DateTime.Now:HH:mm:ss}: {msg}";
            return;
        }

        // A part-ticked item is purged as the part made of its ticked rows, and
        // what is left of it - its unticked rows - stays listed, unticked.
        var selected = new List<OrphanedDirectoryItem>(selections.Count);
        var afterPurge = new List<(OrphanedDirectoryItem Old, OrphanedDirectoryItem? Remaining)>(selections.Count);
        var partial = selections.Where(s => s.Unticked is not null).ToList();
        var sourceByDisc = SourcePathsByDiscPath(partial.Select(s => s.Item));
        foreach (var (item, unticked) in selections)
        {
            if (unticked is null)
            {
                selected.Add(item);
                afterPurge.Add((item, null));
                continue;
            }
            var untickedRows = new HashSet<OrphanedFileInfo>(unticked, ReferenceEqualityComparer.Instance);
            selected.Add(Restrict(item, item.Files!.Where(f => !untickedRows.Contains(f)).ToList(), sourceByDisc));
            var remaining = Restrict(item, unticked, sourceByDisc);
            remaining.IsSelected = false;
            afterPurge.Add((item, remaining));
        }

        _purgeCts?.Dispose();
        _purgeCts = new CancellationTokenSource();
        var ct = _purgeCts.Token;

        LastCleanupResultText = "";

        // Every stage shows in BOTH lines - the header and the line beside Close -
        // and on the set's row in the main window. The first progress report can
        // be a long wait (for the background service's batch, for the re-checks
        // below), and an empty line beside Close looks finished.
        void ShowStage(string text)
        {
            SummaryText = text;
            PurgeStatusText = text;
            RowWork?.Progress(text);
        }

        // Hold the set: its row in the main window, and the background service,
        // which checks this marker before backing the set up. Released when the
        // purge ends, however it ends.
        RowWork?.Begin(_purgeCts);
        using var cleaningHold = _catalog.HoldSetForCleanup(_backupSet.Id);
        ShowStage("Cleaning up: getting started...");
        string rowResult = "Cleanup finished.";
        bool rowError = false;

        try
        {
            // Snapshot data needed by the background thread before leaving
            // the UI thread.  MatchingSourcePaths, ExcessVersionRecords,
            // DiscFilePaths, and DirectoryPath are plain properties, safe
            // to capture.
            var workItems = selected.Select(item => new
            {
                item.DirectoryPath,
                item.Reason,
                item.MatchingSourcePaths,
                item.ExcessVersionRecords,
                item.DiscFilePaths,
                // A catalog-deleted row's stored path, and the source path of a
                // retired record there (the row shows its stored path again when
                // none was known).
                CatalogDeletedFiles = item.Reason == OrphanedReason.CatalogDeleted && item.Files is not null
                    ? item.Files.Where(f => f.DiscRel is not null && !string.Equals(f.Path, f.DiscRel, StringComparison.Ordinal))
                        .Select(f => (DiscRel: f.DiscRel!, SourcePath: f.Path)).ToList()
                    : null,
            }).ToList();

            int backupSetId = _backupSet.Id;
            string? targetDir = _targetDir;
            // Route live progress into BOTH the transient action-row line
            // (PurgeStatusText) and the prominent header subtitle
            // (SummaryText, right under the "Cleanup" title).  The header is
            // where the user's eye rests, so echoing progress there is what
            // makes the purge visibly "doing something" instead of sitting on
            // a static "Purging..." while the real updates hide in the small
            // grey action-row text.
            // Cleanup surfaces progress as text labels (not a percentage bar), so
            // it only needs the report's Text; the shared DestinationFilePurger now
            // speaks ProgressReport (text + optional percent).
            var progress = new Progress<Services.ProgressReport>(report => ShowStage(report.Text));
            var since = new[] { _catalogScanStartedUtc, _destinationScanStartedUtc }
                .Where(t => t is not null).Min();

            // On a background thread, though it awaits: the catalog calls do their
            // SQLite work synchronously before they return (statements, row
            // loops), and the empty-directory sweep can walk thousands of
            // directories. Awaited on the UI thread, both would freeze it.
            int keptForReferences = 0;
            int leftAloneSinceScan = 0;
            int keptInUse = 0;
            var purge = Task.Run(async () =>
            {
                int catPurged = 0;
                // Excess-version records held back because a .fileref still needs
                // their bytes (RecheckNeededCopiesAsync, inside the transaction).
                HashSet<long> keptIds = [];
                // Source paths backed up again since the scan or back on disk, and
                // stored paths belonging to them or written since: left alone (see
                // the re-check).
                var backedUpAgain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rewrittenDiscPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int leftAlone = 0;
                // Stored files a live record points at once the catalog update
                // is done: never deleted (see FindDiscPathsInUseAsync).
                var stillInUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Retired copies made live again for references that needed them.
                var revivedDiscPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int inUseKept = 0;
                int fDeleted = 0;
                int fFailed = 0;
                int fAbsent = 0;
                long bytes = 0;

                // The catalog phase's throttle (the disk phase, in
                // DestinationFilePurger, has its own): a report per work item
                // floods the UI thread on a purge of tens of thousands of them.
                var cadence = new ProgressCadence();

                // Count the thing the user is waiting on (design.md, "Long phases
                // must name what they are doing").  A work item is a DIRECTORY,
                // but the cost is per CATALOG ROW, and one directory can carry
                // hundreds of thousands of them.  Counting directories made the
                // purge sit on a single unchanging "97,059/97,187" for days while
                // it ground through one item's path list — indistinguishable from
                // a freeze, and the second time this exact illusion has been
                // reported.  So the denominator is rows, and the counter advances
                // inside the per-path work, not just between items.
                long totalUnits = 0;
                foreach (var w in workItems)
                {
                    if (w.Reason is OrphanedReason.UntrackedFile
                                  or OrphanedReason.CatalogDeleted)
                        continue;
                    if ((w.Reason == OrphanedReason.ExcessVersion
                         || w.Reason == OrphanedReason.CatalogDuplicate)
                        && w.ExcessVersionRecords is not null)
                        totalUnits += w.ExcessVersionRecords.Count;
                    else if (w.MatchingSourcePaths is not null)
                        totalUnits += w.MatchingSourcePaths.Count;
                    else
                        totalUnits += 1;   // an item with no path list, which purges nothing
                }
                long doneUnits = 0;

                // Emit a throttled progress line.  `force` is for the final
                // report, which must always land so the user sees a true N/N.
                // An empty dirPath drops the trailing ": " rather than printing
                // a dangling separator, and a zero total reports 100% instead of
                // dividing by it — a purge of nothing is complete, not 1/1.
                void ReportUnits(string dirPath, bool force = false)
                {
                    if (!cadence.IsDue() && !force)
                        return;
                    int pct = totalUnits <= 0 ? 100 : (int)(doneUnits * 100L / totalUnits);
                    string suffix = string.IsNullOrEmpty(dirPath) ? "" : $": {dirPath}";
                    ((IProgress<Services.ProgressReport>)progress).Report(
                        $"Updating catalog {doneUnits:N0}/{totalUnits:N0} ({pct}%){suffix}");
                }

                // -- 0. Wait for the background service to stop backing this set
                //       up. It stops a run within a second of seeing the marker
                //       taken above, and starts none while the marker is there;
                //       a run still going would write files at the paths the
                //       purge deletes. A cancel here changes nothing (see the
                //       catch). --
                if (_catalog.IsSetBeingBackedUpInBackground(backupSetId))
                {
                    ((IProgress<Services.ProgressReport>)progress).Report(
                        "Cleaning up: waiting for the background service to pause its backup of this set...");
                    while (_catalog.IsSetBeingBackedUpInBackground(backupSetId))
                        await Task.Delay(250, ct);
                }

                // -- 0b. Hash the plain copies a .fileref might resolve to that
                //       have no hash (a seed with Skip hashing records them so):
                //       the re-check below finds a reference's last copy by hash,
                //       and would let one without a hash be deleted. --
                if (targetDir is not null)
                {
                    ((IProgress<Services.ProgressReport>)progress).Report(
                        "Cleaning up: checking copies that duplicate-file references may need...");
                    await Services.ContentAnchors.HashUnhashedAnchorsAsync(_catalog, backupSetId, targetDir, among: null, ct);
                }

                // -- 0c. A file listed as deleted in the catalog can hold the only
                //       copy of content a live reference needs, on a set whose
                //       references lost their copies before the guards that keep
                //       them existed. Of the ticked ones - what this purge deletes -
                //       find those, reading each in full before the transaction
                //       takes the set's write lock; inside it they are only
                //       rechecked and revived. --
                IReadOnlyList<Services.ContentAnchors.CheckedCopy> neededDeletedInCatalog = [];
                var deletedInCatalog = workItems
                    .Where(w => w.CatalogDeletedFiles is not null)
                    .SelectMany(w => w.CatalogDeletedFiles!)
                    .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (targetDir is not null && deletedInCatalog.Count > 0)
                {
                    var copies = new List<FileRecord>();
                    for (int i = 0; i < deletedInCatalog.Count; i++)
                    {
                        var group = deletedInCatalog[i];
                        if (cadence.IsDue())
                            ((IProgress<Services.ProgressReport>)progress).Report(
                                "Cleaning up: checking whether a broken duplicate-file reference needs a "
                                + $"listed file ({i + 1:N0} of {deletedInCatalog.Count:N0})");
                        var at = group.Select(f => f.DiscRel).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        copies.AddRange((await _catalog.GetFileRecordsByPathAsync(backupSetId, group.Key, ct))
                            .Where(r => r.IsDeleted && at.Contains(r.DiscPath.Replace('/', '\\'))));
                    }
                    neededDeletedInCatalog = await Services.ContentAnchors.CheckCopiesAsync(
                        _catalog, backupSetId, targetDir, copies, ct);
                }

                // -- 1. Catalog updates inside a single transaction. --
                ((IProgress<Services.ProgressReport>)progress).Report("Cleaning up: starting the catalog update...");
                var tx = await _catalog.BeginTransactionAsync(backupSetId, ct,
                    onWaitingForOtherProcess: () => ((IProgress<Services.ProgressReport>)progress).Report(
                        "Cleaning up: waiting for the background backup of this set to pause..."));
                try
                {
                    // Anything backed up since the scan is left alone. The scan's
                    // findings predate it: a file listed as deleted from disk may
                    // have come back and been backed up again - by the app or the
                    // background service - and tombstoning its path would mark the
                    // new record deleted and delete its new copy, since the purge
                    // works by path. Checked here, under the set's write lock, so
                    // nothing can be written between this and the tombstoning;
                    // after it, the cleanup marker keeps the service off the set.
                    if (since is { } sinceUtc)
                    {
                        ((IProgress<Services.ProgressReport>)progress).Report(
                            "Cleaning up: checking for files backed up since the scan...");
                        foreach (var (src, disc) in await _catalog.GetRecordsWrittenSinceAsync(backupSetId, sinceUtc, ct))
                        {
                            backedUpAgain.Add(src);
                            rewrittenDiscPaths.Add(disc.Replace('/', '\\'));
                        }
                    }
                    // A file listed as deleted from disk that is back, unchanged
                    // (restored from the recycle bin, say), writes no record, so
                    // the check above cannot see it: it is looked for.
                    foreach (var w in workItems)
                        if (w.Reason == OrphanedReason.DeletedFromDisk && w.MatchingSourcePaths is not null)
                            foreach (var p in w.MatchingSourcePaths)
                                if (File.Exists(p))
                                    backedUpAgain.Add(p);
                    // The stored copies those paths had when scanned are the ones
                    // the items list; keep them too.
                    if (backedUpAgain.Count > 0 && _activeFiles is not null)
                        foreach (var f in _activeFiles)
                            if (backedUpAgain.Contains(f.SourcePath))
                                rewrittenDiscPaths.Add(f.DiscPath.Replace('/', '\\'));

                    ((IProgress<Services.ProgressReport>)progress).Report(
                        "Cleaning up: checking which older copies duplicate-file references still need...");

                    // The .fileref guard again, now, against EVERYTHING this purge
                    // deletes. The scan-time pass only saw the Excess Versions list:
                    // an excess copy could be listed because another plain copy of
                    // its content survived - which a "deleted from disk" or
                    // "excluded" item ticked alongside it then deleted too. And a
                    // backup between the scan and Clean can have made a new
                    // .fileref to a listed copy (a reverted file). This runs under
                    // the purge's transaction, which holds the set's write lock, so
                    // no reference can appear between this check and the delete.
                    keptIds = await RecheckNeededCopiesAsync(workItems.Select(w => (
                        w.Reason, w.DirectoryPath, w.MatchingSourcePaths, w.ExcessVersionRecords)).ToList(),
                        backupSetId, ct);

                    for (int i = 0; i < workItems.Count; i++)
                    {
                        // Throwing here is the point: tx.Complete() is never
                        // reached, so the transaction rolls back and the purge
                        // leaves the catalog exactly as it found it.  Nothing on
                        // the destination has been touched yet either — physical
                        // deletion is phase 2, strictly after this commits.
                        ct.ThrowIfCancellationRequested();

                        var wi = workItems[i];
                        var dirPath = wi.DirectoryPath;
                        ReportUnits(dirPath);

                        if (wi.Reason is OrphanedReason.UntrackedFile)
                        {
                            // No catalog record exists for untracked files;
                            // nothing to purge from the catalog.  Physical
                            // deletion happens in the next phase.
                            continue;
                        }

                        if (wi.Reason is OrphanedReason.CatalogDeleted)
                        {
                            // Catalog already marks these as deleted — no DB
                            // work needed, only the disk-delete pass.
                            continue;
                        }

                        if ((wi.Reason == OrphanedReason.ExcessVersion
                             || wi.Reason == OrphanedReason.CatalogDuplicate)
                            && wi.ExcessVersionRecords is not null)
                        {
                            // Tombstone by row id, NOT via UpdateFileRecordAsync.
                            // These records come from the classifier, which loads
                            // five columns per row; the whole-row update would
                            // write back defaults for everything else — zeroing
                            // Hash, Version and the storage flags that tell restore
                            // how to read each file. It failed loudly instead
                            // ("disc 0 has no owning set") only because DiscId = 0
                            // cannot be routed to a set, which is the single reason
                            // this was a broken cleanup and not a corrupted catalog.
                            var records = wi.ExcessVersionRecords
                                .Where(r => !keptIds.Contains(r.Id)).ToList();
                            doneUnits += wi.ExcessVersionRecords.Count - records.Count;
                            for (int off = 0; off < records.Count; off += PurgePathChunkSize)
                            {
                                int len = Math.Min(PurgePathChunkSize, records.Count - off);
                                var ids = new List<long>(len);
                                for (int k = off; k < off + len; k++)
                                {
                                    ids.Add(records[k].Id);
                                    // Keep the in-memory copy consistent with the row.
                                    records[k].IsDeleted = true;
                                }

                                catPurged += await _catalog.MarkFileRecordsDeletedByIdsAsync(backupSetId, ids, ct);
                                doneUnits += len;
                                ReportUnits(dirPath);
                            }
                        }
                        else if (wi.MatchingSourcePaths is not null)
                        {
                            // Mark exactly the paths this item listed. Every
                            // category that reaches here now carries its own
                            // path list, which is the only way the catalog write
                            // can be guaranteed to match what the user saw and
                            // ticked.
                            //
                            // Chunked purely so progress can move WITHIN one
                            // directory: a single item can hold hundreds of
                            // thousands of paths, and reporting only between
                            // items is what made this look hung.  The call is
                            // already re-entrant inside the open transaction
                            // (it is invoked once per work item today), so the
                            // extra calls cost one statement prepare per chunk.
                            var paths = backedUpAgain.Count == 0
                                ? wi.MatchingSourcePaths
                                : wi.MatchingSourcePaths.Where(p => !backedUpAgain.Contains(p)).ToList();
                            leftAlone += wi.MatchingSourcePaths.Count - paths.Count;
                            doneUnits += wi.MatchingSourcePaths.Count - paths.Count;
                            for (int off = 0; off < paths.Count; off += PurgePathChunkSize)
                            {
                                int len = Math.Min(PurgePathChunkSize, paths.Count - off);
                                catPurged += await _catalog.MarkFilesDeletedBySourcePathsAsync(
                                    backupSetId, paths.GetRange(off, len), ct);
                                doneUnits += len;
                                ReportUnits(dirPath);
                            }
                        }
                        else
                        {
                            // A catalog-side item always lists its paths, and the
                            // catalog is purged by exactly those; one without a
                            // list purges nothing, rather than everything under its
                            // directory, listed or not. A new category must give
                            // its items MatchingSourcePaths.
                            System.Diagnostics.Debug.Fail($"Cleanup item without a path list: {wi.Reason} {wi.DirectoryPath}");
                            doneUnits++;
                            ReportUnits(dirPath);
                        }
                    }

                    // A copy kept for a reference (above) is skipped by the
                    // excess-version branch, but a category purged by source path
                    // retires every record of its file, the kept one included.
                    // It stays live, as its file stays on disk.
                    if (keptIds.Count > 0)
                        catPurged -= await _catalog.MarkFileRecordsLiveByIdsAsync(backupSetId, keptIds, ct);

                    // The ticked catalog-deleted files a broken reference needs
                    // (found before the transaction, step 0c) are live again, if
                    // nothing changed them since: copies kept for a reference.
                    if (targetDir is not null && neededDeletedInCatalog.Count > 0)
                        foreach (var r in await Services.ContentAnchors.ReviveCheckedAsync(
                                     _catalog, backupSetId, targetDir, neededDeletedInCatalog, ct))
                            revivedDiscPaths.Add(r.DiscPath.Replace('/', '\\'));

                    // Force a final true N/N before the disk-delete phase takes
                    // over, so the catalog phase never ends mid-throttle on a
                    // stale number.
                    doneUnits = totalUnits;
                    ReportUnits(string.Empty, force: true);

                    // Last, still under the lock and after retiring everything
                    // above: which of the files about to be deleted does a live
                    // record still store its content at? None should - but the
                    // scan predates whatever ran since, and a seed records the
                    // files it adopts under their original timestamps, so the
                    // "backed up since the scan" check cannot see it. Adopting an
                    // untracked file and then cleaning with it still ticked
                    // deleted the file the seed had just recorded.
                    if (targetDir is not null)
                    {
                        var candidates = workItems
                            .Where(w => w.DiscFilePaths is not null)
                            .SelectMany(w => w.DiscFilePaths!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (candidates.Count > 0)
                        {
                            ((IProgress<Services.ProgressReport>)progress).Report(
                                "Cleaning up: making sure nothing the catalog still uses is deleted...");
                            stillInUse.UnionWith(await _catalog.FindDiscPathsInUseAsync(backupSetId, candidates, ct));
                        }
                    }

                    tx.Complete();
                }
                finally
                {
                    tx.Dispose();
                }

                // -- 2. Physical file deletion (outside the catalog tx so
                //       failures don't roll the catalog back).  Shared with the
                //       post-edit "remove deleted sources" flow via
                //       DestinationFilePurger so both behave identically. --
                if (targetDir is not null)
                {
                    // Collect every disc path to delete, deduplicated so a
                    // single file shared between categories isn't deleted
                    // (or counted) twice.
                    var allDiscPaths = new HashSet<string>(
                        workItems.Where(w => w.DiscFilePaths is not null)
                                 .SelectMany(w => w.DiscFilePaths!),
                        StringComparer.OrdinalIgnoreCase);
                    // Nothing backed up again since the scan - the stored copies
                    // of those paths, and anything written since - except the
                    // files of excess versions being retired by id: a newer
                    // version only makes them more excess, and new versions never
                    // reuse their numbers, so no new copy shares their path.
                    if (rewrittenDiscPaths.Count > 0)
                    {
                        var retiredById = workItems
                            .Where(w => w.Reason == OrphanedReason.ExcessVersion && w.ExcessVersionRecords is not null)
                            .SelectMany(w => w.ExcessVersionRecords!)
                            .Where(r => !keptIds.Contains(r.Id))
                            .Select(r => r.DiscPath.Replace('/', '\\'))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var d in rewrittenDiscPaths)
                            if (!retiredById.Contains(d))
                                allDiscPaths.Remove(d);
                    }

                    // Never delete the file of a record held back above, whichever
                    // category listed it.
                    foreach (var kept in workItems
                                 .Where(w => w.ExcessVersionRecords is not null)
                                 .SelectMany(w => w.ExcessVersionRecords!)
                                 .Where(r => keptIds.Contains(r.Id)))
                        allDiscPaths.Remove(kept.DiscPath.Replace('/', '\\'));
                    if (keptIds.Count > 0 && _activeFiles is not null)
                        foreach (var f in _activeFiles)
                            if (keptIds.Contains(f.Id))
                                allDiscPaths.Remove(f.DiscPath.Replace('/', '\\'));
                    allDiscPaths.ExceptWith(revivedDiscPaths);

                    // Nor one a live record still points at.
                    foreach (var used in stillInUse)
                        if (allDiscPaths.Remove(used))
                            inUseKept++;

                    // Cooperative, not throwing: the catalog transaction above
                    // has already committed, so a cancel here must still report
                    // what it managed to delete rather than unwinding into the
                    // catch and losing the counts.
                    var (deleted, delFailed, delBytes, delAbsent) =
                        Services.DestinationFilePurger.DeleteFilesAndSweep(
                            targetDir, allDiscPaths, progress, ct);
                    fDeleted += deleted;
                    fFailed += delFailed;
                    bytes += delBytes;
                    fAbsent += delAbsent;
                }

                // -- 3. Drop the purged files from the in-memory active-file
                //       list so subsequent classification phases don't see
                //       them. --
                if (_activeFiles is not null)
                {
                    var purgedPaths = new HashSet<string>(
                        workItems.Where(w => w.MatchingSourcePaths is not null)
                                 .SelectMany(w => w.MatchingSourcePaths!)
                                 .Where(p => !backedUpAgain.Contains(p)),
                        StringComparer.OrdinalIgnoreCase);
                    var purgedRecordIds = new HashSet<long>(
                        workItems.Where(w => w.ExcessVersionRecords is not null)
                                 .SelectMany(w => w.ExcessVersionRecords!)
                                 .Select(r => r.Id)
                                 .Where(id => !keptIds.Contains(id)));

                    _activeFiles.RemoveAll(f => !keptIds.Contains(f.Id)
                        && (purgedPaths.Contains(f.SourcePath) || purgedRecordIds.Contains(f.Id)));
                }

                keptForReferences = keptIds.Count + revivedDiscPaths.Count;
                leftAloneSinceScan = leftAlone;
                keptInUse = inUseKept;
                return (catPurged, fDeleted, fFailed, bytes, fAbsent);
            });
            // An exit stops it as Cancel does, and waits for it to stop: in the
            // catalog phase it rolls back, in the deletion phase it stops between
            // files, and either way what it did not do shows in the next scan.
            using (Services.RunningWork.Track(purge, _purgeCts))
                await purge;
            var (catalogPurged, filesDeleted, deleteFailures, bytesFreed, alreadyAbsent) = purge.Result;

            // Back on the UI thread — update the observable collection.
            foreach (var (old, remaining) in afterPurge)
            {
                int at = Items.IndexOf(old);
                if (at < 0)
                    continue;
                if (remaining is null)
                    Items.RemoveAt(at);
                else
                {
                    remaining.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsAllSelected));
                    Items[at] = remaining;
                }
            }

            RebuildCategories();

            // Compose a summary that reflects both halves of the cleanup.
            var summary = new List<string>();
            if (catalogPurged > 0)
                summary.Add($"purged {catalogPurged:N0} catalog record{(catalogPurged == 1 ? "" : "s")}");
            if (filesDeleted > 0)
                summary.Add($"deleted {filesDeleted:N0} file{(filesDeleted == 1 ? "" : "s")} ({FormatSizeText(bytesFreed)})");
            if (deleteFailures > 0)
                summary.Add($"{deleteFailures:N0} deletion failure{(deleteFailures == 1 ? "" : "s")}");
            if (keptForReferences > 0)
                summary.Add($"kept {keptForReferences:N0} cop{(keptForReferences == 1 ? "y" : "ies")} "
                    + "that duplicate-file references still need");
            if (leftAloneSinceScan > 0)
                summary.Add($"left {leftAloneSinceScan:N0} file{(leftAloneSinceScan == 1 ? "" : "s")} alone "
                    + "that are back on disk or were backed up again since the scan");
            if (keptInUse > 0)
                summary.Add($"kept {keptInUse:N0} stored file{(keptInUse == 1 ? "" : "s")} that the catalog "
                    + "uses again (adopted by a seed, or backed up, since the scan)");
            // Reported rather than ignored: a file the catalog expects but the
            // destination doesn't have is how a half-completed earlier purge — or
            // a destination that isn't really the one the catalog describes —
            // shows itself. Silence here is what let an offline purge look like a
            // successful one.
            if (alreadyAbsent > 0)
                summary.Add($"{alreadyAbsent:N0} already absent from the destination");
            if (summary.Count == 0)
                summary.Add("nothing to clean");

            string composed = char.ToUpperInvariant(summary[0][0]) + summary[0][1..]
                + (summary.Count > 1 ? ", " + string.Join(", ", summary.Skip(1)) : "")
                + $". {Items.Count} item{(Items.Count == 1 ? "" : "s")} remaining.";

            // Reaching here with the token tripped means the cancel landed in
            // the DELETION phase — the catalog had already committed, so this
            // is a partial result, not a clean one, and saying "cleaned N files"
            // without qualification would misrepresent it. The files that were
            // not reached still carry tombstoned catalog rows and come back as
            // "catalog-deleted files" on the next destination scan.
            if (ct.IsCancellationRequested)
                composed = "Cancelled part-way. " + composed
                    + " Backed-up files not yet deleted are still on the"
                    + " destination and will appear under \"catalog-deleted"
                    + " files\" the next time you scan it.";

            SummaryText = composed;
            rowResult = "Cleanup: " + composed;
            rowError = deleteFailures > 0;

            // Stamp the persistent result line with a timestamp so users
            // know which cleanup the message refers to if they come back
            // later and run other actions in the meantime.
            LastCleanupResultText =
                $"Last cleanup at {DateTime.Now:HH:mm:ss}: {composed}";
        }
        catch (OperationCanceledException)
        {
            // Cancelled during the CATALOG phase. tx.Complete() was never
            // reached, so the transaction rolled back: no catalog row changed
            // and no destination file was touched (deletion is phase 2). Say
            // that plainly — "cancelled" on its own invites the user to wonder
            // whether they have been left half-cleaned.
            const string msg =
                "Cleanup cancelled — nothing was changed. The catalog update runs "
                + "in a single transaction, so it rolled back in full, and no "
                + "backed-up files were deleted.";
            SummaryText = msg;
            LastCleanupResultText = $"Last cleanup at {DateTime.Now:HH:mm:ss}: {msg}";
            rowResult = msg;
        }
        catch (Exception ex)
        {
            SummaryText = $"Cleanup failed: {ex.Message}";
            LastCleanupResultText =
                $"Last cleanup at {DateTime.Now:HH:mm:ss} failed: {ex.Message}";
            rowResult = $"Cleanup failed: {ex.Message}";
            rowError = true;
        }
        finally
        {
            PurgeStatusText = "";
            IsPurging = false;
            RowWork?.End(rowResult, rowError);
            _purgeCts?.Dispose();
            _purgeCts = null;
        }
    }

    // ------------------------------------------------------------------
    // Catalog reconcile (dry-run analyze, then explicit apply)
    // ------------------------------------------------------------------

    /// <summary>Why a reconcile was not started: the drive is missing, or the backup folder cannot be used.</summary>
    private string ReconcileRefusalText => !HasFolderProblem
        ? $"Destination not connected: {_targetDir} - connect it and analyze again."
        : DestinationUnavailableText;

    /// <summary>
    /// Dry run: walk the catalog against the destination and report how many
    /// stale <c>.fileref</c> rows would be flipped to plain and how many
    /// active rows point at content that is missing. Mutates nothing; the
    /// result is held for a subsequent <see cref="ReconcileApplyAsync"/>.
    /// </summary>
    private async Task ReconcileAnalyzeAsync()
    {
        if (_targetDir is null || IsReconciling || IsPurging)
            return;

        // Reconcile compares the catalog against the destination, so an absent
        // destination - or records kept in another folder - would make those rows
        // look like missing content. Busy before the check is awaited, so that
        // nothing else starts meanwhile.
        IsReconciling = true;
        await RefreshFolderChecksAsync();
        if (!_destinationAvailable)
        {
            IsReconciling = false;
            ReconcileStatusText = ReconcileRefusalText;
            return;
        }

        SetReconcileReport(null);
        ReconcileStatusText = "Analyzing catalog against destination...";

        try
        {
            var progress = new Progress<Services.ProgressReport>(r => ReconcileStatusText = r.Text);
            // Read-only, and only this window shows its report: it stops with the
            // window. Apply, a write, carries on as the purge does.
            var report = await Task.Run(() =>
                _reconcile.AnalyzeAsync(_backupSet.Id, _targetDir, progress, _closed.Token));

            SetReconcileReport(report);

            long flipBytes = report.Flips.Sum(f => f.SizeBytes);
            long pruneBytes = report.Prunes.Sum(p => p.SizeBytes);

            if (!report.HasChanges)
            {
                ReconcileStatusText = report.OutOfReach > 0
                    ? $"Examined {report.RecordsExamined:N0} records, nothing to reconcile."
                    : report.TargetPresent
                    ? $"Catalog is consistent — examined {report.RecordsExamined:N0} records, nothing to reconcile."
                    : $"Destination not found or empty — examined {report.RecordsExamined:N0} records, "
                      + "no stale references to flip (pruning of missing rows was skipped for safety).";
            }
            else
            {
                var parts = new List<string>();
                if (report.Flips.Count > 0)
                    parts.Add($"{report.Flips.Count:N0} stale reference{(report.Flips.Count == 1 ? "" : "s")} "
                              + $"to flip to plain ({flipBytes:N0} bytes)");
                if (report.Prunes.Count > 0)
                    parts.Add($"{report.Prunes.Count:N0} missing row{(report.Prunes.Count == 1 ? "" : "s")} "
                              + $"to prune ({pruneBytes:N0} bytes)");

                string suffix = report.TargetPresent
                    ? ""
                    : " (destination absent/empty — prune skipped; only reference flips shown).";
                ReconcileStatusText =
                    $"Found {string.Join(" and ", parts)}. Review, then click Apply.{suffix}";
            }
            if (report.OutOfReach > 0)
                ReconcileStatusText += $" {report.OutOfReach:N0} record(s) were left alone: their files are out of reach, "
                    + "in a folder that leads to a drive that is away, or that may not be opened.";
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window closed mid-analysis.
        }
        catch (Exception ex)
        {
            SetReconcileReport(null);
            ReconcileStatusText = $"Analysis failed: {ex.Message}";
        }
        finally
        {
            IsReconciling = false;
        }
    }

    /// <summary>
    /// Apply the changes from the last <see cref="ReconcileAnalyzeAsync"/>. Each
    /// change is re-verified against the current destination before commit, so a
    /// file reappearing or a drive reconnecting can only skip a change, never
    /// destroy data.
    /// </summary>
    private async Task ReconcileApplyAsync()
    {
        var report = _reconcileReport;
        if (_targetDir is null || report is null || !report.HasChanges || IsReconciling || IsPurging)
            return;

        // The report was computed against a destination that may since have been
        // unplugged; applying it then would prune rows whose content is merely
        // unreachable.
        IsReconciling = true;
        await RefreshFolderChecksAsync();
        if (!_destinationAvailable)
        {
            IsReconciling = false;
            ReconcileStatusText = ReconcileRefusalText;
            return;
        }

        ReconcileStatusText = "Applying reconcile...";

        try
        {
            var progress = new Progress<Services.ProgressReport>(r => ReconcileStatusText = r.Text);
            var result = await Task.Run(() =>
                _reconcile.ApplyAsync(_backupSet.Id, report, _targetDir, progress));

            SetReconcileReport(null);

            var parts = new List<string>();
            if (result.Flipped > 0)
                parts.Add($"flipped {result.Flipped:N0} reference{(result.Flipped == 1 ? "" : "s")} to plain");
            if (result.Pruned > 0)
                parts.Add($"pruned {result.Pruned:N0} missing row{(result.Pruned == 1 ? "" : "s")}");
            if (result.Skipped > 0)
                parts.Add($"{result.Skipped:N0} skipped (changed since analysis)");

            ReconcileStatusText = parts.Count == 0
                ? "Reconcile applied — no changes were needed."
                : $"Reconcile applied at {DateTime.Now:HH:mm:ss}: {string.Join(", ", parts)}. "
                  + "Re-run Analyze to confirm the catalog is now clean.";
        }
        catch (Exception ex)
        {
            ReconcileStatusText = $"Apply failed: {ex.Message}";
        }
        finally
        {
            IsReconciling = false;
        }
    }


    /// <summary>
    /// Size formatter for purge-summary strings. Reports a raw byte count (no
    /// KB/MB/GB) so every size shown in the Cleanup view is consistent.
    /// </summary>
    private static string FormatSizeText(long bytes) => $"{bytes:N0} bytes";

    // ------------------------------------------------------------------

    private void UpdateSummaryText()
    {
        // Skipped roots are reported whether or not anything was found: a scan
        // that silently omitted an unplugged drive is a scan whose "nothing to
        // clean up" is not true of the whole set.
        string skipped = _unavailableRoots.Count == 0
            ? ""
            : $"  Skipped {_unavailableRoots.Count} unavailable source "
              + $"root{(_unavailableRoots.Count == 1 ? "" : "s")} "
              + $"({string.Join(", ", _unavailableRoots)}) — files there were not "
              + "classified, because an unreachable drive is not a deleted one.";

        if (Items.Count == 0)
        {
            SummaryText = "Nothing to clean up — the catalog and destination are consistent."
                + skipped;
            return;
        }

        int orphanedCount = Items.Count(i => i.Reason is OrphanedReason.RemovedFromSources or OrphanedReason.DeletedFromDisk);
        int excludedCount = Items.Count(i => i.Reason is OrphanedReason.MatchesExclusionPattern or OrphanedReason.MatchesConfiguredExclusion);
        int excessCount = Items.Count(i => i.Reason == OrphanedReason.ExcessVersion);
        int untrackedCount = Items.Count(i => i.Reason == OrphanedReason.UntrackedFile);
        int catalogDeletedCount = Items.Count(i => i.Reason == OrphanedReason.CatalogDeleted);
        int duplicateCount = Items.Count(i => i.Reason == OrphanedReason.CatalogDuplicate);

        var parts = new List<string>();
        if (orphanedCount > 0)
            parts.Add($"{orphanedCount} orphaned director{(orphanedCount == 1 ? "y" : "ies")}");
        if (excludedCount > 0)
        {
            int totalExcludedFiles = Items
                .Where(i => i.Reason is OrphanedReason.MatchesExclusionPattern or OrphanedReason.MatchesConfiguredExclusion)
                .Sum(i => i.FileCount);
            parts.Add($"{totalExcludedFiles:N0} excluded file{(totalExcludedFiles == 1 ? "" : "s")} in {excludedCount} director{(excludedCount == 1 ? "y" : "ies")}");
        }
        if (excessCount > 0)
        {
            int totalExcessVersions = Items
                .Where(i => i.Reason == OrphanedReason.ExcessVersion)
                .Sum(i => i.FileCount);
            parts.Add($"{totalExcessVersions:N0} excess version{(totalExcessVersions == 1 ? "" : "s")} in {excessCount} director{(excessCount == 1 ? "y" : "ies")}");
        }
        if (untrackedCount > 0)
        {
            int totalUntracked = Items
                .Where(i => i.Reason == OrphanedReason.UntrackedFile)
                .Sum(i => i.FileCount);
            parts.Add($"{totalUntracked:N0} untracked file{(totalUntracked == 1 ? "" : "s")}");
        }
        if (catalogDeletedCount > 0)
        {
            int totalCatalogDeleted = Items
                .Where(i => i.Reason == OrphanedReason.CatalogDeleted)
                .Sum(i => i.FileCount);
            parts.Add($"{totalCatalogDeleted:N0} catalog-deleted file{(totalCatalogDeleted == 1 ? "" : "s")}");
        }
        if (duplicateCount > 0)
        {
            int totalDuplicates = Items
                .Where(i => i.Reason == OrphanedReason.CatalogDuplicate)
                .Sum(i => i.FileCount);
            parts.Add($"{totalDuplicates:N0} duplicate catalog row{(totalDuplicates == 1 ? "" : "s")} in {duplicateCount} director{(duplicateCount == 1 ? "y" : "ies")}");
        }

        SummaryText = string.Join(", ", parts) + " found." + skipped;
    }

    /// <summary>
    /// Returns true when <paramref name="dirPath"/> is currently covered by
    /// the backup set's source selection.  Uses the rich
    /// <see cref="BackupSet.SourceSelections"/> tree when present so that
    /// subdirectories the user explicitly deselected (e.g.
    /// <c>C:\AdobeTemp</c> under a <c>C:\</c> root) are correctly treated as
    /// out-of-sources; falls back to the flat <see cref="BackupSet.SourceRoots"/>
    /// list for legacy backup sets that have no selection tree.
    /// </summary>
    private bool IsDirectoryInSources(string dirPath)
    {
        var selections = _backupSet.SourceSelections;
        if (selections is { Count: > 0 })
        {
            foreach (var root in selections)
            {
                if (IsPathUnderRoot(dirPath, root.Path))
                    return SelectionCoversPath(root, dirPath);
            }
            return false;
        }

        return _backupSet.SourceRoots.Any(root => IsPathUnderRoot(dirPath, root));
    }

    /// <summary>
    /// Recursive descent that mirrors <c>FileScanner.ScanNode</c>'s inclusion
    /// rules: a node with <c>IsSelected == false</c> excludes its entire
    /// subtree; a node with <c>true</c> includes everything (unless an
    /// explicitly-listed child overrides); a <c>null</c> (partial) node covers
    /// its explicitly-decided children, plus any unlisted descendants when it
    /// auto-includes new entries (see <c>SourceSelection.IncludesUnlistedDescendants</c>).
    /// </summary>
    private static bool SelectionCoversPath(SourceSelection node, string targetPath)
    {
        if (node.IsSelected == false)
            return false;

        if (string.Equals(node.Path, targetPath, StringComparison.OrdinalIgnoreCase))
            return node.IsSelected != false;

        // Look for a child that covers (or equals) the target path.
        foreach (var child in node.Children)
        {
            if (IsPathUnderRoot(targetPath, child.Path))
                return SelectionCoversPath(child, targetPath);
        }

        // No child explicitly covers targetPath: it's an unlisted descendant.
        // A directory that auto-includes new entries covers it — whether the
        // directory is fully or partially selected (see IncludesUnlistedDescendants).
        return SourceSelection.IncludesUnlistedDescendants(node);
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> is the same as
    /// <paramref name="root"/> or a descendant of it. Comparison is case-
    /// insensitive and respects path-separator boundaries, so
    /// <c>D:\caitlin's files Backup</c> is NOT treated as being under
    /// <c>D:\caitlin's files</c>.
    /// </summary>
    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="root"/> or sits inside
    /// it, respecting separator boundaries. Delegates to
    /// <see cref="DirectoryPrefixSet.IsPathUnderRoot"/> so the rule has exactly
    /// one definition: <see cref="DirectoryPrefixSet"/> must agree with this for
    /// many roots, and two copies would be free to drift apart.
    /// </summary>
    private static bool IsPathUnderRoot(string path, string root)
        => DirectoryPrefixSet.IsPathUnderRoot(path, root);

    // ------------------------------------------------------------------
    // Classification progress reporter
    // ------------------------------------------------------------------

    /// <summary>
    /// Thread-safe progress counter shared between the background classifier
    /// (which bumps via <see cref="Interlocked"/>) and a UI-thread
    /// <see cref="DispatcherTimer"/> that polls the latest snapshot to
    /// update <see cref="SummaryText"/>.  Avoids cross-thread marshaling
    /// per file at the cost of slightly coarse update granularity.
    /// </summary>
    private sealed class ClassifyProgress
    {
        private readonly object _phaseLock = new();
        private string _phase = "";
        private int _done;
        private int _total;

        // The item being worked on right now, for display. Written by every
        // worker thread and read by the UI timer, but deliberately NOT locked:
        // a reference assignment is atomic on all CLR targets, so a reader sees
        // some thread's most recent path rather than a torn one. Which thread
        // wins is unimportant - this exists so a long phase visibly moves, and
        // so a phase that stalls names the path it stalled on.
        private volatile string? _current;

        public void SetPhase(string name, int total)
        {
            lock (_phaseLock) _phase = name;
            System.Threading.Interlocked.Exchange(ref _total, total);
            System.Threading.Interlocked.Exchange(ref _done, 0);
            _current = null;
        }

        public void SetCurrent(string? path) => _current = path;

        public void Bump() => System.Threading.Interlocked.Increment(ref _done);

        public void Bump(int n) => System.Threading.Interlocked.Add(ref _done, n);

        public void SetDone(int value) =>
            System.Threading.Interlocked.Exchange(ref _done, value);

        public (string Phase, int Done, int Total, string? Current) Snapshot()
        {
            string phase;
            lock (_phaseLock) phase = _phase;
            return (phase, _done, _total, _current);
        }
    }

    private static string FormatProgress((string Phase, int Done, int Total, string? Current) snap)
    {
        if (string.IsNullOrEmpty(snap.Phase))
            return "Classifying...";

        string head;
        if (snap.Total <= 0)
            // Unknown total (e.g. the DB read): show the running count once we
            // have one so the phase still visibly ticks rather than sitting on
            // a static "...".
            head = snap.Done > 0 ? $"{snap.Phase} ({snap.Done:N0})..." : $"{snap.Phase}...";
        else
        {
            int done = Math.Min(snap.Done, snap.Total);
            head = $"{snap.Phase} ({done:N0} of {snap.Total:N0})...";
        }

        // Name the path being worked on. Without this a slow phase is
        // indistinguishable from a hung one - which is exactly how the
        // deleted-file check was read as a freeze.
        return string.IsNullOrEmpty(snap.Current)
            ? head
            : head + "  " + Ellipsize(snap.Current, 70);
    }

    /// <summary>
    /// Shortens a path for status display, keeping the end (the filename), which
    /// is the part that identifies what is happening.
    /// </summary>
    private static string Ellipsize(string path, int max)
    {
        if (path.Length <= max)
            return path;
        return "..." + path[^(max - 3)..];
    }

    private static List<string> ParsePatterns(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];

        return input
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

// ------------------------------------------------------------------

/// <summary>
/// One file shown as a leaf row under its parent directory in the cleanup
/// tree.  <see cref="DisplayName"/> is what the user sees (e.g. just the
/// filename, or the filename plus a version stamp for excess versions);
/// <see cref="Path"/> is the actual full source path used for tooltips.
/// </summary>
/// <summary>
/// One file row under a cleanup category.
/// </summary>
/// <param name="DisplayName">The file's own name, exactly as on disk.</param>
/// <param name="Annotation">
/// Text Lithic adds for disambiguation — "(backed up 2026-08-31 20:42)" and the
/// like — kept SEPARATE from the name rather than concatenated into it.
///
/// <para>Two reasons. It is rendered in a dimmer colour so a reader can tell at a
/// glance which part is the real filename and which part the app invented; and
/// sorting, searching or copying a name should never have to know how to strip a
/// suffix back off.</para>
/// </param>
public sealed record OrphanedFileInfo(
    string DisplayName, string Path, long Size, string? Annotation = null)
{
    /// <summary>
    /// The record this row is, in the categories that list records (excess
    /// versions, catalog duplicates). In the source-side categories a row is a
    /// source path, <see cref="Path"/>.
    /// </summary>
    public long? RecordId { get; init; }

    /// <summary>
    /// The stored file this row is, in the destination-scan categories
    /// (untracked, catalog-deleted): its path relative to the destination, as
    /// in <see cref="OrphanedDirectoryItem.DiscFilePaths"/>.
    /// </summary>
    public string? DiscRel { get; init; }
}

public enum OrphanedReason
{
    /// <summary>The directory still exists on disk but is no longer in the backup sources.</summary>
    RemovedFromSources,

    /// <summary>The directory no longer exists on disk.</summary>
    DeletedFromDisk,

    /// <summary>Files in this directory match a user-typed exclusion pattern (manual scan).</summary>
    MatchesExclusionPattern,

    /// <summary>Files in this directory match the backup set's configured exclusion rules
    /// (global excluded extensions or tier sets with 0 tiers).</summary>
    MatchesConfiguredExclusion,

    /// <summary>File versions that exceed the configured retention tier limits.</summary>
    ExcessVersion,

    /// <summary>
    /// Stray FileRecord pointing at a CURRENT disc location whose SourcePath
    /// is shared by at least one other non-deleted record at the same kind
    /// of location.  Almost always the result of running "Seed from
    /// existing backup" more than once on the same destination before the
    /// seed became idempotent — there's only one physical file on disk, so
    /// the extra catalog rows are dead weight.  Cleaning these does NOT
    /// touch the physical file.
    ///
    /// Purely catalog-derived (like the categories above): detected during the
    /// initial catalog analysis, not the optional destination scan.  Ordered
    /// here so its card groups with the other catalog-scan categories rather
    /// than the destination-scan ones below.
    /// </summary>
    CatalogDuplicate,

    /// <summary>
    /// File found in the backup destination directory that is not tracked by
    /// the catalog at all (e.g. leftover from a previous backup tool, or a
    /// file the catalog forgot about).  Discovered by the optional
    /// "Scan destination filesystem" pass.
    /// </summary>
    UntrackedFile,

    /// <summary>
    /// File marked <see cref="FileRecord.IsDeleted"/> in the catalog but still
    /// physically present in the destination directory.  Discovered by the
    /// optional "Scan destination filesystem" pass.
    /// </summary>
    CatalogDeleted,
}

/// <summary>Column used to sort the cleanup-view tree(s).</summary>
public enum CleanupSortColumn
{
    Name,
    Files,
    Size,
}

/// <summary>
/// One orphaned directory entry in the list.
/// </summary>
public class OrphanedDirectoryItem : ViewModelBase
{
    // Defaults to checked so that newly-classified items appear pre-selected
    // (matching every other node in the tree, which also default to checked).
    // This is also what the OrphanedNodeViewModel constructor expects:
    // it mirrors the wrapped item's IsSelected into its own IsChecked, so a
    // false default would leave every leaf node unchecked even though its
    // interior-directory ancestors are checked — and Purge Selected would
    // silently skip those leaves.
    private bool _isSelected = true;

    public string DirectoryPath { get; set; } = string.Empty;
    public OrphanedReason Reason { get; set; }
    public int FileCount { get; set; }
    public long TotalSizeBytes { get; set; }

    /// <summary>
    /// For <see cref="OrphanedReason.MatchesExclusionPattern"/> and
    /// <see cref="OrphanedReason.MatchesConfiguredExclusion"/> items, the specific
    /// source paths of matching files.  Used for targeted purging (instead of
    /// deleting all files under the directory).
    /// </summary>
    public List<string>? MatchingSourcePaths { get; set; }

    /// <summary>
    /// For <see cref="OrphanedReason.ExcessVersion"/> items, the specific
    /// file records (individual versions) that exceed the retention tier limits.
    /// Used for targeted purging of individual version records.
    /// </summary>
    public List<FileRecord>? ExcessVersionRecords { get; set; }

    /// <summary>
    /// Per-file rows shown as leaf children under this directory in the tree.
    /// Populated by every classification phase so the user can see exactly
    /// which files would be affected, and untick any of them: a row stands for
    /// a source path (<see cref="OrphanedFileInfo.Path"/>), a record
    /// (<see cref="OrphanedFileInfo.RecordId"/>) or a stored file
    /// (<see cref="OrphanedFileInfo.DiscRel"/>), and the purge narrows the item
    /// to its ticked rows (<c>OrphanedDirectoriesViewModel.Restrict</c>).
    /// </summary>
    public List<OrphanedFileInfo>? Files { get; set; }

    /// <summary>
    /// Disc-relative paths (e.g. <c>C\Users\foo\file.txt</c>) of physical
    /// files in the backup destination directory that should be removed
    /// from disk as part of the cleanup action.  Populated:
    ///   • For source-side categories — from the matching file records'
    ///     <see cref="FileRecord.DiscPath"/> values, so cleaning a catalog
    ///     entry also removes the corresponding destination file.
    ///   • For <see cref="OrphanedReason.UntrackedFile"/> and
    ///     <see cref="OrphanedReason.CatalogDeleted"/> — from the
    ///     destination-filesystem scan, since those categories have no
    ///     catalog record (untracked) or only stale ones (catalog-deleted).
    /// Null when the backup set has no target directory configured.
    /// </summary>
    public List<string>? DiscFilePaths { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>
    /// The rows of <see cref="Files"/> the user has unticked. Kept here, with
    /// <see cref="IsSelected"/>, rather than in the tree's nodes: the tree is
    /// rebuilt whenever a scan adds or removes items, and its nodes go with it.
    /// </summary>
    public HashSet<OrphanedFileInfo> UntickedFiles { get; } = [];

    public string ReasonText => Reason switch
    {
        OrphanedReason.RemovedFromSources => "Removed from sources",
        OrphanedReason.DeletedFromDisk => "Deleted from disk",
        OrphanedReason.MatchesExclusionPattern => "Matches exclusion pattern",
        OrphanedReason.MatchesConfiguredExclusion => "Matches configured exclusion",
        OrphanedReason.ExcessVersion => "Excess version (retention)",
        _ => "Unknown",
    };

    public string SizeText => FormatBytes(TotalSizeBytes);

    private static string FormatBytes(long bytes) => $"{bytes:N0}";
}
