using System.Diagnostics;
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
        // One version of each file, its newest: given every record of a path
        // (its versions, its copies), they would otherwise race to be the one
        // left at its name.
        foreach (var file in files
            .GroupBy(f => f.Record.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(versions => versions.MaxBy(f => (f.Record.Version, f.Record.Id))!))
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

        // An empty file needs no disc: its content is known (one recorded
        // without a hash has no other).
        static bool IsEmpty(Target t) => t.Record.SizeBytes == 0
            && (string.IsNullOrEmpty(t.Record.Hash) || EmptyContent.Is(t.Record.Hash));
        foreach (var target in targets.Where(IsEmpty))
            await RestoreEmptyAsync(target, run);

        // Round by round: each restores every file left from the copy it has
        // now; one whose copy is not had, or not right, goes on to its next
        // copy, until it is restored or has none left.
        for (var pending = targets.Where(t => !IsEmpty(t)).ToList(); pending.Count > 0;)
        {
            await RestoreRoundAsync(pending, run);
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
            Warnings = DescribeMadeUp(targets.Where(t => t.Done)).ToList(),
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
        public IReadOnlyList<FileRecord>? Others { get; set; }

        /// <summary>
        /// The discs (each its label, and whether it is a directory set's
        /// folder) whose copies of it could not be read, or were not right.
        /// </summary>
        public HashSet<(string Label, bool Folder)> BadCopiesOn { get; } = [];

        /// <summary>The discs a split copy of it was read off, its whole not right (which of them read it wrong is not to be told).</summary>
        public string? BadSplitOn { get; set; }

        /// <summary>Restored, but not dated as its source was: the destination could not hold the date.</summary>
        public bool Undated { get; set; }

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

        /// <summary>Its copy on <paramref name="disc"/> (the disc's first session) could not be read, or was not right.</summary>
        public void CopyFailed(DiscRecord disc, string message)
        {
            Fail(message, discNotHad: false);
            BadCopiesOn.Add((disc.Label, disc.MediaType == MediaType.Directory || LooksLikeDirectoryPath(disc.Label)));
        }

        /// <summary>Its destination failed, which ends its tries.</summary>
        public void FailAtDestination(string message)
        {
            Fail(message, discNotHad: false);
            DestinationFailed = true;
        }
    }

    /// <summary>
    /// What a round reads off one disc record (a session): the whole files whose
    /// copies are on it, and the chunks of split files.
    /// </summary>
    private sealed class DiscWork(DiscRecord disc, DiscRecord first)
    {
        public DiscRecord Disc { get; } = disc;

        /// <summary>The physical disc's first session, by whose label the disc is asked for.</summary>
        public DiscRecord First { get; } = first;

        public List<Target> Whole { get; } = [];
        public List<(Target Target, FileChunk Chunk)> Chunks { get; } = [];

        /// <summary>
        /// The paths on the disc of some of what is read off it (whole files', a
        /// file reference's content being elsewhere, and chunks'), at most
        /// <see cref="DiscIdentity.Samples"/> spread over them: how a disc without an identity, or
        /// a simulated disc's session, is told (<see cref="DiscIdentity.Holds"/>).
        /// </summary>
        public IReadOnlyList<string> Samples => DiscIdentity.SpreadSample(
            Whole.Select(t => t.Copy.Record).Where(r => !r.IsFileRef).Select(r => r.DiscPath)
                .Concat(Chunks.Select(c => c.Chunk.DiscFilename))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// A restore's progress, its way of asking for a disc, and what it has
    /// learnt of the discs, each physical disc's (<see cref="DiscRecord.PhysicalDiscKey"/>):
    /// those not to be had (skipped, or not to be found), with why, which are not
    /// looked for or asked for again; and the roots given for them, which are
    /// tried before asking again.
    /// </summary>
    private sealed class RestoreRun(
        int totalFiles, long totalBytes, IProgress<RestoreProgress>? progress,
        DiscInsertRequest? requestDisc, CancellationToken ct)
    {
        public DiscInsertRequest? RequestDisc { get; } = requestDisc;
        public CancellationToken Ct { get; } = ct;
        public int FilesDone { get; private set; }
        public long BytesDone { get; private set; }
        public Dictionary<string, string> NotHad { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Given { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Each set's current destination, looked up once (see FindDiscRootAsync).</summary>
        public Dictionary<int, string?> CurrentDestinations { get; } = [];

        private readonly Dictionary<int, IReadOnlyDictionary<int, DiscRecord>> _discsOfSet = [];

        public async Task<IReadOnlyDictionary<int, DiscRecord>> DiscsOfSetAsync(int setId, ICatalogRepository catalog)
        {
            if (!_discsOfSet.TryGetValue(setId, out var discs))
                _discsOfSet[setId] = discs = (await catalog.GetDiscsForBackupSetAsync(setId, Ct)).ToDictionary(d => d.Id);
            return discs;
        }

        private readonly Dictionary<(int Set, string Hash), IReadOnlyList<FileRecord>> _copies = [];

        /// <summary>
        /// The set's copies of the content <paramref name="hash"/>, the newest
        /// first, looked up once a restore: its files of one content share them.
        /// </summary>
        public async Task<IReadOnlyList<FileRecord>> CopiesOfAsync(int setId, string hash, ICatalogRepository catalog)
        {
            var key = (setId, hash);
            if (!_copies.TryGetValue(key, out var copies))
                _copies[key] = copies = await catalog.GetActiveCopiesByHashAsync(setId, hash, Ct);
            return copies;
        }

        /// <summary>The first session of the physical disc <paramref name="disc"/> is a session of: the label written on it.</summary>
        public async Task<DiscRecord> FirstOfAsync(DiscRecord disc, ICatalogRepository catalog) =>
            disc.FirstSessionAmong((await DiscsOfSetAsync(disc.BackupSetId, catalog)).Values);

        public void Restored(Target target)
        {
            target.Done = true;
            FilesDone++;
            BytesDone += target.Record.SizeBytes;
        }

        public void Report(string currentFile) => progress?.Report(new RestoreProgress
        {
            CurrentFile = currentFile,
            FilesCompleted = FilesDone,
            TotalFiles = totalFiles,
            BytesCompleted = BytesDone,
            TotalBytes = totalBytes,
            Percentage = totalBytes > 0 ? (double)BytesDone / totalBytes * 100 : 0,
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
    /// The warnings of the files restored: those restored from another copy,
    /// their own having been unreadable or not what was backed up, one line for
    /// each disc whose copies failed (a disc that may be going bad, to be tested,
    /// or a directory set's folder, to be verified) and for each set of discs a
    /// split copy's chunks came off; and those not dated as their sources were.
    /// </summary>
    private static IEnumerable<string> DescribeMadeUp(IEnumerable<Target> restored)
    {
        var done = restored.ToList();
        static string Were(int count) => count == 1 ? "was" : "were";
        foreach (var bad in done.SelectMany(t => t.BadCopiesOn.Select(on => (On: on, Target: t))).GroupBy(b => b.On))
        {
            int count = bad.Select(b => b.Target).Distinct().Count();
            yield return $"{count:N0} file{(count == 1 ? "'s copy" : "s' copies")} on '{bad.Key.Label}' could not be read, "
                + $"or {Were(count)} not what was backed up, and {(count == 1 ? "it was" : "they were")} restored from "
                + (bad.Key.Folder ? "other copies: check that backup folder (Verify integrity)."
                    : "other copies: test that disc (Test Disc).");
        }
        foreach (var bad in done.Where(t => t.BadSplitOn is not null).GroupBy(t => t.BadSplitOn!))
        {
            int count = bad.Count();
            yield return $"{count:N0} split file{(count == 1 ? ", its" : "s, their")} chunks on {bad.Key}, {Were(count)} "
                + $"not what was backed up, and {(count == 1 ? "it was" : "they were")} restored from other copies: "
                + "test those discs (Test Disc).";
        }
        int undated = done.Count(t => t.Undated);
        if (undated > 0)
            yield return $"{undated:N0} file{(undated == 1 ? "" : "s")} could not be dated as {(undated == 1 ? "its source was" : "their sources were")}: "
                + "the destination cannot hold the date recorded, and the next backup will take "
                + $"{(undated == 1 ? "it" : "them")} for changed.";
    }

    /// <summary>Restore <paramref name="target"/>, an empty file, which needs no disc.</summary>
    private static async Task RestoreEmptyAsync(Target target, RestoreRun run)
    {
        run.Ct.ThrowIfCancellationRequested();
        run.Report(target.Record.SourcePath);
        try
        {
            target.Undated = !await RestoredFiles.RestoreVerifiedAsync(target.DestPath, target.Record.Hash ?? "",
                target.Record.SourceLastWriteUtc, temp => RestoredFiles.WriteHashingAsync(temp, [], run.Ct), run.Ct);
            run.Restored(target);
        }
        catch (RestoreDestinationException ex)
        {
            target.FailAtDestination(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            target.Fail(ex.Message, discNotHad: false);
        }
    }

    /// <summary>
    /// One round: restore each of <paramref name="targets"/> from the copy it
    /// has now, disc by disc, each disc read once for its whole files and its
    /// chunks of split files alike: first the discs to be had without asking (in
    /// a drive, a directory set's folder, one given before), one physical disc's
    /// sessions one after another, then those asked for. A split file's chunks
    /// are written into its temporary file as their discs are read, and it is put
    /// in place once whole and checked. Its temporary file is made, its whole
    /// size, when its first chunk is read (not before the whole files read
    /// earlier have their room), and goes as soon as the file is given up, or
    /// however the round ends, a cancel included. One whose chunks do not cover
    /// it end to end is not restored: what they leave out would be zeros.
    /// </summary>
    private async Task RestoreRoundAsync(List<Target> targets, RestoreRun run)
    {
        var work = new Dictionary<int, DiscWork>();
        var temps = new Dictionary<Target, string>();
        // The labels of the discs each split file's chunks were read off.
        var chunkDiscs = new Dictionary<Target, SortedSet<string>>();
        var split = new List<Target>();
        var failedSplit = new HashSet<Target>();
        try
        {
            foreach (var target in targets)
            {
                var copy = target.Copy;
                if (!copy.Record.IsSplit)
                {
                    (await WorkOn(copy.Disc)).Whole.Add(target);
                    continue;
                }
                if (!CoversWhole(copy.Chunks, copy.Record.SizeBytes))
                {
                    target.Fail("its chunks are not all recorded.", discNotHad: false);
                    continue;
                }
                var discs = await run.DiscsOfSetAsync(copy.Disc.BackupSetId, _catalog);
                if (copy.Chunks.FirstOrDefault(c => !discs.ContainsKey(c.DiscId)) is { } stray)
                {
                    target.Fail($"a chunk of it is on a disc the catalog does not have (id {stray.DiscId}).", discNotHad: false);
                    continue;
                }
                split.Add(target);
                foreach (var chunk in copy.Chunks)
                    (await WorkOn(discs[chunk.DiscId])).Chunks.Add((target, chunk));
            }

            var ordered = work.Values
                .OrderBy(w => w.First.SequenceNumber).ThenBy(w => w.First.Id)
                .ThenBy(w => w.Disc.SequenceNumber).ThenBy(w => w.Disc.Id)
                .ToList();
            var later = new List<DiscWork>();
            foreach (var disc in ordered)
            {
                run.Ct.ThrowIfCancellationRequested();
                var (root, why) = await DiscRootAsync(disc, () => FilesOn(disc), run, ask: false);
                if (root is not null)
                    await ReadDiscAsync(disc, root);
                else if (why is not null)
                    FailAll(disc, why);
                else
                    later.Add(disc);
            }
            foreach (var disc in later)
            {
                run.Ct.ThrowIfCancellationRequested();
                // Not asked for only for chunks of files already given up.
                if (disc.Whole.Count == 0 && disc.Chunks.All(c => failedSplit.Contains(c.Target)))
                    continue;
                var (root, why) = await DiscRootAsync(disc, () => FilesOn(disc), run, ask: true);
                if (root is not null)
                    await ReadDiscAsync(disc, root);
                else
                    FailAll(disc, why ?? throw new UnreachableException("A disc asked for, and not had, comes with why."));
            }

            foreach (var target in split)
            {
                if (failedSplit.Contains(target))
                    continue;
                // Each of its chunks' discs was read, or not had, giving it up.
                if (!temps.TryGetValue(target, out var temp))
                {
                    target.Fail("its chunks were not all read.", discNotHad: false);
                    continue;
                }
                try
                {
                    // Written at offsets, in any order: hashed once whole.
                    target.Undated = !await RestoredFiles.MoveIntoPlaceIfRightAsync(temp, target.DestPath,
                        target.Record.Hash ?? "", null, target.Record.SourceLastWriteUtc, run.Ct);
                    run.Restored(target);
                }
                catch (RestoreDestinationException ex)
                {
                    target.FailAtDestination(ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.Fail(ex.Message, discNotHad: false);
                    target.BadSplitOn = string.Join(", ",
                        (chunkDiscs.TryGetValue(target, out var read) ? read : [target.Copy.Disc.Label]).Select(l => $"'{l}'"));
                }
            }
        }
        finally
        {
            foreach (var temp in temps.Values)
                RestoredFiles.ClearTemporary(temp);
        }

        async Task<DiscWork> WorkOn(DiscRecord disc)
        {
            if (!work.TryGetValue(disc.Id, out var w))
                work[disc.Id] = w = new DiscWork(disc, await run.FirstOfAsync(disc, _catalog));
            return w;
        }

        // How many of the round's files left to restore are read off the physical disc disc is a session of.
        int FilesOn(DiscWork disc) => work.Values
            .Where(w => string.Equals(w.Disc.PhysicalDiscKey, disc.Disc.PhysicalDiscKey, StringComparison.OrdinalIgnoreCase))
            .SelectMany(w => w.Whole.Where(t => !t.Done)
                .Concat(w.Chunks.Select(c => c.Target).Where(t => !failedSplit.Contains(t))))
            .Distinct().Count();

        void FailAll(DiscWork disc, string why)
        {
            foreach (var target in disc.Whole)
                target.Fail(why, discNotHad: true);
            foreach (var (target, _) in disc.Chunks)
            {
                target.Fail(why, discNotHad: true);
                GiveUp(target);
            }
        }

        // A split file given up: its temporary file, if made, goes now, its room with it.
        void GiveUp(Target target)
        {
            failedSplit.Add(target);
            if (temps.Remove(target, out var temp))
                RestoredFiles.ClearTemporary(temp);
        }

        async Task ReadDiscAsync(DiscWork disc, string root)
        {
            await RestoreFromAsync(disc.Whole, disc.First, root, run);
            foreach (var (target, chunk) in disc.Chunks)
            {
                run.Ct.ThrowIfCancellationRequested();
                if (failedSplit.Contains(target))
                    continue;
                run.Report(target.Record.SourcePath);
                if (!temps.TryGetValue(target, out var temp))
                {
                    try
                    {
                        // Sized whole at once: its chunks are written at their offsets, in any order.
                        temp = RestoredFiles.PrepareDestination(target.DestPath);
                        temps[target] = temp;
                        await using var fs = DestinationStream.Open(temp, FileMode.CreateNew);
                        fs.SetLength(target.Copy.Record.SizeBytes);
                    }
                    catch (RestoreDestinationException ex)
                    {
                        target.FailAtDestination(ex.Message);
                        GiveUp(target);
                        continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        target.Fail(ex.Message, discNotHad: false);
                        GiveUp(target);
                        continue;
                    }
                }
                string chunkPath = Path.Combine(root, chunk.DiscFilename);
                if (!chunkDiscs.TryGetValue(target, out var read))
                    chunkDiscs[target] = read = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                read.Add(disc.First.Label);
                try
                {
                    if (!File.Exists(chunkPath))
                        throw new FileNotFoundException($"Chunk file not found: {chunkPath}", chunkPath);
                    await using var chunkStream = RestoredFiles.OpenRead(chunkPath);
                    await using var destStream = DestinationStream.Open(temp, FileMode.Open);
                    destStream.Seek(chunk.Offset, SeekOrigin.Begin);
                    await chunkStream.CopyToAsync(destStream, run.Ct);
                }
                catch (RestoreDestinationException ex)
                {
                    target.FailAtDestination(ex.Message);
                    GiveUp(target);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    target.CopyFailed(disc.First, $"chunk {chunk.Sequence} on '{disc.First.Label}' cannot be read: {ex.Message}");
                    GiveUp(target);
                }
            }
        }
    }

    /// <summary>
    /// The root the files of <paramref name="work"/>'s disc are at,
    /// <paramref name="files"/> (counted only to ask) of the restore's files
    /// being on its physical disc: a root given for that disc before, if it
    /// still holds it (<see cref="DiscIdentity.Holds"/>); a disc mounted that
    /// is it (or a directory set's folder); else, <paramref name="ask"/>ing and
    /// with a way to ask, one the user gives, by the disc's first session's label
    /// (a multisession disc's others name no disc), a disc given that names
    /// another, or a folder that cannot be read or holds none of its files, asked
    /// for again, saying so (the same wrong disc given twice, it is given up; a
    /// root given again with another disc in it is another answer).
    /// Null when it is not had: with why if it will not be (skipped, or not to be
    /// found), the physical disc then not looked for or asked for again; without,
    /// when not mounted and not asked for yet.
    /// </summary>
    private async Task<(string? Root, string? Why)> DiscRootAsync(DiscWork work, Func<int> files, RestoreRun run, bool ask)
    {
        var disc = work.Disc;
        string label = work.First.Label;
        string key = disc.PhysicalDiscKey;
        var samples = work.Samples;
        if (run.NotHad.TryGetValue(key, out var why))
            return (null, why);
        if (run.Given.TryGetValue(key, out var given) && Directory.Exists(given)
            && DiscIdentity.Holds(disc.PhysicalDiscId, label, samples, given, DiscIdentity.VolumeLabelOf(given)) is null)
            return (given, null);
        var (root, refused) = await FindDiscRootAsync(disc, label, samples, run.CurrentDestinations, run.Ct);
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
            why = refused
                ?? (LooksLikeDirectoryPath(disc.Label)
                    ? $"Backup folder not found: '{disc.Label}'. The backup data may have been moved or deleted."
                    : $"Could not find mounted disc '{label}'.");
            run.NotHad[key] = why;
            return (null, why);
        }

        // What was wrong with what was given; what the drives hold, the
        // requester sees for itself (the app's prompt looks, and says).
        string? problem = null;
        (string Root, string? Identity, string? VolumeLabel)? lastWrong = null;
        while (true)
        {
            run.Report($"Please insert disc: {label}");
            string? answer = await run.RequestDisc!(
                new DiscNeeded(label, disc.PhysicalDiscId, files(), samples, problem), run.Ct);
            if (answer is null)
            {
                why = $"Disc '{label}' was not inserted.";
                break;
            }
            bool readable = Directory.Exists(answer);
            string? volumeLabel = readable ? DiscIdentity.VolumeLabelOf(answer) : null;
            string? identity = null;
            string? wrong = readable
                ? DiscIdentity.Holds(disc.PhysicalDiscId, label, samples, answer, volumeLabel, out identity)
                : $"{answer} cannot be read.";
            if (wrong is null)
            {
                run.Given[key] = answer;
                return (answer, null);
            }
            (string Root, string? Identity, string? VolumeLabel) answered = (answer, identity, volumeLabel);
            if (lastWrong is { } last && string.Equals(last.Root, answered.Root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(last.Identity, answered.Identity, StringComparison.OrdinalIgnoreCase)
                && string.Equals(last.VolumeLabel, answered.VolumeLabel, StringComparison.OrdinalIgnoreCase))
            {
                why = wrong;
                break;
            }
            problem = wrong;
            lastWrong = answered;
        }
        run.NotHad[key] = why;
        return (null, why);
    }

    /// <summary>
    /// Restore each of <paramref name="targets"/>, whole-file copies, from its
    /// copy, on the disc <paramref name="disc"/> (its first session) at <paramref name="root"/>.
    /// </summary>
    private async Task RestoreFromAsync(IEnumerable<Target> targets, DiscRecord disc, string root, RestoreRun run)
    {
        foreach (var target in targets)
        {
            run.Ct.ThrowIfCancellationRequested();
            run.Report(target.Record.SourcePath);
            var copy = target.Copy.Record;
            int setId = target.Copy.Disc.BackupSetId;
            try
            {
                // A .fileref stores no bytes: its content is a plain copy
                // elsewhere in the tree, found through the catalog by hash.
                target.Undated = !await RestoredFiles.RestoreVerifiedAsync(target.DestPath, target.Record.Hash ?? "",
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
                target.FailAtDestination(ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                target.CopyFailed(disc, ex.Message);
            }
        }
    }

    /// <summary>
    /// Move <paramref name="target"/> to its next copy: another the set has of
    /// its content (by its hash, in any form: plain, zipped, split; at any path,
    /// a consolidation's, a replacement disc's, the original's; without a hash,
    /// its own version's at its path), the newest first, passing over those
    /// tried and those on physical discs not to be had. False when it has none
    /// left, or its destination failed.
    /// </summary>
    private async Task<bool> NextCopyAsync(Target target, RestoreRun run)
    {
        if (target.DestinationFailed)
            return false;
        int setId = target.Copy.Disc.BackupSetId;
        if (target.Others is null)
        {
            string hash = target.Record.Hash ?? "";
            target.Others = hash.Length > 0
                ? await run.CopiesOfAsync(setId, hash, _catalog)
                : (await _catalog.GetFileRecordsByPathAsync(setId, target.Record.SourcePath, run.Ct))
                    .Where(r => !r.IsDeleted && !r.IsFileRef && r.Version == target.Record.Version)
                    .OrderByDescending(r => r.Id).ToList();
        }
        var discs = await run.DiscsOfSetAsync(setId, _catalog);
        foreach (var other in target.Others)
        {
            if (target.Tried.Contains(other.Id) || !discs.TryGetValue(other.DiscId, out var disc)
                || run.NotHad.ContainsKey(disc.PhysicalDiscKey))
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
        // Named as it is asked for: by the label written on it, its first session's.
        string carried = disc.FirstSessionAmong(await _catalog.GetDiscsForBackupSetAsync(disc.BackupSetId, ct)).Label;
        if (DiscIdentity.RefusedByIdentity(disc.PhysicalDiscId, carried, discRoot,
                isDrive: DiscIdentity.VolumeLabelOf(discRoot) is not null) is { } why)
            throw new WrongDiscException(carried, why);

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
    private async Task<(string? Root, string? Refused)> FindDiscRootAsync(
        DiscRecord disc, string label, IReadOnlyList<string> samples, Dictionary<int, string?> currentDestinations,
        CancellationToken ct)
    {
        var (root, refused) = FindDiscRoot(disc, label, samples);
        if (root is not null || refused is not null)
            return (root, refused);
        if (disc.MediaType != MediaType.Directory && !LooksLikeDirectoryPath(disc.Label))
            return (null, null);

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

        return (current is not null && Directory.Exists(current) ? current : null, null);
    }

    /// <summary>
    /// The mounted disc, or directory backup target, <paramref name="disc"/>
    /// records: a drive's whose disc holds it (<see cref="DiscIdentity.Holds"/>,
    /// by its identity, <paramref name="samples"/> of the paths read off it, and
    /// <paramref name="label"/>, the one the disc carries); or why a disc that
    /// could be taken for it (its label's, or naming it) is not it.
    /// </summary>
    private static (string? Root, string? Refused) FindDiscRoot(
        DiscRecord disc, string label, IReadOnlyList<string> samples)
    {
        // For directory-mode backups, the label IS the target directory path.
        if (Directory.Exists(disc.Label))
            return (disc.Label, null);

        string? refused = null;
        foreach (var (root, volumeLabel) in DiscIdentity.MountedDiscs())
        {
            if (DiscIdentity.Holds(disc.PhysicalDiscId, label, samples, root, volumeLabel, out var identity) is not { } why)
                return (root, null);
            if (refused is null && DiscIdentity.CouldBeTakenFor(disc.PhysicalDiscId, label, identity, volumeLabel))
                refused = why;
        }
        return (null, refused);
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
