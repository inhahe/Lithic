// Regression test for "while the Worker reads a file, no other program can
// rename or delete it" (known-issues.md, 2026-11-22). git gc in a backed-up
// folder failed every time: git renames each pack file into place the moment it
// is written, and the Worker, which had just seen the new file, was reading it
// through a handle that did not share delete access. Editors that save by
// renaming a new file over the old one failed the same way.
//
// Each case changes a source file WHILE the backup is reading it, from the
// backup's own progress callback, which runs inside the read loop:
//   1. renames it (as git does its packs);
//   2. deletes it;
//   3. replaces it by renaming a new file over it (as editors save);
//   4. writes to it in place (as a log is written);
//   5. writes to it, then renames a new file over it, in the same read: the
//      write's oplock break must be acknowledged, or the rename waits for the
//      read to end;
//   6. renames a file on which no oplock can be taken, since another program
//      holds a byte-range lock on it, as databases do: only delete sharing lets
//      that rename through.
// Each change must succeed at once. A file renamed, deleted or replaced is let
// go (SourceFile): the renamed and the deleted are left to later scans, the
// replaced is backed up as it now is, in the same run; the written one is read
// on and backed up; the one with no oplock is read on, renamed or not.
//
// The cases run three times: on the copy path (no dedup, so a new file is hashed
// as it is copied); on the hash-first path (file dedup on, and the files share
// one size, so each is read whole to be hashed before anything is written); and
// with block dedup, streaming, where the changes come during the pre-pass's read
// (a file let go there must be started again from a fresh look), and two more
// files are changed between the pre-pass's read and the main loop's: what is
// stored, and recorded, must be what the second read found - each block named by
// its own bytes, the plain copy's hash its own.
//
// Then SourceFile.ReadAsync, which every one-shot read of a source file goes
// through (disc staging, zips, the estimator): read Unchanging, a file a program
// opens to write, or renames another over, is let go at once and read again.
//
// Mutation runs, each of which must make this harness FAIL:
//   - ReadOplock.TryTake returning null (no oplock): the replaces fail;
//   - SourceFileSharing.WhileInUse back to FileShare.ReadWrite: the file with no
//     oplock can't be renamed (with an oplock, the rename's sharing violation
//     breaks it, and the read lets go);
//   - ReadOplock.OnRequestEnded not acknowledging a write's break: the rename
//     over the written draft is held back; not taking a new oplock: it fails;
//   - oplock requests issued on the calling thread, not one that never exits:
//     the read opened on a thread gone since can't be renamed over;
//   - the manifest describing the pre-pass's read, not the main loop's, or the
//     plain copy recording the hash the earlier read took: the between-reads
//     checks;
//   - the pre-pass's catch swallowing a let-go: the run fails its renamed and
//     deleted files.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using LithicBackup.Core;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Harness;
using LithicBackup.Infrastructure.Data;
using LithicBackup.Infrastructure.Deduplication;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "  ✓ " : "  ✗ FAIL: ") + msg);
    if (!cond) failures++;
}

string root = ScratchFolder.Create("lithic_rename_read_");
var repos = new List<SqliteCatalogRepository>();
// Changes held back by a read finish when it lets go; all are awaited before
// the scratch folder goes.
var heldBack = new List<Task>();

await RunCasesAsync("copy_path", Mode.Copy);
await RunCasesAsync("hash_first_path", Mode.HashFirst);
await RunCasesAsync("block_dedup_path", Mode.BlockDedup);
await ReadAgainCasesAsync();

try { await Task.WhenAll(heldBack); } catch { /* each was reported where it was made */ }
foreach (var repo in repos)
    repo.Dispose();
Check(ScratchFolder.Delete(root), $"the harness leaves no scratch folder behind ({root})");

Console.WriteLine();
if (failures == 0)
{
    Console.WriteLine("ALL PASS");
    return 0;
}
Console.WriteLine($"{failures} CHECK(S) FAILED");
return 1;

// Make a change from another thread, and say how it went: "ok" if it was done
// within 2 s. A change held back by a read would wait for that read to end,
// and the read, here, for this callback: so it is left to finish later.
string MakeAtOnce(Action change)
{
    var task = Task.Run(change);
    heldBack.Add(task);
    try
    {
        return task.Wait(TimeSpan.FromSeconds(2)) ? "ok" : "held back for over 2 s";
    }
    catch (AggregateException ex)
    {
        var inner = ex.InnerException!;
        return $"{inner.GetType().Name}: {inner.Message}";
    }
}

async Task RunCasesAsync(string label, Mode mode)
{
    Console.WriteLine($"=== {label} ===");
    string dir = Path.Combine(root, label);
    string source = Path.Combine(dir, "src");
    string target = Path.Combine(dir, "dst");
    Directory.CreateDirectory(source);
    Directory.CreateDirectory(target);

    var repo = new SqliteCatalogRepository(Path.Combine(dir, "catalog.db"));
    repos.Add(repo);
    var svc = new DirectoryBackupService(repo, new FileScanner(repo), new VersionRetentionService(repo),
        dedup: mode == Mode.BlockDedup ? new BlockDeduplicationEngine() : null);
    var set = await repo.CreateBackupSetAsync(new BackupSet
    {
        Name = label,
        SourceRoots = new List<string> { source },
        CreatedUtc = DateTime.UtcNow,
        DefaultMediaType = MediaType.Directory,
    });
    const int BlockSize = 64 * 1024;
    BackupJob Job() => new()
    {
        BackupSetId = set.Id,
        Sources = { new SourceSelection { Path = source, IsDirectory = true, IsSelected = true } },
        EnableFileDeduplication = mode == Mode.HashFirst,
        EnableDeduplication = mode == Mode.BlockDedup,
        DeduplicationBlockSize = BlockSize,
        // Block dedup streams: the pre-pass reads each file without keeping it,
        // and the main loop reads it again.
        MemoryBudget = mode == Mode.BlockDedup
            ? new MemoryBudgetOptions { Mode = MemoryBudgetMode.Fixed, FixedGb = 0 }
            : null,
        TargetDirectory = target,
        ZipMode = ZipMode.None,
    };

    // Files of one size, each its own content: big enough that the read
    // reports progress several times (every MB) before it ends.
    const int Size = 8 * 1024 * 1024;
    string P(string name) => Path.Combine(source, name);
    string renamed = P("pack.tmp"), renamedTo = P("pack-final.pack");
    string deleted = P("gone.bin"), replaced = P("doc.txt"), written = P("app.log");
    string draft = P("draft.txt"), locked = P("note.knt"), lockedTo = P("note-moved.knt");
    string dupA = P("dup-a.bin"), dupB = P("dup-b.bin"), edited = P("edited.bin");

    var original = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    foreach (string path in new[] { renamed, deleted, replaced, written, draft, locked })
        original[path] = RandomBytes(Size);
    if (mode == Mode.BlockDedup)
    {
        // dup-b shares its first block with dup-a, so both are stored as
        // .dedup manifests; edited.bin shares nothing, so it is a plain copy.
        original[dupA] = RandomBytes(Size);
        original[dupB] = [.. original[dupA].AsSpan(0, BlockSize), .. RandomBytes(Size - BlockSize)];
        original[edited] = RandomBytes(Size);
    }
    foreach (var (path, content) in original)
        await File.WriteAllBytesAsync(path, content);
    byte[] newDoc = RandomBytes(Size / 2);
    byte[] newDraft = RandomBytes(Size / 3);
    byte[] logLine = "a line written while the file was being read\n"u8.ToArray();

    void Append(string path)
    {
        using var log = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        log.Seek(0, SeekOrigin.End);
        log.Write(logLine);
    }
    void RenameOver(string path, byte[] content)
    {
        string fresh = path + ".new";
        File.WriteAllBytes(fresh, content);
        File.Move(fresh, path, overwrite: true);
    }

    // Each change's steps, made one per progress report during the read. The
    // file no oplock can be taken on is renamed during the main loop's read:
    // renamed between the pre-pass and the main loop, it would be a file gone
    // since the scan, a failure as it always was.
    var changes = new Dictionary<string, (string What, Action[] Steps, bool MainLoopOnly)>(StringComparer.OrdinalIgnoreCase)
    {
        [renamed] = ("renamed", [() => File.Move(renamed, renamedTo)], false),
        [deleted] = ("deleted", [() => File.Delete(deleted)], false),
        [replaced] = ("replaced by a new file renamed over it", [() => RenameOver(replaced, newDoc)], false),
        [written] = ("written to", [() => Append(written)], false),
        [draft] = ("written to and then replaced by a new file renamed over it",
                   [() => Append(draft), () => RenameOver(draft, newDraft)], false),
        [locked] = ("renamed, with no oplock (another program holds a byte-range lock on it)",
                    [() => File.Move(locked, lockedTo)], mode == Mode.BlockDedup),
    };
    // Changes between the pre-pass's read and the main loop's (block dedup):
    // made at the main loop's first report for the file, before it reads it.
    var betweenReads = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);
    if (mode == Mode.BlockDedup)
    {
        // Overwrite part of a block in place: dup-b's second (its own), and
        // edited.bin's middle.
        void Overwrite(string path, long offset)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(offset, SeekOrigin.Begin);
            f.Write(RandomBytes(100));
        }
        betweenReads[dupB] = () => Overwrite(dupB, BlockSize + 10);
        betweenReads[edited] = () => Overwrite(edited, Size / 2);
    }

    // What each step came to; whether each between-reads change was made.
    var outcomes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var madeBetween = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var duringRead = new InlineProgress(p =>
    {
        if (p.CurrentFile is not { } file)
            return;
        bool mainLoop = p.PhaseFilesTotal == 0;
        if (mainLoop && p.CurrentFileBytesWritten == 0 && betweenReads.Remove(file, out var edit))
        {
            edit();
            madeBetween.Add(file);
            return;
        }
        if (!changes.TryGetValue(file, out var change) || (change.MainLoopOnly && !mainLoop))
            return;
        if (p.CurrentFileBytesWritten <= 0 || p.CurrentFileBytesWritten >= p.CurrentFileTotalBytes)
            return;   // only while the read is under way
        if (!outcomes.TryGetValue(file, out var done))
            outcomes[file] = done = [];
        if (done.Count < change.Steps.Length)
            done.Add(MakeAtOnce(change.Steps[done.Count]));
    });

    BackupResult first;
    // The program holding note.knt: open for writing, sharing everything, with a
    // shared byte-range lock on its first byte, which others may still read.
    // (Measured: a lock within the file refuses an oplock; one past its end
    // doesn't.)
    using (var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
    {
        if (!ByteRangeLock.TakeShared(holder.SafeFileHandle, 0, 1))
            throw new IOException("could not lock note.knt's first byte");
        first = await svc.ExecuteAsync(Job(), target, null, duringRead, CancellationToken.None);
    }
    Check(first.Success, "the run during which the files changed succeeded, failing none"
        + (first.Success ? "" : $" [failed: {string.Join("; ", first.FailedFiles.Select(f => $"{Path.GetFileName(f.Path)}: {f.Error}"))}]"));

    foreach (var (path, change) in changes)
    {
        var done = outcomes.GetValueOrDefault(path) ?? [];
        string detail = done.Count < change.Steps.Length
            ? $" [{change.Steps.Length - done.Count} step(s) never tried: too little progress came during the read]"
            : done.All(o => o == "ok") ? "" : $" [{string.Join("; ", done)}]";
        Check(done.Count == change.Steps.Length && done.All(o => o == "ok"),
            $"{Path.GetFileName(path)} could be {change.What} at once while it was being read{detail}");
    }

    async Task<FileRecord?> RecordAsync(string path) =>
        (await repo.GetFileRecordsByPathAsync(set.Id, path)).OrderByDescending(r => r.Version).FirstOrDefault();
    async Task<bool> StoredHoldsAsync(FileRecord? record, byte[] content) =>
        record is not null && record.Hash == Sha(content) && record.SizeBytes == content.Length
        && Path.Combine(target, record.DiscPath) is var stored && File.Exists(stored)
        && Sha(await StoredContentAsync(stored, record)) == Sha(content);
    async Task<byte[]> StoredContentAsync(string stored, FileRecord record)
    {
        if (record.IsFileRef)   // a duplicate: the bytes are at its content's plain copy
            return await File.ReadAllBytesAsync(Path.Combine(target,
                JsonSerializer.Deserialize<FileRefManifest>(await File.ReadAllTextAsync(stored))!.ContentPath));
        if (!record.IsDeduped)
            return await File.ReadAllBytesAsync(stored);
        var manifest = JsonSerializer.Deserialize<DedupManifest>(await File.ReadAllTextAsync(stored))!;
        var content = new List<byte>();
        foreach (string h in manifest.BlockHashes)
            content.AddRange(await File.ReadAllBytesAsync(Path.Combine(target, "_blocks", h + ".blk")));
        return [.. content];
    }

    Check(await RecordAsync(renamed) is null, "pack.tmp, renamed while read, was let go: no record of it");
    Check(await RecordAsync(deleted) is null, "gone.bin, deleted while read, was let go: no record of it");
    var doc = await RecordAsync(replaced);
    Check(doc is { Version: 1 } && await StoredHoldsAsync(doc, newDoc),
        "doc.txt, replaced while read, was backed up as it now is, in the same run");
    // The line was appended while the read was under way: the copy has it or
    // not, depending on whether the read had reached the old end; either is
    // the whole file as it was at some moment.
    var log = await RecordAsync(written);
    Check(log is { Version: 1 }
          && (await StoredHoldsAsync(log, original[written])
              || await StoredHoldsAsync(log, [.. original[written], .. logLine])),
        "app.log, written to while read, was read on and backed up");
    Check(await StoredHoldsAsync(await RecordAsync(draft), newDraft),
        "draft.txt, written to and then replaced while read, was backed up as it now is");
    Check(await StoredHoldsAsync(await RecordAsync(locked), original[locked]),
        "note.knt, renamed while read with no oplock, was read on and backed up as it was");

    if (mode == Mode.BlockDedup)
    {
        Check(madeBetween.SetEquals(betweenReads.Keys.Concat(madeBetween)) && madeBetween.Count == 2,
            "dup-b.bin and edited.bin were changed between the pre-pass's read and the main loop's");
        var b = await RecordAsync(dupB);
        Check(b is { IsDeduped: true } && await StoredHoldsAsync(b, await File.ReadAllBytesAsync(dupB)),
            "dup-b.bin, changed between the reads, is stored as .dedup holding what the second read found");
        Check(await StoredHoldsAsync(await RecordAsync(edited), await File.ReadAllBytesAsync(edited)),
            "edited.bin, changed between the reads, is a plain copy recorded with its own hash");
        var misnamed = Directory.EnumerateFiles(Path.Combine(target, "_blocks"), "*.blk")
            .Where(f => Sha(File.ReadAllBytes(f)) != Path.GetFileNameWithoutExtension(f))
            .Select(Path.GetFileName).ToList();
        Check(misnamed.Count == 0, "every stored block holds the bytes its name says"
            + (misnamed.Count == 0 ? "" : $" [not: {string.Join(", ", misnamed)}]"));
    }

    // The next run sees what changed.
    var second = await svc.ExecuteAsync(Job(), target, null, null, CancellationToken.None);
    Check(second.Success, "a second run succeeded"
        + (second.Success ? "" : $" [failed: {string.Join("; ", second.FailedFiles.Select(f => $"{Path.GetFileName(f.Path)}: {f.Error}"))}]"));
    Check(await StoredHoldsAsync(await RecordAsync(renamedTo), original[renamed]),
        "the renamed file is backed up under its new name");
    Check(await StoredHoldsAsync(await RecordAsync(lockedTo), original[locked]),
        "the file renamed with no oplock is backed up under its new name");
    var docAgain = await RecordAsync(replaced);
    Check(docAgain is { Version: 1 },
        "doc.txt needed no second version: what was recorded is what is there");
    Console.WriteLine();
}

// SourceFile.ReadAsync: an Unchanging read let go is read again.
async Task ReadAgainCasesAsync()
{
    Console.WriteLine("=== SourceFile.ReadAsync, unchanging ===");
    string dir = Path.Combine(root, "read_again");
    Directory.CreateDirectory(dir);
    const int Size = 4 * 1024 * 1024;

    // Read the file whole through ReadAsync, making `change` once 1 MB into the
    // first read; returns the bytes read, how many reads it took, and how the
    // change went.
    async Task<(byte[] Read, int Reads, string Change)> ReadChangingAsync(string path, Action change)
    {
        int reads = 0;
        string outcome = "never made";
        byte[] read = await SourceFile.ReadAsync(path, SourceFileSharing.Unchanging, async stream =>
        {
            reads++;
            using var ms = new MemoryStream();
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (reads == 1 && outcome == "never made" && ms.Length >= 1024 * 1024)
                    outcome = MakeAtOnce(change);
            }
            return ms.ToArray();
        }, CancellationToken.None);
        return (read, reads, outcome);
    }

    string w = Path.Combine(dir, "settings.dat");
    await File.WriteAllBytesAsync(w, RandomBytes(Size));
    var (wRead, wReads, wChange) = await ReadChangingAsync(w, () =>
    {
        using var f = new FileStream(w, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        f.Write(RandomBytes(100));
    });
    Check(wChange == "ok", $"its program could open it to write at once while it was read unchanging [{wChange}]");
    Check(wReads == 2 && Sha(wRead) == Sha(await File.ReadAllBytesAsync(w)),
        $"the read let it go and read it again as the program left it ({wReads} reads)");

    string r = Path.Combine(dir, "page.html");
    await File.WriteAllBytesAsync(r, RandomBytes(Size));
    byte[] fresh = RandomBytes(Size / 2);
    var (rRead, rReads, rChange) = await ReadChangingAsync(r, () =>
    {
        File.WriteAllBytes(r + ".new", fresh);
        File.Move(r + ".new", r, overwrite: true);
    });
    Check(rChange == "ok", $"a new file could be renamed over it at once while it was read unchanging [{rChange}]");
    Check(rReads == 2 && Sha(rRead) == Sha(fresh), $"the read let it go and read the new file ({rReads} reads)");

    // Taken every time: let go SourceFile.MaxStartsOver times, then a failure.
    string c = Path.Combine(dir, "churn.bin");
    await File.WriteAllBytesAsync(c, RandomBytes(Size));
    int churnReads = 0;
    Exception? thrown = null;
    try
    {
        await SourceFile.ReadAsync(c, SourceFileSharing.Unchanging, async stream =>
        {
            churnReads++;
            var buf = new byte[64 * 1024];
            long total = 0;
            int n;
            bool changed = false;
            while ((n = await stream.ReadAsync(buf)) > 0)
            {
                total += n;
                if (!changed && total >= 1024 * 1024)
                {
                    changed = true;
                    MakeAtOnce(() =>
                    {
                        File.WriteAllBytes(c + ".new", RandomBytes(Size));
                        File.Move(c + ".new", c, overwrite: true);
                    });
                }
            }
            return total;
        }, CancellationToken.None);
    }
    catch (Exception ex)
    {
        thrown = ex;
    }
    Check(thrown is SourceFileWantedException && churnReads == SourceFile.MaxStartsOver + 1,
        $"a file taken at every read is read {SourceFile.MaxStartsOver + 1} times, then fails as let go "
        + $"({churnReads} reads, {thrown?.GetType().Name ?? "no exception"})");

    // Opened on a thread that has exited since, as a thread-pool thread does
    // once it has been idle a while: the oplock must still be there, with no
    // read since that could ask for it again. (Windows cancels a request when
    // the thread that issued it exits.)
    async Task RenameOverAsync(string label, Stream stream, string path)
    {
        byte[] fresh = RandomBytes(Size / 4);
        string renameOver = MakeAtOnce(() =>
        {
            File.WriteAllBytes(path + ".new", fresh);
            File.Move(path + ".new", path, overwrite: true);
        });
        Check(renameOver == "ok", $"{label}, still lets go for a rename over it [{renameOver}]");
        var buf = new byte[64 * 1024];
        Exception? afterwards = null;
        try { while (await stream.ReadAsync(buf) > 0) { } }
        catch (Exception ex) { afterwards = ex; }
        Check(afterwards is SourceFileWantedException,
            $"and the read under way says so ({afterwards?.GetType().Name ?? "it read on"})");
    }
    Stream OpenOnAThreadThatExits(string path)
    {
        Stream? opened = null;
        var opener = new Thread(() =>
        {
            opened = SourceFile.OpenRead(path, SourceFileSharing.WhileInUse);
            opened.ReadExactly(new byte[64 * 1024]);
        });
        opener.Start();
        opener.Join();
        Thread.Sleep(300);
        return opened!;
    }

    string idx = Path.Combine(dir, "pack.idx");
    await File.WriteAllBytesAsync(idx, RandomBytes(Size));
    await using (var stream = OpenOnAThreadThatExits(idx))
        await RenameOverAsync("a read opened on a thread that has exited", stream, idx);

    // Then written to: the oplock is taken again after the write's break.
    string log = Path.Combine(dir, "pack.log");
    await File.WriteAllBytesAsync(log, RandomBytes(Size));
    await using (var stream = OpenOnAThreadThatExits(log))
    {
        var writer = new Thread(() =>
        {
            using var f = new FileStream(log, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            f.Write(RandomBytes(100));
        });
        writer.Start();
        writer.Join();
        await Task.Delay(300);   // the break is seen, and the oplock taken again
        await RenameOverAsync("a read written to since", stream, log);
    }
    Console.WriteLine();
}

static byte[] RandomBytes(int count)
{
    var bytes = new byte[count];
    RandomNumberGenerator.Fill(bytes);
    return bytes;
}

static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

enum Mode { Copy, HashFirst, BlockDedup }

static class ByteRangeLock
{
    /// <summary>A shared lock on <paramref name="length"/> bytes at <paramref name="offset"/>, held until the handle closes.</summary>
    public static bool TakeShared(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, long length)
    {
        var overlapped = new System.Threading.NativeOverlapped
        {
            OffsetLow = (int)offset,
            OffsetHigh = (int)(offset >> 32),
        };
        return LockFileEx(handle, 0, 0, (uint)length, (uint)(length >> 32), ref overlapped);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool LockFileEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint flags,
        uint reserved, uint lengthLow, uint lengthHigh, ref System.Threading.NativeOverlapped overlapped);
}

/// <summary>Progress delivered on the reporting thread, at once: here, inside the backup's read loop.</summary>
sealed class InlineProgress(Action<BackupProgress> report) : IProgress<BackupProgress>
{
    public void Report(BackupProgress value) => report(value);
}
