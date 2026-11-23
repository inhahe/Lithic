using System.IO.Compression;
using System.Text.Json;
using LithicBackup.Core;
using LithicBackup.Core.Exceptions;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// Implementation of <see cref="IRestoreService"/> that reads files from
/// backup discs (plain, zipped, or split) and writes them to a destination.
/// </summary>
public class RestoreService : IRestoreService
{
    private readonly ICatalogRepository _catalog;
    private readonly IDestinationResolver? _destinationResolver;

    /// <param name="destinationResolver">
    /// Follows a set's destination to the drive letter it has now, by its volume
    /// identity, as a backup does; without one, the stored path is used as it is.
    /// </param>
    public RestoreService(ICatalogRepository catalog, IDestinationResolver? destinationResolver = null)
    {
        _catalog = catalog;
        _destinationResolver = destinationResolver;
    }

    /// <summary>
    /// List all non-deleted files in a backup set with their disc locations.
    /// </summary>
    public async Task<IReadOnlyList<RestorableFile>> GetRestorableFilesAsync(
        int backupSetId, CancellationToken ct = default, IProgress<int>? rowProgress = null)
    {
        var discs = await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct);
        var discLookup = discs.ToDictionary(d => d.Id);
        var results = new List<RestorableFile>();

        foreach (var disc in discs)
        {
            ct.ThrowIfCancellationRequested();

            var files = await _catalog.GetFilesOnDiscAsync(disc.Id, ct);
            foreach (var file in files)
            {
                if (file.IsDeleted)
                    continue;

                var chunks = file.IsSplit
                    ? await _catalog.GetChunksForFileAsync(disc.Id, file.Id, ct)
                    : [];

                results.Add(new RestorableFile
                {
                    Record = file,
                    Disc = disc,
                    Chunks = chunks,
                });

                // Reporting every few thousand rows keeps a large-set load (which
                // can read hundreds of thousands of records over many seconds)
                // from looking like a hang, without per-row callback overhead.
                if (rowProgress is not null && results.Count % 5000 == 0)
                    rowProgress.Report(results.Count);
            }
        }

        rowProgress?.Report(results.Count);
        return results;
    }

    /// <summary>
    /// Materialise a lazy restore-tree selection into concrete
    /// <see cref="RestorableFile"/>s, reading only the selected subset of the
    /// catalog. See <see cref="IRestoreService.MaterializeSelectionAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<RestorableFile>> MaterializeSelectionAsync(
        int backupSetId,
        IReadOnlyCollection<string> selectedDirectoryPrefixes,
        IReadOnlyCollection<string> selectedFilePaths,
        CancellationToken ct = default,
        IProgress<int>? rowProgress = null)
    {
        var discs = await _catalog.GetDiscsForBackupSetAsync(backupSetId, ct);
        var discLookup = discs.ToDictionary(d => d.Id);

        // Collect the latest active record per distinct source path. Selecting a
        // file both individually and via an enclosing directory (or via nested
        // directories) must not restore it twice, so key on the source path.
        var records = new Dictionary<string, FileRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var prefix in selectedDirectoryPrefixes)
        {
            ct.ThrowIfCancellationRequested();
            var under = await _catalog.GetActiveLatestRecordsUnderPrefixAsync(backupSetId, prefix, ct);
            foreach (var rec in under)
                records[rec.SourcePath] = rec;
        }

        foreach (var path in selectedFilePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (records.ContainsKey(path))
                continue;
            var rec = await _catalog.GetActiveLatestRecordByPathAsync(backupSetId, path, ct);
            if (rec is not null)
                records[rec.SourcePath] = rec;
        }

        var results = new List<RestorableFile>(records.Count);
        foreach (var record in records.Values)
        {
            ct.ThrowIfCancellationRequested();

            if (!discLookup.TryGetValue(record.DiscId, out var disc))
                continue; // Orphaned record with no disc — skip rather than crash.

            var chunks = record.IsSplit
                ? await _catalog.GetChunksForFileAsync(record.DiscId, record.Id, ct)
                : [];

            results.Add(new RestorableFile
            {
                Record = record,
                Disc = disc,
                Chunks = chunks,
            });

            if (rowProgress is not null && results.Count % 5000 == 0)
                rowProgress.Report(results.Count);
        }

        rowProgress?.Report(results.Count);
        return results;
    }

    /// <summary>
    /// Restore specific files, routing each to a per-drive destination. See
    /// <see cref="IRestoreService.RestoreAsync"/>.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(
        IReadOnlyList<RestorableFile> files,
        IReadOnlyDictionary<string, string> driveDestinations,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken ct = default,
        DiscInsertRequest? requestDisc = null)
    {
        var errors = new List<string>();
        var targets = new List<Target>(files.Count);
        foreach (var file in files)
        {
            // Route to the destination chosen for this file's source drive,
            // recreating its path below the drive root.
            var (driveKey, relative) = SplitSourcePath(file.Record.SourcePath);
            if (!driveDestinations.TryGetValue(driveKey, out var destRoot) || string.IsNullOrWhiteSpace(destRoot))
            {
                errors.Add($"No destination set for drive '{driveKey}:' — skipping '{file.Record.SourcePath}'.");
                continue;
            }
            targets.Add(new Target(file, Path.Combine(destRoot, relative)));
        }

        var run = new RestoreRun(targets.Count, targets.Sum(t => t.Record.SizeBytes), progress, requestDisc, ct);

        // Round by round: each restores every file left from the copy it has
        // now, disc by disc; one whose copy is not had, or not right, goes on to
        // its next copy, until it is restored or has none left.
        for (var pending = targets; pending.Count > 0;)
        {
            await RestoreWholeFilesAsync(pending.Where(t => !t.Copy.Record.IsSplit).ToList(), run);
            await RestoreSplitFilesAsync(pending.Where(t => t.Copy.Record.IsSplit).ToList(), run);
            var next = new List<Target>();
            foreach (var target in pending)
            {
                if (!target.Done && await NextCopyAsync(target, run))
                    next.Add(target);
            }
            pending = next;
        }

        errors.AddRange(DescribeFailures(targets.Where(t => !t.Done)));
        return new RestoreResult
        {
            Success = errors.Count == 0,
            FilesRestored = run.FilesDone,
            BytesRestored = run.BytesDone,
            Errors = errors,
        };
    }

    /// <summary>
    /// A file to restore: <see cref="Record"/> says what (its path, content,
    /// version and date, which every copy of it restores), <see cref="DestPath"/>
    /// where; <see cref="Copy"/> is the copy of it to try now.
    /// </summary>
    private sealed class Target(RestorableFile file, string destPath)
    {
        public FileRecord Record { get; } = file.Record;
        public string DestPath { get; } = destPath;
        public RestorableFile Copy { get; set; } = file;

        /// <summary>The records of the copies tried.</summary>
        public HashSet<long> Tried { get; } = [file.Record.Id];

        /// <summary>The set's other copies of its content, found once a copy has failed.</summary>
        public List<FileRecord>? Others { get; set; }

        public bool Done { get; set; }

        /// <summary>Its destination failed (full, refused): no other copy would fare better.</summary>
        public bool DestinationFailed { get; set; }

        /// <summary>Why it is not restored, and whether that is its copy's disc not being had.</summary>
        public (string Message, bool DiscNotHad)? Failure { get; private set; }

        /// <summary>A copy failed: a copy found but not right says more than a disc not had, and is kept over it.</summary>
        public void Fail(string message, bool discNotHad)
        {
            if (!discNotHad || Failure is null || Failure.Value.DiscNotHad)
                Failure = (message, discNotHad);
        }
    }

    /// <summary>
    /// A restore's progress, its way of asking for a disc, and what it has
    /// learnt of the discs: those not to be had (skipped, or not to be found),
    /// each with why, which are not looked for or asked for again.
    /// </summary>
    private sealed class RestoreRun(
        int totalFiles, long totalBytes, IProgress<RestoreProgress>? progress,
        DiscInsertRequest? requestDisc, CancellationToken ct)
    {
        public DiscInsertRequest? RequestDisc { get; } = requestDisc;
        public CancellationToken Ct { get; } = ct;
        public int FilesDone { get; private set; }
        public long BytesDone { get; private set; }
        public Dictionary<int, string> NotHad { get; } = [];

        /// <summary>Each set's current destination, looked up once (see FindDiscRootAsync).</summary>
        public Dictionary<int, string?> CurrentDestinations { get; } = [];

        private readonly Dictionary<int, IReadOnlyDictionary<int, DiscRecord>> _discsOfSet = [];

        public async Task<IReadOnlyDictionary<int, DiscRecord>> DiscsOfSetAsync(int setId, ICatalogRepository catalog)
        {
            if (!_discsOfSet.TryGetValue(setId, out var discs))
                _discsOfSet[setId] = discs = (await catalog.GetDiscsForBackupSetAsync(setId, Ct)).ToDictionary(d => d.Id);
            return discs;
        }

        public void Restored(Target target)
        {
            target.Done = true;
            FilesDone++;
            BytesDone += target.Record.SizeBytes;
        }

        public void Report(string currentFile, DiscRecord? needed = null) => progress?.Report(new RestoreProgress
        {
            CurrentFile = currentFile,
            FilesCompleted = FilesDone,
            TotalFiles = totalFiles,
            BytesCompleted = BytesDone,
            TotalBytes = totalBytes,
            Percentage = totalBytes > 0 ? (double)BytesDone / totalBytes * 100 : 0,
            RequiredDiscId = needed?.Id,
            RequiredDiscLabel = needed?.Label,
        });
    }

    /// <summary>
    /// The errors of the files not restored: one line for each disc not had and
    /// the files it kept back, one for each file whose copies were found but not
    /// right.
    /// </summary>
    private static IEnumerable<string> DescribeFailures(IEnumerable<Target> failed)
    {
        foreach (var group in failed.GroupBy(t => t.Failure ?? ("not restored", false)))
        {
            var (message, discNotHad) = group.Key;
            int count = group.Count();
            if (discNotHad)
            {
                yield return $"{message} Skipping {count:N0} file{(count == 1 ? "" : "s")}.";
                continue;
            }
            foreach (var target in group)
                yield return $"Failed to restore '{target.Record.SourcePath}': {message}";
        }
    }

    /// <summary>
    /// The root <paramref name="disc"/>'s files are at, for
    /// <paramref name="files"/> of the restore's files (<paramref name="aFile"/>
    /// the path of one on the disc, or null): a disc mounted that is
    /// it (or a directory set's folder); else, <paramref name="ask"/>ing and with
    /// a way to ask, one the user gives, a disc given that names another disc, or
    /// a folder that cannot be read, asked for again, saying so. Null when it is
    /// not had: with why if it will not be (skipped, or not to be found), the
    /// disc then not looked for or asked for again; without, when not mounted
    /// and not asked for yet.
    /// </summary>
    private async Task<(string? Root, string? Why)> DiscRootAsync(
        DiscRecord disc, int files, string? aFile, RestoreRun run, bool ask)
    {
        if (run.NotHad.TryGetValue(disc.Id, out var why))
            return (null, why);
        var (root, sawAnother) = await FindDiscRootAsync(disc, run.CurrentDestinations, run.Ct);
        if (root is not null)
            return (root, null);
        bool askable = run.RequestDisc is not null
            && disc.MediaType != MediaType.Directory && !LooksLikeDirectoryPath(disc.Label);
        if (askable && !ask)
            return (null, null);
        if (!askable)
        {
            // Directory-mode backups store their data in a folder whose path is
            // the disc label; optical backups use a volume label. Tailor the
            // message so a missing backup folder isn't reported as a missing disc.
            why = sawAnother ? new WrongDiscException(disc.Label).Message
                : LooksLikeDirectoryPath(disc.Label)
                ? $"Backup folder not found: '{disc.Label}'. The backup data may have been moved or deleted."
                : $"Could not find mounted disc '{disc.Label}'.";
            run.NotHad[disc.Id] = why;
            return (null, why);
        }

        string? problem = sawAnother
            ? $"The disc labelled {disc.Label} in the drive is another disc (every set's discs are numbered from Disc-001)."
            : null;
        string? lastWrong = null;
        while (true)
        {
            run.Report($"Please insert disc: {disc.Label}", disc);
            string? given = await run.RequestDisc!(
                new DiscNeeded(disc.Label, disc.PhysicalDiscId, files, aFile, problem), run.Ct);
            if (given is null)
            {
                why = $"Disc '{disc.Label}' was not inserted.";
                break;
            }
            bool readable = Directory.Exists(given);
            if (readable && DiscIdentity.MayBe(disc.PhysicalDiscId, given))
                return (given, null);
            // The same wrong one given again: it is all there is to be had.
            if (string.Equals(given, lastWrong, StringComparison.OrdinalIgnoreCase))
            {
                why = readable ? new WrongDiscException(disc.Label).Message : $"Disc '{disc.Label}' was not inserted.";
                break;
            }
            problem = readable ? $"{given} holds another disc, not {disc.Label}." : $"{given} cannot be read.";
            lastWrong = given;
        }
        run.NotHad[disc.Id] = why;
        return (null, why);
    }

    /// <summary>
    /// Restore each of <paramref name="targets"/>, whole-file copies, from its
    /// copy's disc, disc by disc: the discs to be had without asking first (in
    /// the drives), then those asked for.
    /// </summary>
    private async Task RestoreWholeFilesAsync(List<Target> targets, RestoreRun run)
    {
        var later = new List<IGrouping<int, Target>>();
        foreach (var group in targets.GroupBy(t => t.Copy.Disc.Id).OrderBy(g => g.Key))
        {
            run.Ct.ThrowIfCancellationRequested();
            var (root, why) = await DiscRootAsync(group.First().Copy.Disc, group.Count(), AFileOf(group), run, ask: false);
            if (root is not null)
                await RestoreFromAsync(group, root, run);
            else if (why is not null)
                foreach (var target in group)
                    target.Fail(why, discNotHad: true);
            else
                later.Add(group);
        }
        foreach (var group in later)
        {
            run.Ct.ThrowIfCancellationRequested();
            var (root, why) = await DiscRootAsync(group.First().Copy.Disc, group.Count(), AFileOf(group), run, ask: true);
            if (root is not null)
                await RestoreFromAsync(group, root, run);
            else
                foreach (var target in group)
                    target.Fail(why!, discNotHad: true);
        }
    }

    /// <summary>
    /// The path on their disc of a file <paramref name="targets"/>' copies keep
    /// whole there (a file reference's content may be elsewhere); null for none.
    /// </summary>
    private static string? AFileOf(IEnumerable<Target> targets) =>
        targets.Select(t => t.Copy.Record).FirstOrDefault(r => !r.IsFileRef)?.DiscPath;

    /// <summary>Restore each of <paramref name="targets"/> from its copy, on the disc at <paramref name="root"/>.</summary>
    private async Task RestoreFromAsync(IEnumerable<Target> targets, string root, RestoreRun run)
    {
        foreach (var target in targets)
        {
            run.Ct.ThrowIfCancellationRequested();
            run.Report(target.Record.SourcePath);
            var copy = target.Copy.Record;
            int setId = target.Copy.Disc.BackupSetId;
            try
            {
                string? destDir = Path.GetDirectoryName(target.DestPath);
                if (destDir is not null)
                    Directory.CreateDirectory(destDir);

                // A .fileref stores no bytes: its content is a plain copy
                // elsewhere in the tree, found through the catalog by hash.
                await RestoredFiles.RestoreVerifiedAsync(target.DestPath, target.Record.Hash ?? "",
                    target.Record.SourceLastWriteUtc, temp =>
                        copy.IsZipped ? UnzipFileAsync(Path.Combine(root, copy.DiscPath), temp, run.Ct)
                        : copy.IsFileRef ? RestoreFileRefAsync(setId, copy.Hash!, root, temp, run.Ct)
                        : copy.IsDeduped ? ReassembleDedupAsync(
                            Path.Combine(root, copy.DiscPath), Path.Combine(root, "_blocks"), temp, run.Ct)
                        : RestoredFiles.WriteHashingAsync(
                            temp, [() => RestoredFiles.OpenRead(Path.Combine(root, copy.DiscPath))], run.Ct),
                    run.Ct);
                run.Restored(target);
            }
            catch (RestoreDestinationException ex)
            {
                target.Fail(ex.Message, discNotHad: false);
                target.DestinationFailed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                target.Fail(ex.Message, discNotHad: false);
            }
        }
    }

    /// <summary>
    /// Move <paramref name="target"/> to its next copy: another the set has of
    /// its content (by its hash: at any path, a consolidation's, a replacement
    /// disc's, the original's; without a hash, its own version's at its path),
    /// the newest first, passing over those tried and those on discs not to be
    /// had. False when it has none left, or its destination failed.
    /// </summary>
    private async Task<bool> NextCopyAsync(Target target, RestoreRun run)
    {
        if (target.DestinationFailed)
            return false;
        int setId = target.Copy.Disc.BackupSetId;
        if (target.Others is null)
        {
            string hash = target.Record.Hash ?? "";
            var found = hash.Length > 0
                ? await _catalog.GetActiveRecordsByHashAsync(setId, hash, run.Ct)
                : (await _catalog.GetFileRecordsByPathAsync(setId, target.Record.SourcePath, run.Ct))
                    .Where(r => !r.IsDeleted && r.Version == target.Record.Version).ToList();
            target.Others = found.Where(r => !r.IsFileRef).OrderByDescending(r => r.Id).ToList();
        }
        var discs = await run.DiscsOfSetAsync(setId, _catalog);
        foreach (var other in target.Others)
        {
            if (target.Tried.Contains(other.Id) || run.NotHad.ContainsKey(other.DiscId)
                || !discs.TryGetValue(other.DiscId, out var disc))
                continue;
            target.Tried.Add(other.Id);
            var chunks = other.IsSplit
                ? await _catalog.GetChunksForFileAsync(other.DiscId, other.Id, run.Ct)
                : [];
            target.Copy = new RestorableFile { Record = other, Disc = disc, Chunks = chunks };
            return true;
        }
        return false;
    }

    /// <summary>
    /// Integrity-test one already-burned disc against the catalog. See
    /// <see cref="IRestoreService.VerifyDiscAsync"/>.
    /// </summary>
    public async Task<DiscVerifyResult> VerifyDiscAsync(
        int discId,
        string discRoot,
        bool verifyContents = false,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken ct = default)
    {
        var disc = await _catalog.GetDiscAsync(discId, ct)
            ?? throw new InvalidOperationException($"Disc {discId} not found in the catalog.");

        if (string.IsNullOrWhiteSpace(discRoot) || !Directory.Exists(discRoot))
            throw new DirectoryNotFoundException(
                $"The disc is not readable at '{discRoot}'. Insert the disc and try again.");
        // Tested against this disc's records, another disc would fail every file,
        // and be offered a re-burn it does not need.
        if (!DiscIdentity.MayBe(disc.PhysicalDiscId, discRoot))
            throw new WrongDiscException(disc.Label);

        string blockStore = Path.Combine(discRoot, "_blocks");

        var files = (await _catalog.GetFilesOnDiscAsync(discId, ct))
            .Where(f => !f.IsDeleted)
            .ToList();

        int total = files.Count;
        int checkedCount = 0;
        long bytesChecked = 0;
        long totalBytes = files.Sum(f => f.SizeBytes);
        var issues = new List<DiscFileIssue>();

        foreach (var record in files)
        {
            ct.ThrowIfCancellationRequested();
            checkedCount++;
            bytesChecked += record.SizeBytes;

            progress?.Report(new RestoreProgress
            {
                CurrentFile = record.SourcePath,
                FilesCompleted = checkedCount,
                TotalFiles = total,
                BytesCompleted = bytesChecked,
                TotalBytes = totalBytes,
                Percentage = totalBytes > 0 ? (double)bytesChecked / totalBytes * 100 : 0,
            });

            IReadOnlyList<FileChunk> chunks = record.IsSplit
                ? await _catalog.GetChunksForFileAsync(discId, record.Id, ct)
                : [];

            var issue = await CheckDiscFileAsync(
                disc.BackupSetId, record, chunks, discRoot, blockStore, verifyContents, ct);
            if (issue is not null)
                issues.Add(issue);
        }

        var failedIds = issues
            .Where(i => i.Kind != DiscFileIssueKind.UnresolvedReference)
            .Select(i => i.FileRecordId)
            .Distinct()
            .ToList();

        return new DiscVerifyResult
        {
            FilesChecked = checkedCount,
            BytesChecked = bytesChecked,
            ContentsVerified = verifyContents,
            Cancelled = ct.IsCancellationRequested,
            Issues = issues,
            FailedFileRecordIds = failedIds,
        };
    }

    /// <summary>
    /// Check one catalog file record against its stored representation on the
    /// mounted disc. Returns a <see cref="DiscFileIssue"/> describing the first
    /// problem found, or <c>null</c> when the file verifies cleanly.
    /// </summary>
    private async Task<DiscFileIssue?> CheckDiscFileAsync(
        int backupSetId,
        FileRecord record,
        IReadOnlyList<FileChunk> chunks,
        string discRoot,
        string blockStore,
        bool verifyContents,
        CancellationToken ct)
    {
        DiscFileIssue Issue(DiscFileIssueKind kind, string detail) => new()
        {
            FileRecordId = record.Id,
            SourcePath = record.SourcePath,
            DiscPath = record.DiscPath,
            SizeBytes = record.SizeBytes,
            Kind = kind,
            Detail = detail,
        };

        try
        {
            // --- Split across chunk files -------------------------------------
            if (record.IsSplit)
            {
                if (chunks.Count == 0)
                    return Issue(DiscFileIssueKind.Missing, "No chunk records for split file.");

                long chunkTotal = 0;
                foreach (var chunk in chunks.OrderBy(c => c.Sequence))
                {
                    string p = Path.Combine(discRoot, chunk.DiscFilename);
                    if (!File.Exists(p))
                        return Issue(DiscFileIssueKind.Missing, $"Missing chunk: {chunk.DiscFilename}");
                    chunkTotal += new FileInfo(p).Length;
                }
                if (chunkTotal != record.SizeBytes)
                    return Issue(DiscFileIssueKind.SizeMismatch,
                        $"Chunks total {chunkTotal:N0} B, expected {record.SizeBytes:N0} B.");

                if (verifyContents && !HashEquals(await HashSplitAsync(chunks, discRoot, ct), record.Hash))
                    return Issue(DiscFileIssueKind.ContentMismatch,
                        "Reassembled content does not match the catalog hash.");
                return null;
            }

            // --- File-level dedup reference (.fileref) ------------------------
            if (record.IsFileRef)
            {
                // Resolved as every reference is (PlainContent), on this disc.
                var source = await PlainContent.LocateAsync(_catalog, backupSetId, record.Hash, discRoot, ct);
                if (source.IsEmpty)
                    return null; // nothing to read back, from this disc or another
                bool ptrExists = File.Exists(Path.Combine(discRoot, record.DiscPath));
                if (source.FullPath is not { } plainPath)
                    return Issue(DiscFileIssueKind.UnresolvedReference,
                        ptrExists
                            ? "Backing copy is on another disc; not verified from this disc."
                            : "Reference pointer missing and backing copy is on another disc.");

                long len = new FileInfo(plainPath).Length;
                if (len != record.SizeBytes)
                    return Issue(DiscFileIssueKind.SizeMismatch,
                        $"Backing copy {len:N0} B, expected {record.SizeBytes:N0} B.");

                if (verifyContents && !HashEquals(await RestoredFiles.HashFileAsync(plainPath, ct), record.Hash))
                    return Issue(DiscFileIssueKind.ContentMismatch,
                        "Backing copy content does not match the catalog hash.");
                return null;
            }

            // --- Block-level dedup (.dedup manifest + _blocks) ----------------
            if (record.IsDeduped)
            {
                string manifestPath = Path.Combine(discRoot, record.DiscPath);
                if (!File.Exists(manifestPath))
                    return Issue(DiscFileIssueKind.Missing, "Missing dedup manifest.");

                DedupManifest? manifest;
                try
                {
                    manifest = JsonSerializer.Deserialize<DedupManifest>(
                        await File.ReadAllTextAsync(manifestPath, ct));
                }
                catch
                {
                    return Issue(DiscFileIssueKind.Unreadable, "Dedup manifest is unreadable.");
                }
                if (manifest is null)
                    return Issue(DiscFileIssueKind.Unreadable, "Dedup manifest is empty/invalid.");

                foreach (string bh in manifest.BlockHashes)
                {
                    if (!File.Exists(Path.Combine(blockStore, bh + ".blk")))
                        return Issue(DiscFileIssueKind.Missing, $"Missing block: {bh}.blk");
                }

                if (verifyContents && !HashEquals(await HashDedupAsync(manifest, blockStore, ct), record.Hash))
                    return Issue(DiscFileIssueKind.ContentMismatch,
                        "Reassembled content does not match the catalog hash.");
                return null;
            }

            // --- Zipped -------------------------------------------------------
            if (record.IsZipped)
            {
                string zipPath = Path.Combine(discRoot, record.DiscPath);
                if (!File.Exists(zipPath))
                    return Issue(DiscFileIssueKind.Missing, "Missing zip archive.");

                if (verifyContents)
                {
                    string h;
                    try { h = await HashZipEntryAsync(zipPath, ct); }
                    catch { return Issue(DiscFileIssueKind.Unreadable, "Zip archive could not be read."); }
                    if (!HashEquals(h, record.Hash))
                        return Issue(DiscFileIssueKind.ContentMismatch,
                            "Unzipped content does not match the catalog hash.");
                }
                return null;
            }

            // --- Plain copy ---------------------------------------------------
            string plainFile = Path.Combine(discRoot, record.DiscPath);
            if (!File.Exists(plainFile))
                return Issue(DiscFileIssueKind.Missing, "Missing on disc.");

            long plainLen = new FileInfo(plainFile).Length;
            if (plainLen != record.SizeBytes)
                return Issue(DiscFileIssueKind.SizeMismatch,
                    $"Disc copy {plainLen:N0} B, expected {record.SizeBytes:N0} B.");

            if (verifyContents && !HashEquals(await RestoredFiles.HashFileAsync(plainFile, ct), record.Hash))
                return Issue(DiscFileIssueKind.ContentMismatch,
                    "Disc copy content does not match the catalog hash.");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException ex)
        {
            return Issue(DiscFileIssueKind.Unreadable, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Issue(DiscFileIssueKind.Unreadable, ex.Message);
        }
    }

    private static bool HashEquals(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static Task<string> HashSplitAsync(
        IReadOnlyList<FileChunk> chunks, string discRoot, CancellationToken ct) =>
        RestoredFiles.HashStreamsAsync(chunks.OrderBy(c => c.Sequence)
            .Select(c => (Func<Stream>)(() => RestoredFiles.OpenRead(Path.Combine(discRoot, c.DiscFilename)))), ct);

    private static Task<string> HashDedupAsync(
        DedupManifest manifest, string blockStore, CancellationToken ct) =>
        RestoredFiles.HashStreamsAsync(manifest.BlockHashes
            .Select(bh => (Func<Stream>)(() => RestoredFiles.OpenRead(Path.Combine(blockStore, bh + ".blk")))), ct);

    private static async Task<string> HashZipEntryAsync(string zipPath, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count == 0)
            throw new InvalidOperationException("Zip archive is empty.");
        return await RestoredFiles.HashStreamsAsync([archive.Entries[0].Open], ct);
    }

    /// <summary>
    /// Restore each of <paramref name="targets"/>, split copies, from its chunks,
    /// which may live on different discs. Chunks are grouped by disc so each disc
    /// is read once, the discs to be had without asking first, then those asked
    /// for; each chunk is written at its recorded byte offset, so a file
    /// reassembles whatever order its discs come in. Each file is written to a
    /// temporary file, and moved to its name once whole and checked
    /// (<see cref="RestoredFiles.MoveIntoPlaceIfRightAsync"/>); one not moved is
    /// deleted however the restore ends, a cancel included. A copy whose chunks
    /// do not cover it end to end is not restored: what they leave out would be
    /// put in place as zeros.
    /// </summary>
    private async Task RestoreSplitFilesAsync(List<Target> targets, RestoreRun run)
    {
        if (targets.Count == 0)
            return;
        var discs = await run.DiscsOfSetAsync(targets[0].Copy.Disc.BackupSetId, _catalog);
        var temps = new Dictionary<Target, string>();
        var failed = new HashSet<Target>();
        var chunksByDisc = new Dictionary<int, List<(Target Target, FileChunk Chunk)>>();
        try
        {
            foreach (var target in targets)
            {
                var copy = target.Copy;
                if (!CoversWhole(copy.Chunks, copy.Record.SizeBytes))
                {
                    target.Fail("its chunks are not all recorded.", discNotHad: false);
                    failed.Add(target);
                    continue;
                }

                // Its temporary file (pre-sized, so offset writes land with no
                // stale trailing data) is the finally's to delete from here on,
                // made or not.
                string temp = RestoredFiles.TemporaryPath(target.DestPath);
                temps[target] = temp;
                try
                {
                    string? destDir = Path.GetDirectoryName(target.DestPath);
                    if (destDir is not null)
                        Directory.CreateDirectory(destDir);
                    RestoredFiles.DeleteTemporary(temp);
                    await using var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    fs.SetLength(copy.Record.SizeBytes);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.Fail($"it could not be written: {ex.Message}", discNotHad: false);
                    target.DestinationFailed = true;
                    failed.Add(target);
                    continue;
                }

                foreach (var chunk in copy.Chunks)
                {
                    if (!chunksByDisc.TryGetValue(chunk.DiscId, out var list))
                        chunksByDisc[chunk.DiscId] = list = [];
                    list.Add((target, chunk));
                }
            }

            var later = new List<int>();
            foreach (var discId in chunksByDisc.Keys.Order())
            {
                if (!await RestoreChunksFromAsync(discId, ask: false))
                    later.Add(discId);
            }
            foreach (var discId in later)
                await RestoreChunksFromAsync(discId, ask: true);

            foreach (var target in targets)
            {
                if (failed.Contains(target) || !temps.TryGetValue(target, out var temp))
                    continue;
                try
                {
                    // Written at offsets, in any order: hashed once whole.
                    await RestoredFiles.MoveIntoPlaceIfRightAsync(
                        temp, target.DestPath, target.Record.Hash ?? "", null, target.Record.SourceLastWriteUtc, run.Ct);
                    run.Restored(target);
                }
                catch (RestoreDestinationException ex)
                {
                    target.Fail(ex.Message, discNotHad: false);
                    target.DestinationFailed = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.Fail(ex.Message, discNotHad: false);
                }
            }
        }
        finally
        {
            foreach (var temp in temps.Values)
                RestoredFiles.DeleteTemporary(temp);
        }

        // Read the chunks on the disc discId: true once dealt with (read, or
        // their disc not to be had), false to come back to, asking for it.
        async Task<bool> RestoreChunksFromAsync(int discId, bool ask)
        {
            run.Ct.ThrowIfCancellationRequested();
            var placements = chunksByDisc[discId].Where(p => !failed.Contains(p.Target)).ToList();
            if (placements.Count == 0)
                return true;
            if (!discs.TryGetValue(discId, out var disc))
            {
                foreach (var (target, _) in placements)
                {
                    target.Fail($"a chunk of it is on a disc the catalog does not have (id {discId}).", discNotHad: false);
                    failed.Add(target);
                }
                return true;
            }
            var (root, why) = await DiscRootAsync(
                disc, placements.Select(p => p.Target).Distinct().Count(), placements[0].Chunk.DiscFilename, run, ask);
            if (root is null)
            {
                if (why is null)
                    return false;
                foreach (var (target, _) in placements)
                {
                    target.Fail(why, discNotHad: true);
                    failed.Add(target);
                }
                return true;
            }
            foreach (var (target, chunk) in placements)
            {
                run.Ct.ThrowIfCancellationRequested();
                if (failed.Contains(target))
                    continue;
                run.Report(target.Record.SourcePath);
                string chunkPath = Path.Combine(root, chunk.DiscFilename);
                try
                {
                    if (!File.Exists(chunkPath))
                        throw new FileNotFoundException($"Chunk file not found: {chunkPath}", chunkPath);
                    await using var chunkStream = RestoredFiles.OpenRead(chunkPath);
                    await using var destStream = new FileStream(
                        temps[target], FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                        bufferSize: 81920, useAsync: true);
                    destStream.Seek(chunk.Offset, SeekOrigin.Begin);
                    await chunkStream.CopyToAsync(destStream, run.Ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.Fail($"chunk {chunk.Sequence} on '{disc.Label}' cannot be read: {ex.Message}", discNotHad: false);
                    failed.Add(target);
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="chunks"/> cover a file of <paramref name="size"/>
    /// bytes end to end, none overlapping another.
    /// </summary>
    private static bool CoversWhole(IReadOnlyList<FileChunk> chunks, long size)
    {
        long next = 0;
        foreach (var chunk in chunks.OrderBy(c => c.Offset))
        {
            if (chunk.Offset != next || chunk.Length <= 0)
                return false;
            next += chunk.Length;
        }
        return next == size && (size > 0 || chunks.Count == 0);
    }

    /// <summary>Reassemble the .dedup file at <paramref name="manifestPath"/>; returns the hash of what was written.</summary>
    private static async Task<string> ReassembleDedupAsync(
        string manifestPath, string blockStoreDir, string destPath, CancellationToken ct) =>
        await RestoredFiles.ReassembleDedupAsync(
            await RestoredFiles.ReadDedupManifestAsync(manifestPath, ct), blockStoreDir, destPath, ct);

    /// <summary>
    /// Extract a single file from a zip archive to <paramref name="destPath"/>;
    /// returns the hash of what was written.
    /// </summary>
    private static async Task<string> UnzipFileAsync(
        string zipPath,
        string destPath,
        CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);

        if (archive.Entries.Count == 0)
            throw new InvalidOperationException($"Zip archive is empty: {zipPath}");

        // The zip should contain one file — the original.
        var entry = archive.Entries[0];
        return await RestoredFiles.WriteHashingAsync(destPath, [entry.Open], ct);
    }

    /// <summary>
    /// Restore a file-level dedup reference. A <c>.fileref</c> stores no bytes;
    /// its content is held by a plain copy elsewhere in the same backup set's
    /// tree. Resolve <paramref name="hash"/> to that plain copy via the catalog
    /// and copy it to the destination; returns the hash of what was written.
    /// </summary>
    private async Task<string> RestoreFileRefAsync(
        int backupSetId,
        string hash,
        string discRoot,
        string destPath,
        CancellationToken ct)
    {
        var source = await PlainContent.LocateAsync(_catalog, backupSetId, hash, discRoot, ct);
        if (source.IsEmpty)
            return await RestoredFiles.WriteHashingAsync(destPath, [], ct); // empty content needs no copy
        if (source.FullPath is not { } sourcePath)
        {
            var recorded = await _catalog.GetActivePlainContentPathsByHashAsync(backupSetId, hash, ct);
            throw recorded.Count == 0
                ? new FileNotFoundException($"No plain copy found for referenced content {hash}.")
                : new FileNotFoundException(
                    $"Referenced content file missing: {recorded[0]}"
                    + (recorded.Count > 1 ? $" (and the {recorded.Count - 1:N0} other cop{(recorded.Count == 2 ? "y" : "ies")} recorded)" : ""),
                    Path.Combine(discRoot, recorded[0]));
        }

        return await RestoredFiles.WriteHashingAsync(destPath, [() => RestoredFiles.OpenRead(sourcePath)], ct);
    }

    /// <summary>
    /// Whether a disc label looks like a directory path (directory-mode backup)
    /// rather than an optical volume label. Rooted paths such as
    /// <c>D:\backups\out</c> or <c>\\server\share</c> qualify.
    /// </summary>
    private static bool LooksLikeDirectoryPath(string label) =>
        !string.IsNullOrWhiteSpace(label)
        && (Path.IsPathRooted(label)
            || label.Contains('\\')
            || label.Contains('/'));

    /// <summary>
    /// <see cref="FindDiscRoot"/>, falling back to the set's current destination
    /// for a directory-mode "disc" whose recorded folder is gone.
    /// </summary>
    /// <remarks>
    /// A directory backup's disc record is labelled with the destination folder
    /// as it was when that backup ran (<c>i:\lithicbackup</c>). Nothing updates
    /// those labels when the destination is followed to a new drive letter, or
    /// when the set is imported on a computer where the drive has another letter,
    /// so every version backed up before the change failed to restore with
    /// "Backup folder not found" although the files sat at the same relative
    /// paths under the set's current destination (<c>F:\lithicbackup</c>). Only
    /// Change Destination relabelled them, and only discs whose label matched the
    /// path being changed from. The label still wins whenever its folder exists.
    /// </remarks>
    private async Task<(string? Root, bool SawAnother)> FindDiscRootAsync(
        DiscRecord disc, Dictionary<int, string?> currentDestinations, CancellationToken ct)
    {
        var (root, sawAnother) = FindDiscRoot(disc);
        if (root is not null || sawAnother)
            return (root, sawAnother);
        if (disc.MediaType != MediaType.Directory && !LooksLikeDirectoryPath(disc.Label))
            return (null, false);

        if (!currentDestinations.TryGetValue(disc.BackupSetId, out string? current))
        {
            var set = await _catalog.GetBackupSetAsync(disc.BackupSetId, ct);
            var opts = set?.JobOptions;
            // The stored path is where the destination was when a backup last
            // ran; a set imported where its drive has another letter keeps the old
            // computer's until one does. Follow the volume instead. Nothing is
            // saved: restore only reads, and the next backup records the move.
            string? live = opts is not null
                && _destinationResolver?.Resolve(opts) is { IsConnected: true, LivePath: { } found }
                ? found : null;
            current = opts?.BackupRoot(live);
            currentDestinations[disc.BackupSetId] = current;
        }

        return (current is not null && Directory.Exists(current) ? current : null, false);
    }

    /// <summary>
    /// The mounted disc, or directory backup target, <paramref name="disc"/>
    /// records: the root of a disc whose identity file names it, else of one
    /// with its label that may be it (<see cref="DiscIdentity.MayBe"/>); and
    /// whether a disc with its label was passed over for naming another disc.
    /// </summary>
    private static (string? Root, bool SawAnother) FindDiscRoot(DiscRecord disc)
    {
        // For directory-mode backups, the label IS the target directory path.
        if (Directory.Exists(disc.Label))
            return (disc.Label, false);

        // For optical discs, check mounted drives.
        string? byLabel = null;
        bool sawAnother = false;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.CDRom || !drive.IsReady)
                continue;
            string root = drive.RootDirectory.FullName;
            var named = disc.PhysicalDiscId is { Length: > 0 } ? DiscIdentity.ReadAt(root) : null;
            if (named is { } n && string.Equals(n.Disc, disc.PhysicalDiscId, StringComparison.OrdinalIgnoreCase))
                return (root, false);
            if (string.Equals(drive.VolumeLabel, disc.Label, StringComparison.OrdinalIgnoreCase))
            {
                // One naming another disc is not it, whatever its label.
                if (named is null)
                    byLabel ??= root;
                else
                    sawAnother = true;
            }
        }
        return (byLabel, byLabel is null && sawAnother);
    }

    /// <summary>
    /// Split a source path into its drive key (uppercase drive letter, or
    /// <c>"_"</c> for non-drive paths such as UNC) and the path relative to the
    /// drive root. For example <c>D:\docs\a.txt</c> → (<c>"D"</c>,
    /// <c>"docs\a.txt"</c>).
    /// </summary>
    private static (string driveKey, string relative) SplitSourcePath(string sourcePath)
    {
        var (under, below) = SourcePaths.Split(sourcePath);
        return (under.ToUpperInvariant(), below);
    }
}
