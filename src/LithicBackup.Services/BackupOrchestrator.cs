using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LithicBackup.Core;
using LithicBackup.Core.Exceptions;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Infrastructure.FileSystem;

namespace LithicBackup.Services;

/// <summary>
/// Top-level backup orchestrator: plans, executes, and consolidates.
/// </summary>
public class BackupOrchestrator : IBackupOrchestrator
{
    private readonly ICatalogRepository _catalog;
    private readonly IDiscBurner _burner;
    private readonly IFileScanner _scanner;
    private readonly IBinPacker _packer;
    private readonly IZipHandler _zipHandler;
    private readonly IDiscSessionStrategy _sessionStrategy;
    private readonly IFileSystemMonitor? _fileSystemMonitor;

    public BackupOrchestrator(
        ICatalogRepository catalog,
        IDiscBurner burner,
        IFileScanner scanner,
        IBinPacker packer,
        IZipHandler zipHandler,
        IDiscSessionStrategy sessionStrategy,
        IFileSystemMonitor? fileSystemMonitor = null)
    {
        _catalog = catalog;
        _burner = burner;
        _scanner = scanner;
        _packer = packer;
        _zipHandler = zipHandler;
        _sessionStrategy = sessionStrategy;
        _fileSystemMonitor = fileSystemMonitor;
    }

    // -------------------------------------------------------------------
    // PlanAsync
    // -------------------------------------------------------------------

    public async Task<BackupPlan> PlanAsync(BackupJob job, CancellationToken ct = default,
        IProgress<ScanProgress>? scanProgress = null)
    {
        // 1. Scan source directories (global + tier-set exclusions).
        IReadOnlyList<ScannedFile> scanned;
        await using (var exclusions = await LiveExclusions.StartAsync(_catalog, job, ct))
        {
            scanned = await _scanner.ScanAsync(
                job.Sources, progress: scanProgress, ct, exclusions.Excludes, exclusions.PrunesDirectory);
            // Found before a rule saved during the scan excluded it.
            scanned = scanned.Where(f => !exclusions.ExcludesPlanned(f.FullPath)).ToList();
        }

        // 2. Compute diff against existing catalog (if this is an existing set).
        BackupDiff diff;
        if (job.BackupSetId.HasValue)
        {
            diff = await _scanner.ComputeDiffAsync(scanned, job.BackupSetId.Value, ct);
        }
        else
        {
            diff = new BackupDiff
            {
                NewFiles = scanned,
                ChangedFiles = [],
                DeletedFiles = [],
            };
        }

        // 3. Disc capacities. A fresh disc holds the set's capacity override, or
        //    else what one like the disc in the drive holds, or else what the
        //    set's own discs held (FreshDiscCapacity). The run's first disc may
        //    append to the open disc in the drive instead, so it is packed at what
        //    that has free (ExecuteAsync appends only if it fits).
        long? fixedCapacity = job.CapacityOverrideBytes;
        if (fixedCapacity is null && job.BackupSetId is int setId)
            fixedCapacity = (await _catalog.GetBackupSetAsync(setId, ct))?.CapacityOverrideBytes;
        long fresh, first;
        if (fixedCapacity is long capacity)
            fresh = first = capacity;
        else
        {
            var media = await ReadDriveAsync(ct);
            IReadOnlyList<DiscRecord> setDiscs = job.BackupSetId is int id
                ? await _catalog.GetDiscsForBackupSetAsync(id, ct)
                : [];
            fresh = FreshDiscCapacity(media, setDiscs);
            first = media is { FreeSpaceBytes: > 0 } open && open.FreeSpaceBytes < fresh
                    && job.BackupSetId is int setOfJob && _burner.GetRecorderIds() is { Count: > 0 } drives
                    && await OwnOpenDiscInDriveAsync(drives[0], await _catalog.GetSetDiscIdentityAsync(setOfJob, ct),
                        setDiscs, job.FilesystemType, ct) is not null
                ? open.FreeSpaceBytes
                : fresh;
        }

        // 4. Bin-pack files to discs, keeping room for what is burned beside them.
        var filesToBackup = diff.NewFiles.Concat(diff.ChangedFiles).ToList();
        var allocations = PackKeepingRoom(filesToBackup, first, fresh, job, job.BackupSetId);

        return new BackupPlan
        {
            Job = job,
            Diff = diff,
            DiscAllocations = allocations,
            TotalDiscsRequired = allocations.Count,
            TotalBytes = filesToBackup.Sum(f => f.SizeBytes),
            FreshDiscCapacityBytes = fresh,
        };
    }

    public DiscCompatibilitySummary SummarizeCompatibility(BackupPlan plan, FilesystemType filesystemType)
    {
        int total = 0, incompatible = 0;
        long totalBytes = 0, incompatibleBytes = 0;

        // Walk every file the plan allocated to a disc and apply the exact per-file
        // check the burn uses under ZipMode.IncompatibleOnly (see the zip-handling
        // block in ExecuteAsync), so the reported count matches what would actually
        // be zipped. Dedupe by source path in case a file appears in >1 allocation.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alloc in plan.DiscAllocations)
        {
            foreach (var file in alloc.Files)
            {
                if (!seen.Add(file.FullPath))
                    continue;

                total++;
                totalBytes += file.SizeBytes;
                if (!IsCompatibleForDisc(file.FullPath, filesystemType))
                {
                    incompatible++;
                    incompatibleBytes += file.SizeBytes;
                }
            }
        }

        return new DiscCompatibilitySummary(
            filesystemType, total, totalBytes, incompatible, incompatibleBytes);
    }

    /// <summary>
    /// Whether a source file's <em>disc-relative</em> path (the path that actually
    /// lands on the burned disc — see <see cref="GetRelativeStagingPath"/>) satisfies
    /// the target filesystem's name/path/depth limits. Both the burn's proactive-zip
    /// decision and <see cref="SummarizeCompatibility"/> route through this so the
    /// plan-time warning can't drift from what the burn does.
    /// </summary>
    private static bool IsCompatibleForDisc(string sourceFullPath, FilesystemType fs)
        => PathCompatibility.CheckCompatibility(GetRelativeStagingPath(sourceFullPath), fs) is null;

    // -------------------------------------------------------------------
    // ExecuteAsync
    // -------------------------------------------------------------------

    public Task<BackupResult> ExecuteAsync(
        BackupPlan plan,
        IProgress<BackupProgress>? progress = null,
        CancellationToken ct = default)
    {
        return ExecuteAsync(plan, progress, onFailure: null, requestBlankDisc: null, ct);
    }

    public async Task<BackupResult> ExecuteAsync(
        BackupPlan plan,
        IProgress<BackupProgress>? progress = null,
        FailureCallback? onFailure = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default)
    {
        // A consolidation: the recorded versions it re-burns, by path. See
        // BackupPlan.Consolidating for how it differs from a backup.
        var consolidating = plan.Consolidating;
        DateTime BackedUpUtcOf(string path) =>
            consolidating?.GetValueOrDefault(path)?.BackedUpUtc ?? DateTime.UtcNow;

        var recorderIds = _burner.GetRecorderIds();
        if (recorderIds.Count == 0)
            return Fail("No disc recorder detected.");

        string recorderId = recorderIds[0];

        // Ensure the backup set exists in the catalog.
        int backupSetId;
        if (plan.Job.BackupSetId.HasValue)
        {
            backupSetId = plan.Job.BackupSetId.Value;
        }
        else
        {
            var newSet = await _catalog.CreateBackupSetAsync(new BackupSet
            {
                Name = $"Backup {DateTime.UtcNow:yyyy-MM-dd HH:mm}",
                SourceRoots = plan.Job.Sources.Select(s => s.Path).ToList(),
                CreatedUtc = DateTime.UtcNow,
            }, ct);
            backupSetId = newSet.Id;
        }

        var failedFiles = new List<FailedFile>();
        int discsWritten = 0;
        long totalBytesWritten = 0;

        // Continue disc numbering from any discs already recorded for this set so
        // an incremental (multisession) run doesn't reuse "Disc-001" and collide
        // with an earlier run's disc. Each run's discs get fresh, unique sequence
        // numbers/labels within the set.
        var existingDiscsForSet = await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct);
        int sequenceBase = existingDiscsForSet.Count > 0
            ? existingDiscsForSet.Max(d => d.SequenceNumber)
            : 0;

        // The set's identity, written on each disc it burns fresh, and with it its
        // discs (OwnOpenDiscInDriveAsync says which is one to append to).
        string setIdentity = await _catalog.GetSetDiscIdentityAsync(backupSetId, ct);

        // Build a lookup of max existing version per source path so we can
        // increment version numbers for changed files.  Uses a lightweight
        // SQL aggregate query instead of loading all FileRecord objects.
        var versionInfo = plan.Job.BackupSetId.HasValue
            ? await _catalog.GetLatestVersionInfoAsync(backupSetId, ct)
            : new Dictionary<string, FileVersionInfo>(StringComparer.OrdinalIgnoreCase);

        // Tracks a "skip all" decision: SkipAllForDisc resets per-disc,
        // SkipAllPermanently persists for the entire run.
        BurnFailureAction? permanentSkip = null;

        // Error categories the user chose to "skip all of this type" for.
        // Persists for the entire run (across discs), like permanentSkip.
        var skippedCategories = new HashSet<BackupErrorCategory>();

        var filesystemType = plan.Job.FilesystemType;

        // Files found changed during staging, by the live coordinator, for the
        // next disc.
        var reQueuedFiles = new List<ScannedFile>();

        // A file found changed is re-queued at most MaxRequeues times, then
        // failed: one that never stops changing would otherwise be retried for
        // ever, in its own disc's gaps or on disc after empty disc.
        var timesRequeued = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool MayRequeue(string path)
        {
            int times = timesRequeued.GetValueOrDefault(path);
            if (times < MaxRequeues)
            {
                timesRequeued[path] = times + 1;
                return true;
            }
            failedFiles.Add(new FailedFile
            {
                Path = path,
                Error = $"File kept changing while it was being backed up ({MaxRequeues + 1} tries).",
                ActionTaken = BurnFailureAction.Skip,
                Category = BackupErrorCategory.Other,
            });
            return false;
        }

        // Whole files bumped off a disc because a split (or a previous file) had
        // already filled it. They are placed on the next disc the loop opens.
        var overflowFiles = new List<ScannedFile>();

        // Remainder of a file being split across discs: non-null between the disc
        // that started the split and the disc that finishes it.
        SplitCarry? carry = null;

        // Spill snapshots created for split files; deleted after the whole run.
        var spillDirs = new List<string>();

        // Mutable working copy of the planned allocations. When a disc turns out to
        // physically hold less than it reported (see DiscCapacityExceededException),
        // the tail of this list — every not-yet-burned file — is re-packed at the
        // observed smaller capacity and spliced back in, so the run continues onto
        // fresh discs instead of aborting. plan.DiscAllocations itself is immutable.
        var allocations = plan.DiscAllocations.ToList();

        // Once a disc over-reports its capacity, every subsequent disc is capped to
        // the observed real capacity so the packer can't over-fill again.
        long? capacityCap = null;

        // Set when a disc was abandoned part-written: its retry needs a blank one.
        bool abandonedDisc = false;

        // Files of later discs' allocations a gap on an earlier disc took: each
        // is placed (or failed) there, never again where it was planned.
        var takenForward = new HashSet<ScannedFile>(ReferenceEqualityComparer.Instance);

        // A disc the run opens beyond its allocations (to finish a split, or for
        // files put off) is a fresh one. An allocation's capacity is its
        // TotalBytes + FreeBytes.
        long freshCapacity = plan.FreshDiscCapacityBytes > 0 ? plan.FreshDiscCapacityBytes
            : allocations.Count > 0 ? allocations.Max(a => a.TotalBytes + a.FreeBytes)
            : DefaultDiscCapacity;
        // Such a disc keeps the room the plan's last keeps (it may turn out to
        // be the last): for what every fresh disc carries, and the catalog; as
        // much of it as a disc of what such a disc really holds keeps.
        var extraWanted = RoomWanted(plan.Job, backupSetId, plan.Diff.NewFiles.Concat(plan.Diff.ChangedFiles));
        long ExtraReserve() => ExtraDisc(freshCapacity, capacityCap, extraWanted).Reserve;

        // The set's exclusion rules, followed while the run goes on: a file they
        // exclude by the time its disc is staged is left off it. Not in a
        // consolidation, which re-burns what is recorded already.
        await using var exclusions = await LiveExclusions.StartAsync(_catalog, plan.Job, ct);
        bool ExcludedNow(ScannedFile f) => consolidating is null && exclusions.ExcludesPlanned(f.FullPath);
        var excludedSincePlanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void DropExcluded(List<ScannedFile> putOff) => putOff.RemoveAll(f =>
        {
            if (!ExcludedNow(f))
                return false;
            excludedSincePlanned.Add(f.FullPath);
            return true;
        });

        // Whether a planned file will still be burned when its disc comes: there,
        // not excluded since, and for a consolidation (which takes no changed
        // file) unchanged.
        bool StillToBurn(ScannedFile f)
        {
            if (ExcludedNow(f))
                return false;
            var info = new FileInfo(f.FullPath);
            return info.Exists && (consolidating is null
                || (info.Length == f.SizeBytes && info.LastWriteTimeUtc == f.LastWriteUtc));
        }

        // Whether staging a file ended because the run was cancelled, which is no
        // failure of the file and nothing to ask about.
        bool Cancelled(Exception ex) => ex is OperationCanceledException && ct.IsCancellationRequested;

        // Whether a disc of this run has the catalog, or the run said why not.
        bool catalogAccountedFor = false;

        // Whether the slot being burned has been burned once already, its disc
        // failing its read-back: a second failure ends the run.
        bool retriedReadBack = false;

        // This run, among any earlier one's: its catalogs' names (a session
        // appended to an open disc, the set's or another set's, must not meet an
        // earlier session's copy).
        string runStamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);

        // What a burn to the drive appends: whether the disc in it takes a
        // session of this many bytes.
        async Task<bool> AppendsAsync(long bytes) =>
            (await _sessionStrategy.DecideAsync(recorderId, bytes, ct)).Action == SessionAction.AppendMultisession;

        // Live burn coordinator: real-time FSW-based change detection that
        // catches modifications DURING file copy (complements the inline
        // metadata check which only catches changes BEFORE copy).
        LiveBurnCoordinator? coordinator = null;
        if (_fileSystemMonitor is not null)
        {
            var sourceDirs = plan.Job.Sources
                .Select(s => s.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(Directory.Exists)
                .ToList();

            if (sourceDirs.Count > 0)
            {
                coordinator = new LiveBurnCoordinator(_fileSystemMonitor);
                coordinator.Start(sourceDirs);
            }
        }

        try
        {

        // The loop is driven by the planned allocations, but continues opening
        // extra discs while a split file still has bytes to write (carry) or whole
        // files were bumped off earlier discs (overflowFiles), so a large file can
        // genuinely span multiple physical discs.
        int discIndex = 0;
        while (discIndex < allocations.Count || carry is not null || overflowFiles.Count > 0
            || reQueuedFiles.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            DiscAllocation? allocation = discIndex < allocations.Count
                ? allocations[discIndex]
                : null;
            // Never exceed a real capacity already discovered on an earlier disc.
            long discCapacityForDisc = allocation is not null
                ? Math.Min(allocation.TotalBytes + allocation.FreeBytes, capacityCap ?? long.MaxValue)
                : ExtraDisc(freshCapacity, capacityCap, extraWanted).Capacity;
            // Numbered by the discs burned: a slot whose files all dropped out
            // burns nothing, and takes no number.
            int discSequence = sequenceBase + discsWritten + 1;
            string discLabel = $"Disc-{discSequence:D3}";

            // Per-disc "skip all" decision resets at each new disc.
            BurnFailureAction? discSkip = null;

            void ReportStaging(string currentFile) => progress?.Report(new BackupProgress
            {
                CurrentDisc = discSequence,
                TotalDiscs = Math.Max(Math.Max(plan.TotalDiscsRequired, sequenceBase + allocations.Count), discSequence),
                CurrentFile = currentFile,
                CurrentFileActivity = "Staging files",
                BytesWrittenTotal = totalBytesWritten,
                BytesTotalAll = plan.TotalBytes,
                OverallPercentage = plan.TotalBytes > 0
                    ? (double)totalBytesWritten / plan.TotalBytes * 100
                    : 0,
            });
            var stagingCadence = new ProgressCadence();
            ReportStaging("");

            // Stage files to a temp directory.
            // Staged apart from another set's run (it may stage a disc of the same
            // number meanwhile; another catalog's set may have the same id, so the
            // set's identity names it), and where the set's next run stages that
            // disc again, which clears what a run that died left.
            string stagingDir = Path.Combine(Path.GetTempPath(), "LithicBackup",
                $"set-{setIdentity[..Math.Min(8, setIdentity.Length)]}-disc-{discSequence}");
            ForceDeleteDirectory(stagingDir);
            Directory.CreateDirectory(stagingDir);

            // Read locks held on in-place (uncopied) source files. Kept open from
            // size-validation through the burn so the files can't change, then
            // released in the finally below. Empty in TemporaryCopy mode.
            var heldLocks = new List<FileStream>();

            try
            {
                // Copy files to staging, recording which ones succeed.
                var stagedFiles = new List<StagedFileInfo>();
                long discCapacity = discCapacityForDisc;

                // --- The disc to burn on ---
                // Settled before staging, from what is planned for it, so that a wait
                // for a blank disc holds no source file (in-place staging locks each
                // file it stages until the burn); checked again once staged. A
                // consolidation writes fresh, closed discs only. A backup appends its
                // first disc to the disc in the drive when that takes a session with
                // room for it; any other disc is a fresh one, the one in the drive
                // being full (a disc after the run's first, or a disc abandoned
                // part-written). A fresh disc is waited for, big enough. The disc in
                // the drive is never erased: nothing says which disc it is, and its
                // files' records would point at nothing.
                DropExcluded(overflowFiles);
                DropExcluded(reQueuedFiles);
                long plannedBytes = carry is not null
                    ? discCapacity
                    : Math.Min(discCapacity, (allocation?.TotalBytes ?? 0)
                        + overflowFiles.Sum(f => f.SizeBytes) + reQueuedFiles.Sum(f => f.SizeBytes));
                int discsInRunNow = discsWritten + Math.Max(1, allocations.Count - discIndex);
                // Nothing left for it or after it (all taken into earlier gaps, or
                // gone from their sources): the slot burns nothing, and asks for no
                // disc.
                bool anyLeft = carry is not null || overflowFiles.Count > 0 || reQueuedFiles.Count > 0
                    || allocations.Skip(discIndex).Any(a => a.Files.Any(f =>
                        !takenForward.Contains(f) && StillToBurn(f)));
                string? driveDisc = anyLeft && consolidating is null && discsWritten == 0 && !abandonedDisc
                    ? await OwnOpenDiscInDriveAsync(recorderId, setIdentity, existingDiscsForSet, filesystemType, ct)
                    : null;
                bool appending = driveDisc is not null
                    && await AppendsAsync(plannedBytes + (allocation?.ReservedBytes ?? ExtraReserve()));
                if (anyLeft && !appending && (consolidating is not null || requestBlankDisc is not null))
                    await EnsureBlankDiscAsync(recorderId, discLabel, discsWritten + 1, discsInRunNow,
                        plannedBytes, requestBlankDisc, ct);

                // --- Continue any split carried from the previous disc ---
                // A carried split is placed first, filling this disc before any
                // other file, until either the file is fully written or the disc
                // is full (in which case the carry rolls over to the next disc).
                // Remember whether a split spanned INTO this disc from a prior
                // (already-burned, already-recorded) disc: if so, a capacity failure
                // here cannot be safely re-planned by restarting the whole file
                // (its earlier chunks are already committed to a good disc), so we
                // fall back to the safe abort in that narrow case.
                bool hadIncomingCarry = carry is not null;
                carry = await PlaceSplitChunksAsync(
                    carry, stagedFiles, stagingDir, discCapacity, ct);

                // Build a pending queue from remaining allocations for
                // LiveBurnCoordinator to draw replacements from.
                var pendingQueue = new Queue<ScannedFile>();

                // A file found changed since it was planned: a backup takes it as it
                // now is, into a gap on this disc or else on the next disc; a
                // consolidation leaves it on its disc, since what it re-burns is the
                // version recorded.
                var requeued = new List<ScannedFile>();
                void Requeue(ScannedFile now)
                {
                    if (consolidating is not null || !MayRequeue(now.FullPath))
                        return;
                    pendingQueue.Enqueue(now);
                    requeued.Add(now);
                }

                // Include any files re-queued from a previous disc (changed
                // during staging).
                foreach (var rq in reQueuedFiles)
                {
                    pendingQueue.Enqueue(rq);
                    requeued.Add(rq);
                }
                reQueuedFiles.Clear();

                for (int futureDisc = discIndex + 1; futureDisc < allocations.Count; futureDisc++)
                {
                    foreach (var f in allocations[futureDisc].Files)
                        if (!takenForward.Contains(f))
                            pendingQueue.Enqueue(f);
                }

                // Whole files bumped off earlier discs go first, then this disc's
                // planned files.
                var filesToProcess = new List<ScannedFile>(overflowFiles);
                overflowFiles.Clear();
                if (allocation is not null)
                    filesToProcess.AddRange(allocation.Files.Where(f => !takenForward.Contains(f)));
                int plannedCount = filesToProcess.Count;

                // Index-based loop (not foreach): TryFillGapFromPending appends a
                // replacement file to filesToProcess when the current one is skipped
                // or re-queued, and those appended files must themselves be processed.
                // A foreach would throw because the list is modified mid-iteration.
                for (int fileIndex = 0; fileIndex < filesToProcess.Count; fileIndex++)
                {
                    var file = filesToProcess[fileIndex];
                    ct.ThrowIfCancellationRequested();

                    if (ExcludedNow(file))
                    {
                        excludedSincePlanned.Add(file.FullPath);
                        TryFillGapFromPending(filesToProcess, pendingQueue,
                            discCapacity - stagedFiles.Sum(sf => sf.StagedSizeBytes));
                        continue;
                    }

                    // Copied to the staging folder (or locked and hashed in place)
                    // one by one, which for a disc's worth takes as long as many a
                    // burn: say which it is on.
                    if (stagingCadence.IsDue())
                        ReportStaging(file.FullPath);

                    // --- Live change detection ---
                    // Validate the file hasn't changed since scanning.
                    try
                    {
                        var currentInfo = new FileInfo(file.FullPath);
                        if (!currentInfo.Exists)
                        {
                            // (Gone, a consolidated file just stays on its disc.)
                            if (consolidating is null)
                                failedFiles.Add(new FailedFile
                                {
                                    Path = file.FullPath,
                                    Error = "File no longer exists.",
                                    ActionTaken = BurnFailureAction.Skip,
                                    Category = BackupErrorCategory.NotFound,
                                });
                            // Try to fill gap with a pending file.
                            TryFillGapFromPending(filesToProcess, pendingQueue,
                                discCapacity - stagedFiles.Sum(sf => sf.StagedSizeBytes));
                            continue;
                        }

                        if (currentInfo.Length != file.SizeBytes ||
                            currentInfo.LastWriteTimeUtc != file.LastWriteUtc)
                        {
                            // File changed — re-enqueue with updated metadata.
                            Requeue(new ScannedFile
                            {
                                FullPath = file.FullPath,
                                SizeBytes = currentInfo.Length,
                                LastWriteUtc = currentInfo.LastWriteTimeUtc,
                            });
                            // Try to fill the gap with a pending file that fits.
                            TryFillGapFromPending(filesToProcess, pendingQueue,
                                discCapacity - stagedFiles.Sum(sf => sf.StagedSizeBytes));
                            continue;
                        }
                    }
                    catch (IOException ex)
                    {
                        // Can't check file — skip and try to fill gap.
                        failedFiles.Add(new FailedFile
                        {
                            Path = file.FullPath,
                            Error = "File is inaccessible during staging.",
                            ActionTaken = BurnFailureAction.Skip,
                            Category = BackupErrorClassifier.Classify(ex),
                        });
                        continue;
                    }

                    // Register with live coordinator so FSW catches any writes
                    // that happen DURING the copy below.
                    coordinator?.RegisterStagedFile(file.FullPath);

                    // NOTE: Block-level deduplication is intentionally not applied
                    // to optical/disc backups. Block dedup relies on a persistent
                    // content-addressed _blocks store on the destination that later
                    // runs deduplicate against; optical media is write-once with no
                    // such shared store, so there is nothing to dedup against. (The
                    // previous code here computed a recipe and discarded it apart
                    // from a progress message, storing no blocks — dead work.)
                    // Block dedup is a directory-backup feature; see
                    // DirectoryBackupService.

                    // --- File splitting / spanning ---
                    // Decide whether this file fits in the space left on the disc.
                    // If not, either split it (writing what fits here and carrying
                    // the rest to the next disc) or, when splitting isn't allowed,
                    // bump the whole file to the next disc.
                    long currentUsed = stagedFiles.Sum(sf => sf.StagedSizeBytes);
                    long remainingSpace = discCapacity - currentUsed;

                    if (remainingSpace <= 0)
                    {
                        // Disc already full (e.g. a carried split filled it) —
                        // place this whole file on the next disc.
                        overflowFiles.Add(file);
                        continue;
                    }

                    bool fileExceedsDisc = file.SizeBytes > discCapacity;
                    bool fileExceedsRemaining = file.SizeBytes > remainingSpace;

                    if (fileExceedsRemaining)
                    {
                        bool canSplit = plan.Job.AllowFileSplitting || fileExceedsDisc;
                        if (!canSplit)
                        {
                            // Won't fit and can't split: try later files that do fit
                            // this disc, and place this one on the next disc.
                            overflowFiles.Add(file);
                            continue;
                        }

                        try
                        {
                            // Snapshot the file so every chunk (even those written to
                            // later discs) is byte-consistent, then write as many
                            // chunks as fit here and carry the remainder forward.
                            var newCarry = await BeginSplitAsync(file, spillDirs, ct);
                            if (consolidating is not null
                                && !string.Equals(newCarry.Ctx.Hash, consolidating[file.FullPath].Hash,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                // Not the version recorded: it stays on its discs, and
                                // its snapshot, a disc's worth or more, goes now.
                                try { ForceDeleteDirectory(Path.GetDirectoryName(newCarry.SpillPath)!); } catch { }
                                continue;
                            }
                            carry = await PlaceSplitChunksAsync(
                                newCarry, stagedFiles, stagingDir, discCapacity, ct);
                            continue;
                        }
                        catch (Exception ex) when (!Cancelled(ex))
                        {
                            failedFiles.Add(new FailedFile
                            {
                                Path = file.FullPath,
                                Error = $"Split failed: {ex.Message}",
                                ActionTaken = BurnFailureAction.Skip,
                                Category = BackupErrorClassifier.Classify(ex),
                            });
                            continue;
                        }
                    }

                    // --- Zip handling ---
                    // ZipMode.All -> zip everything.
                    // ZipMode.IncompatibleOnly -> zip only if path is incompatible.
                    // ZipMode.None -> never zip proactively.
                    bool shouldZip = false;
                    if (plan.Job.ZipMode == ZipMode.All)
                    {
                        shouldZip = true;
                    }
                    else if (plan.Job.ZipMode == ZipMode.IncompatibleOnly)
                    {
                        // Check the DISC-RELATIVE path (what actually lands on the
                        // disc), not the raw source path, and route through the same
                        // helper SummarizeCompatibility uses so the plan-time warning
                        // can't disagree with what the burn zips here.
                        shouldZip = !IsCompatibleForDisc(file.FullPath, filesystemType);
                    }

                    // Resolve this file's version now (from the pre-run max) so its
                    // disc path can be made version-unique BEFORE the burn writes it.
                    // A file re-backed-up after changing gets version > 1; on a
                    // multisession append that lands on the SAME physical disc as an
                    // earlier version, a shared disc path would (a) collide in IMAPI's
                    // AddFile after ImportFileSystem imports the earlier session, and
                    // (b) let the newer session shadow the older file so the earlier
                    // version could no longer be read back. Encoding the version into
                    // the disc path (see VersionedDiscPath) keeps every version at a
                    // distinct path, so both problems disappear. versionInfo still
                    // holds the pre-run max here (it's mutated only at record time),
                    // so this matches the version assigned when the record is written.
                    // A consolidation keeps the version it re-burns.
                    int fileVersion = consolidating is not null ? consolidating[file.FullPath].Version
                        : versionInfo.TryGetValue(file.FullPath, out var fvi) ? fvi.MaxVersion + 1
                        : 1;
                    int stagedBefore = stagedFiles.Count;

                    bool retrying = true;

                    while (retrying)
                    {
                        retrying = false;
                        try
                        {
                            if (shouldZip)
                            {
                                // Zip the file into staging directory.
                                var zipped = await _zipHandler.ZipFileAsync(
                                    file.FullPath, stagingDir, ct);
                                string zipRelative = Path.GetFileName(zipped.ZipPath);

                                stagedFiles.Add(new StagedFileInfo
                                {
                                    Source = file,
                                    StagedPath = zipRelative,
                                    IsZipped = true,
                                    IsSplit = false,
                                    StagedSizeBytes = new FileInfo(zipped.ZipPath).Length,
                                    Version = fileVersion,
                                    Hash = zipped.ContentHash,
                                    ContentSize = zipped.ContentSize,
                                });
                            }
                            else if (plan.Job.StagingMode == DiscStagingMode.InPlace)
                            {
                                // Burn-in-place: don't copy the file to temp. Instead
                                // take a read lock on the ORIGINAL and hold it through
                                // the burn, then point the burn item at the source.
                                // FileShare.Read blocks writers (so the file can't grow,
                                // change, or be deleted before it's burned) while still
                                // letting the burner read it concurrently. Unlike every
                                // other read of a source file (SourceFileSharing), it
                                // must block renames and deletes too: the burner opens
                                // the file again by this path. Re-check the
                                // size under the lock for the same growth-safety reason
                                // as the copy path: capacity accounting must match the
                                // bytes that actually land on the disc.
                                string relativePath = GetRelativeStagingPath(file.FullPath);
                                var lockStream = new FileStream(
                                    file.FullPath, FileMode.Open, FileAccess.Read,
                                    FileShare.Read, bufferSize: 4096, useAsync: false);
                                long lockedSize = lockStream.Length;
                                if (lockedSize != file.SizeBytes || lockedSize > remainingSpace)
                                {
                                    lockStream.Dispose();
                                    Requeue(new ScannedFile
                                    {
                                        FullPath = file.FullPath,
                                        SizeBytes = lockedSize,
                                        LastWriteUtc = File.GetLastWriteTimeUtc(file.FullPath),
                                    });
                                    TryFillGapFromPending(
                                        filesToProcess, pendingQueue, remainingSpace);
                                    break;
                                }

                                // Hashed through the lock itself: the bytes the
                                // burner will read, which nothing can change while
                                // it is held.
                                string lockedHash;
                                try
                                {
                                    (lockedHash, _) = await HashingCopy.CopyAsync(lockStream, Stream.Null, ct);
                                }
                                catch
                                {
                                    lockStream.Dispose();
                                    throw;
                                }

                                heldLocks.Add(lockStream);
                                stagedFiles.Add(new StagedFileInfo
                                {
                                    Source = file,
                                    StagedPath = relativePath,
                                    IsZipped = false,
                                    IsSplit = false,
                                    StagedSizeBytes = lockedSize,
                                    HeldLock = lockStream,
                                    Version = fileVersion,
                                    Hash = lockedHash,
                                    ContentSize = lockedSize,
                                });
                            }
                            else
                            {
                                // Preserve relative directory structure within staging.
                                string relativePath = GetRelativeStagingPath(file.FullPath);
                                string destPath = Path.Combine(stagingDir, relativePath);
                                string? destDir = Path.GetDirectoryName(destPath);
                                if (destDir is not null)
                                    Directory.CreateDirectory(destDir);

                                // Open FIRST, sharing it as SourceFileSharing.Unchanging
                                // (no writer can open it meanwhile; its program may
                                // still take it, which lets this read go and starts it
                                // again: see SourceFile), THEN re-check its size and
                                // time while holding it. This closes the window between
                                // the pre-copy metadata check above and the copy
                                // itself: once the file is held it can no longer
                                // change, so the bytes we stage — and the capacity
                                // accounting below — are guaranteed to match what
                                // actually lands on the disc, and their hash, taken as
                                // they are copied, is what the record says it holds.
                                // Without this, a file that grew after the pre-copy
                                // check would be copied at its larger size but counted
                                // at the planned size, and could overflow the disc.
                                var (copy, held) = await TryCopySourceAsync(file.FullPath, destPath, ct,
                                    accept: h => h.Size == file.SizeBytes
                                        && h.LastWriteUtc == file.LastWriteUtc
                                        && h.Size <= remainingSpace);
                                if (copy is not { } staged)
                                {
                                    // Changed since planning (replaced, perhaps, while
                                    // it was being read), or grew past the space left
                                    // on this disc. Don't stage a stale/oversized copy
                                    // — re-queue it as it now is for a later disc and
                                    // try to fill the gap it leaves.
                                    Requeue(new ScannedFile
                                    {
                                        FullPath = file.FullPath,
                                        SizeBytes = held.Size,
                                        LastWriteUtc = held.LastWriteUtc,
                                    });
                                    TryFillGapFromPending(
                                        filesToProcess, pendingQueue, remainingSpace);
                                    break;
                                }

                                stagedFiles.Add(new StagedFileInfo
                                {
                                    Source = file,
                                    StagedPath = relativePath,
                                    IsZipped = false,
                                    IsSplit = false,
                                    StagedSizeBytes = staged.Size,
                                    Version = fileVersion,
                                    Hash = staged.Hash,
                                    ContentSize = staged.Size,
                                });
                            }
                        }
                        catch (Exception ex) when (!Cancelled(ex))
                        {
                            // Determine what action to take.
                            BurnFailureAction action;
                            var category = BackupErrorClassifier.Classify(ex);

                            if (permanentSkip.HasValue)
                            {
                                action = permanentSkip.Value;
                            }
                            else if (discSkip.HasValue)
                            {
                                action = discSkip.Value;
                            }
                            else if (skippedCategories.Contains(category))
                            {
                                // User chose "skip all of this type" for this
                                // error category earlier in the run.
                                action = BurnFailureAction.Skip;
                            }
                            else if (onFailure is not null)
                            {
                                var decision = await onFailure(file.FullPath, ex.Message, category);
                                action = decision.Action;
                            }
                            else
                            {
                                action = BurnFailureAction.Skip;
                            }

                            // Certain actions implicitly set the disc/permanent flags.
                            switch (action)
                            {
                                case BurnFailureAction.SkipAllForDisc:
                                case BurnFailureAction.ZipAllForDisc:
                                    discSkip = action;
                                    break;
                                case BurnFailureAction.SkipAllPermanently:
                                    permanentSkip = action;
                                    break;
                                case BurnFailureAction.SkipAllOfThisType:
                                    // Remember this category and skip this file;
                                    // future failures of the same kind auto-skip.
                                    skippedCategories.Add(category);
                                    action = BurnFailureAction.Skip;
                                    break;
                            }

                            switch (action)
                            {
                                case BurnFailureAction.Retry:
                                    retrying = true;
                                    break;

                                case BurnFailureAction.Abort:
                                    failedFiles.Add(new FailedFile
                                    {
                                        Path = file.FullPath,
                                        Error = ex.Message,
                                        Category = category,
                                        ActionTaken = BurnFailureAction.Abort,
                                    });
                                    throw new OperationCanceledException(
                                        "Backup aborted by user due to file failure.");

                                case BurnFailureAction.Zip:
                                case BurnFailureAction.ZipAllForDisc:
                                    try
                                    {
                                        var zipped = await _zipHandler.ZipFileAsync(
                                            file.FullPath, stagingDir, ct);
                                        string zipRelative = Path.GetFileName(zipped.ZipPath);

                                        stagedFiles.Add(new StagedFileInfo
                                        {
                                            Source = file,
                                            StagedPath = zipRelative,
                                            IsZipped = true,
                                            IsSplit = false,
                                            StagedSizeBytes = new FileInfo(zipped.ZipPath).Length,
                                            Version = fileVersion,
                                            Hash = zipped.ContentHash,
                                            ContentSize = zipped.ContentSize,
                                        });
                                    }
                                    catch (Exception zipEx) when (!Cancelled(zipEx))
                                    {
                                        // Zip also failed — ask user what to do.
                                        // Only offer Skip / Skip All / Abort (zip
                                        // already failed so Zip/Retry won't help).
                                        var zipCategory = BackupErrorClassifier.Classify(zipEx);
                                        if (onFailure is not null
                                            && !permanentSkip.HasValue
                                            && discSkip is not BurnFailureAction.SkipAllForDisc
                                            && !skippedCategories.Contains(zipCategory))
                                        {
                                            var zipDecision = await onFailure(
                                                file.FullPath,
                                                $"Zip also failed: {zipEx.Message}",
                                                zipCategory);

                                            switch (zipDecision.Action)
                                            {
                                                case BurnFailureAction.SkipAllForDisc:
                                                    discSkip = BurnFailureAction.SkipAllForDisc;
                                                    goto default;
                                                case BurnFailureAction.SkipAllPermanently:
                                                    permanentSkip = BurnFailureAction.SkipAllPermanently;
                                                    goto default;
                                                case BurnFailureAction.SkipAllOfThisType:
                                                    skippedCategories.Add(zipCategory);
                                                    goto default;
                                                case BurnFailureAction.Abort:
                                                    failedFiles.Add(new FailedFile
                                                    {
                                                        Path = file.FullPath,
                                                        Error = $"Zip also failed: {zipEx.Message}",
                                                        Category = zipCategory,
                                                        ActionTaken = BurnFailureAction.Abort,
                                                    });
                                                    throw new OperationCanceledException(
                                                        "Backup aborted by user due to file failure.");
                                                default:
                                                    failedFiles.Add(new FailedFile
                                                    {
                                                        Path = file.FullPath,
                                                        Error = $"Zip also failed: {zipEx.Message}",
                                                        Category = zipCategory,
                                                        ActionTaken = zipDecision.Action,
                                                    });
                                                    break;
                                            }
                                        }
                                        else
                                        {
                                            failedFiles.Add(new FailedFile
                                            {
                                                Path = file.FullPath,
                                                Error = $"Zip also failed: {zipEx.Message}",
                                                Category = zipCategory,
                                                ActionTaken = BurnFailureAction.Zip,
                                            });
                                        }
                                    }
                                    break;

                                case BurnFailureAction.Skip:
                                case BurnFailureAction.SkipAllForDisc:
                                case BurnFailureAction.SkipAllPermanently:
                                default:
                                    failedFiles.Add(new FailedFile
                                    {
                                        Path = file.FullPath,
                                        Error = ex.Message,
                                        Category = category,
                                        ActionTaken = action,
                                    });
                                    break;
                            }
                        }
                    }

                    // A consolidation re-burns a recorded version: a copy that is not
                    // it (changed under the same size and time) is left out, and the
                    // file stays on its disc.
                    if (consolidating is not null && stagedFiles.Count > stagedBefore
                        && stagedFiles[^1] is { Split: null } justStaged
                        && !string.Equals(justStaged.Hash, consolidating[file.FullPath].Hash,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        stagedFiles.RemoveAt(stagedFiles.Count - 1);
                        Unstage(justStaged, heldLocks, stagingDir);
                    }
                }

                // What the gaps took (TryFillGapFromPending appends it): placed or
                // failed here, whichever later disc planned it.
                for (int i = plannedCount; i < filesToProcess.Count; i++)
                    takenForward.Add(filesToProcess[i]);

                // Re-queued files no gap on this disc took: to the next disc the
                // run opens (it opens one while overflowFiles has any).
                foreach (var f in requeued)
                {
                    if (pendingQueue.Contains(f))
                        overflowFiles.Add(f);
                }

                // --- Live coordinator post-staging check ---
                // Detect files that changed DURING the copy (the inline metadata
                // check above only catches changes BEFORE the copy starts).
                if (coordinator is not null)
                {
                    // Unregister all files now that staging is complete.
                    foreach (var sf in stagedFiles)
                        coordinator.UnregisterStagedFile(sf.Source.FullPath);

                    var changedDuringStaging = coordinator.GetChangedFiles();
                    if (changedDuringStaging.Count > 0)
                    {
                        var changedSet = new HashSet<string>(
                            changedDuringStaging, StringComparer.OrdinalIgnoreCase);

                        for (int j = stagedFiles.Count - 1; j >= 0; j--)
                        {
                            if (changedSet.Contains(stagedFiles[j].Source.FullPath))
                            {
                                var stale = stagedFiles[j];
                                stagedFiles.RemoveAt(j);
                                Unstage(stale, heldLocks, stagingDir);

                                // Re-queue with fresh metadata for a later disc (not
                                // in a consolidation: see Requeue).
                                if (consolidating is not null)
                                    continue;
                                try
                                {
                                    var freshInfo = new FileInfo(stale.Source.FullPath);
                                    if (freshInfo.Exists && MayRequeue(stale.Source.FullPath))
                                    {
                                        reQueuedFiles.Add(new ScannedFile
                                        {
                                            FullPath = stale.Source.FullPath,
                                            SizeBytes = freshInfo.Length,
                                            LastWriteUtc = freshInfo.LastWriteTimeUtc,
                                        });
                                    }
                                }
                                catch { /* file may have been deleted */ }
                            }
                        }
                        coordinator.ClearChangedFiles();
                    }
                }

                // Excluded while the disc was being staged: off it again, and not on a
                // later one. (Not a split file, whose first part may be on a disc
                // already.)
                DropExcluded(overflowFiles);
                DropExcluded(reQueuedFiles);
                for (int j = stagedFiles.Count - 1; j >= 0; j--)
                {
                    if (stagedFiles[j] is { Split: null } staged && ExcludedNow(staged.Source))
                    {
                        excludedSincePlanned.Add(staged.Source.FullPath);
                        stagedFiles.RemoveAt(j);
                        Unstage(staged, heldLocks, stagingDir);
                    }
                }

                if (stagedFiles.Count == 0)
                {
                    discIndex++;   // all its files dropped out: on to the next
                    continue;
                }

                // The catalog goes on the run's last disc: nothing carried on or put
                // off to a later disc, and nothing left of the later discs' plans
                // (taken into an earlier gap, or no longer to burn). Named by the disc
                // and the run (see runStamp).
                bool lastDisc = carry is null && overflowFiles.Count == 0 && reQueuedFiles.Count == 0
                    && allocations.Skip(discIndex + 1).All(a => a.Files.All(f =>
                        takenForward.Contains(f) || !StillToBurn(f)));
                string catalogName = filesystemType == FilesystemType.ISO9660
                    ? $"LBC{discSequence:D5}.DB"
                    : $"LithicBackup-Catalog-{discLabel}-{runStamp}.db";

                // --- The disc, checked again now it is staged ---
                // What was staged may differ from the plan (a file grown): an append
                // that no longer fits, the room kept for the catalog and software
                // included, needs a blank disc after all, and a blank disc must hold
                // the files. Each returns at once when the disc settled on still does.
                // Settled before the software and the catalog, which go by it.
                long stagedBytes = stagedFiles.Sum(sf => sf.StagedSizeBytes);
                if (appending
                    && (await OwnOpenDiscInDriveAsync(recorderId, setIdentity, existingDiscsForSet, filesystemType, ct)
                            != driveDisc
                        || !await AppendsAsync(stagedBytes + (allocation?.ReservedBytes ?? ExtraReserve()))))
                    appending = false;
                if (!appending && (consolidating is not null || requestBlankDisc is not null))
                    await EnsureBlankDiscAsync(recorderId, discLabel, discsWritten + 1, discsInRunNow,
                        stagedBytes, requestBlankDisc, ct);
                abandonedDisc = false;

                // The disc to burn on, read once: its type for the records, its room
                // for the catalog.
                MediaInfo? media = null;
                try
                {
                    media = await _burner.GetMediaInfoAsync(recorderId, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Nothing readable in the drive: the plan's figures, then.
                }

                // The software, on a fresh disc only: an appended session would meet
                // its paths on the disc's earlier one.
                var softwareItems = plan.Job.IncludeSoftwareOnDisc && !appending
                    ? StageSoftware(stagingDir, zipped: filesystemType == FilesystemType.ISO9660)
                    : [];
                // The restore script, likewise.
                if (plan.Job.IncludeRestoreScriptOnDisc && !appending)
                {
                    string scriptName = filesystemType == FilesystemType.ISO9660 ? "LBRESTOR.PY" : "lithic_restore.py";
                    string scriptPath = Path.Combine(stagingDir, scriptName);
                    File.WriteAllBytes(scriptPath, RestoreScript.Value);
                    softwareItems.Add(new BurnItem(scriptName, scriptPath));
                }

                // The physical disc this session is on: the one appended to, or a
                // fresh one, which its first session names (with the set).
                string physicalDiscId = appending ? driveDisc! : DiscIdentity.NewDisc();
                string identityName = DiscIdentity.FileNameFor(filesystemType);
                string? identityStagedPath = null;
                if (!appending)
                {
                    identityStagedPath = Path.Combine(stagingDir, identityName);
                    File.WriteAllText(identityStagedPath, DiscIdentity.Text(setIdentity, physicalDiscId));
                }

                // This disc's records: written to the catalog once it is burned
                // (final), and before that to the history snapshot burned on it,
                // which must know the disc it is on. Only the final writing changes
                // the run's state (a split's record, the versions), so the snapshot
                // is given copies.
                async Task RecordDiscAsync(IDiscRecordSink into, bool final, CancellationToken ct)
                {
                    var disc = await into.CreateDiscAsync(new DiscRecord
                    {
                        BackupSetId = backupSetId,
                        Label = discLabel,
                        SequenceNumber = discSequence,
                        PhysicalDiscId = physicalDiscId,
                        MediaType = media?.MediaType ?? MediaType.Unknown,
                        FilesystemType = filesystemType,
                        // What the disc holds, as a fresh disc for the set is planned
                        // (read back by FreshDiscCapacity): not what its files could
                        // fill, nor an appended session's share.
                        Capacity = Math.Min(Math.Min(freshCapacity, capacityCap ?? long.MaxValue),
                            media is { TotalCapacityBytes: > 0 } inDrive ? inDrive.TotalCapacityBytes : long.MaxValue),
                        BytesUsed = stagedBytes,
                        IsMultisession = consolidating is null,
                        Status = BurnSessionStatus.Completed,
                        CreatedUtc = DateTime.UtcNow,
                        LastWrittenUtc = DateTime.UtcNow,
                    }, ct);

                    var splitRecords = new Dictionary<SplitContext, FileRecord>();
                    foreach (var staged in stagedFiles)
                    {
                        // --- Split-file chunk ---
                        // Each chunk of a split file is staged on its own disc. The
                        // owning record is created with the first chunk, hidden
                        // (deleted) until its last is recorded: a run stopped between
                        // a split's discs must leave the file's older copies the ones
                        // restore reads, not one with chunks missing.
                        if (staged.Split is { } sc && staged.Chunk is { } chunk)
                        {
                            if (!splitRecords.TryGetValue(sc, out var record))
                            {
                                if (sc.Record is { } earlier)
                                    record = final ? earlier : earlier.Copy();
                                else
                                {
                                    int splitVersion = consolidating is not null
                                        ? consolidating[sc.Source.FullPath].Version
                                        : versionInfo.TryGetValue(sc.Source.FullPath, out var svi) ? svi.MaxVersion + 1
                                        : 1;
                                    // The snapshot's size (the chunks' lengths), not the
                                    // planned one: the bytes written, the source grown or not.
                                    record = await into.CreateFileRecordAsync(new FileRecord
                                    {
                                        DiscId = disc.Id,
                                        SourcePath = sc.Source.FullPath,
                                        DiscPath = chunk.DiscFilename,
                                        SizeBytes = sc.Size,
                                        Hash = sc.Hash,
                                        IsZipped = false,
                                        IsSplit = true,
                                        Version = splitVersion,
                                        SourceLastWriteUtc = sc.Source.LastWriteUtc,
                                        BackedUpUtc = BackedUpUtcOf(sc.Source.FullPath),
                                        IsDeleted = true,
                                    }, ct);
                                    if (final)
                                    {
                                        versionInfo[sc.Source.FullPath] = new FileVersionInfo(
                                            splitVersion, sc.Size, sc.Source.LastWriteUtc, false, false, sc.Hash);
                                        sc.Record = record;
                                    }
                                }
                                splitRecords[sc] = record;
                            }

                            await into.CreateFileChunkAsync(new FileChunk
                            {
                                FileRecordId = record.Id,
                                DiscId = disc.Id,
                                Sequence = chunk.Sequence,
                                Offset = chunk.Offset,
                                Length = chunk.Length,
                                DiscFilename = chunk.DiscFilename,
                            }, ct);
                            if (chunk.Offset + chunk.Length >= sc.Size)
                            {
                                record.IsDeleted = false;
                                await into.UpdateFileRecordAsync(record, ct);
                            }
                            continue;
                        }

                        // Taken as it was staged: what the disc holds, which the live
                        // source, read now, may no longer be. The version was fixed at
                        // staging (see fileVersion), so the recorded DiscPath is the
                        // versioned path burned.
                        if (final)
                            versionInfo[staged.Source.FullPath] = new FileVersionInfo(
                                staged.Version, staged.ContentSize, staged.Source.LastWriteUtc, false, false, staged.Hash!);
                        await into.CreateFileRecordAsync(new FileRecord
                        {
                            DiscId = disc.Id,
                            SourcePath = staged.Source.FullPath,
                            DiscPath = VersionedDiscPath(staged.StagedPath, staged.Version),
                            SizeBytes = staged.ContentSize,
                            Hash = staged.Hash!,
                            IsZipped = staged.IsZipped,
                            IsSplit = staged.IsSplit,
                            Version = staged.Version,
                            SourceLastWriteUtc = staged.Source.LastWriteUtc,
                            BackedUpUtc = BackedUpUtcOf(staged.Source.FullPath),
                        }, ct);
                    }
                }

                // With no room left for it, the catalog is left out, which is said
                // once the disc is recorded (a disc re-planned after this one held
                // less than it claimed may carry it after all).
                string? catalogStagedPath = null;
                string? catalogLeftOut = null;
                if (plan.Job.IncludeCatalogOnDisc && lastDisc)
                {
                    catalogStagedPath = Path.Combine(stagingDir, catalogName);
                    await _catalog.ExportSetHistoryAsync(backupSetId, catalogStagedPath, ct);
                    using (var snapshot = _catalog.OpenHistorySnapshot(backupSetId, catalogStagedPath))
                    using (var snapshotTx = await snapshot.BeginTransactionAsync(ct))
                    {
                        await RecordDiscAsync(snapshot, final: false, ct);
                        snapshotTx.Complete();
                    }
                    // Room: what the plan kept, and no more than the disc settled on
                    // holds (a disc smaller than planned may still hold the files).
                    long besideIt = stagedBytes + softwareItems.Sum(b => new FileInfo(b.SourceAbsolutePath).Length);
                    long room = discCapacity + (allocation?.ReservedBytes ?? ExtraReserve()) - besideIt;
                    long holds = media is null ? 0
                        : media.FreeSpaceBytes > 0 ? media.FreeSpaceBytes : media.TotalCapacityBytes;
                    if (holds > 0)
                        room = Math.Min(room, holds - besideIt);
                    long catalogBytes = new FileInfo(catalogStagedPath).Length;
                    if (catalogBytes > room)
                    {
                        File.Delete(catalogStagedPath);
                        catalogStagedPath = null;
                        catalogLeftOut = $"The catalog ({catalogBytes:N0} bytes) did not fit on the run's last disc "
                            + $"({room:N0} bytes left); this computer's catalog has it all.";
                    }
                }

                // Burn.
                var burnProgress = progress is not null
                    ? new Progress<BurnProgress>(bp =>
                    {
                        progress.Report(new BackupProgress
                        {
                            CurrentDisc = discSequence,
                            TotalDiscs = Math.Max(Math.Max(plan.TotalDiscsRequired, sequenceBase + allocations.Count), discSequence),
                            CurrentFile = bp.CurrentFile,
                            BytesWrittenTotal = totalBytesWritten + bp.BytesWritten,
                            BytesTotalAll = plan.TotalBytes,
                            OverallPercentage = plan.TotalBytes > 0
                                ? (double)(totalBytesWritten + bp.BytesWritten) / plan.TotalBytes * 100
                                : 0,
                            DiscBurnProgress = bp,
                        });
                    })
                    : null;

                // Named as the label written on the disc: its first session's,
                // which a session appended to it keeps.
                string discName = appending
                    ? DiscRecord.FirstSessionOf(driveDisc, existingDiscsForSet)?.Label ?? discLabel
                    : discLabel;

                // A backup leaves the disc open (multisession) so later backups can
                // append to it until it is full. A consolidated disc is closed, and
                // always read back: the discs it replaces are retired on its word.
                var burnOptions = new BurnOptions
                {
                    FilesystemType = filesystemType,
                    Multisession = consolidating is null,
                    VerifyAfterBurn = consolidating is not null || plan.Job.VerifyAfterBurn,
                    VolumeName = DiscVolumeName.For(discName),
                };

                // Build the burn item list. Plain files staged in-place point at
                // their original (locked) source; everything else (zipped, split,
                // software, catalog) points at its temp staging copy.
                var burnItems = new List<BurnItem>(stagedFiles.Count);
                foreach (var sf in stagedFiles)
                {
                    string src = sf.HeldLock is not null
                        ? sf.Source.FullPath
                        : Path.Combine(stagingDir, sf.StagedPath);
                    burnItems.Add(new BurnItem(VersionedDiscPath(sf.StagedPath, sf.Version), src));
                }
                // Software payload and exported catalog always live under staging.
                burnItems.AddRange(softwareItems);
                if (catalogStagedPath is not null)
                    burnItems.Add(new BurnItem(catalogName, catalogStagedPath));
                if (identityStagedPath is not null)
                    burnItems.Add(new BurnItem(identityName, identityStagedPath));

                // Every file not yet on a recorded disc, packed again at capacity
                // onto this slot and after it, the carry, put-off and gap state reset
                // (the re-packed allocations own the remainder now): for this slot to
                // be burned again on a fresh disc, the one in the drive abandoned.
                void ReplanFromHere(long capacity, string why)
                {
                    var remaining = new List<ScannedFile>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    void AddRemaining(ScannedFile f)
                    {
                        if (seen.Add(f.FullPath)) remaining.Add(f);
                    }
                    foreach (var sf in stagedFiles) AddRemaining(sf.Source);
                    if (carry is not null) AddRemaining(carry.Ctx.Source);
                    foreach (var f in overflowFiles) AddRemaining(f);
                    foreach (var f in reQueuedFiles) AddRemaining(f);
                    for (int later = discIndex + 1; later < allocations.Count; later++)
                        foreach (var f in allocations[later].Files)
                            if (!takenForward.Contains(f))
                                AddRemaining(f);

                    var repacked = PackKeepingRoom(remaining, capacity, capacity, plan.Job, backupSetId);
                    // Spliced in at this slot, or, a slot opened past the plan,
                    // where the plan ends, the loop going on from there.
                    int at = Math.Min(discIndex, allocations.Count);
                    allocations = allocations.Take(at).Concat(repacked).ToList();
                    discIndex = at;
                    carry = null;
                    overflowFiles.Clear();
                    reQueuedFiles.Clear();
                    takenForward.Clear();

                    progress?.Report(new BackupProgress
                    {
                        CurrentDisc = discSequence,
                        TotalDiscs = Math.Max(Math.Max(plan.TotalDiscsRequired, sequenceBase + allocations.Count), discSequence),
                        CurrentFile = "Burning the disc again on a blank one...",
                        StatusMessage = why,
                        BytesWrittenTotal = totalBytesWritten,
                        BytesTotalAll = plan.TotalBytes,
                    });
                    abandonedDisc = true;
                }

                // The session written, a read-back unfinished: a backup records the
                // disc all the same (unrecorded, the next run would append the same
                // paths to it), then stops if it was cancelled, or says the disc was
                // not checked. A consolidation's disc is closed, so nothing will
                // append to it, and is not recorded: the discs it would retire go on
                // its word.
                bool readBackCancelled = false;
                string? notReadBack = null;
                try
                {
                    await _burner.BurnAsync(recorderId, burnItems, burnOptions, burnProgress, ct);
                }
                catch (DiscCapacityExceededException capEx) when (!hadIncomingCarry)
                {
                    // The media physically held less than it reported and ran out of
                    // room mid-burn. Nothing was recorded yet (recording follows a
                    // clean burn), so there is nothing to roll back: every later disc
                    // is capped to the observed capacity, and this slot burned again.
                    // (When a split spanned INTO this disc from a prior, recorded
                    // disc, hadIncomingCarry, the run ends instead: restarting the
                    // whole file would write again the chunks already on that disc.)
                    long observed = Math.Max(1, capEx.ObservedCapacityBytes);
                    capacityCap = capacityCap.HasValue ? Math.Min(capacityCap.Value, observed) : observed;
                    ReplanFromHere(capacityCap.Value,
                        $"{discLabel} holds only ~{observed:N0} bytes; re-planning the remaining files.");
                    continue;
                }
                catch (ReadBackFailedException readBack) when (!hadIncomingCarry && !retriedReadBack)
                {
                    // Written, and wrong on reading back: this slot is burned once
                    // more on a blank disc. A fresh disc is set aside. One of the
                    // set's discs appended to keeps its earlier sessions, which hold
                    // versions restore needs, but is closed in the catalog, so that
                    // nothing more is appended over the bad session.
                    retriedReadBack = true;
                    string why;
                    if (appending)
                    {
                        var sessions = existingDiscsForSet.Where(d => d.PhysicalDiscId == driveDisc).ToList();
                        foreach (var session in sessions)
                        {
                            session.IsMultisession = false;
                            await _catalog.UpdateDiscAsync(session, CancellationToken.None);
                        }
                        string first = DiscRecord.FirstSessionOf(driveDisc, sessions)?.Label ?? "the disc in the drive";
                        why = $"The session appended to {first} failed its read-back. Keep {first}: its earlier "
                            + "sessions are needed, but nothing more will be added to it. Burning "
                            + $"{discLabel} again on a blank disc. {readBack.Message}";
                    }
                    else
                        why = $"{discLabel} failed its read-back, and is not to be used: burning it again on a "
                            + $"blank disc. {readBack.Message}";
                    ReplanFromHere(Math.Min(freshCapacity, capacityCap ?? long.MaxValue), why);
                    continue;
                }
                catch (ReadBackIncompleteException readBack) when (consolidating is null)
                {
                    if (readBack.Cancelled)
                        readBackCancelled = true;
                    else
                        notReadBack = readBack.Message;
                }
                catch (ReadBackIncompleteException readBack) when (readBack.Cancelled)
                {
                    throw new OperationCanceledException(readBack.Message, readBack, ct);
                }


                // Record this disc and its files in the catalog. Not cut short by a
                // cancel: the session is on the disc, and unrecorded, the next run
                // would append the same paths to it.
                using var tx = await _catalog.BeginTransactionAsync(backupSetId, CancellationToken.None);
                await RecordDiscAsync(_catalog, final: true, CancellationToken.None);

                // Commit the catalog updates.
                tx.Complete();
                tx.Dispose();
                catalogAccountedFor |= catalogStagedPath is not null || catalogLeftOut is not null;
                if (catalogLeftOut is not null)
                {
                    failedFiles.Add(new FailedFile
                    {
                        Path = catalogName,
                        Error = catalogLeftOut,
                        ActionTaken = BurnFailureAction.Skip,
                        Category = BackupErrorCategory.DiskFull,
                    });
                }

                if (notReadBack is not null)
                    failedFiles.Add(new FailedFile
                    {
                        Path = discLabel,
                        Error = $"Burned and recorded, not read back: {notReadBack}",
                        ActionTaken = BurnFailureAction.Skip,
                        Category = BackupErrorCategory.Other,
                    });

                discsWritten++;
                totalBytesWritten += stagedBytes;
                retriedReadBack = false;
                if (readBackCancelled)
                    throw new OperationCanceledException(
                        $"Cancelled during {discLabel}'s read-back: the disc is burned and recorded, not read back.", ct);
            }
            finally
            {
                // Release any in-place read locks now that the burn (and catalog
                // recording) are done, then clean up the staging directory.
                foreach (var h in heldLocks)
                {
                    try { h.Dispose(); } catch { /* best effort */ }
                }
                try { ForceDeleteDirectory(stagingDir); } catch { }
            }

            discIndex++;
        }

        } // end try (coordinator)
        finally
        {
            coordinator?.Dispose();

            // Remove any spill snapshots taken for split files.
            foreach (var spill in spillDirs)
            {
                try { ForceDeleteDirectory(spill); } catch { }
            }
        }

        // The disc meant to carry the catalog, the run's last as far as could be
        // told, can turn out not to be: a later disc's files all dropping out at
        // staging (a changed file of a consolidation, a copy not its version, a
        // file the user skipped).
        if (plan.Job.IncludeCatalogOnDisc && discsWritten > 0 && !catalogAccountedFor)
            failedFiles.Add(new FailedFile
            {
                Path = "LithicBackup-Catalog",
                Error = "No disc of this run has the catalog: the files of the disc after the one that "
                    + "would have carried it all dropped out. This computer's catalog has it all.",
                ActionTaken = BurnFailureAction.Skip,
                Category = BackupErrorCategory.Other,
            });

        // Update the backup set's last backup timestamp (not for a consolidation,
        // which backs up nothing new).
        // (Every disc burned and recorded: a cancel now changes nothing.)
        var backupSet = consolidating is null
            ? await _catalog.GetBackupSetAsync(backupSetId, CancellationToken.None)
            : null;
        if (backupSet is not null)
        {
            backupSet.LastBackupUtc = DateTime.UtcNow;
            await _catalog.UpdateBackupSetMetadataAsync(backupSet, CancellationToken.None);
        }

        return new BackupResult
        {
            Success = failedFiles.Count == 0,
            DiscsWritten = discsWritten,
            BytesWritten = totalBytesWritten,
            FailedFiles = failedFiles,
            FilesExcludedSincePlanned = excludedSincePlanned.Count,
        };
    }

    // -------------------------------------------------------------------
    // Consolidation
    // -------------------------------------------------------------------

    public async Task<ConsolidationPlan> PlanConsolidationAsync(BackupJob job, CancellationToken ct = default)
    {
        int backupSetId = job.BackupSetId
            ?? throw new ArgumentException("A consolidation is of an existing backup set.", nameof(job));
        var set = await _catalog.GetBackupSetAsync(backupSetId, ct)
            ?? throw new InvalidOperationException($"Backup set {backupSetId} not found.");
        var discs = await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct);
        var inUse = discs.Where(d => d.IsInUse).ToList();
        long fresh = job.CapacityOverrideBytes ?? set.CapacityOverrideBytes
            ?? FreshDiscCapacity(await ReadDriveAsync(ct), discs);

        // Each file's latest version (what restore reads), the discs holding it,
        // and whether its source still holds it (by size and time; the copy's hash
        // decides, as it is staged). A disc holding one that does not stays.
        var homes = await HomesAsync(await _catalog.GetActiveLatestRecordsUnderPrefixAsync(backupSetId, "", ct), ct);
        var staying = new List<(FileRecord Record, string Why)>();
        var pinned = new HashSet<int>();
        var liveBytes = new Dictionary<int, long>();
        foreach (var (record, on) in homes)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(record.SourcePath);
            string? why = !info.Exists ? "gone from its source"
                : info.Length != record.SizeBytes || info.LastWriteTimeUtc != record.SourceLastWriteUtc
                    ? "changed since it was backed up"
                    : null;
            if (why is not null)
                staying.Add((record, why));
            foreach (var (discId, bytes) in on)
            {
                liveBytes[discId] = liveBytes.GetValueOrDefault(discId) + bytes;
                if (why is not null)
                    pinned.Add(discId);
            }
        }

        // The discs to retire, each physical disc whole (PhysicalDiscOf): one not
        // pinned whose latest versions fill at most half of it. A fuller one
        // stays: moving its files would cost about the disc it frees. The open
        // discs burned before discs carried an identity go together, and only
        // when their latest versions take fewer fresh discs than they are records
        // (each counts as a disc, not knowing which share one).
        var retiring = new HashSet<int>();
        int discsToRetire = 0;
        foreach (var physical in inUse.GroupBy(PhysicalDiscOf))
        {
            var sessions = physical.ToList();
            if (sessions.Any(d => pinned.Contains(d.Id)))
                continue;
            long live = sessions.Sum(d => liveBytes.GetValueOrDefault(d.Id));
            bool unidentifiedOpen = physical.Key == UnidentifiedOpenDiscs;
            bool retire = unidentifiedOpen
                ? (live + fresh - 1) / fresh < sessions.Count
                : live * 2 <= DiscCapacityOf(sessions, fresh);
            if (!retire)
                continue;
            retiring.UnionWith(sessions.Select(d => d.Id));
            discsToRetire += unidentifiedOpen ? sessions.Count : 1;
        }

        // What moves: the latest versions on the discs to retire; and, whatever
        // retires, each still at its source whose copy is on a disc no longer in
        // use (marked bad), where it may not be readable.
        var inUseIds = inUse.Select(d => d.Id).ToHashSet();
        var stays = staying.Select(st => st.Record).ToHashSet(ReferenceEqualityComparer.Instance);
        var rescues = homes
            .Where(h => !stays.Contains(h.Record) && h.On.Any(o => !inUseIds.Contains(o.DiscId)))
            .Select(h => h.Record)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var toMove = homes
            .Where(h => rescues.Contains(h.Record) || h.On.Any(o => retiring.Contains(o.DiscId)))
            .Select(h => h.Record)
            .ToList();
        var scanned = toMove.Select(r => new ScannedFile
        {
            FullPath = r.SourcePath,
            SizeBytes = r.SizeBytes,
            LastWriteUtc = r.SourceLastWriteUtc,
        }).ToList();
        var allocations = PackKeepingRoom(scanned, fresh, fresh, job, backupSetId);
        // A file bigger than a disc is packed alone, and split across as many.
        int discsNeeded = allocations.Sum(a =>
        {
            long capacity = Math.Max(1, a.TotalBytes + a.FreeBytes);
            return (int)Math.Max(1, (a.TotalBytes + capacity - 1) / capacity);
        });

        return new ConsolidationPlan
        {
            BackupSetId = backupSetId,
            Burn = new BackupPlan
            {
                Job = job,
                Diff = new BackupDiff { ChangedFiles = scanned },
                DiscAllocations = allocations,
                TotalDiscsRequired = discsNeeded,
                TotalBytes = scanned.Sum(f => f.SizeBytes),
                FreshDiscCapacityBytes = fresh,
                Consolidating = toMove.ToDictionary(r => r.SourcePath, AsciiNoCase.Instance),
            },
            ToMove = toMove,
            Staying = staying,
            DiscsInUse = await _catalog.GetIncrementalDiscCountAsync(backupSetId, ct),
            DiscsToRetire = discsToRetire,
            Rescued = rescues.Count,
        };
    }

    public async Task<ConsolidationResult> ConsolidateAsync(
        ConsolidationPlan plan,
        IProgress<BackupProgress>? progress = null,
        FailureCallback? onFailure = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default)
    {
        int backupSetId = plan.BackupSetId;
        var discsBefore = (await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct))
            .Select(d => d.Id).ToHashSet();

        var burn = plan.ToMove.Count == 0
            ? new BackupResult { Success = true }
            : await ExecuteAsync(plan.Burn, progress, onFailure, requestBlankDisc, ct);

        // Once the discs are burned, the rest is catalog work, not cut short: a
        // cancelled consolidation has retired no disc, a finished one all it can.
        ct = CancellationToken.None;

        // Moved: the version has a copy on a disc this run wrote.
        var files = await _catalog.GetAllFilesForBackupSetAsync(backupSetId, ct, inPathOrder: false);
        var onNewDiscs = files
            .Where(f => !f.IsDeleted && !discsBefore.Contains(f.DiscId))
            .Select(f => VersionKey(f.SourcePath, f.Version))
            .ToHashSet();
        int moved = plan.ToMove.Count(r => onNewDiscs.Contains(VersionKey(r.SourcePath, r.Version)));

        var retirement = await RetireUnneededDiscsAsync(backupSetId, files, ct);
        return new ConsolidationResult
        {
            Burn = burn,
            FilesMoved = moved,
            FilesLeft = plan.ToMove.Count - moved,
            Retired = retirement.Retired,
            OlderVersionsOnRetired = retirement.OlderVersions,
            OpenDiscsKept = retirement.OpenDiscsKept,
            DiscsInUse = await _catalog.GetIncrementalDiscCountAsync(backupSetId, ct),
        };
    }

    /// <summary>
    /// Retire each of the set's discs in use that no longer needs keeping
    /// (<see cref="DiscsToKeep"/>, from the discs holding the latest version of a
    /// file, its record or a chunk of it): mark it
    /// <see cref="BurnSessionStatus.Superseded"/>. <paramref name="files"/> are the
    /// set's records. Returns the discs retired, how many older versions they
    /// still hold (restorable only while they are kept), and how many open discs
    /// were kept only for being open.
    /// </summary>
    private async Task<(List<DiscRecord> Retired, int OlderVersions, int OpenDiscsKept)> RetireUnneededDiscsAsync(
        int backupSetId, IReadOnlyList<FileRecord> files, CancellationToken ct)
    {
        var latest = await _catalog.GetActiveLatestRecordsUnderPrefixAsync(backupSetId, "", ct);
        var holding = (await HomesAsync(latest, ct)).SelectMany(h => h.On.Select(o => o.DiscId)).ToHashSet();
        var discs = await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct);
        var keep = DiscsToKeep(discs, holding);
        var latestVersion = new Dictionary<string, int>(AsciiNoCase.Instance);
        foreach (var r in latest)
            latestVersion[r.SourcePath] = r.Version;
        var activeByDisc = files.Where(f => !f.IsDeleted).ToLookup(f => f.DiscId);

        var retired = new List<DiscRecord>();
        int olderVersions = 0;
        foreach (var disc in discs)
        {
            if (!disc.IsInUse || keep.Contains(disc.Id))
                continue;
            disc.Status = BurnSessionStatus.Superseded;
            await _catalog.UpdateDiscAsync(disc, ct);
            retired.Add(disc);
            // (A copy of a file's latest version is no older one: the moved files'
            // copies left on the disc are the same versions.)
            olderVersions += activeByDisc[disc.Id].Count(f =>
                f.Version < latestVersion.GetValueOrDefault(f.SourcePath, int.MaxValue));
        }
        int openDiscsKept = discs.Count(d => d.IsInUse && PhysicalDiscOf(d) == UnidentifiedOpenDiscs
            && keep.Contains(d.Id) && !holding.Contains(d.Id));
        return (retired, olderVersions, openDiscsKept);
    }

    /// <summary>
    /// Of <paramref name="discs"/>, those in use that must stay so, given the
    /// discs in <paramref name="holding"/> hold a version to keep: every session
    /// of a physical disc (<see cref="PhysicalDiscOf"/>) one of whose sessions
    /// holds one. Retiring one session of a disc another needs would tell the
    /// user to throw the disc away.
    /// </summary>
    private static HashSet<int> DiscsToKeep(IEnumerable<DiscRecord> discs, IReadOnlySet<int> holding) =>
        discs.Where(d => d.IsInUse)
            .GroupBy(PhysicalDiscOf)
            .Where(physical => physical.Any(d => holding.Contains(d.Id)))
            .SelectMany(physical => physical.Select(d => d.Id))
            .ToHashSet();

    /// <summary>
    /// Which physical disc a record is a session of, for retiring discs whole:
    /// its identity; for an open disc burned before discs carried one,
    /// <see cref="UnidentifiedOpenDiscs"/>, all such together (which of them share
    /// a disc is not known); for a closed one without, itself.
    /// </summary>
    private static string PhysicalDiscOf(DiscRecord d) =>
        d.PhysicalDiscId ?? (d.IsMultisession ? UnidentifiedOpenDiscs : $"record {d.Id}");

    /// <summary>The open discs burned before discs carried an identity, as <see cref="PhysicalDiscOf"/> groups them.</summary>
    private const string UnidentifiedOpenDiscs = "unidentified open discs";

    /// <summary>What the physical disc of <paramref name="sessions"/> holds: as recorded, or a fresh disc's.</summary>
    private static long DiscCapacityOf(IReadOnlyList<DiscRecord> sessions, long fresh)
    {
        long recorded = sessions.Max(d => d.Capacity);
        return recorded > 0 ? recorded : fresh;
    }

    /// <summary>
    /// Each of <paramref name="records"/> with the discs holding it and its bytes
    /// on each: its record's disc, or each of a split one's chunks'.
    /// </summary>
    private async Task<List<(FileRecord Record, List<(int DiscId, long Bytes)> On)>> HomesAsync(
        IEnumerable<FileRecord> records, CancellationToken ct)
    {
        var homes = new List<(FileRecord, List<(int, long)>)>();
        foreach (var record in records)
        {
            var on = new List<(int DiscId, long Bytes)>();
            if (record.IsSplit)
                foreach (var chunk in await _catalog.GetChunksForFileAsync(record.DiscId, record.Id, ct))
                    on.Add((chunk.DiscId, chunk.Length));
            if (!on.Any(o => o.DiscId == record.DiscId))
                on.Add((record.DiscId, record.IsSplit ? 0 : record.SizeBytes));
            homes.Add((record, on));
        }
        return homes;
    }

    /// <summary>A key for one version of one source path, its case folded as SQLite's NOCASE folds it.</summary>
    private static string VersionKey(string sourcePath, int version) =>
        AsciiNoCase.Fold(sourcePath) + "|" + version.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Source paths compared as the catalog compares them (COLLATE NOCASE): the
    /// ASCII letters' case folded, no other's. Paths differing only in another
    /// letter's case are two files to restore, so they must be two here.
    /// </summary>
    private sealed class AsciiNoCase : IEqualityComparer<string>
    {
        public static readonly AsciiNoCase Instance = new();

        public static string Fold(string s) =>
            string.Create(s.Length, s, (span, src) =>
            {
                for (int i = 0; i < src.Length; i++)
                    span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i];
            });

        public bool Equals(string? x, string? y) =>
            x is null ? y is null : y is not null && string.Equals(Fold(x), Fold(y), StringComparison.Ordinal);

        public int GetHashCode(string s) => StringComparer.Ordinal.GetHashCode(Fold(s));
    }

    /// <summary>How many times a run re-queues a file found changed before failing it.</summary>
    private const int MaxRequeues = 3;

    /// <summary>The restore script (tools/lithic_restore.py), as built into this assembly.</summary>
    private static readonly Lazy<byte[]> RestoreScript = new(() =>
    {
        using var stream = typeof(BackupOrchestrator).Assembly
            .GetManifestResourceStream("LithicBackup.Services.lithic_restore.py")
            ?? throw new InvalidOperationException("The restore script is not built into the app.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    });

    /// <summary>The room a disc's identity file takes: a sector.</summary>
    private const long IdentityRoom = 2048;

    /// <summary>A BD-R's capacity: what a plan assumes when nothing else says.</summary>
    private const long DefaultDiscCapacity = 25L * 1024 * 1024 * 1024;

    /// <summary>
    /// The disc in the drive <paramref name="recorderId"/>, if a backup of the set
    /// <paramref name="setIdentity"/>, with the discs <paramref name="setDiscs"/>,
    /// appends to it: an open disc of the set's (its identity file, named as a
    /// <paramref name="filesystemType"/> disc names it, says so), every session of
    /// which is in use, none bad, retired or closed. Its identity; else null.
    /// </summary>
    private async Task<string?> OwnOpenDiscInDriveAsync(
        string recorderId, string setIdentity, IReadOnlyList<DiscRecord> setDiscs,
        FilesystemType filesystemType, CancellationToken ct)
    {
        var named = DiscIdentity.Parse(
            await _burner.ReadDiscFileAsync(recorderId, DiscIdentity.FileNameFor(filesystemType), ct));
        if (named is not { } disc || disc.Set != setIdentity)
            return null;
        var sessions = setDiscs.Where(d => d.PhysicalDiscId == disc.Disc).ToList();
        return sessions.Count > 0 && sessions.All(d => d.IsInUse && d.IsMultisession) ? disc.Disc : null;
    }

    /// <summary>What the first drive holds; null when there is no drive, or no disc it can read.</summary>
    private async Task<MediaInfo?> ReadDriveAsync(CancellationToken ct)
    {
        var recorders = _burner.GetRecorderIds();
        if (recorders.Count == 0)
            return null;
        try
        {
            var media = await _burner.GetMediaInfoAsync(recorders[0], ct);
            return media.MediaType == MediaType.Unknown ? null : media;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The capacity of a fresh disc: of one like <paramref name="media"/>, the
    /// disc in the drive, or else the largest of the set's own
    /// <paramref name="discs"/> in use, or else a BD-R's.
    /// </summary>
    private static long FreshDiscCapacity(MediaInfo? media, IReadOnlyList<DiscRecord> discs)
    {
        if (media is { TotalCapacityBytes: > 0 })
            return media.TotalCapacityBytes;
        long ownLargest = discs.Where(d => d.IsInUse).Select(d => d.Capacity).DefaultIfEmpty(0).Max();
        return ownLargest > 0 ? ownLargest : DefaultDiscCapacity;
    }

    /// <summary>
    /// Pack <paramref name="files"/> onto discs, the first holding
    /// <paramref name="firstCapacity"/> and the rest <paramref name="freshCapacity"/>,
    /// keeping room for what <paramref name="job"/> burns beside them: the
    /// software on every disc, and the catalog on the last (estimated for the set
    /// <paramref name="backupSetId"/>, null for one not yet made, and the records
    /// of <paramref name="files"/>). Each allocation's capacity is
    /// what its files may fill, its <see cref="DiscAllocation.ReservedBytes"/> the
    /// room kept. Room for more than half a disc is not kept: the burn leaves out
    /// what does not fit.
    /// </summary>
    private IReadOnlyList<DiscAllocation> PackKeepingRoom(
        IReadOnlyList<ScannedFile> files, long firstCapacity, long freshCapacity, BackupJob job, int? backupSetId)
    {
        var (everyDisc, lastDisc) = RoomKept(job, backupSetId, files, freshCapacity);

        // An open disc's first slot is appended to, without the identity and the
        // software (they go on fresh discs only): no room is kept for them there.
        bool openFirst = firstCapacity < freshCapacity;
        IReadOnlyList<long> Capacities(long reserve) => openFirst && firstCapacity > reserve - everyDisc
            ? [firstCapacity - (reserve - everyDisc), freshCapacity - reserve]
            : [freshCapacity - reserve];
        // Each disc packed, with whether it is that slot: packed at the first of
        // two capacities.
        List<(DiscAllocation Disc, bool OnOpen)> PackAt(IReadOnlyList<ScannedFile> some, IReadOnlyList<long> capacities) =>
            _packer.Pack(some, capacities).Select(a => (a, capacities.Count == 2 && a.CapacityIndex == 0)).ToList();
        var packed = PackAt(files, Capacities(everyDisc));

        // The last disc keeps the catalog's room out of what its files may fill:
        // taken from its free space when that has it, else by packing its files
        // again with the room kept, on it and what no longer fits on a disc after.
        // Not when one of them fits a disc whole only without the catalog: it
        // stays whole, and the burn leaves the catalog out.
        long keptOnLast = 0;
        if (lastDisc > 0 && packed.Count > 0)
        {
            var (last, lastOnOpen) = packed[^1];
            if (last.FreeBytes >= lastDisc)
            {
                packed[^1] = (new DiscAllocation
                {
                    Files = last.Files,
                    TotalBytes = last.TotalBytes,
                    FreeBytes = last.FreeBytes - lastDisc,
                    CapacityIndex = last.CapacityIndex,
                }, lastOnOpen);
                keptOnLast = lastDisc;
            }
            else if (!last.Files.Any(f => f.SizeBytes > freshCapacity - everyDisc - lastDisc
                                          && f.SizeBytes <= freshCapacity - everyDisc))
            {
                packed.RemoveAt(packed.Count - 1);
                packed.AddRange(packed.Count == 0
                    ? PackAt(last.Files, Capacities(everyDisc + lastDisc))
                    : PackAt(last.Files, [freshCapacity - everyDisc - lastDisc]));
                keptOnLast = lastDisc;
            }
        }
        return packed.Select((p, i) => new DiscAllocation
        {
            DiscSequence = i + 1,
            Files = p.Disc.Files,
            TotalBytes = p.Disc.TotalBytes,
            FreeBytes = p.Disc.FreeBytes,
            CapacityIndex = p.Disc.CapacityIndex,
            ReservedBytes = (p.OnOpen ? 0 : everyDisc) + (i == packed.Count - 1 ? keptOnLast : 0),
        }).ToList();
    }

    /// <summary>
    /// The room a fresh disc of <paramref name="freshCapacity"/> keeps for what
    /// <paramref name="job"/> burns beside the files: on every one (its identity,
    /// a sector; the software and the restore script, when wanted), and on the
    /// last more (the catalog, estimated for the set <paramref name="backupSetId"/>
    /// and the records of <paramref name="recorded"/>, the files the run burns).
    /// Room for more than half a disc is not kept: the burn leaves out what does
    /// not fit.
    /// </summary>
    private (long EveryDisc, long LastDisc) RoomKept(
        BackupJob job, int? backupSetId, IEnumerable<ScannedFile> recorded, long freshCapacity) =>
        RoomOn(freshCapacity, RoomWanted(job, backupSetId, recorded));

    /// <summary>
    /// The room <see cref="RoomKept"/> would keep on a disc big enough for it all:
    /// on every disc, and on the last.
    /// </summary>
    private (long EveryDisc, long LastDisc) RoomWanted(
        BackupJob job, int? backupSetId, IEnumerable<ScannedFile> recorded)
    {
        long everyDisc = IdentityRoom
            + (job.IncludeSoftwareOnDisc ? DirectoryBytes(AppDomain.CurrentDomain.BaseDirectory) : 0)
            + (job.IncludeRestoreScriptOnDisc ? RestoreScript.Value.Length : 0);
        long lastDisc = job.IncludeCatalogOnDisc ? CatalogBytesEstimate(backupSetId, recorded) : 0;
        return (everyDisc, lastDisc);
    }

    /// <summary>
    /// Of the room <paramref name="wanted"/> (<see cref="RoomWanted"/>), what a
    /// disc holding <paramref name="capacity"/> keeps: none of either part that
    /// would take more than half of it, so the files keep at least half.
    /// </summary>
    private static (long EveryDisc, long LastDisc) RoomOn(long capacity, (long EveryDisc, long LastDisc) wanted)
    {
        var (everyDisc, lastDisc) = wanted;
        if (everyDisc * 2 > capacity)
            everyDisc = 0;
        if ((everyDisc + lastDisc) * 2 > capacity)
            lastDisc = 0;
        return (everyDisc, lastDisc);
    }

    /// <summary>
    /// A disc the run opens past its allocations, which holds a fresh disc's
    /// capacity (<paramref name="fresh"/>) within the real capacity an earlier
    /// disc turned out to have (<paramref name="cap"/>, if one fell short): the
    /// room of <paramref name="wanted"/> it keeps in case it is the last
    /// (<see cref="RoomOn"/>), and what it holds for files, the rest. One
    /// reckoning, so the two add up to what the disc holds.
    /// </summary>
    private static (long Capacity, long Reserve) ExtraDisc(long fresh, long? cap, (long EveryDisc, long LastDisc) wanted)
    {
        long holds = Math.Min(fresh, cap ?? long.MaxValue);
        var (everyDisc, lastDisc) = RoomOn(holds, wanted);
        return (Math.Max(1, holds - everyDisc - lastDisc), everyDisc + lastDisc);
    }

    /// <summary>
    /// A generous estimate of the catalog's size on a run's last disc: the set's
    /// history now (none for a new set), an eighth more, 256 KB, and the record
    /// of each of the files <paramref name="recorded"/> the run burns.
    /// </summary>
    private long CatalogBytesEstimate(int? backupSetId, IEnumerable<ScannedFile> recorded)
    {
        long history = backupSetId is int id ? _catalog.GetSetHistorySizeBytes(id) : 0;
        return history + history / 8 + recorded.Sum(f => RecordBytesEstimate(f.FullPath)) + 256 * 1024;
    }

    /// <summary>
    /// A generous estimate of what the record of the file at
    /// <paramref name="sourcePath"/> adds to a catalog. Its source path is kept in
    /// the row and in four indexes (their interior pages too), its disc path,
    /// about as long, in the row, and its hash in the row and an index, beside
    /// fixed fields and keys: measured, about 7.5 bytes a byte of path and 115
    /// more; 9 and 400 are kept. A path longer than an index keeps on its page
    /// (SQLite keeps about 1,000 bytes of a key there, at the 4 KB page) takes an
    /// overflow page in each of the four.
    /// </summary>
    private static long RecordBytesEstimate(string sourcePath)
    {
        long path = Encoding.UTF8.GetByteCount(sourcePath);
        return 9 * path + 400 + (path > 900 ? 4 * 4096 : 0);
    }

    /// <summary>The bytes of the files under <paramref name="directory"/>.</summary>
    private static long DirectoryBytes(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    /// <summary>
    /// The version a copy re-burned from <paramref name="original"/>'s source is
    /// recorded as: the original's, if the copy is still that version (its hash);
    /// the latest's (<paramref name="latest"/>, the path's latest active record),
    /// if it is that; otherwise a version of its own, after the latest. Recorded
    /// under the original's number whatever it held, a changed file's copy would
    /// stand for content it isn't.
    /// </summary>
    private static int ReburnedVersion(FileRecord original, string copyHash, FileVersionInfo? latest)
    {
        if (string.Equals(copyHash, original.Hash, StringComparison.OrdinalIgnoreCase))
            return original.Version;
        if (latest is { } l && string.Equals(copyHash, l.Hash, StringComparison.OrdinalIgnoreCase))
            return l.MaxVersion;
        return Math.Max(latest?.MaxVersion ?? 0, original.Version) + 1;
    }

    // -------------------------------------------------------------------
    // ReplaceDiscAsync
    // -------------------------------------------------------------------

    public async Task ReplaceDiscAsync(
        int badDiscId,
        string recorderId,
        IProgress<BackupProgress>? progress = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default)
    {
        // 1. Mark the disc as bad.
        await _catalog.MarkDiscAsBadAsync(badDiscId, ct);

        // 2. Get the bad disc and its files.
        var badDisc = await _catalog.GetDiscAsync(badDiscId, ct)
            ?? throw new InvalidOperationException($"Disc {badDiscId} not found.");

        var filesToReplace = await _catalog.GetFilesForReplacementAsync(badDiscId, ct);
        if (filesToReplace.Count == 0)
            return;

        // 3. Stage from live sources + burn a fresh disc (shared with the
        //    per-file repair path below).
        string physicalDiscId = DiscIdentity.NewDisc();
        var staged = await StageFilesForReburnAsync(
            filesToReplace, badDisc.BackupSetId, recorderId, badDisc.FilesystemType, $"{badDisc.Label}-Replacement",
            physicalDiscId, progress, requestBlankDisc, ct);
        if (staged is null)
            return;

        // 4. Record the new disc + file records: each the version it holds (see
        //    ReburnedVersion), the one the bad disc held while its source still does.
        var versions = await _catalog.GetLatestVersionInfoAsync(badDisc.BackupSetId, ct);
        using var tx = await _catalog.BeginTransactionAsync(badDisc.BackupSetId, ct);

        var newDisc = await _catalog.CreateDiscAsync(new DiscRecord
        {
            BackupSetId = badDisc.BackupSetId,
            Label = $"{badDisc.Label}-Replacement",
            PhysicalDiscId = physicalDiscId,
            SequenceNumber = badDisc.SequenceNumber,
            MediaType = (await _burner.GetMediaInfoAsync(recorderId, ct)).MediaType,
            FilesystemType = badDisc.FilesystemType,
            Capacity = badDisc.Capacity,
            BytesUsed = staged.Sum(s => s.StagedSize),
            IsMultisession = false,
            Status = BurnSessionStatus.Completed,
            CreatedUtc = DateTime.UtcNow,
            LastWrittenUtc = DateTime.UtcNow,
        }, ct);

        // Each record describes the copy staged and burned, not the original's:
        // the file may have changed since it was first backed up.
        foreach (var (original, stagedPath, stagedSize, hash, sourceMtime) in staged)
        {
            int version = ReburnedVersion(
                original, hash, versions.TryGetValue(original.SourcePath, out var v) ? v : null);
            await _catalog.CreateFileRecordAsync(new FileRecord
            {
                DiscId = newDisc.Id,
                SourcePath = original.SourcePath,
                DiscPath = stagedPath,
                SizeBytes = stagedSize,
                Hash = hash,
                Version = version,
                SourceLastWriteUtc = sourceMtime,
                // A copy of the version the original was keeps its backup's time.
                BackedUpUtc = version == original.Version ? original.BackedUpUtc : DateTime.UtcNow,
            }, ct);
        }

        tx.Complete();
        tx.Dispose();
    }

    // -------------------------------------------------------------------
    // ReplaceDiscFilesAsync (repair only the files that failed a disc test)
    // -------------------------------------------------------------------

    public async Task<int> ReplaceDiscFilesAsync(
        int discId,
        IReadOnlyCollection<long> fileRecordIds,
        string recorderId,
        IProgress<BackupProgress>? progress = null,
        BlankDiscRequest? requestBlankDisc = null,
        CancellationToken ct = default)
    {
        if (fileRecordIds.Count == 0)
            return 0;

        var disc = await _catalog.GetDiscAsync(discId, ct)
            ?? throw new InvalidOperationException($"Disc {discId} not found.");

        var idSet = fileRecordIds.ToHashSet();
        var filesToReplace = (await _catalog.GetFilesOnDiscAsync(discId, ct))
            .Where(f => idSet.Contains(f.Id) && !f.IsDeleted)
            .ToList();
        if (filesToReplace.Count == 0)
            return 0;

        // Stage from live sources + burn a fresh supplementary disc.
        string physicalDiscId = DiscIdentity.NewDisc();
        var staged = await StageFilesForReburnAsync(
            filesToReplace, disc.BackupSetId, recorderId, disc.FilesystemType, $"{disc.Label}-Repair",
            physicalDiscId, progress, requestBlankDisc, ct);
        if (staged is null)
            return 0;
        var versions = await _catalog.GetLatestVersionInfoAsync(disc.BackupSetId, ct);

        // The repaired files go onto a new disc appended after the last one in
        // the set; the old disc keeps its still-good files.
        var discs = await _catalog.GetDiscsForBackupSetAsync(disc.BackupSetId, ct);
        int nextSeq = (discs.Count == 0 ? 0 : discs.Max(d => d.SequenceNumber)) + 1;

        using var tx = await _catalog.BeginTransactionAsync(disc.BackupSetId, ct);

        var newDisc = await _catalog.CreateDiscAsync(new DiscRecord
        {
            BackupSetId = disc.BackupSetId,
            Label = $"{disc.Label}-Repair",
            PhysicalDiscId = physicalDiscId,
            SequenceNumber = nextSeq,
            MediaType = (await _burner.GetMediaInfoAsync(recorderId, ct)).MediaType,
            FilesystemType = disc.FilesystemType,
            Capacity = disc.Capacity,
            BytesUsed = staged.Sum(s => s.StagedSize),
            IsMultisession = false,
            Status = BurnSessionStatus.Completed,
            CreatedUtc = DateTime.UtcNow,
            LastWrittenUtc = DateTime.UtcNow,
        }, ct);

        // Each record describes the copy staged and burned (see ReplaceDiscAsync).
        foreach (var (original, stagedPath, stagedSize, hash, sourceMtime) in staged)
        {
            int version = ReburnedVersion(
                original, hash, versions.TryGetValue(original.SourcePath, out var v) ? v : null);
            await _catalog.CreateFileRecordAsync(new FileRecord
            {
                DiscId = newDisc.Id,
                SourcePath = original.SourcePath,
                DiscPath = stagedPath,
                SizeBytes = stagedSize,
                Hash = hash,
                Version = version,
                SourceLastWriteUtc = sourceMtime,
                BackedUpUtc = version == original.Version ? original.BackedUpUtc : DateTime.UtcNow,
            }, ct);

            // Supersede the failed original so restore resolves to the fresh copy
            // on the repair disc rather than the corrupt/missing one.
            original.IsDeleted = true;
            await _catalog.UpdateFileRecordAsync(original, ct);
        }

        tx.Complete();
        tx.Dispose();
        return staged.Count;
    }

    /// <summary>
    /// Stage each of <paramref name="files"/> from its live <see cref="FileRecord.SourcePath"/>
    /// into a temp folder and burn them to a fresh single-session disc via
    /// <paramref name="recorderId"/> (with post-burn verification), the disc to be
    /// labelled <paramref name="label"/> (named when a blank one is asked for) and
    /// identified as <paramref name="physicalDiscId"/>, written on it. Files
    /// whose source no longer exists on disk are skipped. Returns the staged
    /// (original record, disc-relative path, and the staged copy's size, hash and
    /// source last-write time) tuples, or <c>null</c> if nothing could be staged.
    /// The staging folder is always cleaned up: the records are written from these.
    /// </summary>
    private async Task<List<(FileRecord Original, string StagedPath, long StagedSize, string Hash, DateTime SourceLastWriteUtc)>?>
        StageFilesForReburnAsync(
            IReadOnlyList<FileRecord> files,
            int backupSetId,
            string recorderId,
            FilesystemType filesystemType,
            string label,
            string physicalDiscId,
            IProgress<BackupProgress>? progress,
            BlankDiscRequest? requestBlankDisc,
            CancellationToken ct)
    {
        string stagingDir = Path.Combine(
            Path.GetTempPath(), "LithicBackup", $"reburn-{backupSetId}-{Guid.NewGuid():N}");
        ForceDeleteDirectory(stagingDir);
        Directory.CreateDirectory(stagingDir);
        // The disc's identity, burned with it (the staging folder is burned whole).
        File.WriteAllText(Path.Combine(stagingDir, DiscIdentity.FileNameFor(filesystemType)),
            DiscIdentity.Text(await _catalog.GetSetDiscIdentityAsync(backupSetId, ct), physicalDiscId));

        try
        {
            var staged = new List<(FileRecord Original, string StagedPath, long StagedSize, string Hash, DateTime SourceLastWriteUtc)>();
            int idx = 0;
            foreach (var fileRecord in files)
            {
                ct.ThrowIfCancellationRequested();
                idx++;

                if (!File.Exists(fileRecord.SourcePath))
                    continue; // Source file no longer available.

                string relativePath = GetRelativeStagingPath(fileRecord.SourcePath);
                string destPath = Path.Combine(stagingDir, relativePath);
                string? destDir = Path.GetDirectoryName(destPath);
                if (destDir is not null)
                    Directory.CreateDirectory(destDir);

                SourceCopy copy;
                try
                {
                    copy = await CopySourceAsync(fileRecord.SourcePath, destPath, ct);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue; // Gone since the check above.
                }
                staged.Add((fileRecord, relativePath, copy.Size, copy.Hash, copy.LastWriteUtc));

                progress?.Report(new BackupProgress
                {
                    CurrentDisc = 1,
                    TotalDiscs = 1,
                    CurrentFile = $"Staging: {fileRecord.SourcePath}",
                    StatusMessage = "Staging files for re-burn...",
                    OverallPercentage = files.Count > 0 ? (double)idx / files.Count * 50 : 0,
                });
            }

            if (staged.Count == 0)
                return null;

            var burnOptions = new BurnOptions
            {
                FilesystemType = filesystemType,
                Multisession = false,
                VerifyAfterBurn = true,
                VolumeName = DiscVolumeName.For(label),
            };

            var burnProgress = progress is not null
                ? new Progress<BurnProgress>(bp => progress.Report(new BackupProgress
                {
                    CurrentDisc = 1,
                    TotalDiscs = 1,
                    CurrentFile = bp.CurrentFile,
                    BytesWrittenTotal = bp.BytesWritten,
                    BytesTotalAll = bp.TotalBytes,
                    OverallPercentage = 50 + bp.Percentage / 2,
                    DiscBurnProgress = bp,
                }))
                : null;

            // The disc in the drive is the one just tested, most likely: the
            // re-burn needs a blank one.
            await EnsureBlankDiscAsync(recorderId, label, 1, 1, staged.Sum(st => st.StagedSize), requestBlankDisc, ct);

            // Re-burn always copies files to temp staging, so every burn item
            // reads from the staging directory.
            var reburnItems = Directory
                .GetFiles(stagingDir, "*", SearchOption.AllDirectories)
                .Select(f => new BurnItem(Path.GetRelativePath(stagingDir, f), f))
                .ToList();
            // A replacement disc is closed and must be read back to stand in for
            // the bad one: a read-back unfinished fails it, a cancelled one as the
            // cancel it is.
            try
            {
                await _burner.BurnAsync(recorderId, reburnItems, burnOptions, burnProgress, ct);
            }
            catch (ReadBackIncompleteException readBack) when (readBack.Cancelled)
            {
                throw new OperationCanceledException(readBack.Message, readBack, ct);
            }

            return staged;
        }
        finally
        {
            try { ForceDeleteDirectory(stagingDir); } catch { }
        }
    }

    // -------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------

    /// <summary>
    /// Recursively delete a directory, clearing the read-only attribute on every
    /// file first. A plain <see cref="Directory.Delete(string,bool)"/> throws
    /// <see cref="UnauthorizedAccessException"/> on a read-only file, which both
    /// leaks the staging temp folder forever (post-burn cleanup is best-effort)
    /// and, worse, aborts the next disc burn when the unguarded pre-clean hits a
    /// leftover one. <see cref="File.Copy(string,string,bool)"/>, which stages
    /// Lithic's own software, keeps a source's read-only flag.
    /// </summary>
    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                var fi = new FileInfo(file);
                if (fi.IsReadOnly)
                    fi.IsReadOnly = false;
            }
            catch { /* best effort — a stuck attribute must not block cleanup */ }
        }

        Directory.Delete(path, true);
    }

    /// <summary>
    /// Try to pull a file from the pending queue that fits in the remaining space.
    /// </summary>
    private static void TryFillGapFromPending(
        List<ScannedFile> filesToProcess,
        Queue<ScannedFile> pendingQueue,
        long remainingBytes)
    {
        int count = pendingQueue.Count;
        for (int i = 0; i < count; i++)
        {
            var candidate = pendingQueue.Dequeue();
            if (candidate.SizeBytes <= remainingBytes)
            {
                filesToProcess.Add(candidate);
                return;
            }
            pendingQueue.Enqueue(candidate);
        }
    }

    /// <summary>
    /// The path a source file is staged at, under the staging folder, and burned
    /// at on the disc: its directory structure under its drive letter
    /// (<c>C:\Users\foo\file.txt</c> → <c>C\Users\foo\file.txt</c>), or for a
    /// network path under <c>_</c>, its server and share
    /// (<c>\\server\share\dir\file.txt</c> → <c>_\server\share\dir\file.txt</c>),
    /// so that no two sources meet. Always relative: what follows a network
    /// path's root begins with a separator, and combined with it, would stand for
    /// the drive's root, outside the staging folder.
    /// </summary>
    private static string GetRelativeStagingPath(string fullPath)
    {
        var (under, below) = SourcePaths.Split(fullPath);
        return Path.Combine(under, below);
    }

    /// <summary>
    /// Take <paramref name="stale"/>, removed from a disc's staged files, off
    /// the disc: release its burn-in-place lock, if any, and delete its staged
    /// copy (none for a file burned in place).
    /// </summary>
    private static void Unstage(StagedFileInfo stale, List<FileStream> heldLocks, string stagingDir)
    {
        if (stale.HeldLock is not null)
        {
            heldLocks.Remove(stale.HeldLock);
            try { stale.HeldLock.Dispose(); } catch { /* best effort */ }
        }
        string stalePath = Path.Combine(stagingDir, stale.StagedPath);
        try { if (File.Exists(stalePath)) File.Delete(stalePath); }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Wait until the drive <paramref name="recorderId"/> holds a blank disc with
    /// room for <paramref name="bytesNeeded"/>, for the disc to be labelled
    /// <paramref name="label"/>, disc <paramref name="discOfRun"/> of about
    /// <paramref name="discsInRun"/>, asking the user for one
    /// (<paramref name="requestBlankDisc"/>) while it does not. Throws
    /// <see cref="OperationCanceledException"/> when the user cancels, and
    /// <see cref="InvalidOperationException"/> when there is no one to ask.
    /// </summary>
    private async Task EnsureBlankDiscAsync(
        string recorderId, string label, int discOfRun, int discsInRun, long bytesNeeded,
        BlankDiscRequest? requestBlankDisc, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string reason;
            try
            {
                var media = await _burner.GetMediaInfoAsync(recorderId, ct);
                if (media.MediaType == MediaType.Unknown)
                    reason = "There is no disc in the drive, or it cannot be read.";
                else if (!media.IsBlank)
                    reason = "The disc in the drive is not blank.";
                else if (media.TotalCapacityBytes > 0 && media.TotalCapacityBytes < bytesNeeded)
                    reason = $"The blank disc in the drive holds {media.TotalCapacityBytes:N0} bytes; "
                        + $"this disc needs {bytesNeeded:N0}.";
                else
                    return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reason = $"No disc can be read in the drive ({ex.Message}).";
            }
            if (requestBlankDisc is null)
                throw new InvalidOperationException($"{label} needs a blank disc in the drive. {reason}");
            if (!await requestBlankDisc(label, discOfRun, discsInRun, reason, ct))
                throw new OperationCanceledException("Cancelled while waiting for a blank disc.");
        }
    }

    /// <summary>
    /// Produce the on-disc path for a given file version. Version 1 keeps the
    /// natural relative path; later versions insert a <c>.v{N}</c> tag before the
    /// extension (e.g. <c>Users\foo\file.txt</c> → <c>Users\foo\file.v2.txt</c>).
    /// This guarantees every version of a file occupies a distinct disc path, so
    /// re-burning a changed file onto the same physical (multisession) disc neither
    /// collides with the prior version (IMAPI's AddFile rejects duplicate paths)
    /// nor shadows it at restore time.
    /// </summary>
    private static string VersionedDiscPath(string relativePath, int version)
    {
        if (version <= 1) return relativePath;
        string dir = Path.GetDirectoryName(relativePath) ?? "";
        string name = Path.GetFileNameWithoutExtension(relativePath);
        string ext = Path.GetExtension(relativePath);
        string versioned = $"{name}.v{version}{ext}";
        return string.IsNullOrEmpty(dir) ? versioned : Path.Combine(dir, versioned);
    }

    /// <summary>
    /// Stage the running application's folder for a fresh disc: as it is, under
    /// LithicBackup-Software, or, for a file system that takes 8.3 names only
    /// (<paramref name="zipped"/>), as one zip, LBAPP.ZIP, whose names inside it
    /// keep. Returns what it staged, as burn items.
    /// </summary>
    private static List<BurnItem> StageSoftware(string stagingDir, bool zipped)
    {
        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        if (zipped)
        {
            string zip = Path.Combine(stagingDir, "LBAPP.ZIP");
            if (File.Exists(zip))
                File.Delete(zip);
            ZipFile.CreateFromDirectory(appDir, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
            return [new BurnItem("LBAPP.ZIP", zip)];
        }

        string destDir = Path.Combine(stagingDir, "LithicBackup-Software");
        var items = new List<BurnItem>();
        foreach (var file in Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories))
        {
            string destPath = Path.Combine(destDir, Path.GetRelativePath(appDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(file, destPath, overwrite: true);
            items.Add(new BurnItem(Path.GetRelativePath(stagingDir, destPath), destPath));
        }
        return items;
    }

    /// <summary>
    /// Copy the source file at <paramref name="sourcePath"/> to
    /// <paramref name="destPath"/> for a disc, hashing what is copied. Read as
    /// <see cref="SourceFileSharing.Unchanging"/>, so the file can't change
    /// meanwhile; a read let go to its program is started again
    /// (<see cref="SourceFile.ReadAsync"/>). A copy that fails is deleted, since
    /// some callers burn a staging folder whole.
    /// </summary>
    private static async Task<SourceCopy> CopySourceAsync(
        string sourcePath, string destPath, CancellationToken ct) =>
        (await TryCopySourceAsync(sourcePath, destPath, ct, accept: _ => true)).Copy!.Value;

    /// <summary>
    /// <see cref="CopySourceAsync"/>, unless <paramref name="accept"/>, given the
    /// file as it is held, refuses it before anything is copied. Returns the copy,
    /// null when refused, and the file as it was held. A copy refused or failed
    /// is deleted if an attempt wrote it (one let go may have), never otherwise:
    /// the path may be another file's.
    /// </summary>
    private static async Task<(SourceCopy? Copy, HeldFile Held)> TryCopySourceAsync(
        string sourcePath, string destPath, CancellationToken ct, Func<HeldFile, bool> accept)
    {
        bool wrote = false;
        try
        {
            var result = await SourceFile.ReadAsync(sourcePath, SourceFileSharing.Unchanging, async src =>
            {
                // Its time from the handle: of the file being read, whatever is at its path.
                var held = new HeldFile(src.Length, SourceFile.LastWriteTimeUtc(src));
                if (!accept(held))
                    return ((SourceCopy?)null, held);
                wrote = true;
                await using var dst = new FileStream(
                    destPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true);
                var (hash, copied) = await HashingCopy.CopyAsync(src, dst, ct);
                return (new SourceCopy(hash, copied, held.LastWriteUtc), held);
            }, ct);
            if (result.Item1 is null && wrote)
                OwnFiles.TryDelete(destPath);
            return result;
        }
        catch
        {
            if (wrote)
                OwnFiles.TryDelete(destPath);
            throw;
        }
    }

    /// <summary>
    /// A source file copied for a disc (<see cref="CopySourceAsync"/>): the
    /// lowercase-hex SHA-256 and size of the copy, and the source's last-write
    /// time as it was held.
    /// </summary>
    private readonly record struct SourceCopy(string Hash, long Size, DateTime LastWriteUtc);

    /// <summary>A source file's size and last-write time as a read held it.</summary>
    private readonly record struct HeldFile(long Size, DateTime LastWriteUtc);

    private static BackupResult Fail(string message) => new()
    {
        Success = false,
        FailedFiles = [new FailedFile { Path = "", Error = message }],
    };

    /// <summary>
    /// Intermediate record of a staged item, tracking zip/split status. A split
    /// file is staged one chunk at a time: each <see cref="StagedFileInfo"/> with
    /// a non-null <see cref="Split"/> represents a single chunk on the current
    /// disc, and <see cref="Chunk"/> carries that chunk's metadata. All chunks of
    /// the same file share one <see cref="SplitContext"/> so a single
    /// <see cref="FileRecord"/> is created (on the first disc that holds a chunk)
    /// and every chunk — even those burned to later discs — points back to it.
    /// </summary>
    private class StagedFileInfo
    {
        public required ScannedFile Source { get; init; }
        public required string StagedPath { get; init; }
        public required bool IsZipped { get; init; }
        public required bool IsSplit { get; init; }
        public SplitContext? Split { get; init; }
        public FileChunk? Chunk { get; init; }
        public long StagedSizeBytes { get; init; }

        /// <summary>
        /// The lowercase-hex SHA-256 and the size of the file's content as it was
        /// staged: copied, zipped, or (in place) hashed through its lock. Null and
        /// 0 for a chunk of a split, whose file's are in <see cref="Split"/>.
        /// </summary>
        public string? Hash { get; init; }
        public long ContentSize { get; init; }

        /// <summary>
        /// The version number of this file within the backup set (1 for the first
        /// copy, incrementing each time a changed file is re-staged). Versions &gt; 1
        /// are given a distinct on-disc path by <see cref="VersionedDiscPath"/> so
        /// that re-burning a changed file to the same physical disc does not collide
        /// with the prior version's path (IMAPI AddFile rejects duplicate paths) and
        /// so restore does not shadow one version with another.
        /// </summary>
        public int Version { get; init; } = 1;

        /// <summary>
        /// For a plain file staged in-place (burn-in-place mode): the read lock
        /// held on the original source for the duration of the burn. Null when the
        /// file was copied to temp staging instead. When non-null, the burn item
        /// reads from <see cref="Source"/>'s original path rather than a temp copy.
        /// </summary>
        public FileStream? HeldLock { get; init; }
    }

    /// <summary>
    /// Shared state for a file being split across one or more discs. Created when
    /// a file first needs splitting; carries the full-file hash (computed once from
    /// a spill snapshot) and, once the first chunk is recorded, the id of the
    /// owning <see cref="FileRecord"/> so later discs attach their chunks to it.
    /// </summary>
    private sealed class SplitContext
    {
        public required ScannedFile Source { get; init; }
        public required string Hash { get; init; }
        /// <summary>
        /// Actual byte length of the spill snapshot the chunks are carved from
        /// (captured under a read lock when the split began), so the owning
        /// <see cref="FileRecord"/>'s size matches the sum of its chunk lengths
        /// even if the live source grew between planning and the split.
        /// </summary>
        public required long Size { get; init; }

        /// <summary>The owning record once created: hidden until its last chunk is recorded.</summary>
        public FileRecord? Record { get; set; }
    }

    /// <summary>
    /// Progress of a split still being written out disc by disc. Bytes are read
    /// from <see cref="SpillPath"/> (an immutable snapshot of the source taken when
    /// the split began) so every chunk is consistent even if the live source
    /// changes between discs.
    /// </summary>
    private sealed class SplitCarry
    {
        public required SplitContext Ctx { get; init; }
        public required string SpillPath { get; init; }
        public long Offset { get; set; }
        public long Remaining { get; set; }
        public int Sequence { get; set; }
    }

    /// <summary>
    /// Snapshot a file that needs splitting into a private spill directory and
    /// return a fresh <see cref="SplitCarry"/> positioned at its start. The
    /// snapshot (rather than the live file) is the source for every chunk, so a
    /// file that spans discs stays internally consistent even if the original
    /// changes between discs.
    /// </summary>
    private async Task<SplitCarry> BeginSplitAsync(
        ScannedFile file, List<string> spillDirs, CancellationToken ct)
    {
        string spillDir = Path.Combine(
            Path.GetTempPath(), "LithicBackup", $"spill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(spillDir);
        spillDirs.Add(spillDir);

        string spillPath = Path.Combine(spillDir, "data");
        var (hash, size, _) = await CopySourceAsync(file.FullPath, spillPath, ct);

        return new SplitCarry
        {
            Ctx = new SplitContext { Source = file, Hash = hash, Size = size },
            SpillPath = spillPath,
            Offset = 0,
            Remaining = size,
            Sequence = 0,
        };
    }

    /// <summary>
    /// Write as many of a split file's remaining chunks into the current disc's
    /// staging directory as will fit, appending a <see cref="StagedFileInfo"/> per
    /// chunk. Returns the still-unfinished carry (to continue on the next disc) or
    /// <c>null</c> once the whole file has been written. Each chunk fills the disc's
    /// remaining space, so the first chunk on a fresh disc takes a full disc's worth.
    /// </summary>
    private async Task<SplitCarry?> PlaceSplitChunksAsync(
        SplitCarry? carry,
        List<StagedFileInfo> stagedFiles,
        string stagingDir,
        long discCapacity,
        CancellationToken ct)
    {
        if (carry is null)
            return null;

        long used = stagedFiles.Sum(sf => sf.StagedSizeBytes);

        while (carry.Remaining > 0)
        {
            long space = discCapacity - used;
            if (space <= 0)
                return carry; // Disc full — finish this split on the next disc.

            long len = Math.Min(space, carry.Remaining);
            string chunkName = $"{carry.Ctx.Hash[..8]}.{carry.Sequence:D4}.discburn-split";
            string chunkPath = Path.Combine(stagingDir, chunkName);

            await WriteChunkAsync(carry.SpillPath, carry.Offset, len, chunkPath, ct);

            var chunk = new FileChunk
            {
                Sequence = carry.Sequence,
                Offset = carry.Offset,
                Length = len,
                DiscFilename = chunkName,
            };

            stagedFiles.Add(new StagedFileInfo
            {
                Source = carry.Ctx.Source,
                StagedPath = chunkName,
                IsZipped = false,
                IsSplit = true,
                Split = carry.Ctx,
                Chunk = chunk,
                StagedSizeBytes = len,
            });

            carry.Offset += len;
            carry.Remaining -= len;
            carry.Sequence++;
            used += len;
        }

        return null; // Fully written.
    }

    /// <summary>
    /// Copy <paramref name="length"/> bytes starting at <paramref name="offset"/>
    /// from <paramref name="sourcePath"/> into a new file at <paramref name="destPath"/>.
    /// Used to carve one disc-sized chunk out of a spill snapshot.
    /// </summary>
    private static async Task WriteChunkAsync(
        string sourcePath, long offset, long length, string destPath, CancellationToken ct)
    {
        await using var src = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        src.Seek(offset, SeekOrigin.Begin);

        await using var dst = new FileStream(
            destPath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 81920, useAsync: true);

        var buffer = new byte[81920];
        long remaining = length;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await src.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0)
                break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }
}
