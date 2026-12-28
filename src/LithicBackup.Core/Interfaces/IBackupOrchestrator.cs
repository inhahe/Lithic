using LithicBackup.Core.Models;

namespace LithicBackup.Core.Interfaces;

/// <summary>Callback for per-file failure decisions. Must be invoked on the UI thread.</summary>
public delegate Task<FailureDecision> FailureCallback(
    string filePath, string error, BackupErrorCategory category);

/// <summary>
/// Ask the user to put a blank disc in the drive for the disc to be labelled
/// <paramref name="label"/> (the set's numbering), disc
/// <paramref name="discOfRun"/> of about <paramref name="discsInRun"/> the run
/// burns; <paramref name="reason"/> says why the disc in the drive will not do.
/// Completes once the user says the disc is in (the burner looks again), or
/// with false when the user cancels the run, the run's own cancel
/// (<paramref name="ct"/>) included.
/// </summary>
public delegate Task<bool> BlankDiscRequest(
    string label, int discOfRun, int discsInRun, string reason, CancellationToken ct);

/// <summary>
/// Invoked at a backup's periodic commit boundary — the only moment during a
/// long run when the catalog is fully committed and no transaction, per-set gate
/// or cross-process write lock is held. Lets a caller interleave its own catalog
/// work into a scan that would otherwise monopolise the set for hours.
/// </summary>
/// <param name="pathsThisRunWillWrite">
/// Every source path the running backup intends to write. The handler should
/// leave these to it: backing one up here copies the same file twice in one run.
/// (The run numbers each file's version as it writes it, from the catalog under
/// its write lock, so a version written here is followed, not duplicated.)
/// </param>
/// <remarks>
/// Runs inline, so the backup is paused for its duration — keep the work short
/// and self-throttled. Exceptions other than cancellation are swallowed by the
/// caller: this is opportunistic side work and must never fail a backup.
/// </remarks>
public delegate Task CommitBoundaryHandler(
    IReadOnlySet<string> pathsThisRunWillWrite, CancellationToken ct);

/// <summary>The user's decision for a file failure.</summary>
public class FailureDecision
{
    public BurnFailureAction Action { get; init; }
}

/// <summary>
/// Top-level orchestrator: plans, executes, and consolidates backups.
/// </summary>
public interface IBackupOrchestrator
{
    /// <summary>
    /// Scan sources, compute diff against catalog, allocate files to discs.
    /// </summary>
    Task<BackupPlan> PlanAsync(BackupJob job, CancellationToken ct = default,
        IProgress<ScanProgress>? scanProgress = null);

    /// <summary>
    /// Inspect a computed plan and report how many of its files would be auto-zipped
    /// for compatibility with the given disc <paramref name="filesystemType"/> (the
    /// same per-file check the burn applies under <see cref="ZipMode.IncompatibleOnly"/>).
    /// Lets the caller warn the user — and suggest a more permissive format such as
    /// UDF — before the burn silently zips a large fraction of the set.
    /// </summary>
    DiscCompatibilitySummary SummarizeCompatibility(BackupPlan plan, FilesystemType filesystemType);

    /// <summary>
    /// Execute the backup plan: stage files, burn discs, update catalog.
    /// </summary>
    Task<BackupResult> ExecuteAsync(
        BackupPlan plan,
        IProgress<BackupProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>
    /// Execute the backup plan with a per-file failure callback, and
    /// <paramref name="requestBlankDisc"/> to ask for a blank disc whenever a
    /// disc must be fresh: every disc after the run's first (the plan filled the
    /// one before), and the first unless the disc in the drive is an open one
    /// with room for it. Without it, whatever disc is in the drive is written.
    /// </summary>
    Task<BackupResult> ExecuteAsync(
        BackupPlan plan,
        IProgress<BackupProgress>? progress = null,
        FailureCallback? onFailure = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default);

    /// <summary>
    /// Work out what consolidating the set <paramref name="job"/> is for would do,
    /// burning with its disc settings: which files' latest versions can be
    /// re-burned from their sources (those unchanged since they were backed up),
    /// which stay where they are and why, and how many fresh discs it takes.
    /// Reads no file's content.
    /// </summary>
    Task<ConsolidationPlan> PlanConsolidationAsync(BackupJob job, CancellationToken ct = default);

    /// <summary>
    /// Consolidate as <paramref name="plan"/> says: re-burn the latest version of
    /// every file whose source still holds it onto fresh discs, each keeping its
    /// version, and retire the discs no longer needed for any file's latest
    /// version. A file whose copy turns out not to be its recorded version stays
    /// on its disc. Asks for a blank disc before each (<paramref name="requestBlankDisc"/>).
    /// </summary>
    Task<ConsolidationResult> ConsolidateAsync(
        ConsolidationPlan plan,
        IProgress<BackupProgress>? progress = null,
        FailureCallback? onFailure = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default);

    /// <summary>
    /// Replace a bad disc with progress reporting: mark it bad, re-stage every
    /// file it held from the live source, burn a fresh disc (asking for a blank
    /// one: <paramref name="requestBlankDisc"/>), and record the new disc + files
    /// in the catalog. A file whose source no longer holds the version the bad
    /// disc had is recorded as the version it now is.
    /// </summary>
    Task ReplaceDiscAsync(
        int badDiscId,
        string recorderId,
        IProgress<BackupProgress>? progress = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default);

    /// <summary>
    /// Re-burn only the given file records (identified by catalog id) from one
    /// disc onto a new supplementary disc, then mark the old records superseded
    /// so restore resolves to the fresh copies. The original disc and its
    /// still-good files are left untouched. Used to repair just the files that
    /// failed a disc integrity test without discarding the whole disc.
    /// Returns the number of files actually re-burned (source files that no
    /// longer exist on disk are skipped).
    /// </summary>
    Task<int> ReplaceDiscFilesAsync(
        int discId,
        IReadOnlyCollection<long> fileRecordIds,
        string recorderId,
        IProgress<BackupProgress>? progress = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default);
}

/// <summary>The computed plan for a backup operation.</summary>
public class BackupPlan
{
    public BackupJob Job { get; init; } = new();
    public BackupDiff Diff { get; init; } = new();
    public IReadOnlyList<DiscAllocation> DiscAllocations { get; init; } = [];
    public int TotalDiscsRequired { get; init; }
    public long TotalBytes { get; init; }

    /// <summary>
    /// The capacity of a fresh disc for this plan: what a disc the run opens
    /// beyond its allocations (to finish a split, or for files put off) holds.
    /// 0 when unknown: the largest allocation's.
    /// </summary>
    public long FreshDiscCapacityBytes { get; init; }

    /// <summary>
    /// Set for a consolidation: the recorded versions the plan re-burns, by
    /// source path. Each keeps its version number, its hash and when it was
    /// backed up; a file whose copy does not hash to its record, or that has
    /// changed or gone since, is left out rather than taken as it now is; and
    /// every disc is a fresh, closed one, never an append to a disc of the set.
    /// </summary>
    public IReadOnlyDictionary<string, FileRecord>? Consolidating { get; init; }
}

/// <summary>What consolidating a set would do (<see cref="IBackupOrchestrator.PlanConsolidationAsync"/>).</summary>
public sealed class ConsolidationPlan
{
    public required int BackupSetId { get; init; }

    /// <summary>The burn that re-burns the files to move (<see cref="BackupPlan.Consolidating"/>).</summary>
    public required BackupPlan Burn { get; init; }

    /// <summary>
    /// The latest recorded versions to move, whose sources still hold them (by
    /// size and time): those on the discs to retire, and those on a disc no
    /// longer in use (<see cref="Rescued"/>).
    /// </summary>
    public required IReadOnlyList<FileRecord> ToMove { get; init; }

    /// <summary>
    /// The latest recorded versions whose sources no longer hold them, each with
    /// why: they stay on their discs, and keep those in use.
    /// </summary>
    public required IReadOnlyList<(FileRecord Record, string Why)> Staying { get; init; }

    /// <summary>The set's discs in use now (<see cref="ICatalogRepository.GetIncrementalDiscCountAsync"/>).</summary>
    public required int DiscsInUse { get; init; }

    /// <summary>The discs in use the consolidation would retire, once the files on them are moved.</summary>
    public required int DiscsToRetire { get; init; }

    /// <summary>
    /// Of <see cref="ToMove"/>, those whose copy is on a disc no longer in use
    /// (marked bad): moved whatever retires, their only copy there perhaps
    /// unreadable.
    /// </summary>
    public required int Rescued { get; init; }

    /// <summary>Fresh discs the files to move take.</summary>
    public int DiscsNeeded => Burn.TotalDiscsRequired;

    /// <summary>
    /// Whether consolidating would leave the set fewer discs in use than it has.
    /// A rescue alone does not make it so: judged by size and time, it may never
    /// succeed (a source rewritten in place), and would be offered after every
    /// backup; "Consolidate Discs..." does it on its own.
    /// </summary>
    public bool Worthwhile => DiscsToRetire > DiscsNeeded;
}

/// <summary>What a consolidation did.</summary>
public sealed class ConsolidationResult
{
    public required BackupResult Burn { get; init; }

    /// <summary>Files whose latest version now has a copy on the fresh discs.</summary>
    public required int FilesMoved { get; init; }

    /// <summary>Files planned to move that stayed: changed or gone by the time they were read, or failed.</summary>
    public required int FilesLeft { get; init; }

    /// <summary>The discs retired: no longer holding the latest version of any file.</summary>
    public required IReadOnlyList<DiscRecord> Retired { get; init; }

    /// <summary>Older versions the retired discs still hold, restorable only while those discs are kept.</summary>
    public required int OlderVersionsOnRetired { get; init; }

    /// <summary>
    /// Open (multisession) discs kept in use though they hold no latest version,
    /// because another open disc does: the catalog cannot tell which of them are
    /// sessions of one physical disc.
    /// </summary>
    public required int OpenDiscsKept { get; init; }

    /// <summary>The set's discs in use afterwards.</summary>
    public required int DiscsInUse { get; init; }
}

/// <summary>Result of executing a backup plan.</summary>
public class BackupResult
{
    public bool Success { get; init; }
    public int DiscsWritten { get; init; }
    public long BytesWritten { get; init; }
    public IReadOnlyList<FailedFile> FailedFiles { get; init; } = [];

    /// <summary>
    /// Planned files that were not backed up because the set was saved after the
    /// plan with an exclusion rule that matches them, or with them unticked
    /// (<see cref="Models.BackupJob.FollowSavedExclusions"/>). They are no failures.
    /// </summary>
    public int FilesExcludedSincePlanned { get; init; }

    /// <summary>Earlier versions deleted from the destination because the set's retention settings no longer keep them.</summary>
    public int ExpiredVersionsRemoved { get; init; }

    /// <summary>
    /// Such versions it could not delete - in use, or on a drive that is away - and
    /// left for the next backup.
    /// </summary>
    public int ExpiredVersionsLeft { get; init; }
}

/// <summary>
/// A directory backup was cancelled. Still an <see cref="OperationCanceledException"/>,
/// but carrying what a caller needs to report the cancelled run honestly.
/// </summary>
/// <param name="failedFiles">Files that had failed before the cancellation, to list as for a finished run.</param>
/// <param name="copyFinished">
/// Every file had been copied and committed: only verification or retention was
/// cut short, so the backup itself is complete.
/// </param>
/// <param name="cancellation">Where the run stopped: kept as the inner exception.</param>
public sealed class BackupCanceledException(
    IReadOnlyList<FailedFile> failedFiles, bool copyFinished, OperationCanceledException cancellation)
    : OperationCanceledException("The backup was cancelled.", cancellation, cancellation.CancellationToken)
{
    public IReadOnlyList<FailedFile> FailedFiles { get; } = failedFiles;
    public bool CopyFinished { get; } = copyFinished;

    /// <summary>What it had done to the expired versions by then; nothing else of it is filled in.</summary>
    public BackupResult SoFar { get; init; } = new();
}

/// <summary>A file that failed to back up.</summary>
public class FailedFile
{
    public string Path { get; init; } = string.Empty;
    public string Error { get; init; } = string.Empty;
    public BurnFailureAction ActionTaken { get; init; }

    /// <summary>
    /// What kind of failure it was (<see cref="BackupErrorClassifier"/>), where a
    /// file's own read or write failed; <see cref="BackupErrorCategory.Other"/>
    /// otherwise.
    /// </summary>
    public BackupErrorCategory Category { get; init; }
}

/// <summary>Overall progress of a backup execution.</summary>
public class BackupProgress
{
    public int CurrentDisc { get; init; }
    public int TotalDiscs { get; init; }
    public string CurrentFile { get; init; } = string.Empty;
    public long BytesWrittenTotal { get; init; }
    public long BytesTotalAll { get; init; }
    public double OverallPercentage { get; init; }
    public BurnProgress? DiscBurnProgress { get; init; }

    /// <summary>Bytes written so far for the current file (0 if not tracked).</summary>
    public long CurrentFileBytesWritten { get; init; }

    /// <summary>Total size of the current file in bytes (0 if not tracked).</summary>
    public long CurrentFileTotalBytes { get; init; }

    /// <summary>
    /// Optional status message describing the current phase
    /// (e.g. "Scanning source files...", "Computing changes...").
    /// When null or empty, the UI shows default copy-progress text.
    /// </summary>
    public string? StatusMessage { get; init; }

    /// <summary>
    /// What is being done to <see cref="CurrentFile"/> when it is not the copy
    /// itself - e.g. "Checking for duplicates" while a file is read to hash it
    /// before deciding whether to copy it at all. Null means copying. Lets a long
    /// read show as progress on the right file instead of as a frozen display.
    /// </summary>
    public string? CurrentFileActivity { get; init; }

    /// <summary>
    /// For a report from a phase that works through files rather than bytes, such
    /// as the checks before the first file is copied: how many of the phase's
    /// <see cref="PhaseFilesTotal"/> files it has finished.
    /// <see cref="StatusMessage"/> names the phase, and <see cref="CurrentFile"/>
    /// the file it is on (empty when it is not working file by file).
    /// </summary>
    public long PhaseFilesDone { get; init; }

    /// <summary>
    /// Files the phase works through in all, or zero when the report is not from
    /// such a phase. Above zero, the display shows the phase's own progress
    /// instead of the byte totals.
    /// </summary>
    public long PhaseFilesTotal { get; init; }

    /// <summary>
    /// Something the user should know about the run and can act on - that
    /// creating files on the destination is pathologically slow, and why. A
    /// report carrying one carries nothing else; the display keeps it up until
    /// the run ends.
    /// </summary>
    public string? Advisory { get; init; }
}
