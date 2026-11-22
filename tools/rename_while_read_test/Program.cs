// Regression test for "while the Worker reads a file, no other program can
// rename or delete it" (known-issues.md, 2026-11-22). git gc in a backed-up
// folder failed every time: git renames each pack file into place the moment it
// is written, and the Worker, which had just seen the new file, was reading it
// through a handle that did not share delete access. Editors that save by
// renaming a new file over the old one failed the same way.
//
// Each case changes a source file WHILE the backup is reading it, from the
// backup's own per-file progress callback, which runs inside the read loop:
//   1. renames it (as git does its packs);
//   2. deletes it;
//   3. replaces it by renaming a new file over it (as editors save);
//   4. writes to it in place (as a log is written);
// and a fifth file is held open for writing by another handle throughout, so
// that no oplock is granted on it (as KeyNote NF holds its notes).
// Each change must succeed at once. A file renamed, deleted or replaced is let
// go (SourceFile): the renamed and the deleted are left to later scans, the
// replaced is backed up as it now is, in the same run; the written one is read
// on and backed up; the held one is backed up as it is. The cases run twice: on
// the copy path (no dedup, so a new file is hashed as it is copied) and on the
// hash-first path (file dedup on, and the files share one size, so each is read
// whole to be hashed before anything is written).
//
// Mutation runs: with SourceFileSharing.WhileInUse back to FileShare.ReadWrite
// the rename and the delete fail; with ReadOplock.TryRequest returning null the
// rename over the file fails. Either way this harness must FAIL.

using System.Security.Cryptography;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Harness;
using LithicBackup.Infrastructure.Data;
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

await RunCasesAsync("copy_path", fileDedup: false);
await RunCasesAsync("hash_first_path", fileDedup: true);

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

async Task RunCasesAsync(string label, bool fileDedup)
{
    Console.WriteLine($"=== {label} ===");
    string dir = Path.Combine(root, label);
    string source = Path.Combine(dir, "src");
    string target = Path.Combine(dir, "dst");
    Directory.CreateDirectory(source);
    Directory.CreateDirectory(target);

    var repo = new SqliteCatalogRepository(Path.Combine(dir, "catalog.db"));
    repos.Add(repo);
    var svc = new DirectoryBackupService(repo, new FileScanner(repo), new VersionRetentionService(repo));
    var set = await repo.CreateBackupSetAsync(new BackupSet
    {
        Name = label,
        SourceRoots = new List<string> { source },
        CreatedUtc = DateTime.UtcNow,
        DefaultMediaType = MediaType.Directory,
    });
    BackupJob Job() => new()
    {
        BackupSetId = set.Id,
        Sources = { new SourceSelection { Path = source, IsDirectory = true, IsSelected = true } },
        EnableFileDeduplication = fileDedup,
        EnableDeduplication = false,
        TargetDirectory = target,
        ZipMode = ZipMode.None,
    };

    // Files of one size, each its own content: big enough that the read
    // reports progress several times (every MB) before it ends.
    const int Size = 8 * 1024 * 1024;
    string renamed = Path.Combine(source, "pack.tmp");
    string renamedTo = Path.Combine(source, "pack-final.pack");
    string deleted = Path.Combine(source, "gone.bin");
    string replaced = Path.Combine(source, "doc.txt");
    string written = Path.Combine(source, "app.log");
    string held = Path.Combine(source, "note.knt");
    var original = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    foreach (string path in new[] { renamed, deleted, replaced, written, held })
    {
        original[path] = RandomBytes(Size);
        await File.WriteAllBytesAsync(path, original[path]);
    }
    byte[] newDoc = RandomBytes(Size / 2);
    byte[] logLine = "a line written while the file was being read\n"u8.ToArray();

    var changes = new Dictionary<string, (string What, Action Make)>(StringComparer.OrdinalIgnoreCase)
    {
        [renamed] = ("renamed", () => File.Move(renamed, renamedTo)),
        [deleted] = ("deleted", () => File.Delete(deleted)),
        [replaced] = ("replaced by a new file renamed over it", () =>
        {
            string fresh = replaced + ".new";
            File.WriteAllBytes(fresh, newDoc);
            File.Move(fresh, replaced, overwrite: true);
        }),
        [written] = ("written to", () =>
        {
            using var log = new FileStream(written, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            log.Seek(0, SeekOrigin.End);
            log.Write(logLine);
        }),
    };
    // What each change came to, and how long it took: a change held back by
    // the backup's read would take as long as the read.
    var outcomes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var duringRead = new InlineProgress(p =>
    {
        if (p.CurrentFile is not { } file || outcomes.ContainsKey(file) || !changes.TryGetValue(file, out var change))
            return;
        if (p.CurrentFileBytesWritten <= 0 || p.CurrentFileBytesWritten >= p.CurrentFileTotalBytes)
            return;   // only while the read is under way
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            change.Make();
            outcomes[file] = clock.ElapsedMilliseconds < 1000 ? "ok" : $"took {clock.ElapsedMilliseconds} ms";
        }
        catch (Exception ex)
        {
            outcomes[file] = $"{ex.GetType().Name}: {ex.Message}";
        }
    });

    BackupResult first;
    // KeyNote NF's way: open for writing, the whole time.
    using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        first = await svc.ExecuteAsync(Job(), target, null, duringRead, CancellationToken.None);
    Check(first.Success, "the run during which the files changed succeeded, failing none"
        + (first.Success ? "" : $" [failed: {string.Join("; ", first.FailedFiles.Select(f => $"{Path.GetFileName(f.Path)}: {f.Error}"))}]"));

    foreach (var (path, change) in changes)
    {
        string detail = !outcomes.TryGetValue(path, out var outcome) ? " [never tried: no progress came during the read]"
            : outcome == "ok" ? "" : $" [{outcome}]";
        Check(outcome == "ok", $"{Path.GetFileName(path)} could be {change.What} at once while it was being read{detail}");
    }

    async Task<FileRecord?> RecordAsync(string path) =>
        (await repo.GetFileRecordsByPathAsync(set.Id, path)).OrderByDescending(r => r.Version).FirstOrDefault();
    async Task<bool> StoredHoldsAsync(FileRecord? record, byte[] content) =>
        record is not null && record.Hash == Sha(content) && record.SizeBytes == content.Length
        && Path.Combine(target, record.DiscPath) is var stored && File.Exists(stored)
        && Sha(await File.ReadAllBytesAsync(stored)) == Sha(content);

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
    Check(await StoredHoldsAsync(await RecordAsync(held), original[held]),
        "note.knt, held open for writing throughout (no oplock), was backed up as it is");

    // The next run sees what changed.
    var second = await svc.ExecuteAsync(Job(), target, null, null, CancellationToken.None);
    Check(second.Success, "a second run succeeded");
    Check(await StoredHoldsAsync(await RecordAsync(renamedTo), original[renamed]),
        "the renamed file is backed up under its new name");
    var docAgain = await RecordAsync(replaced);
    Check(docAgain is { Version: 1 },
        "doc.txt needed no second version: what was recorded is what is there");
    Console.WriteLine();
}

static byte[] RandomBytes(int count)
{
    var bytes = new byte[count];
    RandomNumberGenerator.Fill(bytes);
    return bytes;
}

static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

/// <summary>Progress delivered on the reporting thread, at once: here, inside the backup's read loop.</summary>
sealed class InlineProgress(Action<BackupProgress> report) : IProgress<BackupProgress>
{
    public void Report(BackupProgress value) => report(value);
}
