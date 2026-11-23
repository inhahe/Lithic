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

    /// <summary>
    /// Callback invoked when a disc needs to be inserted. Receives the disc
    /// label and returns the root path of the mounted disc (e.g., "D:\"),
    /// or null to cancel the restore.
    /// </summary>
    public Func<string, Task<string?>>? DiscInsertCallback { get; set; }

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
    /// Restore specific files, routing each to a per-drive destination.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(
        IReadOnlyList<RestorableFile> files,
        IReadOnlyDictionary<string, string> driveDestinations,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken ct = default)
    {
        // Split files may have chunks on several discs, so they can't be restored
        // within a single disc's pass; handle them separately below. Everything
        // else is grouped by disc for efficient disc-at-a-time processing.
        var splitFiles = files.Where(f => f.Record.IsSplit).ToList();
        var byDisc = files
            .Where(f => !f.Record.IsSplit)
            .GroupBy(f => f.Disc.Id)
            .OrderBy(g => g.Key)
            .ToList();

        int totalFiles = files.Count;
        long totalBytes = files.Sum(f => f.Record.SizeBytes);
        int filesCompleted = 0;
        long bytesCompleted = 0;
        var errors = new List<string>();

        // Each set's current destination, looked up once (see FindDiscRootAsync).
        var currentDestinations = new Dictionary<int, string?>();

        foreach (var discGroup in byDisc)
        {
            ct.ThrowIfCancellationRequested();

            var disc = discGroup.First().Disc;

            // Notify that this disc is needed.
            progress?.Report(new RestoreProgress
            {
                CurrentFile = $"Please insert disc: {disc.Label}",
                FilesCompleted = filesCompleted,
                TotalFiles = totalFiles,
                BytesCompleted = bytesCompleted,
                TotalBytes = totalBytes,
                Percentage = totalBytes > 0 ? (double)bytesCompleted / totalBytes * 100 : 0,
                RequiredDiscId = disc.Id,
                RequiredDiscLabel = disc.Label,
            });

            // Wait for disc insertion via callback.
            string? discRoot = null;
            if (DiscInsertCallback is not null)
            {
                discRoot = await DiscInsertCallback(disc.Label);
                if (discRoot is null)
                {
                    errors.Add($"Disc '{disc.Label}' was not inserted. Skipping {discGroup.Count()} files.");
                    continue;
                }
                if (!DiscIdentity.MayBe(disc.PhysicalDiscId, discRoot))
                {
                    errors.Add(AnotherDisc(disc.Label, discGroup.Count()));
                    continue;
                }
            }
            else
            {
                // No callback — assume disc is already mounted; try common drive letters.
                var (found, sawAnother) = await FindDiscRootAsync(disc, currentDestinations, ct);
                discRoot = found;
                if (discRoot is null)
                {
                    // Directory-mode backups store their data in a folder whose
                    // path is the disc label; optical backups use a volume
                    // label. Tailor the message so a missing backup folder
                    // isn't reported as a missing disc.
                    errors.Add(sawAnother ? AnotherDisc(disc.Label, discGroup.Count())
                        : LooksLikeDirectoryPath(disc.Label)
                        ? $"Backup folder not found: '{disc.Label}'. The backup data may have been moved or deleted. Skipping {discGroup.Count()} files."
                        : $"Could not find mounted disc '{disc.Label}'. Skipping {discGroup.Count()} files.");
                    continue;
                }
            }

            // Process each file on this disc.
            foreach (var restorableFile in discGroup)
            {
                ct.ThrowIfCancellationRequested();

                var record = restorableFile.Record;

                progress?.Report(new RestoreProgress
                {
                    CurrentFile = record.SourcePath,
                    FilesCompleted = filesCompleted,
                    TotalFiles = totalFiles,
                    BytesCompleted = bytesCompleted,
                    TotalBytes = totalBytes,
                    Percentage = totalBytes > 0 ? (double)bytesCompleted / totalBytes * 100 : 0,
                });

                try
                {
                    // Route to the destination chosen for this file's source
                    // drive, recreating its path below the drive root.
                    var (driveKey, relative) = SplitSourcePath(record.SourcePath);
                    if (!driveDestinations.TryGetValue(driveKey, out var destRoot)
                        || string.IsNullOrWhiteSpace(destRoot))
                    {
                        errors.Add(
                            $"No destination set for drive '{driveKey}:' — skipping '{record.SourcePath}'.");
                        continue;
                    }

                    string destPath = Path.Combine(destRoot, relative);
                    string? destDir = Path.GetDirectoryName(destPath);
                    if (destDir is not null)
                        Directory.CreateDirectory(destDir);

                    string root = discRoot;
                    // A .fileref stores no bytes: its content is a plain copy
                    // elsewhere in the tree, found through the catalog by hash.
                    await RestoredFiles.RestoreVerifiedAsync(destPath, record.Hash ?? "", record.SourceLastWriteUtc, temp =>
                        record.IsZipped ? UnzipFileAsync(Path.Combine(root, record.DiscPath), temp, ct)
                        : record.IsFileRef ? RestoreFileRefAsync(disc.BackupSetId, record.Hash!, root, temp, ct)
                        : record.IsDeduped ? ReassembleDedupAsync(Path.Combine(root, record.DiscPath), Path.Combine(root, "_blocks"), temp, ct)
                        : RestoredFiles.WriteHashingAsync(temp, [() => RestoredFiles.OpenRead(Path.Combine(root, record.DiscPath))], ct), ct);

                    filesCompleted++;
                    bytesCompleted += record.SizeBytes;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"Failed to restore '{record.SourcePath}': {ex.Message}");
                }
            }
        }

        // --- Split files (chunks possibly spanning multiple discs) ---
        // Each chunk carries its absolute byte offset, so chunks can be written in
        // any order into the destination file. We process disc-by-disc (mounting
        // each disc once) and seek to each chunk's offset, which lets a single
        // large file be reassembled from pieces on different physical discs.
        if (splitFiles.Count > 0)
        {
            var (splitDone, splitBytes) = await RestoreSplitFilesAsync(
                splitFiles, driveDestinations, errors,
                filesCompleted, totalFiles, bytesCompleted, totalBytes, progress, ct);
            filesCompleted += splitDone;
            bytesCompleted += splitBytes;
        }

        return new RestoreResult
        {
            Success = errors.Count == 0,
            FilesRestored = filesCompleted,
            BytesRestored = bytesCompleted,
            Errors = errors,
        };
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
    /// Reassemble every split file from its chunks, which may live on different
    /// discs. Chunks are grouped by disc so each disc is mounted at most once; each
    /// chunk is written at its recorded byte offset, so cross-disc files reassemble
    /// correctly regardless of the order discs are inserted. Each file is written
    /// to a temporary file, and moved to its name once whole and checked
    /// (<see cref="RestoredFiles.MoveIntoPlaceIfRightAsync"/>); one not moved is
    /// deleted however the restore ends, a cancel included. One whose chunks do
    /// not cover it end to end is not restored: what they leave out would be put
    /// in place as zeros. Returns the number of split files fully restored and
    /// their total bytes.
    /// </summary>
    private async Task<(int Files, long Bytes)> RestoreSplitFilesAsync(
        IReadOnlyList<RestorableFile> splitFiles,
        IReadOnlyDictionary<string, string> driveDestinations,
        List<string> errors,
        int filesCompletedSoFar,
        int totalFiles,
        long bytesCompletedSoFar,
        long totalBytes,
        IProgress<RestoreProgress>? progress,
        CancellationToken ct)
    {
        // Resolve every chunk's disc label so we can request it by insertion.
        var setId = splitFiles[0].Disc.BackupSetId;
        var discById = (await _catalog.GetDiscsForBackupSetAsync(setId, ct))
            .ToDictionary(d => d.Id);

        // Each split file's temporary file (pre-sized, so offset writes land with
        // no stale trailing data) and its name; the files that lost a chunk; and
        // the chunks grouped by the disc they live on.
        var targets = new Dictionary<long, (string Temp, string Final)>();
        var failedRecordIds = new HashSet<long>();
        var chunksByDisc = new Dictionary<int, List<(long RecordId, FileChunk Chunk)>>();
        try
        {
            foreach (var sf in splitFiles)
            {
                var record = sf.Record;
                var (driveKey, relative) = SplitSourcePath(record.SourcePath);
                if (!driveDestinations.TryGetValue(driveKey, out var destRoot)
                    || string.IsNullOrWhiteSpace(destRoot))
                {
                    errors.Add($"No destination set for drive '{driveKey}:' — skipping '{record.SourcePath}'.");
                    failedRecordIds.Add(record.Id);
                    continue;
                }

                if (!CoversWhole(sf.Chunks, record.SizeBytes))
                {
                    errors.Add($"Failed to restore '{record.SourcePath}': its chunks are not all recorded.");
                    failedRecordIds.Add(record.Id);
                    continue;
                }

                // Its temporary file is the finally's to delete from here on,
                // made or not.
                string destPath = Path.Combine(destRoot, relative);
                string temp = RestoredFiles.TemporaryPath(destPath);
                targets[record.Id] = (temp, destPath);
                try
                {
                    string? destDir = Path.GetDirectoryName(destPath);
                    if (destDir is not null)
                        Directory.CreateDirectory(destDir);
                    RestoredFiles.DeleteTemporary(temp);
                    await using var fs = new FileStream(
                        temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    fs.SetLength(record.SizeBytes);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"Failed to prepare '{record.SourcePath}': {ex.Message}");
                    failedRecordIds.Add(record.Id);
                    continue;
                }
                foreach (var chunk in sf.Chunks)
                {
                    if (!chunksByDisc.TryGetValue(chunk.DiscId, out var list))
                        chunksByDisc[chunk.DiscId] = list = [];
                    list.Add((record.Id, chunk));
                }
            }

            foreach (var (discId, placements) in chunksByDisc.OrderBy(kv => kv.Key))
            {
                ct.ThrowIfCancellationRequested();

                if (!discById.TryGetValue(discId, out var chunkDisc))
                {
                    errors.Add($"Chunk references unknown disc id {discId}.");
                    failedRecordIds.UnionWith(placements.Select(p => p.RecordId));
                    continue;
                }

                progress?.Report(new RestoreProgress
                {
                    CurrentFile = $"Please insert disc: {chunkDisc.Label}",
                    FilesCompleted = filesCompletedSoFar,
                    TotalFiles = totalFiles,
                    BytesCompleted = bytesCompletedSoFar,
                    TotalBytes = totalBytes,
                    Percentage = totalBytes > 0 ? (double)bytesCompletedSoFar / totalBytes * 100 : 0,
                    RequiredDiscId = chunkDisc.Id,
                    RequiredDiscLabel = chunkDisc.Label,
                });

                // FindDiscRoot passes over another disc itself; a root the
                // callback gives is checked here.
                string? discRoot;
                bool sawAnother;
                if (DiscInsertCallback is not null)
                {
                    discRoot = await DiscInsertCallback(chunkDisc.Label);
                    sawAnother = discRoot is not null && !DiscIdentity.MayBe(chunkDisc.PhysicalDiscId, discRoot);
                    if (sawAnother)
                        discRoot = null;
                }
                else
                {
                    (discRoot, sawAnother) = FindDiscRoot(chunkDisc);
                }
                if (discRoot is null)
                {
                    errors.Add(sawAnother
                        ? $"{new WrongDiscException(chunkDisc.Label).Message} Its split-file chunks are not restored."
                        : $"Could not mount disc '{chunkDisc.Label}' holding split-file chunks.");
                    failedRecordIds.UnionWith(placements.Select(p => p.RecordId));
                    continue;
                }

                foreach (var (recordId, chunk) in placements)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = targets[recordId];
                    string chunkPath = Path.Combine(discRoot, chunk.DiscFilename);
                    try
                    {
                        if (!File.Exists(chunkPath))
                            throw new FileNotFoundException($"Chunk file not found: {chunkPath}", chunkPath);

                        await using var chunkStream = RestoredFiles.OpenRead(chunkPath);
                        await using var destStream = new FileStream(
                            target.Temp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                            bufferSize: 81920, useAsync: true);
                        destStream.Seek(chunk.Offset, SeekOrigin.Begin);
                        await chunkStream.CopyToAsync(destStream, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        errors.Add($"Failed to restore chunk {chunk.Sequence} from '{chunkDisc.Label}': {ex.Message}");
                        failedRecordIds.Add(recordId);
                    }
                }
            }

            int filesRestored = 0;
            long bytesRestored = 0;
            foreach (var sf in splitFiles)
            {
                if (!targets.TryGetValue(sf.Record.Id, out var target) || failedRecordIds.Contains(sf.Record.Id))
                    continue;
                try
                {
                    // Written at offsets, in any order: hashed once whole.
                    await RestoredFiles.MoveIntoPlaceIfRightAsync(
                        target.Temp, target.Final, sf.Record.Hash ?? "", null, sf.Record.SourceLastWriteUtc, ct);
                    filesRestored++;
                    bytesRestored += sf.Record.SizeBytes;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"Failed to restore '{sf.Record.SourcePath}': {ex.Message}");
                }
            }
            return (filesRestored, bytesRestored);
        }
        finally
        {
            foreach (var (temp, _) in targets.Values)
                RestoredFiles.DeleteTemporary(temp);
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

    /// <summary>What a restore says of the <paramref name="files"/> files of a disc it was given another disc for.</summary>
    private static string AnotherDisc(string label, int files) =>
        $"{new WrongDiscException(label).Message} Skipped {files} files.";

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
