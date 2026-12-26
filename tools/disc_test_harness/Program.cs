// Headless disc backup/restore test harness.
//
// Exercises the full optical-disc pipeline (BackupOrchestrator + SimulatedDiscBurner
// + RestoreService) end to end, without real hardware or the WPF UI. Covers the
// happy paths (single-disc, multi-disc spanning, file-level dedup, zip-all, file
// splitting, disc integrity verify) AND every failure-injection knob the simulated
// burner exposes (no recorder, no media, per-file write failure, catastrophic
// mid-burn failure, post-burn verify failure, erase failure, metadata-only restore).
//
//   disc_test_harness            -> run the full matrix
//
// Exit code 0 = every case met its expectation; 1 = one or more cases failed.

using System.Security.Cryptography;
using LithicBackup.Core;
using LithicBackup.Core.Exceptions;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Harness;
using LithicBackup.Infrastructure.Burning;
using LithicBackup.Infrastructure.Data;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;

string root = ScratchFolder.Create("lithic_disc_");

var runner = new TestRunner(root);

// ------------------------------------------------------------------
// Happy paths
// ------------------------------------------------------------------

await runner.Run("happy-single-disc", async ws =>
{
    var srcs = ws.MakeTree(("docs/a.txt", 40_000), ("docs/b.bin", 120_000), ("readme.md", 2_000));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "backup should succeed");
    ws.Assert(result.DiscsWritten == 1, $"expected 1 disc, got {result.DiscsWritten}");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("happy-multi-disc-span", async ws =>
{
    // 5 files x ~80 KB with a 200 KB disc => spans 3+ discs.
    var srcs = ws.MakeTree(
        ("set/f1.bin", 80_000), ("set/f2.bin", 80_000), ("set/f3.bin", 80_000),
        ("set/f4.bin", 80_000), ("set/f5.bin", 80_000));
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 200_000);
    ws.Assert(result.Success, "backup should succeed");
    ws.Assert(result.DiscsWritten >= 3, $"expected spanning >=3 discs, got {result.DiscsWritten}");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");

    // Multi-disc restore must also work through the NEW lazy materialisation path.
    var lz = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByDirectoryPrefix);
    ws.Assert(lz.Mismatches == 0, $"lazy: {lz.Mismatches} restored file(s) had wrong content");
    ws.Assert(lz.Restored == srcs.Count, $"lazy: restored {lz.Restored}/{srcs.Count} files");
    ws.Assert(lz.Enumerated == srcs.Count, $"lazy: skip-scan enumerated {lz.Enumerated}/{srcs.Count} leaves");
});

await runner.Run("happy-file-dedup", async ws =>
{
    // Two byte-identical files => second stored as a .fileref; restore must
    // resolve it back to the plain copy.
    byte[] dup = TestRunner.Gen(999, 60_000);
    var srcs = ws.MakeTreeBytes(("dup/original.bin", dup), ("dup/copy.bin", dup));
    srcs.AddRange(ws.MakeTree(("unique.bin", 30_000)));
    var (burner, result) = await ws.Backup(srcs, fileDedup: true);
    ws.Assert(result.Success, "backup should succeed");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");

    // The deduped .fileref must also resolve through the NEW lazy restore path.
    var lz = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByDirectoryPrefix);
    ws.Assert(lz.Mismatches == 0, $"lazy: {lz.Mismatches} restored file(s) had wrong content");
    ws.Assert(lz.Restored == srcs.Count, $"lazy: restored {lz.Restored}/{srcs.Count} files");
    ws.Assert(lz.Enumerated == srcs.Count, $"lazy: skip-scan enumerated {lz.Enumerated}/{srcs.Count} leaves");
});

await runner.Run("happy-zip-all", async ws =>
{
    var srcs = ws.MakeTree(("z/one.txt", 50_000), ("z/two.dat", 90_000));
    var (burner, result) = await ws.Backup(srcs, zipMode: ZipMode.All);
    ws.Assert(result.Success, "backup should succeed");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("happy-file-splitting", async ws =>
{
    // One file bigger than a single disc => split into chunks that SPAN multiple
    // physical discs and are reassembled byte-exact on restore. This verifies both
    // the split/reassemble round-trip and that chunks genuinely land on >=2 discs
    // (the fix for known-issues.md: "Oversized file split into chunks does not span
    // physical discs").
    var srcs = ws.MakeTree(("big/huge.bin", 300_000), ("big/small.txt", 5_000));
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 150_000, allowSplitting: true);
    ws.Assert(result.Success, "backup should succeed");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");

    // The oversized file must be split and its chunks must span >=2 distinct discs.
    var records = await ws.AllFileRecords();
    var splitRec = records.FirstOrDefault(f => f.IsSplit && f.SourcePath.EndsWith("huge.bin"));
    ws.Assert(splitRec is not null, "expected huge.bin to be recorded as a split file");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    var chunks = await ws.Catalog.GetChunksForFileAsync(discs[0].Id, splitRec!.Id);
    ws.Assert(chunks.Count >= 2, $"expected >=2 chunks, got {chunks.Count}");
    int distinctDiscs = chunks.Select(c => c.DiscId).Distinct().Count();
    ws.Assert(distinctDiscs >= 2, $"expected chunks to span >=2 discs, spanned {distinctDiscs}");

    // No disc may overflow its capacity now that chunks span discs.
    long overflow = ws.MaxDiscOverflowBytes(burner, 150_000);
    ws.Assert(overflow == 0, $"a disc overflowed capacity by {overflow} bytes");

    // The split file must also round-trip through the NEW lazy restore path, whose
    // MaterializeSelectionAsync hydrates chunks per-record on demand.
    var lz = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByFilePath);
    ws.Assert(lz.Mismatches == 0, $"lazy: {lz.Mismatches} restored file(s) had wrong content");
    ws.Assert(lz.Restored == srcs.Count, $"lazy: restored {lz.Restored}/{srcs.Count} files");
    ws.Assert(lz.Enumerated == srcs.Count, $"lazy: skip-scan enumerated {lz.Enumerated}/{srcs.Count} leaves");
});

// ------------------------------------------------------------------
// Lazy catalog restore (v1.0.36): the GUI now reads the restore tree one
// directory at a time via GetRestoreChildrenAsync and materialises only the
// selected subset via MaterializeSelectionAsync. These cases drive that exact
// path (skip-scan enumeration + on-demand materialisation) end to end.
// ------------------------------------------------------------------

await runner.Run("lazy-catalog-nested-tree-both-modes", async ws =>
{
    // A multi-level tree so the skip-scan must descend several directory levels and
    // jump past whole subtrees between siblings.
    var srcs = ws.MakeTree(
        ("docs/2024/jan/report.txt", 40_000),
        ("docs/2024/jan/notes.md", 6_000),
        ("docs/2024/feb/summary.txt", 22_000),
        ("docs/archive/old.bin", 90_000),
        ("media/img/photo1.bin", 70_000),
        ("media/img/photo2.bin", 55_000),
        ("media/clip.dat", 30_000),
        ("root-note.txt", 3_000));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "backup should succeed");

    // Selecting whole directories (prefix-range materialisation).
    var byDir = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByDirectoryPrefix);
    ws.Assert(byDir.Enumerated == srcs.Count,
        $"by-dir: skip-scan enumerated {byDir.Enumerated}/{srcs.Count} leaves");
    ws.Assert(byDir.Mismatches == 0, $"by-dir: {byDir.Mismatches} restored file(s) had wrong content");
    ws.Assert(byDir.Restored == srcs.Count, $"by-dir: restored {byDir.Restored}/{srcs.Count} files");

    // Selecting individual file leaves (exact-path materialisation).
    var byFile = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByFilePath);
    ws.Assert(byFile.Enumerated == srcs.Count,
        $"by-file: skip-scan enumerated {byFile.Enumerated}/{srcs.Count} leaves");
    ws.Assert(byFile.Mismatches == 0, $"by-file: {byFile.Mismatches} restored file(s) had wrong content");
    ws.Assert(byFile.Restored == srcs.Count, $"by-file: restored {byFile.Restored}/{srcs.Count} files");

    // GetActiveSubtreeStatsAsync (the lazy per-directory count) must agree with the
    // real subtree contents — e.g. everything under docs/2024.
    string src2024 = srcs.First(p => p.Replace('\\', '/').EndsWith("docs/2024/jan/report.txt"));
    string prefix2024 = src2024[..src2024.LastIndexOf("2024", StringComparison.Ordinal)] + "2024";
    var (cnt, bytes) = await ws.Catalog.GetActiveSubtreeStatsAsync(ws.BackupSetId, prefix2024);
    ws.Assert(cnt == 3, $"expected 3 files under docs/2024, subtree stats reported {cnt}");
    ws.Assert(bytes > 0, "expected non-zero aggregate size under docs/2024");
});

await runner.Run("verify-disc-integrity", async ws =>
{
    var srcs = ws.MakeTree(("v/a.bin", 70_000), ("v/b.bin", 40_000));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "backup should succeed");

    // Content-verify every disc in the set against the catalog.
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count >= 1, "expected at least one disc recorded");
    var labelToRoot = await ws.BuildLabelToRootAsync(burner);
    foreach (var disc in discs)
    {
        string discRoot = labelToRoot[disc.Label];
        var restore = new RestoreService(ws.Catalog);
        var vr = await restore.VerifyDiscAsync(disc.Id, discRoot, verifyContents: true);
        ws.Assert(vr.Success, $"disc {disc.Label} failed integrity: {string.Join("; ", vr.Issues.Select(i => $"{i.SourcePath}:{i.Kind}"))}");
    }
});

await runner.Run("reburn-staging-cleanup-handles-readonly-source", async ws =>
{
    // Roadmap item 1: staging cleanup must clear the read-only attribute before
    // deleting the temp staging directory (ForceDeleteDirectory). The re-burn /
    // consolidate paths stage via File.Copy, which PRESERVES the source's read-only
    // flag — so a read-only SOURCE file (git object/pack files, anything copied
    // from read-only media) lands as a read-only STAGED copy. A plain
    // Directory.Delete then throws UnauthorizedAccessException and, because the
    // cleanup is wrapped in catch{}, the reburn still "succeeds" while leaking its
    // staging tree in %TEMP%\LithicBackup\reburn-* forever. (The MAIN backup path
    // stages with a manual stream copy, which creates a fresh non-read-only file,
    // so only the File.Copy-based reburn/consolidate paths hit this.) This test
    // drives ReplaceDiscFilesAsync on a read-only source and pins the observable:
    // no reburn staging directory is left behind.
    var srcs = ws.MakeTree(("ro/locked.bin", 50_000), ("ro/normal.bin", 30_000));
    new FileInfo(srcs[0]).IsReadOnly = true;

    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "initial backup should succeed");

    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    var files = await ws.Catalog.GetFilesOnDiscAsync(disc.Id);
    var lockedId = files.Single(f => f.SourcePath.EndsWith("locked.bin")).Id;

    // Snapshot existing reburn-* staging dirs (the name carries a GUID) so we only
    // judge THIS reburn's cleanup, immune to anything a prior test may have left.
    string lithicTmp = Path.Combine(Path.GetTempPath(), "LithicBackup");
    HashSet<string> Reburns() => Directory.Exists(lithicTmp)
        ? Directory.GetDirectories(lithicTmp, "reburn-*").ToHashSet(StringComparer.OrdinalIgnoreCase)
        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var before = Reburns();

    var orch = ws.BuildOrchestrator(burner);
    int reburned = await orch.ReplaceDiscFilesAsync(disc.Id, new[] { lockedId }, Workspace.RecorderId, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(reburned == 1, $"expected the read-only file re-burned, got {reburned}");

    var leaked = Reburns();
    leaked.ExceptWith(before);
    ws.Assert(leaked.Count == 0,
        $"reburn staging dir leaked (read-only cleanup failed): [{string.Join(", ", leaked.Select(Path.GetFileName))}]");

    // The re-burned read-only file must still restore byte-for-byte.
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");

    // Leave the source tree deletable for the harness's best-effort root cleanup.
    try { new FileInfo(srcs[0]).IsReadOnly = false; } catch { }
});

await runner.Run("readonly-source-main-path-no-staging-leak", async ws =>
{
    // Roadmap item 1, main-burn-path angle: a plain disc backup of read-only
    // source files (git objects, anything off read-only media) must succeed,
    // restore byte-for-byte, and leave NO staging directory behind in
    // %TEMP%\LithicBackup (disc-*/spill-*). The main path stages via a fresh
    // stream copy (so staged files aren't read-only), and all seven cleanup
    // sites route through ForceDeleteDirectory — this pins that a whole set of
    // read-only content burns and cleans up without leaking temp.
    var srcs = ws.MakeTree(
        ("ro/a.bin", 60_000), ("ro/b.bin", 40_000), ("ro/c.bin", 50_000));
    foreach (var s in srcs) new FileInfo(s).IsReadOnly = true;

    string lithicTmp = Path.Combine(Path.GetTempPath(), "LithicBackup");
    HashSet<string> Staging() => Directory.Exists(lithicTmp)
        ? Directory.GetDirectories(lithicTmp, "*")
            .Where(d => { var n = Path.GetFileName(d); return n.StartsWith("set-") || n.StartsWith("spill-"); })
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var before = Staging();

    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "read-only-source backup should succeed");

    var leaked = Staging();
    leaked.ExceptWith(before);
    ws.Assert(leaked.Count == 0,
        $"main-path staging dir leaked on read-only source: [{string.Join(", ", leaked.Select(Path.GetFileName))}]");

    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");

    // Leave the source tree deletable for the harness's best-effort root cleanup.
    foreach (var s in srcs) { try { new FileInfo(s).IsReadOnly = false; } catch { } }
});

// ------------------------------------------------------------------
// Failure injection
// ------------------------------------------------------------------

await runner.Run("fail-no-recorder", async ws =>
{
    var srcs = ws.MakeTree(("x.txt", 1_000));
    // No recorder => ExecuteAsync returns Success=false (does not throw).
    var (_, result) = await ws.Backup(srcs, configure: b => b.SimulateNoRecorder = true);
    ws.Assert(!result.Success, "expected Success=false when no recorder present");
});

await runner.Run("fail-no-media", async ws =>
{
    // Nothing readable in the drive: the run asks for a disc, saying so, and
    // stops when the user cancels.
    var srcs = ws.MakeTree(("x.txt", 1_000));
    var burner = ws.NewBurner(b => b.SimulateNoMedia = true);
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "no-media", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanAsync(ws.JobFor(srcs, useCapacityOverride: false));
    bool cancelled = false;
    try { await orch.ExecuteAsync(plan, requestBlankDisc: ws.BlankDiscs(burner, refuseAt: 1)); }
    catch (OperationCanceledException) { cancelled = true; }
    ws.Assert(cancelled && ws.BlankDiscRequests.Count == 1
              && ws.BlankDiscRequests[0].Reason.Contains("No disc can be read"),
        $"asked once, saying the drive reads nothing, then stopped ({cancelled}, {string.Join(" | ", ws.BlankDiscRequests)})");
});

await runner.Run("fail-per-file-write", async ws =>
{
    var srcs = ws.MakeTree(("a.bin", 20_000), ("b.bin", 20_000));
    // Every file fails to write => BurnAsync throws IOException.
    var ex = await ws.ExpectThrow(() => ws.Backup(srcs,
        configure: b => b.FileFailureProbability = 1.0));
    ws.Assert(ex is IOException, $"expected IOException, got {ex?.GetType().Name ?? "none"}");
});

await runner.Run("fail-catastrophic-mid-burn", async ws =>
{
    var srcs = ws.MakeTree(
        ("c/f1.bin", 30_000), ("c/f2.bin", 30_000), ("c/f3.bin", 30_000), ("c/f4.bin", 30_000));
    // Laser failure at 50% through the disc => IOException mid-burn.
    var ex = await ws.ExpectThrow(() => ws.Backup(srcs,
        configure: b => b.CatastrophicFailureAtPercent = 50));
    ws.Assert(ex is IOException, $"expected IOException, got {ex?.GetType().Name ?? "none"}");
});

await runner.Run("fail-post-burn-verify", async ws =>
{
    var srcs = ws.MakeTree(("a.bin", 40_000));
    // Data written, then post-burn read-back reports a mismatch => BurnException.
    var ex = await ws.ExpectThrow(() => ws.Backup(srcs,
        configure: b => b.SimulateVerifyFailure = true));
    ws.Assert(ex is BurnException, $"expected BurnException, got {ex?.GetType().Name ?? "none"}");
});

await runner.Run("metadata-only-restore-cannot-reconstruct", async ws =>
{
    // StoreFileContents=false: the burn succeeds (structure + hashes recorded) but
    // the shelf holds tiny stubs, so restored bytes must NOT match the source.
    var srcs = ws.MakeTree(("m/a.bin", 50_000), ("m/b.bin", 50_000));
    var (burner, result) = await ws.Backup(srcs, configure: b => b.StoreFileContents = false);
    ws.Assert(result.Success, "metadata-only backup should still succeed");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == srcs.Count,
        $"expected all {srcs.Count} restores to mismatch (stubs), but {srcs.Count - r.Mismatches} matched");
});

// ------------------------------------------------------------------
// ISO-incompatibility -> proactive zip (no user prompts)
// ------------------------------------------------------------------

await runner.Run("iso-incompatible-path-forces-zip", async ws =>
{
    // Lowercase filenames are illegal under ISO 9660 Level 1 (uppercase-only).
    // With ZipMode.IncompatibleOnly the orchestrator must proactively zip them
    // BEFORE any failure path, so the burn succeeds, every record is stored
    // zipped, and the failure callback is never invoked.
    var srcs = ws.MakeTree(("dir/lower.txt", 40_000), ("dir/other.dat", 60_000));
    int prompts = 0;
    var (burner, result) = await ws.Backup(srcs,
        filesystemType: FilesystemType.ISO9660,
        zipMode: ZipMode.IncompatibleOnly,
        onFailure: (_, _, _) => { prompts++; return Task.FromResult(new FailureDecision { Action = BurnFailureAction.Skip }); });

    ws.Assert(result.Success, "backup should succeed by zipping incompatible files");
    ws.Assert(prompts == 0, $"failure callback should never fire for proactive zip, fired {prompts}x");

    var records = await ws.AllFileRecords();
    ws.Assert(records.Count == srcs.Count, $"expected {srcs.Count} records, got {records.Count}");
    ws.Assert(records.All(f => f.IsZipped), "every incompatible file should be stored zipped");

    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("many-incompatible-files-no-repeat-prompt", async ws =>
{
    // A whole volume of ISO-incompatible files must NOT force the user to answer
    // a prompt over and over: proactive zipping means zero callbacks regardless
    // of how many files are incompatible.
    var spec = Enumerable.Range(0, 40)
        .Select(i => ($"vol/file{i}.txt", 2_000 + i))
        .ToArray();
    var srcs = ws.MakeTree(spec);
    int prompts = 0;
    var (burner, result) = await ws.Backup(srcs,
        filesystemType: FilesystemType.ISO9660,
        zipMode: ZipMode.IncompatibleOnly,
        onFailure: (_, _, _) => { prompts++; return Task.FromResult(new FailureDecision { Action = BurnFailureAction.Skip }); });

    ws.Assert(result.Success, "backup of many incompatible files should succeed");
    ws.Assert(prompts == 0, $"expected 0 prompts for {srcs.Count} incompatible files, got {prompts}");

    var records = await ws.AllFileRecords();
    ws.Assert(records.All(f => f.IsZipped), "every file should be zipped");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
});

await runner.Run("plan-time-compat-summary-counts-incompatible", async ws =>
{
    // Plan-time compatibility summary (roadmap item 4): mixed set of ISO 9660
    // Level-1-illegal filenames (lowercase) and legal 8.3 uppercase names.
    // Under ISO 9660 the summary must count exactly the incompatible files; under
    // UDF (permissive) nothing is incompatible.
    var srcs = ws.MakeTree(
        ("d/lower1.txt", 10_000),   // lowercase -> ISO-incompatible
        ("d/lower2.txt", 20_000),   // lowercase -> ISO-incompatible
        ("d/FILEA.TXT", 30_000),    // uppercase 8.3 -> ISO-compatible
        ("d/FILEB.TXT", 40_000));   // uppercase 8.3 -> ISO-compatible

    var (orch, plan) = await ws.PlanFor(srcs, FilesystemType.ISO9660);

    var iso = orch.SummarizeCompatibility(plan, FilesystemType.ISO9660);
    ws.Assert(iso.TotalFiles == 4, $"expected 4 planned files, got {iso.TotalFiles}");
    ws.Assert(iso.IncompatibleFiles == 2,
        $"expected 2 ISO-incompatible files, got {iso.IncompatibleFiles}");
    ws.Assert(iso.IncompatibleBytes == 30_000,
        $"expected 30,000 incompatible bytes, got {iso.IncompatibleBytes}");
    ws.Assert(iso.HasIncompatible, "summary should flag incompatibility");

    var udf = orch.SummarizeCompatibility(plan, FilesystemType.UDF);
    ws.Assert(udf.IncompatibleFiles == 0,
        $"UDF is permissive; expected 0 incompatible, got {udf.IncompatibleFiles}");
    ws.Assert(!udf.HasIncompatible, "UDF summary should flag nothing");
});

await runner.Run("udf-warning-decision-yes-no-cancel", async ws =>
{
    // Roadmap item 4, the DIALOG side: the WPF warning is a thin shell over
    // DiscCompatibilityAdvisor, which the view-model and this test share. Here we
    // drive the three user answers programmatically (no MessageBox) and pin the
    // outcomes: Yes flips the job to UDF and proceeds, No keeps the format and
    // proceeds (files will be zipped at burn), Cancel aborts.
    //
    // 30 lowercase files => ISO-incompatible; well past the significance floor
    // (>=5% files / >=5% bytes / >=20 files) so ShouldWarn fires.
    var spec = Enumerable.Range(0, 30).Select(i => ($"vol/file{i}.txt", 3_000 + i)).ToArray();
    var srcs = ws.MakeTree(spec);
    var (orch, plan) = await ws.PlanFor(srcs, FilesystemType.ISO9660);
    var summary = orch.SummarizeCompatibility(plan, FilesystemType.ISO9660);

    // Significance gate: fires for ISO with many incompatible files...
    ws.Assert(DiscCompatibilityAdvisor.ShouldWarn(ZipMode.IncompatibleOnly, FilesystemType.ISO9660, summary),
        "warning should fire for ISO 9660 with 30 incompatible files");
    // ...never for UDF (nothing more permissive to suggest)...
    var udfSummary = orch.SummarizeCompatibility(plan, FilesystemType.UDF);
    ws.Assert(!DiscCompatibilityAdvisor.ShouldWarn(ZipMode.IncompatibleOnly, FilesystemType.UDF, udfSummary),
        "warning must never fire when the format is already UDF");
    // ...and never when zipping isn't the compatibility fallback.
    ws.Assert(!DiscCompatibilityAdvisor.ShouldWarn(ZipMode.All, FilesystemType.ISO9660, summary),
        "warning must not fire under ZipMode.All (unconditional zip, not a compat fallback)");

    // Yes -> switch this run to UDF, proceed.
    var jobYes = new BackupJob { FilesystemType = FilesystemType.ISO9660 };
    bool proceedYes = DiscCompatibilityAdvisor.ApplyChoice(jobYes, UdfWarningChoice.SwitchToUdf);
    ws.Assert(proceedYes, "Yes should proceed with the burn");
    ws.Assert(jobYes.FilesystemType == FilesystemType.UDF, "Yes should switch the job to UDF");

    // No -> keep the selected format, proceed (incompatible files get zipped).
    var jobNo = new BackupJob { FilesystemType = FilesystemType.ISO9660 };
    bool proceedNo = DiscCompatibilityAdvisor.ApplyChoice(jobNo, UdfWarningChoice.KeepFormat);
    ws.Assert(proceedNo, "No should still proceed with the burn");
    ws.Assert(jobNo.FilesystemType == FilesystemType.ISO9660, "No should leave the format unchanged");

    // Cancel -> abort, format untouched.
    var jobCancel = new BackupJob { FilesystemType = FilesystemType.ISO9660 };
    bool proceedCancel = DiscCompatibilityAdvisor.ApplyChoice(jobCancel, UdfWarningChoice.Cancel);
    ws.Assert(!proceedCancel, "Cancel should abort the backup");
    ws.Assert(jobCancel.FilesystemType == FilesystemType.ISO9660, "Cancel should leave the format unchanged");
});

await runner.Run("udf-warning-below-threshold-stays-silent", async ws =>
{
    // The warning must NOT interrupt for a trivial amount of incompatibility: a
    // single lowercase (ISO-incompatible) file among 40 legal 8.3 uppercase names
    // is below the 5%-files / 5%-bytes / 20-files floor, so ShouldWarn is false and
    // the burn's IncompatibleOnly fallback just zips that one file silently.
    var spec = Enumerable.Range(0, 41).Select(i =>
        (i == 0 ? "vol/lower.txt" : $"vol/FILE{i}.TXT", 3_000)).ToArray();
    var srcs = ws.MakeTree(spec);
    var (orch, plan) = await ws.PlanFor(srcs, FilesystemType.ISO9660);
    var summary = orch.SummarizeCompatibility(plan, FilesystemType.ISO9660);

    ws.Assert(summary.IncompatibleFiles == 1,
        $"fixture should have exactly 1 incompatible file, got {summary.IncompatibleFiles}");
    ws.Assert(!DiscCompatibilityAdvisor.ShouldWarn(ZipMode.IncompatibleOnly, FilesystemType.ISO9660, summary),
        "1 incompatible file out of 41 is below every threshold; must not warn");
});

// ------------------------------------------------------------------
// Disc-fault repair: re-burn failed files onto a fresh disc
// ------------------------------------------------------------------

await runner.Run("replace-disc-files-repair", async ws =>
{
    // Simulate finding a fault in some files on a burned disc, then repairing
    // just those files onto a new supplementary disc via ReplaceDiscFilesAsync.
    var srcs = ws.MakeTree(("r/a.bin", 40_000), ("r/b.bin", 50_000), ("r/c.bin", 30_000));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "initial backup should succeed");

    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    var files = await ws.Catalog.GetFilesOnDiscAsync(disc.Id);
    var badIds = files.Where(f => f.SourcePath.EndsWith("a.bin") || f.SourcePath.EndsWith("b.bin"))
        .Select(f => f.Id).ToList();

    // Re-burn on the SAME burner so the shelf's session counter continues.
    var orch = ws.BuildOrchestrator(burner);
    int reburned = await orch.ReplaceDiscFilesAsync(disc.Id, badIds, Workspace.RecorderId, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(reburned == badIds.Count, $"expected {badIds.Count} files re-burned, got {reburned}");

    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Any(d => d.Label.EndsWith("-Repair")), "expected a new -Repair disc");

    // Originals for the repaired files must be superseded (IsDeleted) so restore
    // resolves to the fresh copies; the untouched file stays live.
    var after = await ws.Catalog.GetFilesOnDiscAsync(disc.Id);
    ws.Assert(after.Where(f => badIds.Contains(f.Id)).All(f => f.IsDeleted),
        "repaired originals should be marked deleted");
    ws.Assert(after.Single(f => f.SourcePath.EndsWith("c.bin")).IsDeleted == false,
        "untouched file should remain live");

    // Unchanged since, the repaired files are fresh copies of the same versions.
    var repairDisc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single(d => d.Label.EndsWith("-Repair"));
    var repaired = await ws.Catalog.GetFilesOnDiscAsync(repairDisc.Id);
    ws.Assert(repaired.Count == badIds.Count && repaired.All(f => f.Version == 1),
        $"repaired copies keep version 1, got [{string.Join(",", repaired.Select(f => f.Version))}]");

    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("replace-disc-files-source-deleted", async ws =>
{
    // If a source file has since been deleted, the repair must skip it gracefully
    // (no crash), leave its original record intact, and report it wasn't re-burned.
    var srcs = ws.MakeTree(("d/keep.bin", 40_000), ("d/gone.bin", 40_000));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "initial backup should succeed");

    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    var files = await ws.Catalog.GetFilesOnDiscAsync(disc.Id);
    var goneRec = files.Single(f => f.SourcePath.EndsWith("gone.bin"));

    // Delete the live source, then try to repair it.
    File.Delete(goneRec.SourcePath);

    var orch = ws.BuildOrchestrator(burner);
    int reburned = await orch.ReplaceDiscFilesAsync(disc.Id, new[] { goneRec.Id }, Workspace.RecorderId, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(reburned == 0, $"expected 0 re-burned (source deleted), got {reburned}");

    var after = await ws.Catalog.GetFilesOnDiscAsync(disc.Id);
    ws.Assert(after.Single(f => f.Id == goneRec.Id).IsDeleted == false,
        "deleted-source original must stay live (nothing replaced it)");
    ws.Assert(!(await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Any(d => d.Label.EndsWith("-Repair")),
        "no repair disc should be created when nothing could be staged");
});

await runner.Run("replace-disc-files-source-grown", async ws =>
{
    // If a source file has grown since backup, the repair disc must capture the
    // NEW bytes and record the NEW size (regression guard for the stale-size bug).
    byte[] original = TestRunner.Gen(7, 40_000);
    byte[] grown = TestRunner.Gen(8, 90_000);
    var srcs = ws.MakeTreeBytes(("g/data.bin", original));
    var (burner, result) = await ws.Backup(srcs);
    ws.Assert(result.Success, "initial backup should succeed");

    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    var rec = (await ws.Catalog.GetFilesOnDiscAsync(disc.Id)).Single();

    // Grow the live source, then repair.
    File.WriteAllBytes(rec.SourcePath, grown);

    var orch = ws.BuildOrchestrator(burner);
    int reburned = await orch.ReplaceDiscFilesAsync(disc.Id, new[] { rec.Id }, Workspace.RecorderId, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(reburned == 1, $"expected 1 file re-burned, got {reburned}");

    // The new record on the repair disc must carry the grown size, not the stale one.
    var repairDisc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId))
        .Single(d => d.Label.EndsWith("-Repair"));
    var newRec = (await ws.Catalog.GetFilesOnDiscAsync(repairDisc.Id)).Single();
    ws.Assert(newRec.SizeBytes == grown.Length,
        $"repair record size should be grown size {grown.Length}, got {newRec.SizeBytes}");

    // Restore must yield the grown content (the version actually on the repair disc).
    var expected = new Dictionary<string, byte[]> { [srcs[0]] = grown };
    var r = await ws.RestoreAndVerify(burner, srcs, expected);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
});

// ------------------------------------------------------------------
// Media that over-reports its capacity -> graceful re-plan onto more discs
// ------------------------------------------------------------------

await runner.Run("disc-over-reports-capacity", async ws =>
{
    // Plan thinks everything fits on one 200 KB disc, but the media's REAL
    // writable capacity is only 100 KB. The burn fails partway through with a
    // DiscCapacityExceededException; the orchestrator must catch it, discard the
    // partial (uncatalogued) disc, cap all remaining discs to the OBSERVED
    // capacity, re-pack the not-yet-burned files, and continue — so the backup
    // succeeds across more (smaller) discs instead of aborting.
    var srcs = ws.MakeTree(("o/a.bin", 60_000), ("o/b.bin", 60_000), ("o/c.bin", 30_000));
    var (burner, result) = await ws.Backup(srcs,
        capacityBytes: 200_000,
        configure: b => b.ActualCapacityBytes = 100_000);

    ws.Assert(result.Success, "backup should succeed by re-planning onto more discs at the observed capacity");

    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count >= 2, $"150 KB of data at 100 KB/disc should need >= 2 discs, got {discs.Count}");

    // No burned disc may exceed the media's TRUE writable capacity.
    long overflow = ws.MaxDiscOverflowBytes(burner, 100_000);
    ws.Assert(overflow == 0, $"a disc exceeded the observed 100 KB capacity by {overflow} bytes");

    // Every file must still restore with correct content after the re-plan.
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("file-grows-between-plan-and-burn", async ws =>
{
    // A file grows AFTER the plan is fixed but BEFORE staging. The burn must not
    // stage a stale (too-small) size and overflow the disc: the grown file is
    // re-detected, re-queued at its true size, and bumped to the next disc. The
    // restore must yield the GROWN content (staging reads the current bytes under
    // a read lock), and no disc may exceed its capacity.
    var srcs = ws.MakeTree(("g/a.bin", 80_000), ("g/b.bin", 80_000), ("g/c.bin", 80_000));
    string grownPath = srcs[0];
    var grown = TestRunner.Gen(9999, 250_000);
    var (burner, result) = await ws.Backup(srcs,
        capacityBytes: 300_000,
        betweenPlanAndExecute: () => { File.WriteAllBytes(grownPath, grown); return Task.CompletedTask; });

    ws.Assert(result.Success, "backup should succeed despite the file growing");

    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count >= 2, $"grown file should have been bumped to a 2nd disc, got {discs.Count}");

    long overflow = ws.MaxDiscOverflowBytes(burner, 300_000);
    ws.Assert(overflow == 0, $"a disc overflowed capacity by {overflow} bytes");

    // The catalog must record the grown file at its TRUE (grown) size, not the plan.
    var records = await ws.AllFileRecords();
    var rec = records.First(r => r.SourcePath == grownPath && !r.IsDeleted);
    ws.Assert(rec.SizeBytes == grown.Length,
        $"recorded size {rec.SizeBytes} should equal grown size {grown.Length}");

    // Restore must reproduce the grown content (RestoreAndVerify compares to the
    // current source, which is now the grown file).
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

// ------------------------------------------------------------------
// Burn-in-place: plain files burned directly from source (no temp copy)
// ------------------------------------------------------------------

await runner.Run("burn-in-place-basic", async ws =>
{
    // Several plain files spanning two discs, burned in-place (no temp copy).
    // The burn must read straight from the source under a held read lock, and
    // restore must reproduce every file byte-for-byte.
    var srcs = ws.MakeTree(
        ("p/a.bin", 120_000), ("p/b.bin", 120_000),
        ("p/c.bin", 120_000), ("p/d.bin", 120_000));
    var (burner, result) = await ws.Backup(srcs,
        capacityBytes: 300_000,
        stagingMode: DiscStagingMode.InPlace);

    ws.Assert(result.Success, "in-place backup should succeed");

    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count >= 2, $"4x120KB over 300KB discs should need >=2 discs, got {discs.Count}");

    long overflow = ws.MaxDiscOverflowBytes(burner, 300_000);
    ws.Assert(overflow == 0, $"a disc overflowed capacity by {overflow} bytes");

    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == srcs.Count, $"restored {r.Restored}/{srcs.Count} files");
});

await runner.Run("burn-in-place-growth-safe", async ws =>
{
    // The growth-safety guarantee must also hold in burn-in-place mode: a file
    // that grows after planning is re-checked under the read lock taken at
    // staging time, re-queued at its true size, and bumped to a later disc so
    // no disc overflows. Restore yields the grown content read from the source.
    var srcs = ws.MakeTree(("g/a.bin", 80_000), ("g/b.bin", 80_000), ("g/c.bin", 80_000));
    string grownPath = srcs[0];
    var grown = TestRunner.Gen(4242, 250_000);
    var (burner, result) = await ws.Backup(srcs,
        capacityBytes: 300_000,
        stagingMode: DiscStagingMode.InPlace,
        betweenPlanAndExecute: () => { File.WriteAllBytes(grownPath, grown); return Task.CompletedTask; });

    ws.Assert(result.Success, "in-place backup should succeed despite the file growing");

    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count >= 2, $"grown file should have been bumped to a 2nd disc, got {discs.Count}");

    long overflow = ws.MaxDiscOverflowBytes(burner, 300_000);
    ws.Assert(overflow == 0, $"a disc overflowed capacity by {overflow} bytes");

    var records = await ws.AllFileRecords();
    var rec = records.First(r => r.SourcePath == grownPath && !r.IsDeleted);
    ws.Assert(rec.SizeBytes == grown.Length,
        $"recorded size {rec.SizeBytes} should equal grown size {grown.Length}");

    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
});

// ------------------------------------------------------------------
// Multisession: append a second run onto an existing disc
// ------------------------------------------------------------------

await runner.Run("multisession-append-restores-both-sessions", async ws =>
{
    // Two backup runs to the SAME set on the SAME (non-blank, room-to-spare) disc.
    // The second run must APPEND via multisession — a new disc record with a fresh,
    // non-colliding label — and restore must reproduce files from BOTH sessions.
    // This exercises the multisession orchestration end to end: the session
    // decision, cross-run disc numbering, and per-session restore. (The IMAPI2
    // ImportFileSystem step that makes this work on real hardware is exercised only
    // by code review; the simulator models each session as its own disc surface.)
    var burner = ws.NewBurner();

    // --- Session 1: two files onto a blank disc. ---
    var first = ws.MakeTree(("s1/a.bin", 60_000), ("s1/b.bin", 40_000));
    var (_, r1) = await ws.Backup(first, burner: burner);
    ws.Assert(r1.Success, "first backup should succeed");
    int setId = ws.BackupSetId;
    var discs1 = await ws.Catalog.GetDiscsForBackupSetAsync(setId);
    ws.Assert(discs1.Count == 1, $"expected 1 disc after session 1, got {discs1.Count}");

    // --- Session 2: incremental run to the SAME set/burner appends via multisession. ---
    var second = ws.MakeTree(("s2/c.bin", 50_000), ("s2/d.bin", 30_000));
    var (_, r2) = await ws.Backup(second, burner: burner, existingSetId: setId);
    ws.Assert(r2.Success, "second (append) backup should succeed");

    var discs = (await ws.Catalog.GetDiscsForBackupSetAsync(setId)).OrderBy(d => d.Id).ToList();
    ws.Assert(discs.Count == 2, $"expected 2 disc records (one per session), got {discs.Count}");

    // The append run must record only its two new files on the new session's disc.
    var session2Files = await ws.Catalog.GetFilesOnDiscAsync(discs[1].Id);
    ws.Assert(session2Files.Count == 2, $"append run should record 2 new files, got {session2Files.Count}");

    // Cross-run disc labels must be unique. Regression guard: discSequence used to
    // reset to 1 every run, so each run's first disc collided on "Disc-001", which
    // made the second session's files unrestorable (the label mapped to one disc).
    ws.Assert(discs.Select(d => d.Label).Distinct().Count() == discs.Count,
        $"disc labels collided across sessions: [{string.Join(",", discs.Select(d => d.Label))}]");

    // Restore the whole set: files from BOTH sessions must return byte-for-byte.
    var all = new List<string>();
    all.AddRange(first);
    all.AddRange(second);
    var r = await ws.RestoreAndVerify(burner, all);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
    ws.Assert(r.Restored == all.Count, $"restored {r.Restored}/{all.Count} files");
});

await runner.Run("each-disc-is-burned-with-its-label-as-its-volume-name", async ws =>
{
    // Disc-001 burned, a session appended to it, Disc-003 on a fresh disc, a
    // repair of Disc-001's a: each disc named by the label written on it, in
    // the characters a volume name takes (the session appended to Disc-001
    // keeps its name). An ISO 9660 disc is named so too.
    ws.Assert(DiscVolumeName.For("Disc-001") == "DISC_001" && DiscVolumeName.For("Disc-003-Replacement") == "DISC_003_REPLAC",
        $"a label's volume name ({DiscVolumeName.For("Disc-001")}, {DiscVolumeName.For("Disc-003-Replacement")})");
    ws.Assert(DiscVolumeName.Invalid("Disc-001", FilesystemType.UDF) is not null
              && DiscVolumeName.Invalid("DISC_001", FilesystemType.ISO9660) is null
              && DiscVolumeName.Invalid("disc.001", FilesystemType.UDF) is null
              && DiscVolumeName.Invalid("disc.001", FilesystemType.Joliet) is not null
              && DiscVolumeName.Invalid(new string('A', 16), FilesystemType.UDF) is not null,
        "a volume name in the characters, and of the length, each file system takes");
    ws.Assert(DiscVolumeName.Names("DISC_001", "Disc-001") && DiscVolumeName.Names("disc-001", "Disc-001")
              && !DiscVolumeName.Names("DISCBURN", "Disc-001") && !DiscVolumeName.Names("", "Disc-001"),
        "a drive's volume label names a label by its volume name, or as it is");

    var burner = ws.NewBurner();
    var a = ws.MakeTree(("vn/a.bin", 30_000));
    await ws.Backup(a, burner: burner);
    await ws.Backup(a.Concat(ws.MakeTree(("vn/b.bin", 30_000))).ToList(), burner: burner, existingSetId: ws.BackupSetId);
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a.Concat(ws.MakeTree(("vn/c.bin", 30_000))).ToList(), burner: burner, existingSetId: ws.BackupSetId);
    var discs = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    var aRecord = (await ws.Catalog.GetFilesOnDiscAsync(discs[0].Id)).Single();
    await ws.BuildOrchestrator(burner).ReplaceDiscFilesAsync(discs[0].Id, [aRecord.Id], Workspace.RecorderId,
        requestBlankDisc: ws.BlankDiscs(burner));
    discs = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    string Names() => string.Join(", ", Enumerable.Range(1, 4).Select(n => burner.VolumeNameOf(Workspace.RecorderId, n) ?? "-"));
    ws.Assert(string.Join(", ", discs.Select(d => d.Label)) == "Disc-001, Disc-002, Disc-003, Disc-001-Repair"
              && discs[1].PhysicalDiscId == discs[0].PhysicalDiscId,
        $"set-up: Disc-001, a session appended to it, Disc-003, a repair ({string.Join(", ", discs.Select(d => d.Label))})");
    ws.Assert(Names() == "DISC_001, DISC_001, DISC_003, DISC_001_REPAIR",
        $"each disc named by its label, the appended session by its disc's ({Names()})");

    burner.InsertBlankDisc(Workspace.RecorderId);
    var (_, iso) = await ws.Backup(ws.MakeTree(("vn/iso.bin", 30_000)), burner: burner, filesystemType: FilesystemType.ISO9660);
    ws.Assert(iso.Success && burner.VolumeNameOf(Workspace.RecorderId, 5) == "DISC_001",
        $"an ISO 9660 disc is named so too ({burner.VolumeNameOf(Workspace.RecorderId, 5) ?? "-"}; {iso.FailedFiles.Count} failed)");
});

await runner.Run("staging-paths-stay-inside-and-apart", ws =>
{
    // A network path's rest begins with a separator: combined as it was, it
    // stood for the drive's root, outside the staging folder, and two shares
    // with the same rest met.
    var stagingPath = typeof(BackupOrchestrator).GetMethod("GetRelativeStagingPath",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    string Staged(string source) => (string)stagingPath.Invoke(null, [source])!;
    var sources = new[]
    {
        @"C:\Users\foo\file.txt",
        @"D:\Users\foo\file.txt",
        @"\\server\share\dir\file.txt",
        @"\\other\share\dir\file.txt",
        @"\\server\docs\dir\file.txt",
    };
    var staged = sources.Select(Staged).ToList();
    foreach (var (source, path) in sources.Zip(staged))
        ws.Assert(!Path.IsPathRooted(path), $"{source} stages at a relative path (got {path})");
    ws.Assert(staged.Distinct(StringComparer.OrdinalIgnoreCase).Count() == sources.Length,
        $"no two sources share a staging path (got {string.Join(", ", staged)})");
    ws.Assert(staged[0] == @"C\Users\foo\file.txt" && staged[2] == @"_\server\share\dir\file.txt",
        $"a drive path keeps its letter, a network path its server and share (got {staged[0]}, {staged[2]})");
    return Task.CompletedTask;
});

await runner.Run("changed-file-reburn-gets-distinct-disc-path", async ws =>
{
    // A file that CHANGES between two backup runs to the same set is re-staged as
    // a new version. On a multisession append that lands on the SAME physical disc
    // as the earlier version, both versions would otherwise map to the same disc
    // path — which (a) collides in IMAPI's AddFile after ImportFileSystem imports
    // the earlier session and (b) lets the newer file shadow the older at restore.
    // The fix gives version > 1 a distinct on-disc path (VersionedDiscPath). This
    // test asserts the invariant that makes that safe: every version of a source
    // path occupies a DISTINCT DiscPath, and restore reproduces the latest content.
    var burner = ws.NewBurner();

    // --- Run 1: original content. ---
    var v1 = ws.MakeTree(("docs/report.txt", 50_000));
    var (_, r1) = await ws.Backup(v1, burner: burner);
    ws.Assert(r1.Success, "first backup should succeed");
    int setId = ws.BackupSetId;

    // --- Change the file in place, then run 2 (incremental append). ---
    var v2Content = TestRunner.Gen(9999, 70_000);
    ws.MakeTreeBytes(("docs/report.txt", v2Content)); // overwrites same source path
    var (_, r2) = await ws.Backup(v1, burner: burner, existingSetId: setId);
    ws.Assert(r2.Success, "second (changed-file) backup should succeed");

    // Two records for the same source path: versions 1 and 2 with DISTINCT DiscPaths.
    var records = (await ws.AllFileRecords())
        .Where(r => r.SourcePath.EndsWith("report.txt", StringComparison.OrdinalIgnoreCase))
        .OrderBy(r => r.Version).ToList();
    ws.Assert(records.Count == 2, $"expected 2 versions of the changed file, got {records.Count}");
    ws.Assert(records.Select(r => r.Version).SequenceEqual(new[] { 1, 2 }),
        $"expected versions [1,2], got [{string.Join(",", records.Select(r => r.Version))}]");
    ws.Assert(records.Select(r => r.DiscPath).Distinct().Count() == 2,
        $"versions must occupy distinct disc paths, got [{string.Join(",", records.Select(r => r.DiscPath))}]");
    ws.Assert(records[1].DiscPath.Contains(".v2", StringComparison.OrdinalIgnoreCase),
        $"version 2 disc path should carry a .v2 tag, got '{records[1].DiscPath}'");

    // Restore the whole set: the current (v2) source must return byte-for-byte.
    var r = await ws.RestoreAndVerify(burner, v1);
    ws.Assert(r.Mismatches == 0, $"{r.Mismatches} restored file(s) had wrong content");
});

// ------------------------------------------------------------------
// Blank discs, consolidation, and the versions re-burns record
// ------------------------------------------------------------------

await runner.Run("multi-disc-backup-asks-for-each-later-disc", async ws =>
{
    // The plan fills each disc, so every disc after the run's first is a fresh
    // one: the run asks for a blank disc for it, and for no other.
    var srcs = ws.MakeTree(("span/a.bin", 60_000), ("span/b.bin", 60_000), ("span/c.bin", 60_000));
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 100_000);
    ws.Assert(result.Success && result.DiscsWritten == 3, $"expected 3 discs, got {result.DiscsWritten}");
    ws.Assert(ws.BlankDiscRequests.Select(r => r.Disc).SequenceEqual([2, 3])
              && ws.BlankDiscRequests.Select(r => r.Label).SequenceEqual(["Disc-002", "Disc-003"]),
        $"expected blank discs asked for discs 2 and 3, got [{string.Join(",", ws.BlankDiscRequests)}]");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0 && r.Restored == srcs.Count, $"restore: {r.Mismatches} mismatches, {r.Restored} restored");
});

await runner.Run("consolidation-moves-unchanged-latest-versions", async ws =>
{
    // Six runs, each on a fresh disc: a b c; a changed, d; b changed, e; e
    // changed, f; g; h. Nothing has changed since, so every latest version
    // moves onto one fresh disc, and with none left on them, all six retire.
    var burner = ws.NewBurner();
    var all = new List<string>();
    async Task RunAsync(params (string Rel, int Seed)[] changes)
    {
        foreach (var (rel, seed) in changes)
        {
            string path = ws.MakeTreeBytes((rel, TestRunner.Gen(seed, 30_000 + seed))).Single();
            if (!all.Contains(path)) all.Add(path);
        }
        burner.InsertBlankDisc(Workspace.RecorderId);
        var (_, r) = await ws.Backup(all, burner: burner,
            existingSetId: ws.BackupSetId == 0 ? null : ws.BackupSetId);
        ws.Assert(r.Success && r.DiscsWritten == 1, $"a run should write one disc, wrote {r.DiscsWritten}");
    }
    await RunAsync(("c/a.bin", 1), ("c/b.bin", 2), ("c/c.bin", 3));
    await RunAsync(("c/a.bin", 11), ("c/d.bin", 4));
    await RunAsync(("c/b.bin", 12), ("c/e.bin", 5));
    await RunAsync(("c/e.bin", 15), ("c/f.bin", 6));
    await RunAsync(("c/g.bin", 7));
    await RunAsync(("c/h.bin", 8));
    ws.Assert(ws.BlankDiscRequests.Count == 0, "each run finds a blank disc in the drive");

    var discsBefore = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    var latestBefore = (await ws.AllFileRecords()).Where(f => !f.IsDeleted)
        .GroupBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.Version).ThenByDescending(f => f.Id).First(),
            StringComparer.OrdinalIgnoreCase);
    ws.Assert(discsBefore.Count == 6 && discsBefore.All(d => d.IsMultisession)
              && await ws.Catalog.GetIncrementalDiscCountAsync(ws.BackupSetId) == 6, "six open discs in use before");
    ws.Assert(discsBefore.Select(d => d.PhysicalDiscId).Distinct().Count() == 6, "six physical discs");

    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(all));
    var moving = plan.ToMove.Select(r => Path.GetFileName(r.SourcePath)).OrderBy(n => n).ToList();
    ws.Assert(moving.SequenceEqual(["a.bin", "b.bin", "c.bin", "d.bin", "e.bin", "f.bin", "g.bin", "h.bin"]),
        $"to move: [{string.Join(",", moving)}]");
    ws.Assert(plan.Staying.Count == 0, $"nothing stays ({plan.Staying.Count})");
    ws.Assert(plan.DiscsNeeded == 1 && plan.Worthwhile, $"one fresh disc, worthwhile (needed {plan.DiscsNeeded})");

    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.Burn.Success && result.FilesMoved == 8 && result.FilesLeft == 0,
        $"moved {result.FilesMoved}, left {result.FilesLeft}, success {result.Burn.Success}");
    ws.Assert(ws.BlankDiscRequests.Count == 1, $"one blank disc asked for, an open one being in the drive ({ws.BlankDiscRequests.Count})");

    var discsAfter = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    var fresh = discsAfter.Single(d => discsBefore.All(b => b.Id != d.Id));
    ws.Assert(!fresh.IsMultisession, "the consolidated disc is closed");
    var onFresh = await ws.Catalog.GetFilesOnDiscAsync(fresh.Id);
    foreach (var was in latestBefore.Values)
    {
        var copy = onFresh.SingleOrDefault(f => f.SourcePath.Equals(was.SourcePath, StringComparison.OrdinalIgnoreCase));
        ws.Assert(copy is not null && copy.Version == was.Version && copy.Hash == was.Hash
                  && copy.BackedUpUtc == was.BackedUpUtc,
            $"{Path.GetFileName(was.SourcePath)}: a copy of version {was.Version} with its hash and backup time on the fresh disc");
    }
    ws.Assert(onFresh.Count == moving.Count, $"nothing else on the fresh disc ({onFresh.Count})");

    ws.Assert(result.Retired.Count == 6 && result.OpenDiscsKept == 0,
        $"all six open discs retired ({result.Retired.Count}; {result.OpenDiscsKept} kept)");
    ws.Assert(discsAfter.Where(d => d.Id != fresh.Id).All(d => d.Status == BurnSessionStatus.Superseded),
        "the retired discs are marked superseded");
    ws.Assert(result.OlderVersionsOnRetired == 3,
        $"a's, b's and e's first versions are the older versions left on them ({result.OlderVersionsOnRetired})");
    ws.Assert(result.DiscsInUse == 1 && await ws.Catalog.GetIncrementalDiscCountAsync(ws.BackupSetId) == 1,
        $"one disc in use after ({result.DiscsInUse})");

    // Restore reads each file's latest version from the fresh disc.
    var lz = await ws.RestoreAndVerifyLazy(burner, all, LazySelectionMode.ByFilePath);
    ws.Assert(lz.Mismatches == 0 && lz.Restored == all.Count,
        $"restore of the latest versions: {lz.Mismatches} mismatches, {lz.Restored}/{all.Count} restored");
    var labelToRoot = await ws.BuildLabelToRootAsync(burner);
    var vr = await new RestoreService(ws.Catalog).VerifyDiscAsync(fresh.Id, labelToRoot[fresh.Label], verifyContents: true);
    ws.Assert(vr.Success, $"the fresh disc verifies: {string.Join("; ", vr.Issues.Select(i => $"{i.SourcePath}:{i.Kind}"))}");
});

await runner.Run("consolidation-keeps-a-disc-while-one-of-its-sessions-is-needed", async ws =>
{
    // Three runs, each a session on one open disc: a b; c; d. Then b changes,
    // not backed up, and its latest version stays on the first session. The
    // disc stays, every session of it, however little the others hold; and so
    // nothing on it is moved, which would only add a disc.
    var burner = ws.NewBurner();
    var ab = ws.MakeTree(("k/a.bin", 30_000), ("k/b.bin", 30_000));
    await ws.Backup(ab, burner: burner);
    var c = ws.MakeTree(("k/c.bin", 30_000));
    await ws.Backup(ab.Concat(c).ToList(), burner: burner, existingSetId: ws.BackupSetId);
    var d = ws.MakeTree(("k/d.bin", 30_000));
    var all = ab.Concat(c).Concat(d).ToList();
    await ws.Backup(all, burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(await ws.Catalog.GetIncrementalDiscCountAsync(ws.BackupSetId) == 1, "one disc in use before");
    var bBackedUp = File.ReadAllBytes(ab[1]);
    File.WriteAllBytes(ab[1], TestRunner.Gen(6060, 33_000));

    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(all));
    ws.Assert(plan.ToMove.Count == 0 && plan.Staying.Count == 1 && plan.DiscsToRetire == 0 && !plan.Worthwhile,
        $"nothing moves, b stays, nothing to retire ({plan.ToMove.Count}, {plan.Staying.Count}, {plan.DiscsToRetire})");
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.Burn.Success && result.FilesMoved == 0 && ws.BlankDiscRequests.Count == 0,
        $"nothing burned ({result.FilesMoved} moved, {ws.BlankDiscRequests.Count} discs asked for)");
    ws.Assert(result.Retired.Count == 0 && result.OpenDiscsKept == 0,
        $"none retired ({result.Retired.Count}, {result.OpenDiscsKept})");
    ws.Assert(result.DiscsInUse == 1, $"one disc in use after ({result.DiscsInUse})");
    var lz = await ws.RestoreAndVerifyLazy(burner, all, LazySelectionMode.ByFilePath,
        new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [ab[1]] = bBackedUp });
    ws.Assert(lz.Mismatches == 0 && lz.Restored == all.Count,
        $"restore gives b's backed-up version, from its open disc, and the rest: {lz.Mismatches} mismatches, {lz.Restored} restored");
});

await runner.Run("consolidation-retires-closed-discs-one-by-one", async ws =>
{
    // A first consolidation puts a b c d on two closed discs, two files each.
    // Both files of the first are changed and backed up, on one open disc; one
    // of the second is changed since. A second consolidation retires the first
    // closed disc (only older versions left on it) and the open one, nearly
    // empty, its pair moving; the second closed disc, holding the version that
    // stays, stays.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("r/a.bin", 30_000), ("r/b.bin", 30_000), ("r/c.bin", 30_000), ("r/d.bin", 30_000));
    await ws.BackupEachAsync(burner, srcs);
    var orch = ws.BuildOrchestrator(burner);
    var first = await orch.ConsolidateAsync(
        await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 70_000)),
        requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(first.Burn.DiscsWritten == 2 && first.Retired.Count == 4 && first.DiscsInUse == 2,
        $"first: {first.Burn.DiscsWritten} discs written, {first.Retired.Count} retired, {first.DiscsInUse} in use");
    var closed = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId))
        .Where(d => d.IsInUse).OrderBy(d => d.Id).ToList();
    ws.Assert(closed.Count == 2 && closed.All(d => !d.IsMultisession), "two closed discs in use");
    var onFirst = (await ws.Catalog.GetFilesOnDiscAsync(closed[0].Id)).Select(f => f.SourcePath).ToList();
    var onSecond = (await ws.Catalog.GetFilesOnDiscAsync(closed[1].Id)).Select(f => f.SourcePath).ToList();
    ws.Assert(onFirst.Count == 2 && onSecond.Count == 2, $"two files on each ({onFirst.Count}, {onSecond.Count})");

    int seed = 500;
    foreach (var path in onFirst)
        File.WriteAllBytes(path, TestRunner.Gen(seed++, 31_000));
    var (_, backup) = await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(backup.Success && backup.DiscsWritten == 1, "the changed pair backed up");
    File.WriteAllBytes(onSecond[0], TestRunner.Gen(seed++, 32_000));

    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs));
    ws.Assert(plan.ToMove.Count == 2 && plan.Staying.Count == 1 && plan.DiscsToRetire == 2 && plan.Worthwhile,
        $"the pair moves, two discs to retire ({plan.ToMove.Count}, {plan.Staying.Count}, {plan.DiscsToRetire}, {plan.Worthwhile})");
    var second = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    var retired = second.Retired.Select(d => d.Id).ToHashSet();
    ws.Assert(second.Retired.Count == 2 && retired.Contains(closed[0].Id) && !retired.Contains(closed[1].Id),
        $"retired the closed disc of older versions and the open one ({string.Join(",", second.Retired.Select(d => d.Label))})");
    ws.Assert(second.OlderVersionsOnRetired == 2, $"the pair's first versions are left on them ({second.OlderVersionsOnRetired})");
    ws.Assert(second.DiscsInUse == 2, $"two discs in use after ({second.DiscsInUse})");
});

await runner.Run("consolidation-leaves-a-copy-that-is-not-its-version", async ws =>
{
    // x is rewritten with other bytes of its size, its time put back: the plan,
    // which reads no content, takes it for unchanged; its copy's hash does not.
    var burner = ws.NewBurner();
    var x = ws.MakeTree(("x/x.bin", 40_000));
    var (_, r1) = await ws.Backup(x, burner: burner);
    var y = ws.MakeTree(("x/y.bin", 30_000));
    var both = x.Concat(y).ToList();
    var (_, r2) = await ws.Backup(both, burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(r1.Success && r2.Success, "two runs, two discs");
    var xDisc = (await ws.AllFileRecords()).Single(f => f.SourcePath == x[0]).DiscId;
    var time = File.GetLastWriteTimeUtc(x[0]);
    File.WriteAllBytes(x[0], TestRunner.Gen(4242, 40_000));
    File.SetLastWriteTimeUtc(x[0], time);

    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(both));
    ws.Assert(plan.ToMove.Count == 2, $"the plan takes both for unchanged ({plan.ToMove.Count})");
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.FilesMoved == 1 && result.FilesLeft == 1, $"moved {result.FilesMoved}, left {result.FilesLeft}");
    var xRecords = (await ws.AllFileRecords()).Where(f => f.SourcePath == x[0]).ToList();
    ws.Assert(xRecords.Count == 1 && xRecords[0].DiscId == xDisc, "x stays on its disc alone");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Single(d => d.Id == xDisc).Status == BurnSessionStatus.Completed, "and its disc stays in use");
    ws.Assert(result.Retired.Count == 0 && discs.All(d => d.Status != BurnSessionStatus.Superseded),
        $"y's session, its file moved, is kept with x's on their one disc ({result.Retired.Count} retired)");
});

await runner.Run("consolidation-leaves-a-file-changed-after-planning", async ws =>
{
    // Changed between the plan and the burn, a file is left on its disc: a
    // consolidation re-burns recorded versions, never what a file has become.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("p/a.bin", 30_000));
    await ws.Backup(a, burner: burner);
    var b = ws.MakeTree(("p/b.bin", 30_000));
    var both = a.Concat(b).ToList();
    await ws.Backup(both, burner: burner, existingSetId: ws.BackupSetId);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(both));
    ws.Assert(plan.ToMove.Count == 2, "both planned to move");
    File.WriteAllBytes(a[0], TestRunner.Gen(5150, 35_000));
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.FilesMoved == 1 && result.FilesLeft == 1, $"moved {result.FilesMoved}, left {result.FilesLeft}");
    var aRecords = (await ws.AllFileRecords()).Where(f => f.SourcePath == a[0]).ToList();
    ws.Assert(aRecords.Count == 1 && aRecords[0].Version == 1, "a keeps its one record, version 1, on its old disc");
});

await runner.Run("consolidation-stops-when-no-blank-disc-is-given", async ws =>
{
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("s/a.bin", 30_000));
    await ws.Backup(a, burner: burner);
    var b = ws.MakeTree(("s/b.bin", 30_000));
    await ws.Backup(a.Concat(b).ToList(), burner: burner, existingSetId: ws.BackupSetId);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(a.Concat(b).ToList()));
    bool cancelled = false;
    try { await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner, refuseAt: 1)); }
    catch (OperationCanceledException) { cancelled = true; }
    ws.Assert(cancelled, "refusing the blank disc cancels the consolidation");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count == 2 && discs.All(d => d.Status == BurnSessionStatus.Completed),
        "no disc written, none retired");
});

await runner.Run("replace-disc-records-the-versions-it-holds", async ws =>
{
    // Disc 1 holds a (v1) and b (v1); disc 2 c v1 and a v2. Then b changes. A
    // replacement of disc 1 records a as v2 (its source holds v2, the latest),
    // and b as a version of its own (v2), never as the v1 it no longer is.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("v/a.bin", 30_000), ("v/b.bin", 30_000));
    var (_, r1) = await ws.Backup(srcs, burner: burner);
    var aV2 = TestRunner.Gen(777, 31_000);
    ws.MakeTreeBytes(("v/a.bin", aV2));
    var c = ws.MakeTree(("v/c.bin", 20_000));
    var (_, r2) = await ws.Backup(srcs.Concat(c).ToList(), burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(r1.Success && r2.Success, "two runs");
    var bNew = TestRunner.Gen(888, 30_000);
    ws.MakeTreeBytes(("v/b.bin", bNew));

    var disc1 = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).First();
    var before = await ws.Catalog.GetFilesOnDiscAsync(disc1.Id);
    var orch = ws.BuildOrchestrator(burner);
    await orch.ReplaceDiscAsync(disc1.Id, Workspace.RecorderId, requestBlankDisc: ws.BlankDiscs(burner));
    var replacement = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single(d => d.Label.EndsWith("-Replacement"));
    ws.Assert(replacement.PhysicalDiscId is not null && replacement.PhysicalDiscId != disc1.PhysicalDiscId,
        "the replacement is a disc of its own");
    var onIt = await ws.Catalog.GetFilesOnDiscAsync(replacement.Id);
    var a = onIt.Single(f => f.SourcePath == srcs[0]);
    var b = onIt.Single(f => f.SourcePath == srcs[1]);
    ws.Assert(a.Version == 2, $"a's copy is recorded as the latest version it holds, 2 (got {a.Version})");
    ws.Assert(b.Version == 2 && b.Hash != before.Single(f => f.SourcePath == srcs[1]).Hash,
        $"b's copy, changed, is a version of its own, 2 (got {b.Version})");
    var expected = new Dictionary<string, byte[]> { [srcs[0]] = aV2, [srcs[1]] = bNew };
    var lz = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByFilePath, expected);
    ws.Assert(lz.Mismatches == 0, $"restore gives a's and b's latest: {lz.Mismatches} mismatches");
});

await runner.Run("a-disc-whose-files-all-dropped-out-is-skipped", async ws =>
{
    // Planned [a b] [c]; a is deleted before the burn. The gap it leaves takes c
    // onto the first disc, so the second has nothing left: nothing is asked for
    // or burned for it, and c is on one disc only.
    var srcs = ws.MakeTree(("e/a.bin", 50_000), ("e/b.bin", 40_000), ("e/c.bin", 40_000));
    var (_, result) = await ws.Backup(srcs, capacityBytes: 100_000,
        betweenPlanAndExecute: () => { File.Delete(srcs[0]); return Task.CompletedTask; });
    ws.Assert(result.DiscsWritten == 1, $"one disc written ({result.DiscsWritten})");
    ws.Assert(ws.BlankDiscRequests.Count == 0, $"no blank disc asked for ({ws.BlankDiscRequests.Count})");
    var records = await ws.AllFileRecords();
    ws.Assert(records.Count(r => r.SourcePath == srcs[2]) == 1, "c recorded once");
    ws.Assert(result.FailedFiles.Count == 1 && result.FailedFiles[0].Path == srcs[0], "a failed: gone");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count == 1 && discs[0].SequenceNumber == 1, "one disc record, numbered 1");
});

await runner.Run("a-file-grown-past-its-disc-goes-on-the-next", async ws =>
{
    // a, b and c fit one disc as planned; c grows before it is staged, past what
    // is left of the disc. It goes on a second disc as it now is.
    var srcs = ws.MakeTree(("g/a.bin", 90_000), ("g/b.bin", 85_000), ("g/c.bin", 80_000));
    var grown = TestRunner.Gen(3131, 250_000);
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 300_000,
        betweenPlanAndExecute: () => { File.WriteAllBytes(srcs[2], grown); return Task.CompletedTask; });
    ws.Assert(result.Success && result.FailedFiles.Count == 0 && result.DiscsWritten == 2,
        $"two discs, nothing failed ({result.DiscsWritten}, {result.FailedFiles.Count})");
    var c = (await ws.AllFileRecords()).Where(r => r.SourcePath == srcs[2]).ToList();
    ws.Assert(c.Count == 1 && c[0].SizeBytes == grown.Length, $"c recorded once, as it now is ({c.Count})");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0 && r.Restored == 3, $"restore: {r.Mismatches} mismatches, {r.Restored} restored");
});

await runner.Run("a-split-file-stopped-between-discs-keeps-its-older-version", async ws =>
{
    // big's second version is split across two discs, and the run stops when
    // the second disc is refused. Until its last chunk is recorded, the split
    // copy is no version to restore: big's first stays its latest.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("sp/big.bin", 100_000));
    var v1 = File.ReadAllBytes(big[0]);
    await ws.Backup(big, burner: burner);
    ws.MakeTreeBytes(("sp/big.bin", TestRunner.Gen(4711, 100_000)));
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanAsync(ws.JobFor(big, capacityBytes: 60_000, allowSplitting: true));
    bool stopped = false;
    try { await orch.ExecuteAsync(plan, requestBlankDisc: ws.BlankDiscs(burner, refuseAt: 1)); }
    catch (OperationCanceledException) { stopped = true; }
    ws.Assert(stopped, "refusing the second disc stops the run");
    var latest = (await ws.Catalog.GetActiveLatestRecordsUnderPrefixAsync(ws.BackupSetId, ""))
        .Single(f => f.SourcePath.Equals(big[0], StringComparison.OrdinalIgnoreCase));
    ws.Assert(latest.Version == 1 && !latest.IsSplit, $"big's latest version is still 1 (got {latest.Version})");
    var lz = await ws.RestoreAndVerifyLazy(burner, big, LazySelectionMode.ByFilePath,
        new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [big[0]] = v1 });
    ws.Assert(lz.Mismatches == 0 && lz.Restored == 1,
        $"restore gives big's first version: {lz.Mismatches} mismatches, {lz.Restored} restored");

    // The hidden copy is no backup of big: the next run backs it up again.
    var (_, again) = await ws.Backup(big, burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(again.Success && again.DiscsWritten == 1, $"the next run backs big up ({again.DiscsWritten} discs)");
    var now = await ws.RestoreAndVerifyLazy(burner, big, LazySelectionMode.ByFilePath);
    ws.Assert(now.Mismatches == 0 && now.Restored == 1,
        $"restore then gives big as it is: {now.Mismatches} mismatches, {now.Restored} restored");
});

await runner.Run("a-blank-disc-too-small-is-asked-again", async ws =>
{
    // The blank disc in the drive holds 40 KB, the disc to burn needs 50 KB: a
    // bigger one is asked for.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 40_000);
    ws.OnBlankDisc = b => b.DiscCapacityBytes = 200_000;
    var srcs = ws.MakeTree(("t/a.bin", 50_000));
    var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 100_000);
    ws.Assert(result.Success && result.DiscsWritten == 1, "the run burns once given a big enough disc");
    ws.Assert(ws.BlankDiscRequests.Count == 1 && ws.BlankDiscRequests[0].Reason.Contains("40,000"),
        $"one blank disc asked for, saying the one in the drive is too small ({string.Join(" | ", ws.BlankDiscRequests)})");
});

await runner.Run("a-run-appends-only-when-the-open-disc-has-room", async ws =>
{
    // The open disc in the drive has 20 KB left; the next run needs 30 KB, so it
    // asks for a blank disc rather than appending past the end.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 50_000);
    var a = ws.MakeTree(("o/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 50_000);
    var b = ws.MakeTree(("o/b.bin", 30_000));
    var (_, second) = await ws.Backup(a.Concat(b).ToList(), burner: burner, capacityBytes: 50_000,
        existingSetId: ws.BackupSetId);
    ws.Assert(second.Success && ws.BlankDiscRequests.Count == 1,
        $"one blank disc asked for ({ws.BlankDiscRequests.Count})");
    ws.Assert(ws.BlankDiscRequests[0] is { Label: "Disc-002", Disc: 1 },
        $"named by the set's numbering, the run's first ({string.Join(" | ", ws.BlankDiscRequests)})");
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(media.SessionCount == 1, $"the run's disc is a fresh one (sessions on it: {media.SessionCount})");
});

await runner.Run("consolidation-verifies-its-discs-whatever-the-set-says", async ws =>
{
    // The set burns without reading back; a consolidation reads its discs back
    // anyway, since the discs it retires go on their word. A disc that fails the
    // read-back retires nothing.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("vf/a.bin", 30_000));
    await ws.Backup(a, burner: burner);
    var b = ws.MakeTree(("vf/b.bin", 30_000));
    var both = a.Concat(b).ToList();
    await ws.Backup(both, burner: burner, existingSetId: ws.BackupSetId);
    burner.SimulateVerifyFailure = true;
    var job = ws.JobFor(both);
    job.VerifyAfterBurn = false;
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(job);
    bool failed;
    try { failed = !(await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner))).Burn.Success; }
    catch (Exception ex) when (ex is not OperationCanceledException) { failed = true; }
    ws.Assert(failed, "the failed read-back fails the consolidation");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(discs.Count(d => d.IsInUse) == 2 && discs.All(d => d.Status != BurnSessionStatus.Superseded),
        "no disc retired");
});

await runner.Run("consolidation-leaves-full-closed-discs-alone", async ws =>
{
    // Two closed discs from a consolidation, each most of the way full, then a
    // backup adding e on an open disc. A consolidation would move only e: the
    // full closed discs would cost about the discs they free; and e alone is
    // not worth a fresh disc.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("f/a.bin", 30_000), ("f/b.bin", 30_000), ("f/c.bin", 30_000), ("f/d.bin", 30_000));
    await ws.BackupEachAsync(burner, srcs);
    var orch = ws.BuildOrchestrator(burner);
    await orch.ConsolidateAsync(await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 70_000)),
        requestBlankDisc: ws.BlankDiscs(burner));
    var e = ws.MakeTree(("f/e.bin", 20_000));
    var all = srcs.Concat(e).ToList();
    await ws.Backup(all, burner: burner, existingSetId: ws.BackupSetId);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(all, capacityBytes: 70_000));
    ws.Assert(plan.ToMove.Count == 1 && plan.ToMove[0].SourcePath == e[0] && plan.DiscsToRetire == 1 && !plan.Worthwhile,
        $"only e moves, not worthwhile ({plan.ToMove.Count}, {plan.DiscsToRetire}, {plan.Worthwhile})");
});

await runner.Run("a-file-too-big-for-the-open-disc-goes-whole-on-a-fresh-one", async ws =>
{
    // The open disc in the drive has 40 KB left; the next run's files are 70 KB
    // and an empty one, splitting off. They go on a fresh disc together, the big
    // one whole: nothing is split from the open disc's free space, nor appended
    // to it for the empty file alone.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 100_000);
    var a = ws.MakeTree(("w/a.bin", 60_000));
    await ws.Backup(a, burner: burner, useCapacityOverride: false);
    var b = ws.MakeTree(("w/b.bin", 70_000), ("w/keep", 0));
    var (_, second) = await ws.Backup(a.Concat(b).ToList(), burner: burner, useCapacityOverride: false,
        existingSetId: ws.BackupSetId);
    var bRecord = (await ws.AllFileRecords()).Single(r => r.SourcePath == b[0]);
    ws.Assert(second.Success && second.DiscsWritten == 1 && !bRecord.IsSplit,
        $"b whole on one disc ({second.DiscsWritten} discs, split {bRecord.IsSplit})");
    ws.Assert(ws.BlankDiscRequests.Count == 1, $"a blank disc asked for ({ws.BlankDiscRequests.Count})");
});

await runner.Run("a-disc-opened-beyond-the-plan-holds-a-fresh-discs-worth", async ws =>
{
    // The open disc has 40 KB left, and the run's c (20 KB) and d (10 KB) are
    // planned onto it. d grows to 80 KB before it is staged: it goes on a disc
    // after, a fresh one, whole.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 100_000);
    var a = ws.MakeTree(("x/a.bin", 60_000));
    await ws.Backup(a, burner: burner, useCapacityOverride: false);
    var cd = ws.MakeTree(("x/c.bin", 20_000), ("x/d.bin", 10_000));
    var all = a.Concat(cd).ToList();
    var (_, second) = await ws.Backup(all, burner: burner, useCapacityOverride: false, allowSplitting: true,
        existingSetId: ws.BackupSetId,
        betweenPlanAndExecute: () => { File.WriteAllBytes(cd[1], TestRunner.Gen(8080, 80_000)); return Task.CompletedTask; });
    var dRecord = (await ws.AllFileRecords()).Where(r => r.SourcePath == cd[1]).ToList();
    ws.Assert(second.Success && second.DiscsWritten == 2 && dRecord.Count == 1 && !dRecord[0].IsSplit,
        $"d whole on a second disc ({second.DiscsWritten} discs, {dRecord.Count} records, split {dRecord.FirstOrDefault()?.IsSplit})");
});

await runner.Run("a-wait-for-a-blank-disc-locks-no-source", async ws =>
{
    // Staged in place, each file is held from staging to the burn. Asked for
    // each later disc, the user's programs can still write every source file.
    var srcs = ws.MakeTree(("l/a.bin", 60_000), ("l/b.bin", 60_000), ("l/c.bin", 60_000));
    var locked = new List<string>();
    ws.OnBlankDisc = _burner =>
    {
        foreach (var path in srcs)
        {
            try { using var _ = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); }
            catch (IOException) { locked.Add(Path.GetFileName(path)); }
        }
    };
    var (_, result) = await ws.Backup(srcs, capacityBytes: 100_000, stagingMode: DiscStagingMode.InPlace);
    ws.Assert(result.Success && result.DiscsWritten == 3 && ws.BlankDiscRequests.Count == 2,
        $"three discs, two asked for ({result.DiscsWritten}, {ws.BlankDiscRequests.Count})");
    ws.Assert(locked.Count == 0, $"no source locked while asking ({string.Join(", ", locked)})");
});

await runner.Run("the-catalog-goes-on-the-last-disc-burned", async ws =>
{
    // Planned [a b] [c] with the catalog; a is deleted before the burn, the gap
    // takes c onto the first disc, and the second slot burns nothing. The
    // catalog is on the first disc, the run's last.
    var srcs = ws.MakeTree(("y/a.bin", 2_000_000), ("y/b.bin", 1_600_000), ("y/c.bin", 1_600_000));
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 4_700_000, includeCatalog: true,
        betweenPlanAndExecute: () => { File.Delete(srcs[0]); return Task.CompletedTask; });
    ws.Assert(result.DiscsWritten == 1, $"one disc ({result.DiscsWritten})");
    ws.Assert(Workspace.CatalogOn(burner, 1, "Disc-001") is not null,
        "the catalog is on it");
});

await runner.Run("the-plan-keeps-room-for-the-catalog", async ws =>
{
    // Five files fill a 1 MB disc but for 50 KB; the catalog needs more. The
    // plan moves files to a second disc to make room for it there, so no disc
    // overflows.
    var burner = ws.NewBurner(b => b.ActualCapacityBytes = 1_000_000);
    var srcs = ws.MakeTree(("z/a.bin", 190_000), ("z/b.bin", 190_000), ("z/c.bin", 190_000),
        ("z/d.bin", 190_000), ("z/e.bin", 190_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "catalog-room", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanAsync(ws.JobFor(srcs, capacityBytes: 1_000_000, includeCatalog: true));
    var last = plan.DiscAllocations.LastOrDefault();
    ws.Assert(plan.DiscAllocations.Count == 2 && last is { ReservedBytes: > 0 },
        $"two discs, room kept on the last ({plan.DiscAllocations.Count}, {last?.ReservedBytes})");
    if (plan.DiscAllocations.Count == 2)
    {
        var result = await orch.ExecuteAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
        ws.Assert(result.Success && result.FailedFiles.Count == 0 && result.DiscsWritten == 2
                  && ws.BlankDiscRequests.Count == 1,
            $"two discs, no overflow ({result.DiscsWritten}, {ws.BlankDiscRequests.Count} asked for, "
            + $"{string.Join("; ", result.FailedFiles.Select(f => f.Error))})");
        ws.Assert(Workspace.CatalogOn(burner, 2, "Disc-002") is not null,
            "the catalog is on the second disc");
    }
});

await runner.Run("an-exclusion-saved-during-a-run-keeps-files-off-its-discs", async ws =>
{
    // Six files, two to a disc. A rule that excludes three of them is saved as
    // the first disc is staged: none of the three is burned, the one being staged
    // included, and the catalog still goes on the run's last disc.
    var burner = ws.NewBurner(b => b.ActualCapacityBytes = 200_000);
    var srcs = ws.MakeTree(("x/1.bin", 90_000), ("x/1.tmp", 90_000), ("x/2.bin", 90_000),
        ("x/2.tmp", 90_000), ("x/3.bin", 90_000), ("x/3.tmp", 90_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet
    {
        Name = "live-exclusions", CreatedUtc = DateTime.UtcNow, JobOptions = new JobOptions(),
    });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    var job = ws.JobFor(srcs, capacityBytes: 200_000, includeCatalog: true);
    job.OptionsReadAtStamp = await ws.Catalog.GetBackupSetsChangeStampAsync();
    var plan = await orch.PlanAsync(job);

    string? staging = null;
    var result = await orch.ExecuteAsync(plan, new SyncProgress<BackupProgress>(p =>
    {
        if (staging is not null || p.CurrentFileActivity != "Staging files" || p.CurrentFile.Length == 0)
            return;
        staging = p.CurrentFile;
        set.JobOptions.ExcludedExtensions.Add("*.tmp");
        ws.Catalog.UpdateBackupSetMetadataAsync(set).GetAwaiter().GetResult();
        Thread.Sleep(2500);
    }), requestBlankDisc: ws.BlankDiscs(burner));

    var recorded = await ws.Catalog.GetAllFilesForBackupSetAsync(ws.BackupSetId);
    ws.Assert(plan.Diff.NewFiles.Count == 6 && staging is not null && srcs.Contains(staging, StringComparer.OrdinalIgnoreCase),
        $"staging names the file it is on, by its full path ({staging})");
    ws.Assert(result.Success && result.FailedFiles.Count == 0 && result.FilesExcludedSincePlanned == 3,
        $"the run says it left three out ({result.FilesExcludedSincePlanned}; "
        + $"{string.Join("; ", result.FailedFiles.Select(f => f.Error))})");
    ws.Assert(recorded.Count == 3 && recorded.All(f => f.SourcePath.EndsWith(".bin")),
        $"none of them is recorded ({string.Join(", ", recorded.Select(f => Path.GetFileName(f.SourcePath)))})");
    ws.Assert(!burner.GetAllDiscPaths().SelectMany(d => Directory.EnumerateFiles(d, "*.tmp", SearchOption.AllDirectories)).Any(),
        "or on a disc");
    ws.Assert(Enumerable.Range(1, result.DiscsWritten).Any(n => Workspace.CatalogOn(burner, n, $"Disc-{n:D3}") is not null),
        $"the catalog is on one of the {result.DiscsWritten} disc(s)");
});

await runner.Run("a-file-put-off-to-another-disc-and-then-excluded-asks-for-no-disc", async ws =>
{
    // The middle file of three grows as the first is staged, no longer fits, and
    // is put off to a second disc. Excluded before the first is burned, it needs
    // none: the catalog goes on the first, and no blank disc is asked for.
    var burner = ws.NewBurner(b => b.ActualCapacityBytes = 400_000);
    var srcs = ws.MakeTree(("y/a.bin", 70_000), ("y/b.log", 60_000), ("y/c.bin", 50_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet
    {
        Name = "put-off", CreatedUtc = DateTime.UtcNow, JobOptions = new JobOptions(),
    });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    var job = ws.JobFor(srcs, capacityBytes: 400_000, includeCatalog: true);
    job.OptionsReadAtStamp = await ws.Catalog.GetBackupSetsChangeStampAsync();
    var plan = await orch.PlanAsync(job);

    var staged = new List<string>();
    var result = await orch.ExecuteAsync(plan, new SyncProgress<BackupProgress>(p =>
    {
        if (p.CurrentFileActivity != "Staging files" || p.CurrentFile.Length == 0)
            return;
        staged.Add(Path.GetFileName(p.CurrentFile));
        if (staged.Count == 1)
            File.WriteAllBytes(srcs[1], new byte[390_000]);
        if (staged.Count == 3)
        {
            set.JobOptions.ExcludedExtensions.Add("*.log");
            ws.Catalog.UpdateBackupSetMetadataAsync(set).GetAwaiter().GetResult();
        }
        Thread.Sleep(staged.Count == 3 ? 2500 : 600);   // past the report's cadence, or the save's look
    }), requestBlankDisc: ws.BlankDiscs(burner));

    ws.Assert(staged.SequenceEqual(["a.bin", "b.log", "c.bin"]), $"staged in order ({string.Join(", ", staged)})");
    ws.Assert(result.Success && result.DiscsWritten == 1 && result.FilesExcludedSincePlanned == 1
              && ws.BlankDiscRequests.Count == 0,
        $"one disc, nothing asked, one left out ({result.DiscsWritten}, {ws.BlankDiscRequests.Count}, "
        + $"{result.FilesExcludedSincePlanned}; {string.Join("; ", result.FailedFiles.Select(f => f.Error))})");
    ws.Assert(Workspace.CatalogOn(burner, 1, "Disc-001") is not null, "the catalog is on it");
});

foreach (var staging in new[] { DiscStagingMode.TemporaryCopy, DiscStagingMode.InPlace })
await runner.Run($"a-cancel-while-staging-is-no-failed-file-{staging}", async ws =>
{
    // Cancelled as a file is being staged: the run ends, cancelled. The file did
    // not fail, and there is nothing to ask about it.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("q/a.bin", 90_000), ("q/b.bin", 90_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "cancel-staging", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanAsync(ws.JobFor(srcs, stagingMode: staging));
    using var cts = new CancellationTokenSource();
    int asked = 0;
    bool cancelled = false;
    try
    {
        await orch.ExecuteAsync(plan,
            new SyncProgress<BackupProgress>(p => { if (p.CurrentFile.EndsWith(".bin")) cts.Cancel(); }),
            onFailure: (_, _, _) => { asked++; return Task.FromResult(new FailureDecision { Action = BurnFailureAction.Skip }); },
            requestBlankDisc: ws.BlankDiscs(burner), ct: cts.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    ws.Assert(cancelled && asked == 0, $"cancelled, with nothing asked (cancelled {cancelled}, asked {asked} time(s))");
    ws.Assert((await ws.Catalog.GetAllFilesForBackupSetAsync(ws.BackupSetId)).Count == 0, "and nothing recorded");
});

await runner.Run("a-plan-with-no-disc-in-the-drive-takes-the-sets-own", async ws =>
{
    // The set's discs hold 200 KB. Planned with nothing readable in the drive,
    // a fresh disc is taken to hold what the set's own did, not a BD-R's 25 GB.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 200_000);
    var a = ws.MakeTree(("n/a.bin", 50_000));
    await ws.Backup(a, burner: burner, useCapacityOverride: false);
    var a2 = ws.MakeTree(("n/a2.bin", 50_000));
    a = a.Concat(a2).ToList();
    await ws.Backup(a, burner: burner, useCapacityOverride: false, existingSetId: ws.BackupSetId);
    var recorded = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(recorded.Count == 2 && recorded.All(d => d.Capacity == 200_000),
        $"each disc recorded as holding 200,000, the appended session's too ({string.Join(", ", recorded.Select(d => d.Capacity))})");
    burner.SimulateNoMedia = true;
    var b = ws.MakeTree(("n/b.bin", 50_000));
    var orch = ws.BuildOrchestrator(burner);
    BackupPlan? plan = null;
    try { plan = await orch.PlanAsync(ws.JobFor(a.Concat(b).ToList(), useCapacityOverride: false)); }
    catch (Exception ex) { ws.Assert(false, $"planning threw {ex.GetType().Name}: {ex.Message}"); }
    ws.Assert(plan is { FreshDiscCapacityBytes: 200_000 },
        $"a fresh disc holds the set's 200,000 bytes (got {plan?.FreshDiscCapacityBytes})");
});

await runner.Run("the-catalog-on-the-last-disc-knows-that-disc", async ws =>
{
    // Two runs, the catalog on each one's disc. Imported into a fresh set, the
    // second disc's copy knows every disc, its own included: every file
    // restores from it alone.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("h/a.bin", 300_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true);
    var b = ws.MakeTree(("h/b.bin", 300_000));
    var all = a.Concat(b).ToList();
    var (_, second) = await ws.Backup(all, burner: burner, capacityBytes: 4_700_000, includeCatalog: true,
        existingSetId: ws.BackupSetId);
    ws.Assert(second.Success && second.DiscsWritten == 1, $"the second run burns one disc ({second.DiscsWritten})");
    // Named by its disc: the session appended to the first run's open disc
    // must not meet that session's copy.
    string snapshot = Workspace.CatalogOn(burner, 2, "Disc-002") ?? "(none)";
    string mode = "";
    if (File.Exists(snapshot))
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={snapshot};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        mode = (string)cmd.ExecuteScalar()!;
    }
    ws.Assert(mode == "delete", $"the second disc's catalog is one file, in rollback mode ({mode})");
    var fresh = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "imported", CreatedUtc = DateTime.UtcNow });
    int imported = File.Exists(snapshot) ? await ws.Catalog.ImportSetHistoryAsync(fresh.Id, snapshot) : 0;
    ws.Assert(imported == 2, $"both files' records imported ({imported})");
    string original = await ws.Catalog.GetSetDiscIdentityAsync(ws.BackupSetId);
    string carried = await ws.Catalog.GetSetDiscIdentityAsync(fresh.Id);
    ws.Assert(carried != original,
        "imported beside the set it came from, the copy gets an identity of its own: the discs stay that set's");
    ws.BackupSetId = fresh.Id;
    var lz = await ws.RestoreAndVerifyLazy(burner, all, LazySelectionMode.ByFilePath);
    ws.Assert(lz.Mismatches == 0 && lz.Restored == 2,
        $"every file restores from the imported copy: {lz.Mismatches} mismatches, {lz.Restored} restored");
});

await runner.Run("a-file-that-fits-only-without-the-catalog-stays-whole", async ws =>
{
    // A 990 KB file on 1 MB discs, with the catalog: it fits a disc whole only
    // without the catalog. It stays whole, splitting being off, and the catalog
    // is left out, and said so.
    var srcs = ws.MakeTree(("q/big.bin", 990_000));
    var (_, result) = await ws.Backup(srcs, capacityBytes: 1_000_000, includeCatalog: true);
    var record = (await ws.AllFileRecords()).Single();
    ws.Assert(result.DiscsWritten == 1 && !record.IsSplit,
        $"one disc, the file whole ({result.DiscsWritten} discs, split {record.IsSplit})");
    ws.Assert(result.FailedFiles.Count == 1 && result.FailedFiles[0].Path.StartsWith("LithicBackup-Catalog-"),
        $"the catalog left out ({string.Join("; ", result.FailedFiles.Select(f => f.Path))})");
});

await runner.Run("a-consolidation-puts-the-catalog-where-it-ends", async ws =>
{
    // Planned [a b] [c] with the catalog; c changes after planning, so the
    // consolidation leaves it and ends with the first disc: the catalog is on it.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("k4/a.bin", 2_000_000), ("k4/b.bin", 2_000_000), ("k4/c.bin", 1_000_000));
    await ws.BackupEachAsync(burner, srcs);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 4_700_000, includeCatalog: true));
    ws.Assert(plan.Burn.DiscAllocations.Count == 2, $"two discs planned ({plan.Burn.DiscAllocations.Count})");
    File.WriteAllBytes(srcs[2], TestRunner.Gen(4040, 1_100_000));
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.Burn.DiscsWritten == 1 && result.Burn.FailedFiles.Count == 0,
        $"one disc, nothing failed ({result.Burn.DiscsWritten}, {string.Join("; ", result.Burn.FailedFiles.Select(f => f.Path))})");
    ws.Assert(Workspace.CatalogOn(burner, 4, "Disc-004") is not null,
        "the catalog is on the one disc burned");
});

await runner.Run("a-run-says-when-no-disc-got-the-catalog", async ws =>
{
    // As above, but c is rewritten with other bytes of its size and time: it
    // looks unchanged until its copy's hash says otherwise, on the second disc,
    // which then burns nothing. No disc has the catalog, and the run says so.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("k5/a.bin", 2_000_000), ("k5/b.bin", 2_000_000), ("k5/c.bin", 1_000_000));
    await ws.BackupEachAsync(burner, srcs);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 4_700_000, includeCatalog: true));
    var time = File.GetLastWriteTimeUtc(srcs[2]);
    File.WriteAllBytes(srcs[2], TestRunner.Gen(5050, 1_000_000));
    File.SetLastWriteTimeUtc(srcs[2], time);
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.Burn.DiscsWritten == 1, $"one disc burned ({result.Burn.DiscsWritten})");
    ws.Assert(result.Burn.FailedFiles.Any(f => f.Path == "LithicBackup-Catalog"),
        $"the run says no disc has the catalog ({string.Join("; ", result.Burn.FailedFiles.Select(f => f.Path))})");
});

await runner.Run("a-re-plan-after-a-short-disc-keeps-room-for-the-catalog", async ws =>
{
    // The discs claim 10 MB and hold 5. The re-plan after the first overflows
    // keeps room for the catalog on its last disc, as the plan did.
    var burner = ws.NewBurner(b => b.ActualCapacityBytes = 5_000_000);
    var srcs = ws.MakeTree(("r5/a.bin", 2_475_000), ("r5/b.bin", 2_475_000), ("r5/c.bin", 2_475_000),
        ("r5/d.bin", 2_475_000));
    var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 10_000_000, includeCatalog: true);
    ws.Assert(result.Success && result.FailedFiles.Count == 0,
        $"everything burned, the catalog too ({string.Join("; ", result.FailedFiles.Select(f => f.Path + ": " + f.Error))})");
});

await runner.Run("a-consolidation-rescues-what-is-only-on-a-bad-disc", async ws =>
{
    // The set's one disc is marked bad (a replacement that never happened). Its
    // files' latest versions, their sources unchanged, are re-burned though no
    // disc retires.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("bd/a.bin", 30_000), ("bd/b.bin", 30_000));
    await ws.Backup(srcs, burner: burner);
    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    await ws.Catalog.MarkDiscAsBadAsync(disc.Id);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs));
    ws.Assert(plan.ToMove.Count == 2 && plan.Rescued == 2 && plan.DiscsToRetire == 0 && !plan.Worthwhile,
        $"both rescued, not offered for that alone ({plan.ToMove.Count}, {plan.Rescued}, {plan.DiscsToRetire}, {plan.Worthwhile})");
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.FilesMoved == 2 && result.DiscsInUse == 1, $"moved {result.FilesMoved}, {result.DiscsInUse} in use");
    var lz = await ws.RestoreAndVerifyLazy(burner, srcs, LazySelectionMode.ByFilePath);
    ws.Assert(lz.Mismatches == 0 && lz.Restored == 2, $"restore from the fresh disc: {lz.Mismatches} mismatches, {lz.Restored} restored");
});

await runner.Run("the-catalog-fits-the-disc-in-the-drive", async ws =>
{
    // Planned for 1 MB discs; the blank disc inserted holds 610 KB. The file
    // (600 KB) fits it; the catalog beside it would not, and is left out rather
    // than overflowing the disc.
    var burner = ws.NewBurner(b => { b.DiscCapacityBytes = 610_000; b.ActualCapacityBytes = 610_000; });
    var srcs = ws.MakeTree(("cf/a.bin", 600_000));
    var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, includeCatalog: true);
    ws.Assert(result.DiscsWritten == 1 && burner.BurnsAttempted == 1,
        $"one disc, burned once: no overflow and retry ({result.DiscsWritten}, {burner.BurnsAttempted} burns)");
    ws.Assert(result.FailedFiles.Count == 1 && result.FailedFiles[0].Path.StartsWith("LithicBackup-Catalog-"),
        $"the catalog left out ({string.Join("; ", result.FailedFiles.Select(f => f.Path))})");
});

await runner.Run("a-plan-keeps-the-catalogs-room-within-the-disc", async ws =>
{
    // One 600 KB file on a 1 MB disc, with the catalog: the room kept for it
    // comes out of the disc's free space, never on top of it.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("pk/a.bin", 600_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "room", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var plan = await ws.BuildOrchestrator(burner).PlanAsync(ws.JobFor(srcs, capacityBytes: 1_000_000, includeCatalog: true));
    var only = plan.DiscAllocations.Single();
    ws.Assert(only.ReservedBytes > 0 && only.TotalBytes + only.FreeBytes + only.ReservedBytes == 1_000_000,
        $"files, free space and kept room make the disc ({only.TotalBytes} + {only.FreeBytes} + {only.ReservedBytes})");
});

await runner.Run("a-cancel-after-the-write-still-records-the-disc", async ws =>
{
    // The run is cancelled once its disc is written, during the read-back. The
    // disc is recorded all the same, and the next run appends to it without
    // meeting its paths.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("cw/a.bin", 40_000));
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "cancel", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    using var cts = new CancellationTokenSource();
    burner.OnSessionWritten = cts.Cancel;
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanAsync(ws.JobFor(a, includeCatalog: true));
    bool cancelled = false;
    try { await orch.ExecuteAsync(plan, requestBlankDisc: ws.BlankDiscs(burner), ct: cts.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    burner.OnSessionWritten = null;
    ws.Assert(cancelled, "the run ends cancelled");
    ws.Assert((await ws.AllFileRecords()).Count(r => r.SourcePath == a[0]) == 1, "the written disc is recorded");
    var b = ws.MakeTree(("cw/b.bin", 40_000));
    var (_, next) = await ws.Backup(a.Concat(b).ToList(), burner: burner, existingSetId: ws.BackupSetId,
        includeCatalog: true);
    ws.Assert(next.Success && next.DiscsWritten == 1,
        $"the next run appends ({next.DiscsWritten}, {string.Join("; ", next.FailedFiles.Select(f => f.Error))})");
});

await runner.Run("a-backup-appends-only-to-a-disc-of-its-own", async ws =>
{
    // Set A's first backup leaves its disc open in the drive. Set B's first
    // backup does not append to it: it asks for a blank disc.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("os/a.bin", 40_000));
    var (_, first) = await ws.Backup(a, burner: burner, includeCatalog: true);
    ws.BlankDiscRequests.Clear();
    var b = ws.MakeTree(("os/b.bin", 40_000));
    var (_, second) = await ws.Backup(b, burner: burner, includeCatalog: true);
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(first.Success && second.Success && second.DiscsWritten == 1 && ws.BlankDiscRequests.Count == 1
              && media.SessionCount == 1,
        $"B on a fresh disc of its own ({second.Success}, {ws.BlankDiscRequests.Count} asked for, {media.SessionCount} sessions)");
});

await runner.Run("the-sessions-of-one-disc-count-once", async ws =>
{
    // Three runs append to one disc: three records of one physical disc, which
    // counts once, its identity written by its first session only.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("so1/a.bin", 30_000));
    await ws.Backup(srcs, burner: burner);
    for (int i = 0; i < 2; i++)
    {
        srcs.AddRange(ws.MakeTree(($"so1/{i}.bin", 30_000)));
        await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId);
    }
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    int inUse = await ws.Catalog.GetIncrementalDiscCountAsync(ws.BackupSetId);
    int identities = Enumerable.Range(1, 3)
        .Count(n => File.Exists(Path.Combine(burner.GetDiscPath(Workspace.RecorderId, n), "LithicBackup-Disc.id")));
    ws.Assert(discs.Count == 3 && discs.Select(d => d.PhysicalDiscId).Distinct().Count() == 1
              && discs[0].PhysicalDiscId is not null && inUse == 1 && identities == 1,
        $"three sessions of one disc ({discs.Count} records, {discs.Select(d => d.PhysicalDiscId).Distinct().Count()} discs, "
        + $"{inUse} in use, {identities} identity files)");
});

await runner.Run("a-disc-without-an-identity-is-not-appended-to", async ws =>
{
    // The open disc in the drive was burned by something else (no identity):
    // the backup asks for a blank disc rather than append to it.
    var burner = ws.NewBurner();
    var foreign = ws.MakeTree(("fr/other.bin", 20_000));
    await burner.BurnAsync(Workspace.RecorderId, [new BurnItem("other.bin", foreign[0])],
        new BurnOptions { Multisession = true, VerifyAfterBurn = false });
    var srcs = ws.MakeTree(("fr/a.bin", 30_000));
    var (_, result) = await ws.Backup(srcs, burner: burner);
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(result.Success && ws.BlankDiscRequests.Count == 1 && media.SessionCount == 1,
        $"a fresh disc ({ws.BlankDiscRequests.Count} asked for, {media.SessionCount} sessions)");
});

await runner.Run("consolidation-retires-one-physical-disc-of-several", async ws =>
{
    // Three physical discs: a and b on the first, c on the second, d on the
    // third. b changes since, so the first is pinned; the other two, nearly
    // empty, retire on their own, c and d moving.
    var burner = ws.NewBurner();
    var ab = ws.MakeTree(("pd/a.bin", 30_000), ("pd/b.bin", 30_000));
    await ws.Backup(ab, burner: burner);
    var all = ab.ToList();
    foreach (var name in new[] { "c", "d" })
    {
        burner.InsertBlankDisc(Workspace.RecorderId);
        all.AddRange(ws.MakeTree(($"pd/{name}.bin", 30_000)));
        await ws.Backup(all, burner: burner, existingSetId: ws.BackupSetId);
    }
    File.WriteAllBytes(ab[1], TestRunner.Gen(7171, 33_000));
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(all));
    ws.Assert(plan.DiscsInUse == 3 && plan.DiscsToRetire == 2 && plan.ToMove.Count == 2 && plan.Worthwhile,
        $"two of three discs retire ({plan.DiscsInUse}, {plan.DiscsToRetire}, {plan.ToMove.Count}, {plan.Worthwhile})");
    var result = await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    ws.Assert(result.Retired.Count == 2 && result.DiscsInUse == 2,
        $"the two retired, the pinned one and the fresh one in use ({result.Retired.Count}, {result.DiscsInUse})");
});

await runner.Run("full-open-discs-are-not-moved-for-nothing", async ws =>
{
    // Two closed discs from a consolidation, then three of the four files
    // changed and backed up on an open disc, which they fill: the closed discs,
    // holding one latest version between them, retire, d moving; the open disc,
    // as full as a fresh one would be, stays.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("fo/a.bin", 30_000), ("fo/b.bin", 30_000), ("fo/c.bin", 30_000), ("fo/d.bin", 30_000));
    await ws.BackupEachAsync(burner, srcs);
    var orch = ws.BuildOrchestrator(burner);
    await orch.ConsolidateAsync(await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 70_000)),
        requestBlankDisc: ws.BlankDiscs(burner));
    var closed = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Where(d => d.IsInUse).ToList();
    var dDisc = (await ws.AllFileRecords()).Single(r => r.SourcePath == srcs[3] && closed.Any(c => c.Id == r.DiscId)).DiscId;
    int seed = 900;
    foreach (var path in srcs.Take(3))
        File.WriteAllBytes(path, TestRunner.Gen(seed++, 21_000));
    await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId, capacityBytes: 70_000);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 70_000));
    ws.Assert(plan.ToMove.Count == 1 && plan.ToMove[0].SourcePath == srcs[3] && plan.DiscsToRetire == 2,
        $"only d moves, the two closed discs retiring ({plan.ToMove.Count}, {plan.DiscsToRetire}, d on {dDisc})");
});

await runner.Run("the-software-goes-only-on-a-fresh-disc", async ws =>
{
    // With the software on each disc, a second run appends to the first's disc:
    // the software, there already, is not burned again over it.
    var burner = ws.NewBurner();
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "software", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    async Task<BackupResult> RunAsync(List<string> srcs)
    {
        var job = ws.JobFor(srcs);
        job.IncludeSoftwareOnDisc = true;
        return await orch.ExecuteAsync(await orch.PlanAsync(job), requestBlankDisc: ws.BlankDiscs(burner));
    }
    var a = ws.MakeTree(("so/a.bin", 40_000));
    var first = await RunAsync(a);
    var b = ws.MakeTree(("so/b.bin", 40_000));
    BackupResult? second = null;
    try { second = await RunAsync(a.Concat(b).ToList()); }
    catch (Exception ex) { ws.Assert(false, $"the second run threw {ex.GetType().Name}: {ex.Message}"); }
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(first.Success && second is { Success: true, DiscsWritten: 1 } && media.SessionCount == 2,
        $"the second run appends ({second?.Success}, {second?.DiscsWritten}, {media.SessionCount} sessions)");
});

await runner.Run("an-open-disc-without-room-for-the-catalog-is-not-packed-onto", async ws =>
{
    // The open disc has less room left than the catalog needs. The run's files,
    // a tiny one among them, go on a fresh disc together: no session is appended
    // to the open disc for the tiny one alone.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 1_000_000);
    var a = ws.MakeTree(("nr/a.bin", 800_000));
    await ws.Backup(a, burner: burner, useCapacityOverride: false, includeCatalog: true);
    var more = ws.MakeTree(("nr/b.bin", 100_000), ("nr/c.bin", 1));
    var (_, second) = await ws.Backup(a.Concat(more).ToList(), burner: burner, useCapacityOverride: false,
        includeCatalog: true, existingSetId: ws.BackupSetId);
    ws.Assert(second.Success && second.DiscsWritten == 1,
        $"one fresh disc ({second.DiscsWritten}, {string.Join("; ", second.FailedFiles.Select(f => f.Path))})");
});

await runner.Run("a-consolidation-cancelled-in-its-read-back-retires-nothing", async ws =>
{
    // Four runs, a session each; the consolidation onto one fresh disc is
    // cancelled while that disc is read back. Unverified, the disc is not
    // recorded, and no disc retires on its word.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("cr/a.bin", 30_000), ("cr/b.bin", 30_000), ("cr/c.bin", 30_000), ("cr/d.bin", 30_000));
    await ws.BackupEachAsync(burner, srcs);
    var before = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    var orch = ws.BuildOrchestrator(burner);
    var plan = await orch.PlanConsolidationAsync(ws.JobFor(srcs, capacityBytes: 200_000));
    ws.Assert(plan.Worthwhile && plan.DiscsNeeded == 1, $"one fresh disc for four ({plan.DiscsNeeded}, {plan.Worthwhile})");
    using var cts = new CancellationTokenSource();
    burner.OnSessionWritten = cts.Cancel;
    bool cancelled = false;
    try { await orch.ConsolidateAsync(plan, requestBlankDisc: ws.BlankDiscs(burner), ct: cts.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    burner.OnSessionWritten = null;
    var after = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(cancelled, "the consolidation ends cancelled");
    ws.Assert(after.Count == before.Count && after.All(d => d.Status != BurnSessionStatus.Superseded),
        $"no disc recorded, none retired ({before.Count} then {after.Count})");
});

await runner.Run("a-disc-failing-its-read-back-is-burned-again", async ws =>
{
    // The first burn's read-back finds it wrong: that disc is set aside, and
    // the run burns it again on a blank disc, recording that one.
    int written = 0;
    var burner = ws.NewBurner(b => b.SimulateVerifyFailure = true);
    burner.OnSessionWritten = () => { if (++written == 2) burner.SimulateVerifyFailure = false; };
    var srcs = ws.MakeTree(("rf/a.bin", 40_000));
    var (_, result) = await ws.Backup(srcs, burner: burner);
    burner.OnSessionWritten = null;
    ws.Assert(result.Success && result.DiscsWritten == 1 && burner.BurnsAttempted == 2 && ws.BlankDiscRequests.Count == 1,
        $"burned twice, recorded once ({result.Success}, {result.DiscsWritten}, {burner.BurnsAttempted} burns, "
        + $"{ws.BlankDiscRequests.Count} discs asked for)");
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0, $"restore from the second disc: {r.Mismatches} mismatches");
});

await runner.Run("a-staged-path-past-max-path-opens-for-the-burner", async ws =>
{
    // A staged copy under a deep source path runs past 260 characters. The path
    // the burner gives SHCreateStreamOnFileEx opens it all the same.
    string dir = Path.Combine(Path.GetTempPath(), "LithicBackup", "long-path-probe");
    string deep = dir;
    while (deep.Length < 300)
        deep = Path.Combine(deep, "a-fairly-long-directory-name-to-pass-max-path");
    Directory.CreateDirectory(deep);
    string file = Path.Combine(deep, "probe.bin");
    File.WriteAllBytes(file, [1, 2, 3]);
    try
    {
        var longPath = (string)typeof(Imapi2DiscBurner).GetMethod("Win32LongPath",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [file])!;
        bool opened;
        try
        {
            var stream = LongPathProbe.SHCreateStreamOnFileEx(longPath, 0x20, 0, false, null);
            System.Runtime.InteropServices.Marshal.ReleaseComObject(stream);
            opened = true;
        }
        catch (Exception) { opened = false; }
        ws.Assert(file.Length > 260 && opened, $"a {file.Length}-character path opens ({longPath[..8]}...)");
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
    await Task.CompletedTask;
});

await runner.Run("the-open-disc-keeps-no-room-for-the-app", async ws =>
{
    // With the app on each disc, the second run's plan puts its file on the
    // open disc the first left, keeping no room there for the app, which is
    // not burned on an appended session; and the run appends.
    var burner = ws.NewBurner();
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "app-room", CreatedUtc = DateTime.UtcNow });
    ws.BackupSetId = set.Id;
    var orch = ws.BuildOrchestrator(burner);
    BackupJob JobOf(List<string> srcs)
    {
        var job = ws.JobFor(srcs, useCapacityOverride: false);
        job.IncludeSoftwareOnDisc = true;
        return job;
    }
    var a = ws.MakeTree(("ar/a.bin", 30_000));
    var first = await orch.ExecuteAsync(await orch.PlanAsync(JobOf(a)), requestBlankDisc: ws.BlankDiscs(burner));
    var b = ws.MakeTree(("ar/b.bin", 30_000));
    var plan = await orch.PlanAsync(JobOf(a.Concat(b).ToList()));
    var onOpen = plan.DiscAllocations.FirstOrDefault();
    ws.Assert(plan.DiscAllocations.Count == 1 && onOpen is { ReservedBytes: 0 },
        $"one disc, no room kept for the app on it ({plan.DiscAllocations.Count}, {onOpen?.ReservedBytes})");
    var second = await orch.ExecuteAsync(plan, requestBlankDisc: ws.BlankDiscs(burner));
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(first.Success && second.Success && media.SessionCount == 2,
        $"the second run appends ({second.Success}, {media.SessionCount} sessions)");
});

await runner.Run("a-disc-copy-unreadable-in-the-read-back-is-burned-again", async ws =>
{
    // A file of the first burn cannot be read back off the disc: a read-back
    // failure like a mismatch, the slot burned again on a blank disc.
    var burner = ws.NewBurner();
    FileStream? held = null;
    burner.OnSessionWritten = () =>
    {
        if (held is not null)
            return;
        var copy = Directory.EnumerateFiles(burner.GetDiscPath(Workspace.RecorderId, 1), "*.bin", SearchOption.AllDirectories)
            .First();
        held = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.None);
    };
    var srcs = ws.MakeTree(("ur/a.bin", 40_000));
    var (_, result) = await ws.Backup(srcs, burner: burner);
    burner.OnSessionWritten = null;
    held?.Dispose();
    ws.Assert(result.Success && result.DiscsWritten == 1 && burner.BurnsAttempted == 2,
        $"burned twice, recorded once ({result.Success}, {result.DiscsWritten}, {burner.BurnsAttempted} burns)");
});

await runner.Run("another-sets-open-disc-is-not-planned-onto", async ws =>
{
    // Set A's disc, 600 KB free, is in the drive. Set B's plan does not pack a
    // first disc at that free space, A's disc not being one B appends to: its
    // 700 KB go on one fresh disc.
    var burner = ws.NewBurner(b => b.DiscCapacityBytes = 1_000_000);
    var a = ws.MakeTree(("ap/a.bin", 400_000));
    await ws.Backup(a, burner: burner, useCapacityOverride: false);
    var b = ws.MakeTree(("ap/b.bin", 400_000), ("ap/c.bin", 300_000));
    var (_, second) = await ws.Backup(b, burner: burner, useCapacityOverride: false);
    ws.Assert(second.Success && second.DiscsWritten == 1, $"one fresh disc for B ({second.DiscsWritten})");
});

await runner.Run("a-disc-with-a-bad-session-is-not-appended-to", async ws =>
{
    // Two runs append to one disc; Test Disc finds the second session bad. The
    // next run does not append to that disc.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("bs/a.bin", 30_000));
    await ws.Backup(srcs, burner: burner);
    srcs.AddRange(ws.MakeTree(("bs/b.bin", 30_000)));
    await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId);
    var second = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).Last();
    await ws.Catalog.MarkDiscAsBadAsync(second.Id);
    ws.BlankDiscRequests.Clear();
    srcs.AddRange(ws.MakeTree(("bs/c.bin", 30_000)));
    var (_, third) = await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId);
    ws.Assert(third.Success && ws.BlankDiscRequests.Count == 1, $"a blank disc asked for ({ws.BlankDiscRequests.Count})");
});

await runner.Run("an-appended-session-failing-its-read-back-closes-its-disc", async ws =>
{
    // The second run's session, appended to the first's disc, fails its
    // read-back. The run burns it again on a blank disc, and closes the first
    // disc in the catalog: kept, its first session's versions needed, but
    // appended to no more.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("ac/a.bin", 30_000));
    await ws.Backup(srcs, burner: burner);
    int written = 0;
    burner.SimulateVerifyFailure = true;
    burner.OnSessionWritten = () => { if (++written == 2) burner.SimulateVerifyFailure = false; };
    srcs.AddRange(ws.MakeTree(("ac/b.bin", 30_000)));
    var (_, second) = await ws.Backup(srcs, burner: burner, existingSetId: ws.BackupSetId);
    burner.OnSessionWritten = null;
    burner.SimulateVerifyFailure = false;
    var discs = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    ws.Assert(second.Success && discs.Count == 2 && !discs[0].IsMultisession && discs[0].IsInUse
              && discs[1].PhysicalDiscId != discs[0].PhysicalDiscId,
        $"the first disc closed, in use; the session on a disc of its own ({second.Success}, {discs.Count}, "
        + $"{discs.FirstOrDefault()?.IsMultisession})");
});

await runner.Run("an-iso9660-disc-carries-8.3-names", async ws =>
{
    // An ISO 9660-only set's discs carry the identity and the catalog under 8.3
    // names, and a second run appends, reading the identity back.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("is/A.TXT", 20_000));
    await ws.Backup(srcs, burner: burner, filesystemType: FilesystemType.ISO9660, includeCatalog: true);
    string disc1 = burner.GetDiscPath(Workspace.RecorderId, 1);
    ws.Assert(File.Exists(Path.Combine(disc1, "LBDISC.ID")) && Directory.GetFiles(disc1, "LBC*.DB").Length == 1,
        $"LBDISC.ID and an LBC*.DB on the disc ({string.Join(", ", Directory.GetFiles(disc1).Select(Path.GetFileName))})");
    srcs.AddRange(ws.MakeTree(("is/B.TXT", 20_000)));
    var (_, second) = await ws.Backup(srcs, burner: burner, filesystemType: FilesystemType.ISO9660, includeCatalog: true,
        existingSetId: ws.BackupSetId);
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(second.Success && media.SessionCount == 2, $"the second run appends ({media.SessionCount} sessions)");
});

await runner.Run("the-restore-script-restores-a-disc-set", async ws =>
{
    // Two runs with the catalog and the restore script: a and b zipped; then a
    // changed (version 2) and c, too big for a disc, split across three. The
    // script burned on the discs, given them all and nothing else, restores
    // each file's latest version.
    var burner = ws.NewBurner();
    var ab = ws.MakeTree(("rs/a.bin", 50_000), ("rs/b.bin", 50_000));
    await ws.Backup(ab, burner: burner, zipMode: ZipMode.All, capacityBytes: 4_700_000, includeCatalog: true,
        includeScript: true);
    string script = Path.Combine(burner.GetDiscPath(Workspace.RecorderId, 1), "lithic_restore.py");
    ws.Assert(File.Exists(script), "the script is on the first disc");
    var aV2 = TestRunner.Gen(6161, 60_000);
    ws.MakeTreeBytes(("rs/a.bin", aV2));
    var c = ws.MakeTree(("rs/c.bin", 2_500_000));
    var all = ab.Concat(c).ToList();
    var (_, second) = await ws.Backup(all, burner: burner, capacityBytes: 1_000_000, allowSplitting: true,
        includeCatalog: true, includeScript: true, existingSetId: ws.BackupSetId);
    long over = ws.MaxDiscOverflowBytes(burner, 1_000_000);
    ws.Assert(over <= 0, $"no disc of 1 MB holds more ({over:N0} bytes over)");
    ws.Assert(second.Success && second.DiscsWritten >= 3,
        $"c split across discs ({second.DiscsWritten} discs; {string.Join("; ", second.FailedFiles.Select(f => f.Path + ": " + f.Error))})");

    // The drive mapped in lower case and as a root (c:\): a drive letter's case
    // means nothing, nor its separator.
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(script,
        [.. burner.GetAllDiscPaths(), "--map", $@"c:\={output}", "--no-prompt"]);
    ws.Assert(exit == 0, $"the script succeeds (exit {exit}): {said[..Math.Min(600, said.Length)]}");
    string Restored(string source) => Path.Combine(output, source[3..]);
    ws.Assert(SameBytes(Restored(ab[0]), aV2), "a restored as its second version");
    ws.Assert(Math.Abs((File.GetLastWriteTimeUtc(Restored(ab[0])) - File.GetLastWriteTimeUtc(ab[0])).TotalMilliseconds) < 1,
        $"dated as its source ({File.GetLastWriteTimeUtc(Restored(ab[0])):o}, source {File.GetLastWriteTimeUtc(ab[0]):o})");
    ws.Assert(SameBytes(Restored(ab[1]), File.ReadAllBytes(ab[1])), "b restored from its zip");
    ws.Assert(SameBytes(Restored(c[0]), File.ReadAllBytes(c[0])), "c restored from its chunks");
});

await runner.Run("the-restore-script-names-every-earlier-version", async ws =>
{
    // Two versions of a, a run each, restored with --prev: the latest under a's
    // name, the first beside it as a.v1.bin, not over the latest.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("pv/a.bin", 40_000));
    byte[] v1 = File.ReadAllBytes(a[0]);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    var v2 = TestRunner.Gen(6262, 45_000);
    ws.MakeTreeBytes(("pv/a.bin", v2));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true,
        existingSetId: ws.BackupSetId);
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(burner.GetDiscPath(Workspace.RecorderId, 1), "lithic_restore.py"),
        [.. burner.GetAllDiscPaths(), "--map", $"C={output}", "--prev", "--no-prompt"]);
    string latest = Path.Combine(output, a[0][3..]);
    string first = Path.Combine(Path.GetDirectoryName(latest)!, "a.v1.bin");
    ws.Assert(exit == 0, $"the script succeeds (exit {exit}): {said[..Math.Min(600, said.Length)]}");
    ws.Assert(SameBytes(latest, v2), "the latest version under a's name");
    ws.Assert(SameBytes(first, v1), "the first as a.v1.bin beside it");
});

await runner.Run("the-restore-script-wants-the-catalog-of-a-lone-disc", async ws =>
{
    // A run of two discs, the catalog on the second. Given the first alone, the
    // script knows it for a disc (its identity file) and asks for the disc
    // with the catalog, rather than reading it as a directory backup.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("ld/a.bin", 600_000), ("ld/b.bin", 600_000));
    var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, includeCatalog: true,
        includeScript: true);
    ws.Assert(result.DiscsWritten == 2, $"two discs ({result.DiscsWritten})");
    string first = burner.GetDiscPath(Workspace.RecorderId, 1);
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(first, "lithic_restore.py"),
        first, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit != 0 && said.Contains("last disc", StringComparison.Ordinal),
        $"the script asks for the catalog's disc (exit {exit}): {said[..Math.Min(600, said.Length)]}");
    ws.Assert(!Directory.Exists(output), "and restores nothing");
});

await runner.Run("the-restore-script-takes-each-file-from-its-own-disc", async ws =>
{
    // Two sets, each with a disc holding a at the same path, other content. Given
    // the other set's disc first, the script still takes a from the disc its
    // record names (the identity file says which that is).
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("od/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    var mine = TestRunner.Gen(6363, 30_000);
    ws.MakeTreeBytes(("od/a.bin", mine));
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string others = burner.GetDiscPath(Workspace.RecorderId, 1);
    string own = burner.GetDiscPath(Workspace.RecorderId, 2);
    string rel = Path.GetRelativePath(others, Directory.GetFiles(others, "a.bin", SearchOption.AllDirectories).Single());
    ws.Assert(File.Exists(Path.Combine(own, rel)), $"both discs hold {rel}");
    // Through its own set's catalog: the discs hold two sets' (see
    // the-restore-script-asks-which-set-to-restore).
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(own, "lithic_restore.py"),
        others, own, "--catalog", Workspace.CatalogOn(burner, 2, "Disc-001")!, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit == 0, $"the script succeeds (exit {exit}): {said[..Math.Min(600, said.Length)]}");
    ws.Assert(SameBytes(Path.Combine(output, a[0][3..]), mine), "a restored from its own set's disc");
});

await runner.Run("the-restore-script-asks-which-set-to-restore", async ws =>
{
    // Two sets' discs given together, the second set's newer. The script does
    // not restore the newest catalog's set unasked: it lists both, and stops
    // without asking, or restores the one chosen.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ws/a.bin", 30_000));
    byte[] first = File.ReadAllBytes(a[0]);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    ws.MakeTreeBytes(("ws/a.bin", TestRunner.Gen(6565, 30_000)));
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string one = burner.GetDiscPath(Workspace.RecorderId, 1), two = burner.GetDiscPath(Workspace.RecorderId, 2);
    string script = Path.Combine(one, "lithic_restore.py");
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(script, one, two, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit != 0 && said.Contains("more than one backup set", StringComparison.Ordinal) && !Directory.Exists(output),
        $"without asking, it says so and restores nothing (exit {exit}): {said[..Math.Min(800, said.Length)]}");
    // The newest first: the first set, older, is the second listed.
    (exit, said) = await Workspace.RunPythonAsync([script, one, two, "--map", $"C={output}"], input: "2\n");
    ws.Assert(exit == 0 && SameBytes(Path.Combine(output, a[0][3..]), first),
        $"asked, it restores the set chosen (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("the-restore-script-takes-another-copy-of-a-version", async ws =>
{
    // The newest copy of a's version is on a disc not given (a newer catalog
    // records one on Disc-009, as a consolidation or a replacement disc does);
    // the copy on the disc given is restored instead.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ac/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string later = Path.Combine(ws.Dir, "later disc");
    Directory.CreateDirectory(later);
    string catalog = Path.Combine(later, "LithicBackup-Catalog-Disc-009-29990101T000000000Z.db");
    File.Copy(Workspace.CatalogOn(burner, 1, "Disc-001")!, catalog);
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={catalog};Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TEMP TABLE d AS SELECT * FROM Discs LIMIT 1;
            UPDATE d SET Id = 999, Label = 'Disc-009', PhysicalDiscId = 'ffffffffffffffffffffffffffffffff',
                CreatedUtc = '2999-01-01T00:00:00.0000000Z';
            INSERT INTO Discs SELECT * FROM d;
            INSERT INTO Files (DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                               IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc)
                SELECT 999, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                       IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc
                FROM Files WHERE SourcePath LIKE '%a.bin';
            """;
        cmd.ExecuteNonQuery();
    }
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(disc, "lithic_restore.py"),
        disc, later, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit == 0 && said.Contains("Disc-009", StringComparison.Ordinal),
        $"the script restores through the newer catalog (exit {exit}): {said[..Math.Min(800, said.Length)]}");
    ws.Assert(SameBytes(Path.Combine(output, a[0][3..]), File.ReadAllBytes(a[0])), "a restored from the copy given");
});

await runner.Run("a-damaged-copy-is-kept-aside-not-restored", async ws =>
{
    // The only copy given of a is damaged (a copy of the disc, its bytes
    // flipped). a is not restored, and its damaged content is kept as
    // a.bin.lithic-damaged. Given the damaged copy and the disc in one run, a
    // restores from the disc and the run's damaged copy goes; a file of that
    // name the run did not make is never written over or removed.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("dc/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string script = Path.Combine(disc, "lithic_restore.py");
    string copy = Path.Combine(ws.Dir, "disc copy");
    CopyTreeAs(disc, copy);
    string onCopy = Directory.GetFiles(copy, "a.bin", SearchOption.AllDirectories).Single();
    byte[] bad = File.ReadAllBytes(onCopy);
    bad[100] ^= 0xFF;
    File.WriteAllBytes(onCopy, bad);
    string Restored(string output) => Path.Combine(ws.Dir, output, a[0][3..]);

    var (exit, said) = await Workspace.RunScriptAsync(script, copy, "--map", $"C={Path.Combine(ws.Dir, "one")}", "--no-prompt");
    string one = Restored("one");
    ws.Assert(exit != 0 && !File.Exists(one) && SameBytes(one + ".lithic-damaged", bad),
        $"a is not restored, its damaged copy kept aside (exit {exit}): {said[..Math.Min(800, said.Length)]}");

    (exit, said) = await Workspace.RunScriptAsync(script, copy, disc, "--map", $"C={Path.Combine(ws.Dir, "two")}", "--no-prompt");
    string two = Restored("two");
    ws.Assert(exit == 0 && SameBytes(two, File.ReadAllBytes(a[0])) && !File.Exists(two + ".lithic-damaged"),
        $"given the disc too, a restores from it, and the run's damaged copy goes (exit {exit}): {said[..Math.Min(800, said.Length)]}");

    // The first run's damaged copy, its name the restore's own, goes once a
    // later run restores a.
    (exit, said) = await Workspace.RunScriptAsync(script, disc, "--map", $"C={Path.Combine(ws.Dir, "one")}", "--no-prompt");
    ws.Assert(exit == 0 && SameBytes(one, File.ReadAllBytes(a[0])) && !File.Exists(one + ".lithic-damaged"),
        $"a later run restores a, and the earlier damaged copy goes (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("a-destination-error-is-not-blamed-on-the-copy", async ws =>
{
    // A folder stands where a is to go: the restore fails at the destination.
    // It says so as it is, and does not take the copies for unreadable and try
    // each in turn.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("de/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string copy = Path.Combine(ws.Dir, "disc copy");
    CopyTreeAs(disc, copy);
    string output = Path.Combine(ws.Dir, "script-restore");
    Directory.CreateDirectory(Path.Combine(output, a[0][3..]));
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(disc, "lithic_restore.py"),
        copy, disc, "--map", $"C={output}", "--overwrite", "--no-prompt");
    ws.Assert(exit != 0 && !said.Contains("cannot be read", StringComparison.Ordinal)
              && said.Contains("ERROR", StringComparison.Ordinal),
        $"the destination's error is said as it is (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("a-write-error-is-the-destinations", async ws =>
{
    // Writing a's temporary file fails as a drive pulled out does: an I/O
    // error that names no file. The script says so as it is, and does not take
    // the copies for unreadable and read each in turn.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("we/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string copy = Path.Combine(ws.Dir, "disc copy");
    CopyTreeAs(disc, copy);
    string script = Path.Combine(disc, "lithic_restore.py");
    string output = Path.Combine(ws.Dir, "script-restore");
    string code = string.Join("\n",
        "import builtins, errno, sys",
        "real = builtins.open",
        "class Failing:",
        "    def __init__(self, f): self.f = f",
        "    def write(self, b): raise OSError(errno.EIO, 'I/O error')",
        "    def __getattr__(self, name): return getattr(self.f, name)",
        "    def __enter__(self): return self",
        "    def __exit__(self, *a): self.f.close()",
        "def opener(file, mode='r', *a, **k):",
        "    f = real(file, mode, *a, **k)",
        "    return Failing(f) if 'w' in mode and str(file).endswith('.lithic-part') else f",
        "builtins.open = opener",
        "sys.argv = sys.argv[1:]",
        "exec(compile(real(sys.argv[0], encoding='utf-8').read(), sys.argv[0], 'exec'))");
    var (exit, said) = await Workspace.RunPythonAsync(["-c", code, script, copy, disc, "--map", $"C={output}", "--no-prompt"]);
    ws.Assert(exit != 0 && !said.Contains("cannot be read", StringComparison.Ordinal)
              && said.Contains("I/O error", StringComparison.Ordinal),
        $"the write's error is said as it is (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("a-split-copys-chunk-is-taken-from-the-next-root", async ws =>
{
    // big split across discs; given first, copies of the discs, one chunk
    // damaged on its copy, then the discs: big restores, its chunks taken from
    // the discs.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("sc/big.bin", 2_500_000));
    var (_, result) = await ws.Backup(big, burner: burner, capacityBytes: 1_000_000, allowSplitting: true,
        includeCatalog: true, includeScript: true);
    var discs = Enumerable.Range(1, result.DiscsWritten).Select(n => burner.GetDiscPath(Workspace.RecorderId, n)).ToList();
    var copies = discs.Select(d => Path.Combine(ws.Dir, "copy of " + Path.GetFileName(d))).ToList();
    for (int i = 0; i < discs.Count; i++)
        CopyTreeAs(discs[i], copies[i]);
    string chunk = Directory.GetFiles(copies[1], "*.discburn-split", SearchOption.AllDirectories).First();
    byte[] bytes = File.ReadAllBytes(chunk);
    bytes[100] ^= 0xFF;
    File.WriteAllBytes(chunk, bytes);
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(discs[0], "lithic_restore.py"),
        [.. copies, .. discs, "--map", $"C={output}", "--no-prompt"]);
    ws.Assert(exit == 0 && SameBytes(Path.Combine(output, big[0][3..]), File.ReadAllBytes(big[0])),
        $"big restores from the discs (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("an-in-app-restore-writes-over-a-stale-part-file-and-keeps-the-file-it-replaces", async ws =>
{
    // The disc's a is read-only (as files off a disc are); a killed restore
    // left a read-only a.bin.lithic-part; a.bin is there already, made in 2001.
    // The restore writes a over it in place: the file keeps its creation time,
    // and is not read-only; and no part file is left.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("sp/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    string onDisc = Directory.GetFiles(burner.GetDiscPath(Workspace.RecorderId, 1), "a.bin", SearchOption.AllDirectories).Single();
    File.SetAttributes(onDisc, FileAttributes.ReadOnly);
    string output = Path.Combine(ws.Dir, "app-restore");
    string restored = Path.Combine(output, a[0][3..]);
    Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
    File.WriteAllText(restored, "the user's own a");
    var made = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    File.SetCreationTimeUtc(restored, made);
    // Read-only, as files earlier builds restored off a disc are.
    File.SetAttributes(restored, FileAttributes.ReadOnly);
    File.WriteAllText(restored + ".lithic-part", "a killed restore's");
    File.SetAttributes(restored + ".lithic-part", FileAttributes.ReadOnly);
    // An earlier restore's damaged copy, open in another program meanwhile.
    File.WriteAllText(restored + ".lithic-damaged", "an earlier restore's");
    var restore = new RestoreService(ws.Catalog);
    RestoreResult result;
    using (new FileStream(restored + ".lithic-damaged", FileMode.Open, FileAccess.Read, FileShare.None))
    {
        result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [a[0][..1].ToUpperInvariant()] = output },
            requestDisc: Workspace.Shelf(burner));
    }
    File.SetAttributes(onDisc, FileAttributes.Normal);
    ws.Assert(result.Errors.Count == 0 && result.FilesRestored == 1 && SameBytes(restored, File.ReadAllBytes(a[0])),
        $"a restores over a read-only file, its old damaged copy held open ({string.Join("; ", result.Errors)})");
    ws.Assert(File.GetCreationTimeUtc(restored) == made, $"over the file there in place (made {File.GetCreationTimeUtc(restored):u})");
    ws.Assert(!File.GetAttributes(restored).HasFlag(FileAttributes.ReadOnly), "not read-only");
    var sourceWritten = File.GetLastWriteTimeUtc(a[0]);
    ws.Assert(Math.Abs((File.GetLastWriteTimeUtc(restored) - sourceWritten).TotalMilliseconds) < 1,
        $"dated as its source was ({File.GetLastWriteTimeUtc(restored):o}, source {sourceWritten:o})");
    ws.Assert(!File.Exists(restored + ".lithic-part"), "and the stale part file is gone");
});

await runner.Run("an-in-app-restore-asks-for-each-disc-it-needs", async ws =>
{
    // a and c on Disc-001, b on Disc-002, neither in a drive: the restore asks
    // for each once, saying how many of its files are on it, and restores all.
    // Asked again with Disc-002 skipped, b is not restored, said once for it.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("rq/a.bin", 600_000), ("rq/b.bin", 600_000), ("rq/c.bin", 30_000));
    var (_, backup) = await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000);
    ws.Assert(backup.DiscsWritten == 2, $"set-up: two discs ({backup.DiscsWritten})");
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var dests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output };
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId), dests,
        requestDisc: (needed, ct) =>
        {
            asked.Add(needed);
            return Workspace.Shelf(burner)(needed, ct);
        });
    ws.Assert(result.Errors.Count == 0 && result.FilesRestored == 3
              && srcs.All(s => SameBytes(Path.Combine(output, s[3..]), File.ReadAllBytes(s))),
        $"every file restores ({result.FilesRestored}; {string.Join("; ", result.Errors)})");
    string Asked() => string.Join(", ", asked.Select(a => $"{a.Label} ({a.Files})"));
    ws.Assert(Asked() == "Disc-001 (2), Disc-002 (1)" && asked.All(a => a.Samples.Count > 0 && a.PhysicalDiscId is not null),
        $"each disc asked for once, with its files (asked {Asked()})");

    asked.Clear();
    string again = Path.Combine(ws.Dir, "app-restore-again");
    result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = again },
        requestDisc: (needed, ct) =>
        {
            asked.Add(needed);
            return needed.Label == "Disc-002" ? Task.FromResult<string?>(null) : Workspace.Shelf(burner)(needed, ct);
        });
    ws.Assert(result.FilesRestored == 2 && !File.Exists(Path.Combine(again, srcs[1][3..]))
              && result.Errors.SequenceEqual(["Disc 'Disc-002' was not inserted. Skipping 1 file."]),
        $"Disc-002 skipped, b is not restored, and it is said once ({string.Join("; ", result.Errors)})");
    ws.Assert(asked.Count(a => a.Label == "Disc-002") == 1, $"and Disc-002 is not asked for again (asked {Asked()})");
});

await runner.Run("an-in-app-restore-asks-again-for-a-disc-given-wrong", async ws =>
{
    // Two sets, each with a Disc-001 holding a at the same path. Restoring the
    // second, given the first's Disc-001 for its own, the restore asks again,
    // saying the disc given is another; given its own, a restores.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("rw/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    var mine = TestRunner.Gen(6565, 30_000);
    ws.MakeTreeBytes(("rw/a.bin", mine));
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    var answers = new Queue<string>([burner.GetDiscPath(Workspace.RecorderId, 1), burner.GetDiscPath(Workspace.RecorderId, 2)]);
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [a[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, _) =>
        {
            asked.Add(needed);
            return Task.FromResult<string?>(answers.Count > 0 ? answers.Dequeue() : null);
        });
    ws.Assert(asked.Count == 2 && asked[0].Problem is null && asked[1].Problem?.Contains("another disc", StringComparison.Ordinal) == true,
        $"asked again, saying the disc given is another ({string.Join(" | ", asked.Select(n => n.Problem ?? "-"))})");
    ws.Assert(result.Errors.Count == 0 && SameBytes(Path.Combine(output, a[0][3..]), mine),
        $"given its own, a restores ({string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-takes-another-copy-of-a-file", async ws =>
{
    // a's newest copy is on Disc-009 (recorded so, as a consolidation records
    // its copies), another on Disc-001. Skipping Disc-009, a restores from
    // Disc-001. Given Disc-009 with its copy damaged, it does too, and no damaged
    // copy is left. When the destination itself fails, no other copy is tried.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ac/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    RecordCopiesOnDiscNine(ws, "%a.bin", whole: false);
    // Disc-009: a copy of the disc, its identity naming Disc-009, a's copy damaged.
    string nine = Path.Combine(ws.Dir, "disc nine");
    CopyTreeAs(disc, nine);
    File.WriteAllText(Path.Combine(nine, "LithicBackup-Disc.id"), "LithicBackup disc\nset x\ndisc ffffffffffffffffffffffffffffffff\n");
    string onNine = Directory.GetFiles(nine, "a.bin", SearchOption.AllDirectories).Single();
    byte[] good = File.ReadAllBytes(onNine), bad = (byte[])good.Clone();
    bad[100] ^= 0xFF;
    File.WriteAllBytes(onNine, bad);

    var restore = new RestoreService(ws.Catalog);
    async Task<(RestoreResult Result, List<string> Asked)> RestoreTo(string output, bool skipNine)
    {
        var asked = new List<string>();
        var files = await restore.MaterializeSelectionAsync(ws.BackupSetId, [], [a[0]]);
        var result = await restore.RestoreAsync(files,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [a[0][..1].ToUpperInvariant()] = output },
            requestDisc: (needed, _) =>
            {
                asked.Add(needed.Label);
                return Task.FromResult<string?>(needed.Label == "Disc-009" ? (skipNine ? null : nine) : disc);
            });
        return (result, asked);
    }

    string one = Path.Combine(ws.Dir, "skipped nine");
    var (skipped, askedSkipped) = await RestoreTo(one, skipNine: true);
    ws.Assert(skipped.Errors.Count == 0 && SameBytes(Path.Combine(one, a[0][3..]), File.ReadAllBytes(a[0]))
              && string.Join(", ", askedSkipped) == "Disc-009, Disc-001",
        $"Disc-009 skipped, a restores from Disc-001 (asked {string.Join(", ", askedSkipped)}; {string.Join("; ", skipped.Errors)})");

    string two = Path.Combine(ws.Dir, "damaged nine");
    var (damaged, _) = await RestoreTo(two, skipNine: false);
    string restoredTwo = Path.Combine(two, a[0][3..]);
    ws.Assert(damaged.Errors.Count == 0 && SameBytes(restoredTwo, File.ReadAllBytes(a[0]))
              && !File.Exists(restoredTwo + ".lithic-damaged"),
        $"Disc-009's copy damaged, a restores from Disc-001, and no damaged copy is left ({string.Join("; ", damaged.Errors)})");
    ws.Assert(damaged.Warnings.Count == 1 && damaged.Warnings[0].Contains("'Disc-009'", StringComparison.Ordinal)
              && skipped.Warnings.Count == 0,
        $"and it warns of Disc-009, a disc skipped being no such warning ({string.Join("; ", damaged.Warnings)} | {string.Join("; ", skipped.Warnings)})");

    File.WriteAllBytes(onNine, good);
    string three = Path.Combine(ws.Dir, "blocked");
    Directory.CreateDirectory(Path.Combine(three, a[0][3..]));
    var (blocked, askedBlocked) = await RestoreTo(three, skipNine: false);
    ws.Assert(blocked.Errors.Count == 1 && string.Join(", ", askedBlocked) == "Disc-009",
        $"the destination failing, no other copy is tried (asked {string.Join(", ", askedBlocked)}; {string.Join("; ", blocked.Errors)})");

    // A file where a's folder is to be: its folder cannot be made.
    string four = Path.Combine(ws.Dir, "no folder");
    string folder = Path.GetDirectoryName(Path.Combine(four, a[0][3..]))!;
    Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
    File.WriteAllText(folder, "a file standing where a folder is to be");
    var (noFolder, askedNoFolder) = await RestoreTo(four, skipNine: false);
    ws.Assert(noFolder.Errors.Count == 1 && string.Join(", ", askedNoFolder) == "Disc-009",
        $"its folder not to be made, no other copy is tried (asked {string.Join(", ", askedNoFolder)}; {string.Join("; ", noFolder.Errors)})");

    // A killed restore's temporary file, held open by another program: it
    // cannot be cleared, and the destination's error is the one said.
    string five = Path.Combine(ws.Dir, "stuck part");
    string restoredFive = Path.Combine(five, a[0][3..]);
    Directory.CreateDirectory(Path.GetDirectoryName(restoredFive)!);
    File.WriteAllText(restoredFive + ".lithic-part", "a killed restore's");
    RestoreResult stuck;
    List<string> askedStuck;
    using (new FileStream(restoredFive + ".lithic-part", FileMode.Open, FileAccess.Read, FileShare.None))
        (stuck, askedStuck) = await RestoreTo(five, skipNine: false);
    ws.Assert(stuck.Errors.Count == 1 && string.Join(", ", askedStuck) == "Disc-009"
              && stuck.Errors[0].Contains("lithic-part", StringComparison.Ordinal),
        $"its stale part file not to be cleared, no other copy is tried (asked {string.Join(", ", askedStuck)}; {string.Join("; ", stuck.Errors)})");

    // Recorded as last written before any date a file can carry: a restores
    // all the same, from the copy asked for first, undated, and says so.
    ExecuteOnSet(ws, "UPDATE Files SET SourceLastWriteUtc = '1500-01-01T00:00:00.0000000Z' WHERE SourcePath LIKE '%a.bin';");
    string undatableAt = Path.Combine(ws.Dir, "undatable");
    var (undatable, askedUndatable) = await RestoreTo(undatableAt, skipNine: false);
    ws.Assert(undatable.Errors.Count == 0 && string.Join(", ", askedUndatable) == "Disc-009"
              && SameBytes(Path.Combine(undatableAt, a[0][3..]), File.ReadAllBytes(a[0]))
              && undatable.Warnings.Count == 1 && undatable.Warnings[0].Contains("could not be dated", StringComparison.Ordinal),
        $"not to be dated, a restores, and it says so (asked {string.Join(", ", askedUndatable)}; {string.Join("; ", undatable.Errors)} | {string.Join("; ", undatable.Warnings)})");
});

await runner.Run("an-in-app-restore-reads-a-disc-a-file-is-gone-from", async ws =>
{
    // a and b on Disc-001, a's file gone from the disc (as Test Disc finds a
    // file missing): the disc is still the disc, b restores, and a alone fails.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("fg/a.bin", 30_000), ("fg/b.bin", 30_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 4_700_000);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string onDisc = Directory.GetFiles(disc, "a.bin", SearchOption.AllDirectories).Single();
    File.SetAttributes(onDisc, FileAttributes.Normal);
    File.Delete(onDisc);
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, ct) =>
        {
            asked.Add(needed);
            return Workspace.Shelf(burner)(needed, ct);
        });
    ws.Assert(SameBytes(Path.Combine(output, srcs[1][3..]), File.ReadAllBytes(srcs[1])) && asked.Count == 1
              && result.Errors.Count == 1 && result.Errors[0].Contains("a.bin", StringComparison.Ordinal),
        $"b restores off the disc, a alone fails (asked {asked.Count}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-takes-a-copy-of-part-of-a-disc", async ws =>
{
    // 40 files on Disc-001; given for it a folder its second half was copied
    // to, without the disc's identity file: looked for over the whole disc,
    // half of what is looked for is there, so it is taken; the files there
    // restore, the others fail.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(Enumerable.Range(1, 40).Select(n => ($"pc/f{n:D2}.bin", 2_000)).ToArray());
    await ws.Backup(srcs, burner: burner, capacityBytes: 4_700_000);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string half = Path.Combine(ws.Dir, "second half");
    foreach (string src in srcs.Skip(20))
    {
        string onDisc = Directory.GetFiles(disc, Path.GetFileName(src), SearchOption.AllDirectories).Single();
        string copy = Path.Combine(half, Path.GetRelativePath(disc, onDisc));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(onDisc, copy);
    }
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, _) =>
        {
            asked.Add(needed);
            return Task.FromResult<string?>(asked.Count == 1 ? half : null);
        });
    ws.Assert(asked.Count == 1 && srcs.Skip(20).All(s => SameBytes(Path.Combine(output, s[3..]), File.ReadAllBytes(s)))
              && !srcs.Take(20).Any(s => File.Exists(Path.Combine(output, s[3..]))) && result.Errors.Count == 20,
        $"the copy taken, its half restores (asked {asked.Count}; {result.FilesRestored} restored; {string.Join(" | ", asked.Select(n => n.Problem ?? "-"))})");
});

await runner.Run("an-in-app-restore-looks-up-the-copies-of-one-content-once", async ws =>
{
    // 30 files of one content on Disc-001, skipped: the set's copies of that
    // content are looked up once, not once a file.
    var burner = ws.NewBurner();
    byte[] same = TestRunner.Gen(4242, 5_000);
    var srcs = ws.MakeTreeBytes(Enumerable.Range(1, 30).Select(n => ($"oc1/{n}.bin", same)).ToArray());
    await ws.Backup(srcs, burner: burner, capacityBytes: 4_700_000);
    var (catalog, calls) = CountingCatalog.Over(ws.Catalog);
    var restore = new RestoreService(catalog);
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, "app-restore") },
        requestDisc: (_, _) => Task.FromResult<string?>(null));
    int lookups = calls.Count(nameof(ICatalogRepository.GetActiveCopiesByHashAsync));
    ws.Assert(lookups == 1 && result.Errors.SequenceEqual(["Disc 'Disc-001' was not inserted. Skipping 30 files."]),
        $"looked up once ({lookups}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-asks-again-for-another-wrong-disc-in-the-same-drive", async ws =>
{
    // One drive. Asked for the second set's Disc-001, the user puts in the
    // first set's, then a third disc, then the right one: each wrong one is
    // said, the drive asked about again, and a restores.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("wd/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    var mine = TestRunner.Gen(6767, 30_000);
    ws.MakeTreeBytes(("wd/a.bin", mine));
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    string first = burner.GetDiscPath(Workspace.RecorderId, 1), second = burner.GetDiscPath(Workspace.RecorderId, 2);
    string third = Path.Combine(ws.Dir, "a third disc");
    CopyTreeAs(first, third);
    File.WriteAllText(Path.Combine(third, "LithicBackup-Disc.id"), "LithicBackup disc\nset x\ndisc cccccccccccccccccccccccccccccccc\n");
    var putIn = new Queue<string>([first, third, second]);
    string drive = Path.Combine(ws.Dir, "the drive");
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [a[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, _) =>
        {
            asked.Add(needed);
            if (putIn.Count == 0)
                return Task.FromResult<string?>(null);
            if (Directory.Exists(drive))
                Directory.Delete(drive, recursive: true);
            CopyTreeAs(putIn.Dequeue(), drive);
            return Task.FromResult<string?>(drive);
        });
    ws.Assert(asked.Count == 3 && asked.Skip(1).All(n => n.Problem?.Contains("another disc", StringComparison.Ordinal) == true)
              && result.Errors.Count == 0 && SameBytes(Path.Combine(output, a[0][3..]), mine),
        $"each wrong disc said, the drive asked about again, a restores ({string.Join(" | ", asked.Select(n => n.Problem ?? "-"))}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-given-every-version-restores-the-newest", async ws =>
{
    // f backed up with content, then empty: given both versions (as the set's
    // whole list gives them), the restore leaves the newest, the empty one.
    var burner = ws.NewBurner();
    var f = ws.MakeTree(("nv/f.bin", 30_000));
    await ws.Backup(f, burner: burner, capacityBytes: 4_700_000);
    ws.MakeTreeBytes(("nv/f.bin", []));
    await ws.Backup(f, burner: burner, capacityBytes: 4_700_000, existingSetId: ws.BackupSetId);
    var restore = new RestoreService(ws.Catalog);
    var files = await restore.GetRestorableFilesAsync(ws.BackupSetId);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(files,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [f[0][..1].ToUpperInvariant()] = output },
        requestDisc: Workspace.Shelf(burner));
    string restored = Path.Combine(output, f[0][3..]);
    ws.Assert(files.Count(r => r.Record.SourcePath == f[0]) == 2, $"set-up: both versions given ({files.Count})");
    ws.Assert(result.Errors.Count == 0 && result.FilesRestored == 1 && File.Exists(restored) && new FileInfo(restored).Length == 0,
        $"the newest, empty, is left ({result.FilesRestored} restored; {(File.Exists(restored) ? new FileInfo(restored).Length : -1)} bytes)");
});

await runner.Run("an-in-app-restore-takes-another-copy-zipped", async ws =>
{
    // a zipped on Disc-001; its newest copy, zipped too, recorded on Disc-009.
    // Disc-009 skipped, a restores from Disc-001's zip.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("az/a.bin", 30_000));
    await ws.Backup(a, burner: burner, zipMode: ZipMode.All, capacityBytes: 4_700_000);
    RecordCopiesOnDiscNine(ws, "%a.bin", whole: false);
    var (result, asked) = await RestoreSkippingNine(ws, burner, a, "app-restore");
    ws.Assert(result.Errors.Count == 0 && SameBytes(Path.Combine(ws.Dir, "app-restore", a[0][3..]), File.ReadAllBytes(a[0]))
              && string.Join(", ", asked) == "Disc-009, Disc-001",
        $"Disc-009 skipped, a restores from Disc-001's zip (asked {string.Join(", ", asked)}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-takes-another-copy-split", async ws =>
{
    // big split across three discs; its newest copy, whole, recorded on
    // Disc-009. Disc-009 skipped, big restores from its chunks.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("as/big.bin", 2_500_000));
    await ws.Backup(big, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    RecordCopiesOnDiscNine(ws, "%big.bin", whole: true);
    var (result, asked) = await RestoreSkippingNine(ws, burner, big, "app-restore");
    ws.Assert(result.Errors.Count == 0 && SameBytes(Path.Combine(ws.Dir, "app-restore", big[0][3..]), File.ReadAllBytes(big[0]))
              && string.Join(", ", asked) == "Disc-009, Disc-001, Disc-002, Disc-003",
        $"Disc-009 skipped, big restores from its chunks (asked {string.Join(", ", asked)}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-asks-for-no-disc-for-chunks-of-a-file-given-up", async ws =>
{
    // big split across three discs, Disc-001 skipped: big is given up, and its
    // other discs, which hold nothing else, are not asked for.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("cg/big.bin", 2_500_000));
    await ws.Backup(big, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    var asked = new List<string>();
    var restore = new RestoreService(ws.Catalog);
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [big[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, "app-restore") },
        requestDisc: (needed, ct) =>
        {
            asked.Add(needed.Label);
            return needed.Label == "Disc-001" ? Task.FromResult<string?>(null) : Workspace.Shelf(burner)(needed, ct);
        });
    ws.Assert(string.Join(", ", asked) == "Disc-001"
              && result.Errors.SequenceEqual(["Disc 'Disc-001' was not inserted. Skipping 1 file."]),
        $"only Disc-001 is asked for (asked {string.Join(", ", asked)}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-makes-empty-files-without-their-disc", async ws =>
{
    // e and f empty, a not, all on Disc-001, which is skipped: e and f are
    // made all the same, dated as their sources were, and only a's disc is
    // asked for, for a alone. Restoring e and f alone asks for no disc.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("em/e.txt", 0), ("em/f.txt", 0), ("em/a.bin", 30_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 4_700_000);
    var restore = new RestoreService(ws.Catalog);
    var dests = (string output) => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [srcs[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, output),
    };
    var asked = new List<DiscNeeded>();
    DiscInsertRequest skip = (needed, _) =>
    {
        asked.Add(needed);
        return Task.FromResult<string?>(null);
    };
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId), dests("all"),
        requestDisc: skip);
    string Made(string output, string src) => Path.Combine(ws.Dir, output, src[3..]);
    ws.Assert(srcs.Take(2).All(s => File.Exists(Made("all", s)) && new FileInfo(Made("all", s)).Length == 0
                  && File.GetLastWriteTimeUtc(Made("all", s)) == File.GetLastWriteTimeUtc(s))
              && !File.Exists(Made("all", srcs[2])) && result.FilesRestored == 2,
        $"e and f are made, dated as their sources, a is not ({result.FilesRestored} restored)");
    ws.Assert(asked.Count == 1 && asked[0].Files == 1
              && result.Errors.SequenceEqual(["Disc 'Disc-001' was not inserted. Skipping 1 file."]),
        $"only a's disc is asked for, for a alone ({string.Join(", ", asked.Select(n => $"{n.Label} ({n.Files})"))}; {string.Join("; ", result.Errors)})");

    asked.Clear();
    result = await restore.RestoreAsync(await restore.MaterializeSelectionAsync(ws.BackupSetId, [], srcs.Take(2).ToList()),
        dests("empty"), requestDisc: skip);
    ws.Assert(result.Errors.Count == 0 && result.FilesRestored == 2 && asked.Count == 0,
        $"e and f alone ask for no disc (asked {asked.Count}; {string.Join("; ", result.Errors)})");

    // f recorded without a hash (as a seed without hashing records it) is
    // made all the same. e, dated before any date a file can carry, is made
    // undated, which is said. Each is reported as the file at hand. A restore
    // cancelled before it starts makes none.
    ExecuteOnSet(ws, "UPDATE Files SET Hash = '' WHERE SourcePath LIKE '%f.txt'; "
        + "UPDATE Files SET SourceLastWriteUtc = '1500-01-01T00:00:00.0000000Z' WHERE SourcePath LIKE '%e.txt';");
    var emptyOnes = await restore.MaterializeSelectionAsync(ws.BackupSetId, [], srcs.Take(2).ToList());
    var reported = new List<string>();
    asked.Clear();
    result = await restore.RestoreAsync(emptyOnes, dests("odd"), new Recorded<RestoreProgress>(p => reported.Add(p.CurrentFile)),
        requestDisc: skip);
    ws.Assert(File.Exists(Made("odd", srcs[1])) && File.Exists(Made("odd", srcs[0])) && asked.Count == 0
              && result.Errors.Count == 0 && result.Warnings.SequenceEqual(result.Warnings.Where(w => w.StartsWith("1 file could not be dated", StringComparison.Ordinal)))
              && result.Warnings.Count == 1,
        $"f, without a hash, is made; e, not to be dated, is made undated, which is said (asked {asked.Count}; {string.Join("; ", result.Errors)} | {string.Join("; ", result.Warnings)})");
    ws.Assert(srcs.Take(2).All(reported.Contains), $"each is reported as the file at hand ({string.Join(", ", reported)})");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    Exception? stopped = null;
    try
    {
        await restore.RestoreAsync(emptyOnes, dests("cancelled"), ct: cancelled.Token, requestDisc: skip);
    }
    catch (Exception ex)
    {
        stopped = ex;
    }
    ws.Assert(stopped is OperationCanceledException && !Directory.Exists(Path.Combine(ws.Dir, "cancelled")),
        $"cancelled before it starts, it makes none ({stopped?.GetType().Name ?? "not stopped"})");
});

await runner.Run("an-in-app-restore-takes-no-room-for-a-split-file-before-it-must", async ws =>
{
    // a whole on a later disc than big's first, big split across three discs;
    // Disc-002 skipped. Asked for Disc-001, the restore has made no temporary
    // file for big yet; asked for a's disc, big given up, its temporary file
    // is gone. a restores.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("tr/a.bin", 30_000), ("tr/big.bin", 2_500_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    var records = await ws.AllFileRecords();
    var whole = records.Single(r => r.SourcePath.EndsWith("a.bin", StringComparison.Ordinal));
    var split = records.Single(r => r.IsSplit);
    var chunks = await ws.Catalog.GetChunksForFileAsync(split.DiscId, split.Id);
    var discs = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).ToDictionary(d => d.Id);
    string aLabel = discs[whole.DiscId].Label;
    ws.Assert(chunks.Select(c => discs[c.DiscId].Label).Distinct().SequenceEqual(["Disc-001", "Disc-002", "Disc-003"])
              && aLabel != "Disc-001" && aLabel != "Disc-002",
        $"set-up: big's chunks on Disc-001 to Disc-003, a on {aLabel}");
    string output = Path.Combine(ws.Dir, "app-restore");
    var parts = new List<string>();
    var restore = new RestoreService(ws.Catalog);
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, ct) =>
        {
            int left = Directory.Exists(output) ? Directory.GetFiles(output, "*.lithic-part*", SearchOption.AllDirectories).Length : 0;
            parts.Add($"{needed.Label} {left}");
            return needed.Label == "Disc-002" ? Task.FromResult<string?>(null) : Workspace.Shelf(burner)(needed, ct);
        });
    ws.Assert(string.Join(", ", parts) == $"Disc-001 0, Disc-002 1, {aLabel} 0",
        $"no temporary file before big's first chunk, none once it is given up (asked, with part files: {string.Join(", ", parts)})");
    ws.Assert(SameBytes(Path.Combine(output, srcs[0][3..]), File.ReadAllBytes(srcs[0])) && !File.Exists(Path.Combine(output, srcs[1][3..]))
              && result.Errors.SequenceEqual(["Disc 'Disc-002' was not inserted. Skipping 1 file."]),
        $"a restores, big does not ({string.Join("; ", result.Errors)})");
});

await runner.Run("a-catalog-free-restore-goes-on-past-a-folder-it-cannot-make", async ws =>
{
    // A directory backup's f and g, in folders of their own; a file stands
    // where f's folder is to be. f is not restored, and says so; g is.
    string backup = Path.Combine(ws.Dir, "directory backup");
    byte[] f = TestRunner.Gen(8181, 10_000), g = TestRunner.Gen(8282, 10_000);
    Directory.CreateDirectory(Path.Combine(backup, "C", "docs"));
    Directory.CreateDirectory(Path.Combine(backup, "C", "other"));
    File.WriteAllBytes(Path.Combine(backup, "C", "docs", "f.bin"), f);
    File.WriteAllBytes(Path.Combine(backup, "C", "other", "g.bin"), g);
    string output = Path.Combine(ws.Dir, "free-restore");
    Directory.CreateDirectory(Path.Combine(output, "C"));
    File.WriteAllText(Path.Combine(output, "C", "docs"), "a file where f's folder is to be");
    RestoreResult? result = null;
    Exception? thrown = null;
    try
    {
        result = await new CatalogFreeRestoreService().RestoreAsync(backup, output);
    }
    catch (Exception ex)
    {
        thrown = ex;
    }
    ws.Assert(thrown is null && result!.Errors.Count == 1 && result.Errors[0].Contains("f.bin", StringComparison.Ordinal)
              && SameBytes(Path.Combine(output, "C", "other", "g.bin"), g),
        $"f is not restored, and says so; g is ({thrown?.GetType().Name ?? string.Join("; ", result!.Errors)})");
});

await runner.Run("an-in-app-restore-asks-once-for-a-disc-given-as-a-folder", async ws =>
{
    // a and b on Disc-001, a's newest copy recorded on Disc-009. Disc-001 is
    // given as a folder its files were copied to, Disc-009 skipped: a then
    // restores from the folder given, which is not asked for again.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("gf/a.bin", 30_000), ("gf/b.bin", 30_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 4_700_000);
    RecordCopiesOnDiscNine(ws, "%a.bin", whole: false);
    string copy = Path.Combine(ws.Dir, "copy of disc one");
    CopyTreeAs(burner.GetDiscPath(Workspace.RecorderId, 1), copy);
    var asked = new List<string>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    // Selected by path, a's newest copy is Disc-009's: the set's whole list
    // knows only the discs the catalog maps to it, Disc-009 not among them.
    var result = await restore.RestoreAsync(await restore.MaterializeSelectionAsync(ws.BackupSetId, [], srcs),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output },
        requestDisc: (needed, _) =>
        {
            asked.Add(needed.Label);
            return Task.FromResult<string?>(needed.Label == "Disc-001" ? copy : null);
        });
    ws.Assert(result.Errors.Count == 0 && srcs.All(s => SameBytes(Path.Combine(output, s[3..]), File.ReadAllBytes(s)))
              && string.Join(", ", asked) == "Disc-001, Disc-009",
        $"both restore, Disc-001 asked for once (asked {string.Join(", ", asked)}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-reads-a-disc-once-for-its-files-and-chunks", async ws =>
{
    // a whole and a chunk of big on one disc, not big's first; b whole (a's
    // content, recorded so) on big's first, with its first chunk; big's
    // other chunks on others. One drive, the disc asked for put in it in
    // place of the one there: each disc is asked for once.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("oc/a.bin", 30_000), ("oc/big.bin", 2_500_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    var records = await ws.AllFileRecords();
    var whole = records.Single(r => r.SourcePath.EndsWith("a.bin", StringComparison.Ordinal));
    var split = records.Single(r => r.IsSplit);
    var chunks = await ws.Catalog.GetChunksForFileAsync(split.DiscId, split.Id);
    int firstChunkDisc = chunks.MinBy(c => c.Sequence)!.DiscId;
    ws.Assert(chunks.Any(c => c.DiscId == whole.DiscId) && firstChunkDisc != whole.DiscId,
        $"set-up: a's disc holds a chunk of big, not its first (a on {whole.DiscId}; chunks on {string.Join(", ", chunks.Select(c => c.DiscId))})");
    string firstLabel = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single(d => d.Id == firstChunkDisc).Label;
    string onFirst = Path.Combine((await ws.BuildLabelToRootAsync(burner))[firstLabel], whole.DiscPath);
    Directory.CreateDirectory(Path.GetDirectoryName(onFirst)!);
    File.Copy(burner.GetAllDiscPaths().Select(p => Path.Combine(p, whole.DiscPath)).First(File.Exists), onFirst);
    ExecuteOnSet(ws, """
        INSERT INTO Files (DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                           IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc)
            SELECT $disc, replace(SourcePath, 'a.bin', 'b.bin'), DiscPath, SizeBytes, Hash, IsZipped, IsSplit,
                   IsDeduped, IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc
            FROM Files WHERE Id = $a;
        """, ("$disc", firstChunkDisc), ("$a", whole.Id));
    string b = Path.Combine(Path.GetDirectoryName(srcs[0])!, "b.bin");
    var asked = new List<string>();
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    string drive = Path.Combine(ws.Dir, "the drive");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = output },
        requestDisc: async (needed, ct) =>
        {
            asked.Add(needed.Label);
            if (await Workspace.Shelf(burner)(needed, ct) is not { } disc)
                return null;
            if (Directory.Exists(drive))
                Directory.Delete(drive, recursive: true);
            CopyTreeAs(disc, drive);
            return drive;
        });
    int discs = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Count;
    ws.Assert(result.Errors.Count == 0 && srcs.All(s => SameBytes(Path.Combine(output, s[3..]), File.ReadAllBytes(s)))
              && SameBytes(Path.Combine(output, b[3..]), File.ReadAllBytes(srcs[0]))
              && asked.Count == discs && asked.Distinct().Count() == discs,
        $"all three restore, each of the {discs} discs asked for once (asked {string.Join(", ", asked)}; {string.Join("; ", result.Errors)})");
});

await runner.Run("an-in-app-restore-asks-for-a-multisession-disc-once-by-its-first-label", async ws =>
{
    // Three backups appended to one disc: three sessions, Disc-001 to
    // Disc-003, one physical disc, which only ever carried the label Disc-001.
    // Restoring all, it is asked for once, by that label, with all six files;
    // skipped, it is not asked for again, and said once.
    var burner = ws.NewBurner();
    var srcs = new List<string>();
    for (int run = 1; run <= 3; run++)
    {
        var files = ws.MakeTree(($"ms/{run}a.bin", 30_000), ($"ms/{run}b.bin", 30_000));
        await ws.Backup(files, burner: burner, existingSetId: run == 1 ? null : ws.BackupSetId);
        srcs.AddRange(files);
    }
    var sessions = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).OrderBy(d => d.Id).ToList();
    ws.Assert(string.Join(", ", sessions.Select(d => d.Label)) == "Disc-001, Disc-002, Disc-003"
              && sessions.Select(d => d.PhysicalDiscId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
              && sessions[0].PhysicalDiscId is { Length: > 0 },
        $"set-up: three sessions of one disc ({string.Join(", ", sessions.Select(d => $"{d.Label} {d.PhysicalDiscId}"))})");
    // Test Disc, given another disc for the third session, names the disc as
    // it is written on it: Disc-001.
    string another = Path.Combine(ws.Dir, "another disc");
    Directory.CreateDirectory(another);
    File.WriteAllText(Path.Combine(another, "LithicBackup-Disc.id"), "LithicBackup disc\nset x\ndisc bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n");
    var refused = await ws.ExpectThrow(async () => (object)await new RestoreService(ws.Catalog).VerifyDiscAsync(sessions[2].Id, another));
    ws.Assert(refused is WrongDiscException && refused.Message.Contains("'Disc-001'", StringComparison.Ordinal)
              && !refused.Message.Contains("Disc-003", StringComparison.Ordinal),
        $"Test Disc refuses another disc, naming the disc Disc-001 ({refused?.Message})");

    // The disc as a drive shows it, its sessions' files together.
    string mounted = Path.Combine(ws.Dir, "the disc");
    for (int n = 1; n <= 3; n++)
    {
        string session = burner.GetDiscPath(Workspace.RecorderId, n);
        foreach (string file in Directory.GetFiles(session, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(mounted, Path.GetRelativePath(session, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
    var asked = new List<DiscNeeded>();
    var restore = new RestoreService(ws.Catalog);
    string Asked() => string.Join(", ", asked.Select(n => $"{n.Label} ({n.Files})"));
    async Task<RestoreResult> RestoreTo(string output, string? answer, List<string>? only = null) =>
        await restore.RestoreAsync(only is null ? await restore.GetRestorableFilesAsync(ws.BackupSetId)
                : await restore.MaterializeSelectionAsync(ws.BackupSetId, [], only),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, output) },
            requestDisc: (needed, _) =>
            {
                asked.Add(needed);
                return Task.FromResult(answer);
            });

    var result = await RestoreTo("all", mounted);
    ws.Assert(result.Errors.Count == 0 && srcs.All(s => SameBytes(Path.Combine(ws.Dir, "all", s[3..]), File.ReadAllBytes(s)))
              && Asked() == "Disc-001 (6)",
        $"every file restores, the disc asked for once, by Disc-001, with all six (asked {Asked()}; {string.Join("; ", result.Errors)})");

    asked.Clear();
    result = await RestoreTo("skipped", null);
    ws.Assert(result.FilesRestored == 0 && Asked() == "Disc-001 (6)"
              && result.Errors.SequenceEqual(["Disc 'Disc-001' was not inserted. Skipping 6 files."]),
        $"skipped, it is not asked for again, and said once (asked {Asked()}; {string.Join("; ", result.Errors)})");

    // The third session's files alone: still Disc-001, not Disc-003.
    asked.Clear();
    result = await RestoreTo("third", null, srcs[4..]);
    ws.Assert(Asked() == "Disc-001 (2)"
              && result.Errors.SequenceEqual(["Disc 'Disc-001' was not inserted. Skipping 2 files."]),
        $"the third session's files alone, it is asked for as Disc-001 (asked {Asked()}; {string.Join("; ", result.Errors)})");

    // Given for them the first session's folder, which carries the disc's
    // identity but not their files, it says so and asks again.
    asked.Clear();
    var answers = new Queue<string>([burner.GetDiscPath(Workspace.RecorderId, 1), mounted]);
    result = await restore.RestoreAsync(await restore.MaterializeSelectionAsync(ws.BackupSetId, [], srcs[4..]),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [srcs[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, "third given") },
        requestDisc: (needed, _) =>
        {
            asked.Add(needed);
            return Task.FromResult<string?>(answers.Dequeue());
        });
    ws.Assert(asked.Count == 2 && asked[1].Problem?.Contains("does not hold", StringComparison.Ordinal) == true
              && result.Errors.Count == 0 && srcs[4..].All(s => SameBytes(Path.Combine(ws.Dir, "third given", s[3..]), File.ReadAllBytes(s))),
        $"given a folder without their files, it asks again, saying so ({string.Join(" | ", asked.Select(n => n.Problem ?? "-"))}; {string.Join("; ", result.Errors)})");
});

// Record in ws's set a disc, Disc-009 (on no shelf), and on it the newest
// copy of each file whose source path is LIKE the pattern given: stored as
// the set has it, or, with whole, whole; as a consolidation records the
// copies it makes.
static void RecordCopiesOnDiscNine(Workspace ws, string like, bool whole) => ExecuteOnSet(ws, $"""
    CREATE TEMP TABLE d AS SELECT * FROM Discs LIMIT 1;
    UPDATE d SET Id = 999, Label = 'Disc-009', PhysicalDiscId = 'ffffffffffffffffffffffffffffffff';
    INSERT INTO Discs SELECT * FROM d;
    INSERT INTO Files (DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                       IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc)
        SELECT 999, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, {(whole ? "0" : "IsSplit")}, IsDeduped,
               IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc
        FROM Files WHERE SourcePath LIKE $like;
    """, ("$like", like));

// Run sql, with its parameters, on ws's set's own database.
static void ExecuteOnSet(Workspace ws, string sql, params (string Name, object Value)[] parameters)
{
    using var conn = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={Path.Combine(ws.SetsDir, $"set-{ws.BackupSetId}.db")};Pooling=False");
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters)
        cmd.Parameters.AddWithValue(name, value);
    cmd.ExecuteNonQuery();
}

// Restore files of ws's set to the folder output in ws's own, Disc-009
// skipped, the other discs given off burner's shelf; with the labels the
// restore asked for, in order.
static async Task<(RestoreResult Result, List<string> Asked)> RestoreSkippingNine(
    Workspace ws, SimulatedDiscBurner burner, List<string> files, string output)
{
    var asked = new List<string>();
    var restore = new RestoreService(ws.Catalog);
    var result = await restore.RestoreAsync(await restore.MaterializeSelectionAsync(ws.BackupSetId, [], files),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [files[0][..1].ToUpperInvariant()] = Path.Combine(ws.Dir, output) },
        requestDisc: (needed, ct) =>
        {
            asked.Add(needed.Label);
            return needed.Label == "Disc-009" ? Task.FromResult<string?>(null) : Workspace.Shelf(burner)(needed, ct);
        });
    return (result, asked);
}

await runner.Run("a-split-file-whose-chunks-are-not-all-recorded-is-not-restored", async ws =>
{
    // A split file, recorded without a hash (as a seed without hashing records
    // it), lost one of its chunk records. The restore says so, and puts no
    // zero-filled file at its name.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("nc/big.bin", 2_500_000));
    await ws.Backup(big, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    ExecuteOnSet(ws, "DELETE FROM FileChunks WHERE Sequence = (SELECT MAX(Sequence) FROM FileChunks); "
        + "UPDATE Files SET Hash = '' WHERE IsSplit = 1;");
    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    var result = await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [big[0][..1].ToUpperInvariant()] = output },
        requestDisc: Workspace.Shelf(burner));
    var left = Directory.Exists(output) ? Directory.GetFiles(output, "*", SearchOption.AllDirectories) : [];
    ws.Assert(left.Length == 0 && result.Errors.Any(e => e.Contains("not all recorded", StringComparison.Ordinal)),
        $"nothing is put in place, and it says why ({string.Join("; ", result.Errors)}; left {left.Length})");
});

await runner.Run("a-cancelled-in-app-restore-leaves-no-part-file", async ws =>
{
    // big split across discs; the restore is cancelled when it asks for the
    // second disc. The part file it was writing goes.
    var burner = ws.NewBurner();
    var big = ws.MakeTree(("cx/big.bin", 2_500_000));
    await ws.Backup(big, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    using var cts = new CancellationTokenSource();
    int asked = 0;
    var restore = new RestoreService(ws.Catalog);
    var shelf = Workspace.Shelf(burner);
    string output = Path.Combine(ws.Dir, "app-restore");
    Exception? thrown = null;
    try
    {
        await restore.RestoreAsync(await restore.GetRestorableFilesAsync(ws.BackupSetId),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [big[0][..1].ToUpperInvariant()] = output },
            ct: cts.Token,
            requestDisc: (needed, ct) =>
            {
                if (++asked == 2)
                    cts.Cancel();
                return shelf(needed, ct);
            });
    }
    catch (Exception ex)
    {
        thrown = ex;
    }
    var left = Directory.Exists(output) ? Directory.GetFiles(output, "*", SearchOption.AllDirectories) : [];
    ws.Assert(thrown is OperationCanceledException && left.Length == 0,
        $"cancelled ({thrown?.GetType().Name}), nothing is left ({string.Join(", ", left)})");
});

await runner.Run("two-split-files-of-long-names-restore-in-one-folder", async ws =>
{
    // Two split files whose names are too long to take ".lithic-part", in one
    // folder: each has a temporary file of its own, and both restore. One's,
    // left read-only by a killed restore, is found by the next and goes.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(($"ln2/{new string('x', 246)}.bin", 1_500_000), ($"ln2/{new string('y', 246)}.bin", 1_500_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    var temporaryPath = typeof(RestoreService).Assembly.GetType("LithicBackup.Services.RestoredFiles")!
        .GetMethod("TemporaryPath")!;
    string stale = (string)temporaryPath.Invoke(null, [Path.Combine(ws.RestoreDir, srcs[0][3..])])!;
    Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
    File.WriteAllText(stale, "a killed restore's");
    File.SetAttributes(stale, FileAttributes.ReadOnly);
    var r = await ws.RestoreAndVerify(burner, srcs);
    ws.Assert(r.Mismatches == 0 && r.Restored == 2, $"both restore ({r.Restored} restored, {r.Mismatches} mismatches)");
    ws.Assert(!File.Exists(stale), "and the killed restore's temporary file is gone");
});

await runner.Run("a-catalog-free-restore-replaces-no-file-with-a-damaged-copy", async ws =>
{
    // A directory backup's f.txt, block-deduplicated, one of its blocks
    // damaged; the destination has the user's own f.txt. The catalog-free
    // restore says f's copy is not what was backed up, leaves the user's file
    // as it was, and keeps what it read as f.txt.lithic-damaged.
    string backup = Path.Combine(ws.Dir, "directory backup");
    string blocks = Path.Combine(backup, "_blocks");
    Directory.CreateDirectory(blocks);
    Directory.CreateDirectory(Path.Combine(backup, "C", "docs"));
    byte[] content = TestRunner.Gen(7272, 10_000);
    string hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    byte[] stored = (byte[])content.Clone();
    stored[50] ^= 0xFF;
    File.WriteAllBytes(Path.Combine(blocks, "b1.blk"), stored);
    File.WriteAllText(Path.Combine(backup, "C", "docs", "f.txt.dedup"), System.Text.Json.JsonSerializer.Serialize(
        new DedupManifest { OriginalName = "f.txt", OriginalSize = content.Length, OriginalHash = hash, BlockSize = content.Length, BlockHashes = ["b1"] }));
    string output = Path.Combine(ws.Dir, "free-restore");
    string restored = Path.Combine(output, "C", "docs", "f.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
    File.WriteAllText(restored, "the user's own f");
    var result = await new CatalogFreeRestoreService().RestoreAsync(backup, output);
    ws.Assert(File.ReadAllText(restored) == "the user's own f"
              && result.Errors.Any(e => e.Contains("hash differs", StringComparison.Ordinal)),
        $"the damaged copy does not replace the user's file ({string.Join("; ", result.Errors)})");
    ws.Assert(SameBytes(restored + ".lithic-damaged", stored), "what was read is kept beside it");
});

await runner.Run("a-copy-that-cannot-be-read-gives-way-to-the-next", async ws =>
{
    // a zipped; given first, a copy of the disc whose zip is not a zip (a
    // read gone wrong), then the disc: the zip that cannot be read is passed
    // over for the disc's own. And a stale a.bin.lithic-part, a killed run's,
    // read-only (as the app's is, a copy off a disc being read-only), is
    // cleared before the file is written, and goes.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("cr/a.bin", 30_000));
    await ws.Backup(a, burner: burner, zipMode: ZipMode.All, capacityBytes: 4_700_000, includeCatalog: true,
        includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string script = Path.Combine(disc, "lithic_restore.py");
    string copy = Path.Combine(ws.Dir, "disc copy");
    CopyTreeAs(disc, copy);
    string zip = Directory.GetFiles(copy, "*.zip", SearchOption.AllDirectories).Single();
    File.WriteAllText(zip, "not a zip");
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(script, copy, disc, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit == 0 && SameBytes(Path.Combine(output, a[0][3..]), File.ReadAllBytes(a[0])),
        $"a restores from the disc (exit {exit}): {said[..Math.Min(800, said.Length)]}");

    // A zip whose compression method the script has not (an error of another
    // kind than a read's) gives way all the same.
    string copyTwo = Path.Combine(ws.Dir, "disc copy two");
    CopyTreeAs(disc, copyTwo);
    string zipTwo = Directory.GetFiles(copyTwo, "*.zip", SearchOption.AllDirectories).Single();
    byte[] zipped = File.ReadAllBytes(zipTwo);
    int local = zipped.AsSpan().IndexOf(new byte[] { (byte)'P', (byte)'K', 3, 4 }),
        central = zipped.AsSpan().IndexOf(new byte[] { (byte)'P', (byte)'K', 1, 2 });
    zipped[local + 8] = 98; zipped[local + 9] = 0;
    zipped[central + 10] = 98; zipped[central + 11] = 0;
    File.WriteAllBytes(zipTwo, zipped);
    string outputTwo = Path.Combine(ws.Dir, "script-restore-two");
    (exit, said) = await Workspace.RunScriptAsync(script, copyTwo, disc, "--map", $"C={outputTwo}", "--no-prompt");
    ws.Assert(exit == 0 && SameBytes(Path.Combine(outputTwo, a[0][3..]), File.ReadAllBytes(a[0])),
        $"past a zip it cannot open, a restores from the disc (exit {exit}): {said[..Math.Min(800, said.Length)]}");

    string again = Path.Combine(ws.Dir, "script-restore-again");
    string restored = Path.Combine(again, a[0][3..]);
    Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
    File.WriteAllText(restored + ".lithic-part", "a killed run's");
    File.SetAttributes(restored + ".lithic-part", FileAttributes.ReadOnly);
    (exit, said) = await Workspace.RunScriptAsync(script, disc, "--map", $"C={again}", "--no-prompt");
    ws.Assert(exit == 0 && SameBytes(restored, File.ReadAllBytes(a[0])) && !File.Exists(restored + ".lithic-part"),
        $"over a stale read-only part file, a restores, and that goes (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("the-restore-script-asks-for-another-copys-disc", async ws =>
{
    // a's newest copy is on the disc given, damaged; another copy of its version
    // is on Disc-009, not given (recorded by a newer catalog). Asked, the script
    // asks for Disc-009, and restores a from it.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ak/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string damaged = Path.Combine(ws.Dir, "damaged disc");
    CopyTreeAs(disc, damaged);
    string onDamaged = Directory.GetFiles(damaged, "a.bin", SearchOption.AllDirectories).Single();
    byte[] bad = File.ReadAllBytes(onDamaged);
    bad[100] ^= 0xFF;
    File.WriteAllBytes(onDamaged, bad);
    // Disc-009: a's file where the disc has it, and an identity naming it.
    string nine = Path.Combine(ws.Dir, "disc nine");
    string onDisc = Directory.GetFiles(disc, "a.bin", SearchOption.AllDirectories).Single();
    string onNine = Path.Combine(nine, Path.GetRelativePath(disc, onDisc));
    Directory.CreateDirectory(Path.GetDirectoryName(onNine)!);
    File.Copy(onDisc, onNine);
    string set = File.ReadAllLines(Path.Combine(disc, "LithicBackup-Disc.id")).First(l => l.StartsWith("set "))[4..];
    File.WriteAllText(Path.Combine(nine, "LithicBackup-Disc.id"),
        $"LithicBackup disc\nset {set}\ndisc ffffffffffffffffffffffffffffffff\n");
    // The newer catalog: Disc-009, and a's copy on it, older than the disc's.
    string later = Path.Combine(ws.Dir, "later disc");
    Directory.CreateDirectory(later);
    string catalog = Path.Combine(later, "LithicBackup-Catalog-Disc-009-29990101T000000000Z.db");
    File.Copy(Workspace.CatalogOn(burner, 1, "Disc-001")!, catalog);
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={catalog};Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TEMP TABLE d AS SELECT * FROM Discs LIMIT 1;
            UPDATE d SET Id = 999, Label = 'Disc-009', PhysicalDiscId = 'ffffffffffffffffffffffffffffffff',
                CreatedUtc = '2999-01-01T00:00:00.0000000Z';
            INSERT INTO Discs SELECT * FROM d;
            INSERT INTO Files (Id, DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                               IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc)
                SELECT 0, 999, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, IsDeduped,
                       IsFileRef, Version, IsDeleted, SourceLastWriteUtc, BackedUpUtc
                FROM Files WHERE SourcePath LIKE '%a.bin';
            """;
        cmd.ExecuteNonQuery();
    }
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunPythonAsync(
        [Path.Combine(disc, "lithic_restore.py"), damaged, later, "--map", $"C={output}"], input: nine + "\n");
    ws.Assert(exit == 0 && said.Contains("Disc-009", StringComparison.Ordinal)
              && SameBytes(Path.Combine(output, a[0][3..]), File.ReadAllBytes(a[0])),
        $"it asks for Disc-009, and restores a from it (exit {exit}): {said[..Math.Min(1000, said.Length)]}");
});

await runner.Run("the-restore-script-asks-for-a-multisession-disc-once-by-its-first-label", async ws =>
{
    // Three backups appended to one disc (sessions Disc-001 to Disc-003), the
    // script given only the newest catalog. It asks for the disc once, as
    // Disc-001, the label written on it; declined, not again.
    var burner = ws.NewBurner();
    var srcs = new List<string>();
    for (int run = 1; run <= 3; run++)
    {
        srcs.AddRange(ws.MakeTree(($"sm/{run}.bin", 30_000)));
        await ws.Backup(srcs.ToList(), burner: burner, existingSetId: run == 1 ? null : ws.BackupSetId,
            includeCatalog: true, includeScript: true);
    }
    var sessions = await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId);
    ws.Assert(sessions.Count == 3 && sessions.Select(d => d.PhysicalDiscId).Distinct().Count() == 1,
        $"set-up: three sessions of one disc ({string.Join(", ", sessions.Select(d => $"{d.Label} {d.PhysicalDiscId}"))})");
    string catalogOnly = Path.Combine(ws.Dir, "the catalog");
    Directory.CreateDirectory(catalogOnly);
    string catalog = Workspace.CatalogOn(burner, 3, "Disc-003")!;
    File.Copy(catalog, Path.Combine(catalogOnly, Path.GetFileName(catalog)));
    var (exit, said) = await Workspace.RunPythonAsync(
        [Path.Combine(burner.GetDiscPath(Workspace.RecorderId, 1), "lithic_restore.py"), catalogOnly,
         "--map", $"{srcs[0][..1]}={Path.Combine(ws.Dir, "script-restore")}"], input: "\n\n\n\n");
    int asks = said.Split(": put it in and give its folder").Length - 1;
    ws.Assert(asks == 1 && said.Contains("is on Disc-001", StringComparison.Ordinal),
        $"asked once, for Disc-001 (exit {exit}, asked {asks}): {said[..Math.Min(1500, said.Length)]}");
});

await runner.Run("a-newer-catalog-of-no-set-is-not-taken-for-this-sets", async ws =>
{
    // Beside a set's disc, a newer catalog without a set identity: once a set
    // has one, its catalogs carry it, so that catalog is another set's, and the
    // script asks which set to restore rather than restoring it.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ns/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string other = Path.Combine(ws.Dir, "older build's disc");
    Directory.CreateDirectory(other);
    string catalog = Path.Combine(other, "LithicBackup-Catalog-Disc-001-29990101T000000000Z.db");
    File.Copy(Workspace.CatalogOn(burner, 1, "Disc-001")!, catalog);
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={catalog};Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DROP TABLE SetIdentity; UPDATE Discs SET CreatedUtc = '2999-01-01T00:00:00.0000000Z';";
        cmd.ExecuteNonQuery();
    }
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(disc, "lithic_restore.py"),
        disc, other, "--map", $"C={Path.Combine(ws.Dir, "script-restore")}", "--no-prompt");
    ws.Assert(exit != 0 && said.Contains("more than one backup set", StringComparison.Ordinal),
        $"it does not restore the other catalog's set unasked (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("an-in-app-restore-replaces-no-file-with-a-damaged-copy", async ws =>
{
    // The disc's copy of a is damaged, and the destination already has a file
    // at a's name. The restore says a's copy is not what was backed up, and
    // leaves the destination's file as it was. A split file with a damaged
    // chunk is not restored either.
    var burner = ws.NewBurner();
    var srcs = ws.MakeTree(("ir/a.bin", 30_000), ("ir/big.bin", 2_500_000));
    await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, allowSplitting: true);
    foreach (var name in new[] { "a.bin" })
    {
        string onDisc = burner.GetAllDiscPaths()
            .Select(d => Directory.GetFiles(d, name, SearchOption.AllDirectories).FirstOrDefault())
            .First(f => f is not null)!;
        byte[] bytes = File.ReadAllBytes(onDisc);
        bytes[100] ^= 0xFF;
        File.SetAttributes(onDisc, FileAttributes.Normal);
        File.WriteAllBytes(onDisc, bytes);
    }
    string chunk = burner.GetAllDiscPaths()
        .SelectMany(d => Directory.GetFiles(d, "*.discburn-split", SearchOption.AllDirectories)).First();
    byte[] part = File.ReadAllBytes(chunk);
    part[100] ^= 0xFF;
    File.SetAttributes(chunk, FileAttributes.Normal);
    File.WriteAllBytes(chunk, part);

    var restore = new RestoreService(ws.Catalog);
    string output = Path.Combine(ws.Dir, "app-restore");
    string restoredA = Path.Combine(output, srcs[0][3..]);
    string restoredBig = Path.Combine(output, srcs[1][3..]);
    Directory.CreateDirectory(Path.GetDirectoryName(restoredA)!);
    File.WriteAllText(restoredA, "the user's own a");
    var files = await restore.GetRestorableFilesAsync(ws.BackupSetId);
    var result = await restore.RestoreAsync(files, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [srcs[0][..1].ToUpperInvariant()] = output,
    }, requestDisc: Workspace.Shelf(burner));
    ws.Assert(File.ReadAllText(restoredA) == "the user's own a"
              && result.Errors.Any(e => e.Contains("a.bin", StringComparison.Ordinal) && e.Contains("hash differs", StringComparison.Ordinal)),
        $"a's damaged copy does not replace the destination's file ({string.Join("; ", result.Errors)})");
    ws.Assert(File.Exists(restoredA + ".lithic-damaged") && !SameBytes(restoredA + ".lithic-damaged", File.ReadAllBytes(srcs[0])),
        "what was read of it is kept beside it, for what can be saved");
    ws.Assert(!File.Exists(restoredBig)
              && result.Errors.Any(e => e.Contains("big.bin", StringComparison.Ordinal) && e.Contains("hash differs", StringComparison.Ordinal))
              && !result.Errors.Any(e => e.Contains("chunk", StringComparison.Ordinal)),
        $"nor is the split file restored with a damaged chunk, its chunks all read ({string.Join("; ", result.Errors)})");
    var left = Directory.GetFiles(output, "*.lithic-part*", SearchOption.AllDirectories);
    ws.Assert(left.Length == 0 && result.FilesRestored == 0, $"and no part file is left ({left.Length}), nothing counted restored ({result.FilesRestored})");
});

static void CopyTreeAs(string from, string to)
{
    foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
    {
        string target = Path.Combine(to, Path.GetRelativePath(from, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target);
    }
}

await runner.Run("the-restore-script-restores-a-name-near-the-longest", async ws =>
{
    // A file whose name is 245 characters, ten short of the most a name may
    // have: it restores, its temporary file's name no longer.
    var burner = ws.NewBurner();
    string name = new string('n', 241) + ".bin";
    var a = ws.MakeTree(($"ln/{name}", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(disc, "lithic_restore.py"),
        disc, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit == 0 && SameBytes(Path.Combine(output, a[0][3..]), File.ReadAllBytes(a[0])),
        $"the file restores (exit {exit}): {said[..Math.Min(800, said.Length)]}");
});

await runner.Run("the-restore-script-restores-a-directory-backup-without-sqlite", async ws =>
{
    // On a Python without the sqlite3 module, a directory backup, which needs
    // no catalog, still restores; a disc set is refused, saying why.
    string backup = Path.Combine(ws.Dir, "directory backup");
    Directory.CreateDirectory(Path.Combine(backup, "C", "docs"));
    File.WriteAllText(Path.Combine(backup, "C", "docs", "f.txt"), "a directory backup's file");
    var storedAt = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(Path.Combine(backup, "C", "docs", "f.txt"), storedAt);
    string script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "lithic_restore.py"));
    ws.Assert(File.Exists(script), $"set-up: the script is at {script}");
    string output = Path.Combine(ws.Dir, "script-restore");
    string WithoutSqlite(params string[] argv) =>
        "import sys; sys.modules['sqlite3'] = None; "
        + $"sys.argv = {PythonList([script, .. argv])}; "
        + $"exec(compile(open(sys.argv[0], encoding='utf-8').read(), sys.argv[0], 'exec'))";
    var (exit, said) = await Workspace.RunPythonAsync(["-c", WithoutSqlite(backup, "--map", $"C={output}")]);
    ws.Assert(exit == 0 && File.ReadAllText(Path.Combine(output, "docs", "f.txt")) == "a directory backup's file",
        $"the directory backup restores (exit {exit}): {said[..Math.Min(800, said.Length)]}");
    ws.Assert(File.GetLastWriteTimeUtc(Path.Combine(output, "docs", "f.txt")) == storedAt, "dated as the stored file");

    var burner = ws.NewBurner();
    await ws.Backup(ws.MakeTree(("nq/a.bin", 1000)), burner: burner, capacityBytes: 4_700_000, includeCatalog: true);
    (exit, said) = await Workspace.RunPythonAsync(["-c", WithoutSqlite(burner.GetDiscPath(Workspace.RecorderId, 1),
        "--map", $"C={output}-disc", "--no-prompt")]);
    ws.Assert(exit != 0 && said.Contains("no sqlite3 module", StringComparison.Ordinal),
        $"a disc set is refused, saying why (exit {exit}): {said[..Math.Min(800, said.Length)]}");

    static string PythonList(string[] items) =>
        "[" + string.Join(", ", items.Select(i => "'" + i.Replace(@"\", @"\\").Replace("'", @"\'") + "'")) + "]";
});

await runner.Run("a-failed-restore-leaves-no-part-written-file", async ws =>
{
    // c split across three discs or more; restored without a middle one, it
    // fails, and leaves nothing at its name (a rerun skips what is there); the
    // rerun with every disc restores it.
    var burner = ws.NewBurner();
    var c = ws.MakeTree(("pf/c.bin", 2_500_000));
    var (_, result) = await ws.Backup(c, burner: burner, capacityBytes: 1_000_000, allowSplitting: true,
        includeCatalog: true, includeScript: true);
    ws.Assert(result.Success && result.DiscsWritten >= 3, $"c split across discs ({result.DiscsWritten})");
    var discs = Enumerable.Range(1, result.DiscsWritten).Select(n => burner.GetDiscPath(Workspace.RecorderId, n)).ToList();
    string script = Path.Combine(discs[0], "lithic_restore.py");
    string output = Path.Combine(ws.Dir, "script-restore");
    string restored = Path.Combine(output, c[0][3..]);
    var (exit, said) = await Workspace.RunScriptAsync(script, discs[0], discs[^1], "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit != 0 && said.Contains("not given", StringComparison.Ordinal),
        $"without a middle disc c fails (exit {exit}): {said[..Math.Min(600, said.Length)]}");
    var left = Directory.Exists(output) ? Directory.GetFiles(output, "*", SearchOption.AllDirectories) : [];
    ws.Assert(left.Length == 0, $"and leaves nothing behind ({string.Join(", ", left)})");

    // A chunk cut short (a disc read part-way): c fails once its first chunk is
    // written, and leaves nothing at its name either.
    var copies = new List<string>();
    foreach (string disc in discs)
    {
        string copy = Path.Combine(ws.Dir, "copy of " + Path.GetFileName(disc));
        foreach (string file in Directory.GetFiles(disc, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(copy, Path.GetRelativePath(disc, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        copies.Add(copy);
    }
    string cut = Directory.GetFiles(copies[1], "*.discburn-split", SearchOption.AllDirectories).First();
    using (var chunk = new FileStream(cut, FileMode.Open))
        chunk.SetLength(chunk.Length / 2);
    (exit, said) = await Workspace.RunScriptAsync(script, [.. copies, "--map", $"C={output}", "--no-prompt"]);
    left = Directory.Exists(output) ? Directory.GetFiles(output, "*", SearchOption.AllDirectories) : [];
    ws.Assert(exit != 0 && said.Contains("shorter than recorded", StringComparison.Ordinal) && left.Length == 0,
        $"a chunk cut short fails c part-way, leaving nothing ({string.Join(", ", left)}; exit {exit}): {said[..Math.Min(600, said.Length)]}");

    (exit, said) = await Workspace.RunScriptAsync(script, [.. discs, "--map", $"C={output}", "--no-prompt"]);
    ws.Assert(exit == 0 && SameBytes(restored, File.ReadAllBytes(c[0])),
        $"the rerun with every disc restores it (exit {exit}): {said[..Math.Min(600, said.Length)]}");
});

await runner.Run("the-restore-script-passes-over-a-catalog-it-cannot-read", async ws =>
{
    // Beside the disc: a newer "catalog" that is not a database, and a newer
    // one damaged (a table gone). The script says so of each and restores
    // through the disc's own.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("uc/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true, includeScript: true);
    string disc = burner.GetDiscPath(Workspace.RecorderId, 1);
    string real = Workspace.CatalogOn(burner, 1, "Disc-001")!;
    string other = Path.Combine(ws.Dir, "other disc");
    Directory.CreateDirectory(other);
    File.WriteAllText(Path.Combine(other, "LithicBackup-Catalog-Disc-009-29990101T000000000Z.db"), "not a database");
    string damaged = Path.Combine(other, "LithicBackup-Catalog-Disc-008-29980101T000000000Z.db");
    File.Copy(real, damaged);
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={damaged};Pooling=False"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Discs SET CreatedUtc = '2998-01-01 00:00:00'; DROP TABLE FileChunks;";
        cmd.ExecuteNonQuery();
    }
    string output = Path.Combine(ws.Dir, "script-restore");
    var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(disc, "lithic_restore.py"),
        other, disc, "--map", $"C={output}", "--no-prompt");
    ws.Assert(exit == 0, $"the script succeeds (exit {exit}): {said[..Math.Min(800, said.Length)]}");
    ws.Assert(said.Contains("Disc-009", StringComparison.Ordinal) && said.Contains("Disc-008", StringComparison.Ordinal)
        && said.Contains("older catalog", StringComparison.Ordinal),
        $"it says which it passed over: {said[..Math.Min(2000, said.Length)]}");
    ws.Assert(SameBytes(Path.Combine(output, a[0][3..]), File.ReadAllBytes(a[0])), "a restored");
});

await runner.Run("the-restore-script-reads-discs-whatever-their-names-case", async ws =>
{
    // Discs copied into case-sensitive folders, below one whose name holds a
    // wildcard character: a UDF set's as they are, and an ISO 9660 set's with
    // every name in lower case, as a case-sensitive mount shows its 8.3 names.
    // The script finds the catalog, the discs and the files all the same.
    string sensitive = Path.Combine(ws.Dir, "case sensitive");
    Directory.CreateDirectory(sensitive);
    var fsutil = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
        "fsutil.exe", ["file", "setCaseSensitiveInfo", sensitive, "enable"]) { UseShellExecute = false, RedirectStandardOutput = true })!;
    await fsutil.WaitForExitAsync();
    ws.Assert(fsutil.ExitCode == 0, "set-up: the folder is case-sensitive");

    var burner = ws.NewBurner();
    foreach (var (fs, tag, lower) in new[] { (FilesystemType.UDF, "Udf", false), (FilesystemType.ISO9660, "Iso", true) })
    {
        burner.InsertBlankDisc(Workspace.RecorderId);
        var before = burner.GetAllDiscPaths().ToHashSet();
        var srcs = ws.MakeTree(($"{tag}/A.bin", 600_000), ($"{tag}/B.bin", 600_000));
        var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 1_000_000, filesystemType: fs,
            includeCatalog: true, includeScript: true);
        var discs = burner.GetAllDiscPaths().Where(p => !before.Contains(p))
            .OrderBy(p => int.Parse(Path.GetFileName(p)["disc-".Length..])).ToList();
        ws.Assert(result.DiscsWritten == 2 && discs.Count == 2, $"{fs}: two discs ({result.DiscsWritten}, {discs.Count} on the shelf)");
        var copies = new List<string>();
        foreach (string disc in discs)
        {
            string copy = Path.Combine(sensitive, $"set [{tag}]", Path.GetFileName(disc));
            CopyTree(disc, copy, lower);
            copies.Add(copy);
        }
        string script = fs == FilesystemType.ISO9660 ? "LBRESTOR.PY" : "lithic_restore.py";
        string output = Path.Combine(ws.Dir, "script-restore-" + tag);
        var (exit, said) = await Workspace.RunScriptAsync(Path.Combine(copies[0], lower ? script.ToLowerInvariant() : script),
            [.. copies, "--map", $"C={output}", "--map", @"Z=D:\nowhere", "--no-prompt"]);
        ws.Assert(exit == 0, $"{fs}: the script succeeds (exit {exit}): {said[..Math.Min(1200, said.Length)]}");
        foreach (string src in srcs)
            ws.Assert(SameBytes(Path.Combine(output, src[3..]), File.ReadAllBytes(src)), $"{fs}: {Path.GetFileName(src)} restored");
        ws.Assert(said.Contains("'Z' is not in this backup", StringComparison.Ordinal),
            $"{fs}: a drive mapped that the backup lacks is said: {said[..Math.Min(1200, said.Length)]}");
    }

    static void CopyTree(string from, string to, bool lower)
    {
        string Name(string path) => lower ? Path.GetFileName(path).ToLowerInvariant() : Path.GetFileName(path);
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Name(file)));
        foreach (string dir in Directory.GetDirectories(from))
            CopyTree(dir, Path.Combine(to, Name(dir)), lower);
    }
});

await runner.Run("a-network-source-stays-inside-backup-and-restore", async ws =>
{
    // A file backed up from a share restores below the "_" destination, by
    // server and share: not at the rest of its path on the current drive, and
    // apart from another share's file of the same rest.
    var split = typeof(RestoreService).GetMethod("SplitSourcePath",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    (string Drive, string Relative) Split(string path)
    {
        var tuple = (System.Runtime.CompilerServices.ITuple)split.Invoke(null, [path])!;
        return ((string)tuple[0]!, (string)tuple[1]!);
    }
    string dest = @"E:\restored";
    var one = Split(@"\\server\share\dir\file.txt");
    var other = Split(@"\\other\docs\dir\file.txt");
    string onePath = Path.Combine(dest, one.Relative);
    string otherPath = Path.Combine(dest, other.Relative);
    ws.Assert(one.Drive == "_" && onePath == @"E:\restored\server\share\dir\file.txt",
        $"a share's file restores inside the destination (got {one.Drive}, {onePath})");
    ws.Assert(onePath != otherPath, $"two shares' files apart (got {onePath}, {otherPath})");
    var local = Split(@"C:\Users\me\file.txt");
    ws.Assert(local == ("C", @"Users\me\file.txt"), $"a drive's file as before (got {local})");

    // A directory backup keeps it below "_" by server and share too, inside the
    // destination folder.
    var discPath = typeof(DirectoryBackupService).GetMethod("GetCurrentDiscPath",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    string stored = (string)discPath.Invoke(null, [@"\\server\share\dir\file.txt", false, false])!;
    ws.Assert(stored == @"_\server\share\dir\file.txt",
        $"a directory backup stores a share's file inside its destination (got {stored})");
    ws.Assert(SourcePaths.Split(@"C:dir\file.txt") == ("C", @"dir\file.txt"),
        "a drive-relative path goes under its drive");

    // Seeded from such a destination, the share's file is recorded at its share
    // path, beside a drive's file.
    string mirror = Path.Combine(ws.Dir, "mirror");
    Directory.CreateDirectory(Path.Combine(mirror, "_", "server", "share", "dir"));
    Directory.CreateDirectory(Path.Combine(mirror, "C", "local"));
    File.WriteAllText(Path.Combine(mirror, "_", "server", "share", "dir", "file.txt"), "a share's file");
    File.WriteAllText(Path.Combine(mirror, "C", "local", "g.txt"), "a drive's file");
    var set = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "seeded", CreatedUtc = DateTime.UtcNow });
    var service = new DirectoryBackupService(ws.Catalog, new FileScanner(ws.Catalog), new VersionRetentionService(ws.Catalog));
    await service.SeedFromExistingDirectoryAsync(set.Id, mirror);
    var heads = await ws.Catalog.GetLatestVersionInfoAsync(set.Id);
    ws.Assert(heads.ContainsKey(@"\\server\share\dir\file.txt") && heads.ContainsKey(@"C:\local\g.txt"),
        $"a seed records the share's file at its share path (got {string.Join(", ", heads.Keys)})");
});

await runner.Run("an-imported-history-takes-its-discs-identity", async ws =>
{
    // Imported into a set that has an identity of its own already, with no
    // other set holding the snapshot's, the set takes the snapshot's: the discs
    // it names are its own, to append to.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ii/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true);
    string snapshot = Workspace.CatalogOn(burner, 1, "Disc-001")!;
    string original = await ws.Catalog.GetSetDiscIdentityAsync(ws.BackupSetId);
    await ws.Catalog.DeleteBackupSetAsync(ws.BackupSetId);
    var fresh = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "imported", CreatedUtc = DateTime.UtcNow });
    string own = await ws.Catalog.GetSetDiscIdentityAsync(fresh.Id);
    int imported = await ws.Catalog.ImportSetHistoryAsync(fresh.Id, snapshot);
    string carried = await ws.Catalog.GetSetDiscIdentityAsync(fresh.Id);
    ws.Assert(imported == 1 && own != original && carried == original,
        $"the set takes the snapshot's identity (imported {imported}; carried the original's: {carried == original})");

    var b = ws.MakeTree(("ii/b.bin", 30_000));
    var (_, second) = await ws.Backup([.. a, .. b], burner: burner, capacityBytes: 4_700_000, existingSetId: fresh.Id);
    var media = await burner.GetMediaInfoAsync(Workspace.RecorderId);
    ws.Assert(second.Success && media.SessionCount == 2, $"and appends to the disc ({media.SessionCount} sessions)");
});

await runner.Run("an-import-beside-a-set-it-cannot-read-keeps-what-it-imported", async ws =>
{
    // Another set's database cannot be opened. The import, committed, stands:
    // its discs kept; and the set, unable to tell whether that set holds the
    // snapshot's identity, takes one of its own.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("iu/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000, includeCatalog: true);
    string snapshot = Workspace.CatalogOn(burner, 1, "Disc-001")!;
    string original = await ws.Catalog.GetSetDiscIdentityAsync(ws.BackupSetId);
    await ws.Catalog.DeleteBackupSetAsync(ws.BackupSetId);
    var broken = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "unreadable", CreatedUtc = DateTime.UtcNow });
    Directory.CreateDirectory(Path.Combine(ws.SetsDir, $"set-{broken.Id}.db"));
    var fresh = await ws.Catalog.CreateBackupSetAsync(new BackupSet { Name = "imported", CreatedUtc = DateTime.UtcNow });
    int imported = -1;
    string? threw = null;
    try { imported = await ws.Catalog.ImportSetHistoryAsync(fresh.Id, snapshot); }
    catch (Exception ex) { threw = $"{ex.GetType().Name}: {ex.Message}"; }
    ws.Assert(threw is null && imported == 1, $"the import succeeds (imported {imported}; threw {threw})");
    var discs = await ws.Catalog.GetDiscsForBackupSetAsync(fresh.Id);
    ws.Assert(discs.Count == 1, $"its disc is kept ({discs.Count})");
    ws.Assert(await ws.Catalog.GetSetDiscIdentityAsync(fresh.Id) != original, "and it takes an identity of its own");
});

await runner.Run("a-source-gone-before-its-read-back-fails-the-check", async ws =>
{
    // The read-back of a disc whose staged source has gone: the check fails,
    // saying so, rather than the run throwing the missing file.
    var verifier = typeof(SimulatedDiscBurner).Assembly.GetType("LithicBackup.Infrastructure.Burning.BurnVerifier")!;
    var verify = verifier.GetMethod("VerifyAsync")!;
    string disc = Path.Combine(ws.Dir, "verified disc");
    Directory.CreateDirectory(disc);
    File.WriteAllText(Path.Combine(disc, "f.txt"), "on the disc");
    var items = new List<BurnItem> { new("f.txt", Path.Combine(ws.Dir, "gone.txt")) };
    Exception? thrown = null;
    try
    {
        await (Task)verify.Invoke(null, [items, disc, 11L, System.Diagnostics.Stopwatch.StartNew(), null, CancellationToken.None])!;
    }
    catch (Exception ex)
    {
        thrown = ex;
    }
    ws.Assert(thrown is ReadBackFailedException && thrown.Message.Contains("unreadable", StringComparison.Ordinal),
        $"the check fails, saying why (got {thrown?.GetType().Name}: {thrown?.Message})");

    // A disc none of whose 80 files is there lists 50 of them, and says there
    // are more: a failure that skips the rest of its item is counted too.
    string empty = Path.Combine(ws.Dir, "empty disc");
    Directory.CreateDirectory(empty);
    string source = Path.Combine(ws.Dir, "source.txt");
    File.WriteAllText(source, "staged");
    var missing = Enumerable.Range(0, 80).Select(i => new BurnItem($"f{i}.txt", source)).ToList();
    thrown = null;
    try
    {
        await (Task)verify.Invoke(null, [missing, empty, 480L, System.Diagnostics.Stopwatch.StartNew(), null, CancellationToken.None])!;
    }
    catch (Exception ex)
    {
        thrown = ex;
    }
    int listed = thrown?.Message.Split('\n').Count(l => l.Contains("missing on disc", StringComparison.Ordinal)) ?? 0;
    ws.Assert(listed == 50 && thrown!.Message.Contains("further mismatches not listed", StringComparison.Ordinal),
        $"50 of the 80 missing files are listed ({listed})");
});

await runner.Run("an-in-app-restore-takes-no-file-from-another-disc", async ws =>
{
    // Two sets, each with a Disc-001 holding a at the same path, other content.
    // Restoring the second with the first's Disc-001 given for its own restores
    // nothing from it, and says it is another disc; given its own, a restores.
    var burner = ws.NewBurner();
    var a = ws.MakeTree(("ad/a.bin", 30_000));
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    var mine = TestRunner.Gen(6464, 30_000);
    ws.MakeTreeBytes(("ad/a.bin", mine));
    burner.InsertBlankDisc(Workspace.RecorderId);
    await ws.Backup(a, burner: burner, capacityBytes: 4_700_000);
    string output = Path.Combine(ws.Dir, "app-restore");
    string restored = Path.Combine(output, a[0][3..]);
    async Task<RestoreResult> RestoreFrom(string root)
    {
        var restore = new RestoreService(ws.Catalog);
        var files = await restore.GetRestorableFilesAsync(ws.BackupSetId);
        var dests = files.Select(f => f.Record.SourcePath[..1].ToUpperInvariant()).Distinct()
            .ToDictionary(k => k, _ => output, StringComparer.OrdinalIgnoreCase);
        return await restore.RestoreAsync(files, dests, requestDisc: (_, _) => Task.FromResult<string?>(root));
    }
    var wrong = await RestoreFrom(burner.GetDiscPath(Workspace.RecorderId, 1));
    ws.Assert(!File.Exists(restored) && wrong.Errors.Any(e => e.Contains("another disc", StringComparison.Ordinal)),
        $"the other set's disc restores nothing, and is said to be another ({string.Join("; ", wrong.Errors)})");
    var right = await RestoreFrom(burner.GetDiscPath(Workspace.RecorderId, 2));
    ws.Assert(right.Errors.Count == 0 && SameBytes(restored, mine), $"its own restores a ({string.Join("; ", right.Errors)})");

    // Test Disc refuses the other set's disc, rather than failing every file on
    // it and offering a re-burn.
    var disc = (await ws.Catalog.GetDiscsForBackupSetAsync(ws.BackupSetId)).Single();
    Exception? refused = null;
    try { await new RestoreService(ws.Catalog).VerifyDiscAsync(disc.Id, burner.GetDiscPath(Workspace.RecorderId, 1)); }
    catch (Exception ex) { refused = ex; }
    ws.Assert(refused is WrongDiscException, $"Test Disc refuses it (got {refused?.GetType().Name}: {refused?.Message})");
    var own = await new RestoreService(ws.Catalog).VerifyDiscAsync(disc.Id, burner.GetDiscPath(Workspace.RecorderId, 2));
    ws.Assert(own.Success, "and passes its own");
});

await runner.Run("an-extra-disc-past-the-plan-keeps-room-for-the-runs-catalog", async ws =>
{
    // 3,000 small files and three that grow after the plan to 4.8 MB, on 10 MB
    // discs with the catalog: two grown files go past the plan. The disc they go
    // on may be the last, so it keeps room for the catalog of the run's records,
    // which a new set's history (none) does not count.
    var specs = Enumerable.Range(0, 3000).Select(i => ($"x/s{i:D4}.txt", 64)).ToList();
    specs.AddRange([("x/g1.bin", 1000), ("x/g2.bin", 1000), ("x/g3.bin", 1000)]);
    var srcs = ws.MakeTree([.. specs]);
    var grown = srcs.TakeLast(3).ToList();
    var (burner, result) = await ws.Backup(srcs, capacityBytes: 10_000_000, includeCatalog: true,
        betweenPlanAndExecute: () =>
        {
            for (int i = 0; i < grown.Count; i++)
                File.WriteAllBytes(grown[i], TestRunner.Gen(7100 + i, 4_800_000));
            return Task.CompletedTask;
        });
    var catalogOut = result.FailedFiles.Where(f => f.Path.StartsWith("LithicBackup-Catalog-", StringComparison.Ordinal)).ToList();
    ws.Assert(result.Success && catalogOut.Count == 0,
        $"the catalog is burned ({result.DiscsWritten} discs; {string.Join("; ", result.FailedFiles.Select(f => f.Path + ": " + f.Error))})");
    long over = ws.MaxDiscOverflowBytes(burner, 10_000_000);
    ws.Assert(over <= 0, $"no disc holds more than 10 MB ({over:N0} bytes over)");

    // Once a disc has turned out to hold less than it claimed, the room comes
    // out of what such a disc really holds.
    var extra = typeof(BackupOrchestrator).GetMethod("ExtraDisc",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    long Extra(long fresh, long? cap, long every, long last)
    {
        var (capacity, reserve) = ((long, long))extra.Invoke(null, [fresh, cap, (every, last)])!;
        ws.Assert(capacity + reserve == Math.Min(fresh, cap ?? long.MaxValue), "what it holds and keeps add up to the disc");
        return capacity;
    }
    ws.Assert(Extra(10_000_000, 7_000_000, 0, 3_300_000) == 3_700_000,
        $"a disc 7 MB really holds keeps 3.3 MB of it (holds {Extra(10_000_000, 7_000_000, 0, 3_300_000):N0} for files)");
    ws.Assert(Extra(10_000_000, null, 0, 3_300_000) == 6_700_000, "a fresh disc keeps it of its own capacity");
    // Room for more than half of what the disc really holds is not kept there:
    // a disc of 3 MB keeps no 3.3 MB for the catalog (it would hold 1 byte).
    ws.Assert(Extra(10_000_000, 3_000_000, 0, 3_300_000) == 3_000_000,
        $"a disc 3 MB really holds keeps no room it cannot (holds {Extra(10_000_000, 3_000_000, 0, 3_300_000):N0})");
    ws.Assert(Extra(10_000_000, 3_000_000, 1_000_000, 3_300_000) == 2_000_000,
        "and keeps what fits of the rest (1 MB for every disc)");
});

await runner.Run("the-catalogs-room-covers-records-of-long-paths", async ws =>
{
    // Sets of files deep in folders named in more than ASCII, each backed up
    // with the catalog: the room kept for the catalog holds the one burned, and
    // not twice over. The deepest's paths pass what an index keeps of a key on
    // its page.
    var burner = ws.NewBurner();
    var orchestrator = ws.BuildOrchestrator(burner);
    var estimate = typeof(BackupOrchestrator).GetMethod("CatalogBytesEstimate",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    int shelfDisc = 0;
    foreach (var (tag, folders, count) in new[] { ("lp", 5, 2000), ("lq", 30, 300) })
    {
        string deep = string.Join("/", Enumerable.Range(0, folders).Select(i => $"Ünïcødé-földer-{i}-ßßßßßßßß"));
        var srcs = ws.MakeTree([.. Enumerable.Range(0, count).Select(i => ($"{tag}/{deep}/fïle-{i:D4}.txt", 64))]);
        var files = srcs.Select(p => new ScannedFile { FullPath = p, SizeBytes = 64, LastWriteUtc = DateTime.UtcNow }).ToList();
        long kept = (long)estimate.Invoke(orchestrator, [null, files])!;
        burner.InsertBlankDisc(Workspace.RecorderId);
        var (_, result) = await ws.Backup(srcs, burner: burner, capacityBytes: 100_000_000, includeCatalog: true);
        shelfDisc += result.DiscsWritten;
        string? catalog = Workspace.CatalogOn(burner, shelfDisc, "Disc-001");
        long burned = catalog is null ? 0 : new FileInfo(catalog).Length;
        int pathBytes = System.Text.Encoding.UTF8.GetByteCount(srcs[0]);
        Console.WriteLine($"  [room] {count:N0} paths of {pathBytes:N0} bytes: kept {kept:N0} bytes for a {burned:N0}-byte catalog");
        ws.Assert(result.Success && burned > 0,
            $"{tag}: the catalog is burned ({string.Join("; ", result.FailedFiles.Select(f => f.Error))})");
        ws.Assert(burned <= kept && kept <= 2 * burned,
            $"{tag}: the room kept, {kept:N0} bytes, holds the {burned:N0}-byte catalog, and not twice over (paths of {pathBytes:N0} bytes)");
    }
});

static bool SameBytes(string path, byte[] bytes) =>
    File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);

runner.Record("the harness leaves no scratch folder behind", ScratchFolder.Delete(root), root);
return runner.Report();

// ======================================================================
// Test framework
// ======================================================================

/// <summary>How a lazy restore selection is expressed to
/// <see cref="RestoreService.MaterializeSelectionAsync"/>: as whole-directory
/// prefixes (a checked directory) or as individual file paths (checked leaves).
/// Testing both covers the prefix-range and exact-path branches of the materialiser.</summary>
enum LazySelectionMode { ByDirectoryPrefix, ByFilePath }

sealed class TestRunner
{
    private readonly string _root;
    private readonly List<(string Name, bool Passed, string Detail)> _results = new();

    public TestRunner(string root) => _root = root;

    public async Task Run(string name, Func<Workspace, Task> body)
    {
        // HARNESS_ONLY=<part of a name>[|<another>...] runs only the cases whose
        // names hold one of them.
        if (Environment.GetEnvironmentVariable("HARNESS_ONLY") is { Length: > 0 } only
            && !only.Split('|').Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase)))
            return;
        Console.WriteLine($"\n=== {name} ===");
        Workspace? ws = null;
        try
        {
            ws = new Workspace(Path.Combine(_root, name));
            await body(ws);
            _results.Add((name, true, ws.FirstFailure ?? ""));
            if (ws.FirstFailure is null)
                Console.WriteLine($"  PASS");
            else
            {
                _results[^1] = (name, false, ws.FirstFailure);
                Console.WriteLine($"  FAIL: {ws.FirstFailure}");
            }
        }
        catch (Exception ex)
        {
            _results.Add((name, false, $"unexpected exception: {ex.GetType().Name}: {ex.Message}"));
            Console.WriteLine($"  FAIL: unexpected exception: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ws?.Dispose();
        }
    }

    /// <summary>Count a check made outside any case, so that the summary includes it.</summary>
    /// <param name="detail">Shown beside a failure.</param>
    public void Record(string name, bool passed, string detail)
    {
        _results.Add((name, passed, detail));
        Console.WriteLine($"\n=== {name} ===\n  {(passed ? "PASS" : "FAIL: " + detail)}");
    }

    public int Report()
    {
        int passed = _results.Count(r => r.Passed);
        Console.WriteLine($"\n================ SUMMARY ================");
        foreach (var (name, ok, detail) in _results)
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(ok ? "" : $"  -- {detail}")}");
        Console.WriteLine($"----------------------------------------");
        Console.WriteLine($"  {passed}/{_results.Count} passed");
        return passed == _results.Count ? 0 : 1;
    }

    public static byte[] Gen(int seed, int len)
    {
        var r = new Random(seed);
        var b = new byte[len];
        r.NextBytes(b);
        return b;
    }
}

sealed class Workspace : IDisposable
{
    private readonly string _dir;
    private readonly string _sourceDir;
    private readonly string _shelfDir;
    private readonly string _restoreDir;
    private readonly string _catalogPath;
    private int _seed = 1;

    public SqliteCatalogRepository Catalog { get; }
    public int BackupSetId { get; set; }
    public string? FirstFailure { get; private set; }

    /// <summary>The case's own folder, for its scratch files (removed with it).</summary>
    public string Dir => _dir;

    /// <summary>Where <see cref="RestoreAndVerify"/> restores to, each drive's files below it.</summary>
    public string RestoreDir => _restoreDir;

    /// <summary>Where the catalog keeps each set's database (sets/set-{id}.db).</summary>
    public string SetsDir => Path.Combine(_dir, "sets");

    /// <summary>
    /// Run the restore script <paramref name="script"/> with <paramref name="args"/>:
    /// its exit code and all it printed, standard output then standard error.
    /// </summary>
    public static Task<(int Exit, string Said)> RunScriptAsync(string script, params string[] args) =>
        RunPythonAsync([script, .. args]);

    /// <summary>
    /// Run python with <paramref name="args"/>, <paramref name="input"/> on its
    /// standard input (then closed): its exit code and all it printed.
    /// </summary>
    public static async Task<(int Exit, string Said)> RunPythonAsync(string[] args, string? input = null)
    {
        var python = new System.Diagnostics.ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        python.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (string arg in args)
            python.ArgumentList.Add(arg);
        using var run = System.Diagnostics.Process.Start(python)!;
        if (input is not null)
            await run.StandardInput.WriteAsync(input);
        run.StandardInput.Close();
        var output = run.StandardOutput.ReadToEndAsync();
        var errors = run.StandardError.ReadToEndAsync();
        await run.WaitForExitAsync();
        return (run.ExitCode, await output + await errors);
    }

    public Workspace(string dir)
    {
        _dir = dir;
        _sourceDir = Path.Combine(dir, "source");
        _shelfDir = Path.Combine(dir, "shelf");
        _restoreDir = Path.Combine(dir, "restore");
        _catalogPath = Path.Combine(dir, "catalog.db");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_shelfDir);
        Directory.CreateDirectory(_restoreDir);
        Catalog = new SqliteCatalogRepository(_catalogPath);
    }

    public void Assert(bool condition, string message)
    {
        if (!condition && FirstFailure is null)
            FirstFailure = message;
    }

    /// <summary>The blank discs runs asked for (<see cref="BlankDiscs"/>), each as (label, disc of the run, discs in run, why).</summary>
    public List<(string Label, int Disc, int OfDiscs, string Reason)> BlankDiscRequests { get; } = [];

    /// <summary>What the user does to the burner before inserting each blank disc asked for (a bigger one, say).</summary>
    public Action<SimulatedDiscBurner>? OnBlankDisc { get; set; }

    /// <summary>
    /// What a user asked for a blank disc does: put one into
    /// <paramref name="burner"/>'s drive, or, with <paramref name="refuseAt"/>,
    /// cancel when asked for that many'th disc.
    /// </summary>
    public BlankDiscRequest BlankDiscs(SimulatedDiscBurner burner, int? refuseAt = null) => (label, disc, of, reason, _) =>
    {
        BlankDiscRequests.Add((label, disc, of, reason));
        if (refuseAt is int n && BlankDiscRequests.Count >= n)
            return Task.FromResult(false);
        OnBlankDisc?.Invoke(burner);
        burner.InsertBlankDisc(RecorderId);
        return Task.FromResult(true);
    };

    // -- source tree -------------------------------------------------

    public List<string> MakeTree(params (string RelPath, int Size)[] files)
    {
        var made = new List<string>();
        foreach (var (rel, size) in files)
            made.Add(MakeFile(rel, TestRunner.Gen(_seed++, size)));
        return made;
    }

    public List<string> MakeTreeBytes(params (string RelPath, byte[] Content)[] files)
    {
        var made = new List<string>();
        foreach (var (rel, content) in files)
            made.Add(MakeFile(rel, content));
        return made;
    }

    private string MakeFile(string rel, byte[] content)
    {
        string full = Path.GetFullPath(Path.Combine(_sourceDir, rel));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    // -- burner + pipeline wiring ------------------------------------

    public SimulatedDiscBurner NewBurner(Action<SimulatedDiscBurner>? configure = null)
    {
        var burner = new SimulatedDiscBurner
        {
            ShelfDirectory = _shelfDir,
            SpeedMultiplier = 10_000.0, // run fast; we don't care about timing here
            StoreFileContents = true,
        };
        configure?.Invoke(burner);
        return burner;
    }

    /// <summary>
    /// Plan + execute a backup. Returns the burner (needed for restore disc
    /// lookup) and the result. When <paramref name="expectThrow"/> is false the
    /// caller expects a non-throwing outcome (e.g. Success=false).
    /// </summary>
    public const string RecorderId = "SIM_RECORDER_0";

    /// <summary>The catalog burned on the shelf's disc <paramref name="shelfDisc"/> for the disc <paramref name="label"/>, or null.</summary>
    public static string? CatalogOn(SimulatedDiscBurner burner, int shelfDisc, string label)
    {
        string dir = burner.GetDiscPath(RecorderId, shelfDisc);
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, $"LithicBackup-Catalog-{label}-*.db").SingleOrDefault()
            : null;
    }

    public async Task<(SimulatedDiscBurner Burner, BackupResult Result)> Backup(
        List<string> sources,
        long? capacityBytes = 4_700_000_000L,
        bool useCapacityOverride = true,
        bool fileDedup = false,
        ZipMode zipMode = ZipMode.None,
        bool allowSplitting = false,
        FilesystemType filesystemType = FilesystemType.UDF,
        FailureCallback? onFailure = null,
        SimulatedDiscBurner? burner = null,
        Action<SimulatedDiscBurner>? configure = null,
        Func<Task>? betweenPlanAndExecute = null,
        DiscStagingMode stagingMode = DiscStagingMode.TemporaryCopy,
        int? existingSetId = null,
        bool includeCatalog = false,
        bool includeScript = false)
    {
        burner ??= NewBurner(configure);

        // Reuse an existing set (for incremental / multisession runs) or create a
        // fresh one. Reusing keeps the catalog history so the scanner diffs the new
        // source tree against what's already backed up and only stages new files.
        if (existingSetId is int reuse)
        {
            BackupSetId = reuse;
        }
        else
        {
            var set = await Catalog.CreateBackupSetAsync(new BackupSet
            {
                Name = "harness-set",
                SourceRoots = new List<string> { _sourceDir },
                CreatedUtc = DateTime.UtcNow,
            });
            BackupSetId = set.Id;
        }

        var orchestrator = BuildOrchestrator(burner);

        var job = JobFor(sources, capacityBytes, useCapacityOverride, fileDedup, zipMode, allowSplitting,
            filesystemType, stagingMode, includeCatalog, includeScript);

        var plan = await orchestrator.PlanAsync(job);
        Console.WriteLine($"  [plan] cap={job.CapacityOverrideBytes} allocs={plan.DiscAllocations.Count} " +
            $"totBytes={plan.TotalBytes} newFiles={plan.Diff.NewFiles.Count} " +
            $"allocSizes=[{string.Join(",", plan.DiscAllocations.Select(a => a.TotalBytes))}]");
        // Optional hook to mutate the source tree AFTER the plan is fixed but BEFORE
        // execution/staging — used to test files that grow between plan and burn.
        if (betweenPlanAndExecute is not null)
            await betweenPlanAndExecute();
        var result = await orchestrator.ExecuteAsync(plan, progress: null, onFailure: onFailure,
            requestBlankDisc: BlankDiscs(burner), ct: CancellationToken.None);
        return (burner, result);
    }

    /// <summary>
    /// Back up <paramref name="files"/> a run each, into one set, each run on a
    /// blank disc of its own: the set has as many open discs as files, mostly
    /// empty, which a consolidation can put on fewer.
    /// </summary>
    public async Task BackupEachAsync(SimulatedDiscBurner burner, IReadOnlyList<string> files)
    {
        for (int i = 0; i < files.Count; i++)
        {
            burner.InsertBlankDisc(RecorderId);
            await Backup(files.Take(i + 1).ToList(), burner: burner, existingSetId: i == 0 ? null : BackupSetId);
        }
    }

    /// <summary>The job <see cref="Backup"/> runs, for these sources and settings (a consolidation plans with it too).</summary>
    public BackupJob JobFor(
        List<string> sources,
        long? capacityBytes = 4_700_000_000L,
        bool useCapacityOverride = true,
        bool fileDedup = false,
        ZipMode zipMode = ZipMode.None,
        bool allowSplitting = false,
        FilesystemType filesystemType = FilesystemType.UDF,
        DiscStagingMode stagingMode = DiscStagingMode.TemporaryCopy,
        bool includeCatalog = false,
        bool includeScript = false) =>
        new BackupJob
        {
            BackupSetId = BackupSetId,
            Sources = sources.Select(s => new SourceSelection
            {
                Path = s,
                IsDirectory = false,
                IsSelected = true,
            }).ToList(),
            IncludeCatalogOnDisc = includeCatalog,
            IncludeRestoreScriptOnDisc = includeScript,
            EnableFileDeduplication = fileDedup,
            EnableDeduplication = false,
            ZipMode = zipMode,
            AllowFileSplitting = allowSplitting,
            FilesystemType = filesystemType,
            VerifyAfterBurn = true,
            CapacityOverrideBytes = useCapacityOverride ? capacityBytes : null,
            StagingMode = stagingMode,
        };

    /// <summary>
    /// A restore's way of asking for a disc, answered off <paramref name="burner"/>'s
    /// shelf as the app's prompt answers (DiscPrompting.Find): the folder that
    /// holds what the restore reads off the disc asked for (DiscIdentity.Holds:
    /// each session is a folder of its own there); or none.
    /// </summary>
    public static DiscInsertRequest Shelf(SimulatedDiscBurner burner) => (needed, _) => Task.FromResult(
        burner.GetAllDiscPaths().FirstOrDefault(root =>
            DiscIdentity.Holds(needed.PhysicalDiscId, needed.Label, needed.Samples, root, volumeLabel: null) is null));

    public BackupOrchestrator BuildOrchestrator(IDiscBurner burner)
    {
        var scanner = new FileScanner(Catalog);
        var packer = new BinPacker();
        var zipHandler = new ZipHandler();
        var sessionStrategy = new DiscSessionStrategy(burner);
        return new BackupOrchestrator(Catalog, burner, scanner, packer, zipHandler,
            sessionStrategy, fileSystemMonitor: null);
    }

    /// <summary>Plan a set of sources without executing, returning the orchestrator
    /// (for SummarizeCompatibility) and the computed plan.</summary>
    public async Task<(BackupOrchestrator Orchestrator, BackupPlan Plan)> PlanFor(
        List<string> sources,
        FilesystemType filesystemType,
        ZipMode zipMode = ZipMode.IncompatibleOnly)
    {
        var burner = NewBurner(null);
        var set = await Catalog.CreateBackupSetAsync(new BackupSet
        {
            Name = "harness-set",
            SourceRoots = new List<string> { _sourceDir },
            CreatedUtc = DateTime.UtcNow,
        });
        BackupSetId = set.Id;

        var orchestrator = BuildOrchestrator(burner);
        var job = new BackupJob
        {
            BackupSetId = BackupSetId,
            Sources = sources.Select(s => new SourceSelection
            {
                Path = s,
                IsDirectory = false,
                IsSelected = true,
            }).ToList(),
            IncludeCatalogOnDisc = false,
            ZipMode = zipMode,
            FilesystemType = filesystemType,
            CapacityOverrideBytes = 4_700_000_000L,
        };
        var plan = await orchestrator.PlanAsync(job);
        return (orchestrator, plan);
    }

    // -- restore + verify --------------------------------------------

    /// <summary>Every file record across all discs in the current backup set.</summary>
    public async Task<List<FileRecord>> AllFileRecords()
    {
        var discs = await Catalog.GetDiscsForBackupSetAsync(BackupSetId);
        var all = new List<FileRecord>();
        foreach (var d in discs)
            all.AddRange(await Catalog.GetFilesOnDiscAsync(d.Id));
        return all;
    }

    /// <summary>
    /// Each of the set's disc labels, to the shelf folder that is it. The shelf
    /// holds a folder per session burned, of every set, in order, set aside or
    /// recorded (only a disc's first session carries its identity file). Each
    /// record, in order, takes the first folder not yet taken that holds one of
    /// its files and whose identity names its disc, or names none (a later
    /// session); one whose identity names it first. A record with no file to
    /// look for takes the next folder whose identity does not name another disc.
    /// </summary>
    public async Task<Dictionary<string, string>> BuildLabelToRootAsync(SimulatedDiscBurner burner)
    {
        var discs = (await Catalog.GetDiscsForBackupSetAsync(BackupSetId))
            .OrderBy(d => d.Id).ToList();
        var shelf = new List<(string Root, string? Id)>();
        for (int n = 1; Directory.Exists(burner.GetDiscPath(RecorderId, n)); n++)
        {
            string root = burner.GetDiscPath(RecorderId, n);
            string? file = new[] { "LithicBackup-Disc.id", "LBDISC.ID" }
                .Select(name => Path.Combine(root, name)).FirstOrDefault(File.Exists);
            string? id = file is null ? null : File.ReadAllLines(file)
                .FirstOrDefault(l => l.StartsWith("disc ", StringComparison.Ordinal))?[5..].Trim();
            shelf.Add((root, id));
        }
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < discs.Count; i++)
        {
            var disc = discs[i];
            string? probe = (await Catalog.GetFilesOnDiscAsync(disc.Id))
                .Where(f => !f.IsFileRef && !f.IsSplit).Select(f => f.DiscPath).FirstOrDefault();
            bool Names(string? id) => id is not null && string.Equals(id, disc.PhysicalDiscId, StringComparison.OrdinalIgnoreCase);
            var fits = shelf.Where(s => !taken.Contains(s.Root) && (s.Id is null || Names(s.Id))
                && (probe is null || File.Exists(Path.Combine(s.Root, probe))));
            string root = fits.OrderBy(s => Names(s.Id) ? 0 : 1).Select(s => s.Root).FirstOrDefault()
                ?? burner.GetDiscPath(RecorderId, i + 1);
            taken.Add(root);
            map[disc.Label] = root;
        }
        return map;
    }

    /// <summary>
    /// Largest amount by which any burned disc's actual on-shelf bytes exceed the
    /// given capacity (0 if every disc is within capacity). Used to surface the
    /// oversized-file-splitting overflow limitation.
    /// </summary>
    public long MaxDiscOverflowBytes(SimulatedDiscBurner burner, long capacity)
    {
        long worst = 0;
        foreach (var discPath in burner.GetAllDiscPaths())
        {
            long bytes = Directory.EnumerateFiles(discPath, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith("_manifest.json", StringComparison.OrdinalIgnoreCase))
                .Sum(f => new FileInfo(f).Length);
            worst = Math.Max(worst, bytes - capacity);
        }
        return worst;
    }

    /// <summary>
    /// Restore the whole set and compare each source file to its restored copy by
    /// SHA-256. <paramref name="expectedContentByRel"/> optionally overrides the
    /// bytes a given source path (relative-to-drive) should restore to — used when
    /// the live source has changed (e.g. grown) since backup and we want to compare
    /// against the version actually captured on disc rather than the current file.
    /// </summary>
    public async Task<(int Restored, int Mismatches)> RestoreAndVerify(
        SimulatedDiscBurner burner, List<string> sources,
        IReadOnlyDictionary<string, byte[]>? expectedContentByPath = null)
    {
        var restore = new RestoreService(Catalog);

        var restorable = await restore.GetRestorableFilesAsync(BackupSetId);

        // Route every drive letter seen in the set to our restore output dir.
        var driveDests = restorable
            .Select(rf => DriveKey(rf.Record.SourcePath))
            .Distinct()
            .ToDictionary(k => k, _ => _restoreDir, StringComparer.OrdinalIgnoreCase);

        var result = await restore.RestoreAsync(restorable, driveDests, requestDisc: Shelf(burner));

        int mismatches = 0;
        foreach (var src in sources)
        {
            string restored = Path.Combine(_restoreDir, RelToDriveRoot(src));
            if (!File.Exists(restored)) { mismatches++; continue; }

            bool ok = expectedContentByPath is not null
                      && expectedContentByPath.TryGetValue(src, out var expected)
                ? HashEqualsBytes(restored, expected)
                : HashEquals(src, restored);
            if (!ok) mismatches++;
        }
        return (result.FilesRestored, mismatches);
    }

    /// <summary>
    /// Restore + verify driving the NEW lazy catalog path the GUI now uses. Walks the
    /// restore tree one directory at a time with the loose-index skip-scan
    /// (<see cref="SqliteCatalogRepository.GetRestoreChildrenAsync"/>) exactly as the
    /// GUI does on expand, expresses a "select everything" choice as either directory
    /// prefixes or individual file paths, then materialises it with
    /// <see cref="RestoreService.MaterializeSelectionAsync"/> — instead of the eager
    /// whole-catalog <c>GetRestorableFilesAsync</c>. Returns the restored count, the
    /// mismatch count, and how many leaf files the skip-scan enumerated (so a caller
    /// can assert it saw exactly the set's distinct active source paths).
    /// </summary>
    public async Task<(int Restored, int Mismatches, int Enumerated)> RestoreAndVerifyLazy(
        SimulatedDiscBurner burner, List<string> sources, LazySelectionMode mode,
        IReadOnlyDictionary<string, byte[]>? expectedContentByPath = null)
    {
        var restore = new RestoreService(Catalog);

        // Walk the whole tree lazily, one directory at a time — this exercises the
        // skip-scan enumerator at every level rather than an eager whole-catalog read.
        var rootPrefixes = new List<string>();
        var leafPaths = new List<string>();
        foreach (var child in await Catalog.GetRestoreChildrenAsync(BackupSetId, ""))
        {
            if (child.IsDirectory) { rootPrefixes.Add(child.FullPath); await WalkLazyLeaves(child, leafPaths); }
            else leafPaths.Add(child.FullPath);
        }

        int enumerated = leafPaths.Count;

        // Express the selection two different ways to cover both branches of
        // MaterializeSelectionAsync (prefix-range query vs. exact-path lookup).
        IReadOnlyCollection<string> dirPrefixes, filePaths;
        if (mode == LazySelectionMode.ByDirectoryPrefix)
        {
            // "Select all" on each root drive/share = one prefix per root. Any leaf
            // sitting directly at a root (not under one of those prefixes) is listed
            // explicitly, mirroring how the tree collects a root-level file.
            dirPrefixes = rootPrefixes;
            filePaths = leafPaths.Where(p => rootPrefixes.All(
                pr => !p.StartsWith(pr.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
        }
        else
        {
            dirPrefixes = System.Array.Empty<string>();
            filePaths = leafPaths;
        }

        var restorable = await restore.MaterializeSelectionAsync(BackupSetId, dirPrefixes, filePaths);

        var driveDests = restorable
            .Select(rf => DriveKey(rf.Record.SourcePath))
            .Distinct()
            .ToDictionary(k => k, _ => _restoreDir, StringComparer.OrdinalIgnoreCase);

        var result = await restore.RestoreAsync(restorable, driveDests, requestDisc: Shelf(burner));

        int mismatches = 0;
        foreach (var src in sources)
        {
            string restored = Path.Combine(_restoreDir, RelToDriveRoot(src));
            if (!File.Exists(restored)) { mismatches++; continue; }

            bool ok = expectedContentByPath is not null
                      && expectedContentByPath.TryGetValue(src, out var expected)
                ? HashEqualsBytes(restored, expected)
                : HashEquals(src, restored);
            if (!ok) mismatches++;
        }
        return (result.FilesRestored, mismatches, enumerated);
    }

    /// <summary>Recursively collect leaf (file) paths under a tree node using the same
    /// skip-scan enumerator the GUI drives on expand.</summary>
    private async Task WalkLazyLeaves(RestoreTreeChild node, List<string> leaves)
    {
        foreach (var child in await Catalog.GetRestoreChildrenAsync(BackupSetId, node.FullPath))
        {
            if (child.IsDirectory) await WalkLazyLeaves(child, leaves);
            else leaves.Add(child.FullPath);
        }
    }

    private static bool HashEqualsBytes(string filePath, byte[] expected)
    {
        using var sha = SHA256.Create();
        byte[] hf;
        using (var s = File.OpenRead(filePath)) hf = sha.ComputeHash(s);
        return hf.SequenceEqual(sha.ComputeHash(expected));
    }

    private static string DriveKey(string path) =>
        path.Length >= 2 && path[1] == ':' ? char.ToUpperInvariant(path[0]).ToString() : "_";

    private static string RelToDriveRoot(string path)
    {
        string r = Path.GetPathRoot(path) ?? "";
        return path[r.Length..];
    }

    private static bool HashEquals(string a, string b)
    {
        using var sha = SHA256.Create();
        byte[] ha, hb;
        using (var sa = File.OpenRead(a)) ha = sha.ComputeHash(sa);
        using (var sb = File.OpenRead(b)) hb = sha.ComputeHash(sb);
        return ha.SequenceEqual(hb);
    }

    // -- exception expectations --------------------------------------

    public async Task<Exception?> ExpectThrow(Func<Task<object>> action)
    {
        try { await action(); return null; }
        catch (Exception ex) { return ex; }
    }

    public async Task<Exception?> ExpectThrow(
        Func<Task<(SimulatedDiscBurner, BackupResult)>> action)
    {
        try { await action(); return null; }
        catch (Exception ex) { return ex; }
    }

    public void Dispose() => Catalog.Dispose();
}

/// <summary>A catalog that counts the calls made of it, each by its method's name, and passes them on.</summary>
class CountingCatalog : System.Reflection.DispatchProxy
{
    private ICatalogRepository _inner = null!;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _calls = new();

    /// <summary>A catalog passing every call on to <paramref name="inner"/>, and its count of them.</summary>
    public static (ICatalogRepository Catalog, CountingCatalog Calls) Over(ICatalogRepository inner)
    {
        var catalog = Create<ICatalogRepository, CountingCatalog>();
        var calls = (CountingCatalog)(object)catalog;
        calls._inner = inner;
        return (catalog, calls);
    }

    /// <summary>How many calls of the method <paramref name="name"/> were made.</summary>
    public int Count(string name) => _calls.GetValueOrDefault(name);

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        _calls.AddOrUpdate(method!.Name, 1, (_, n) => n + 1);
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}

/// <summary>Progress reported as it is, on the reporting thread (Progress posts it later).</summary>
sealed class Recorded<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>The call the IMAPI burner opens each burned file's stream with.</summary>
static class LongPathProbe
{
    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true, PreserveSig = false)]
    public static extern System.Runtime.InteropServices.ComTypes.IStream SHCreateStreamOnFileEx(
        string pszFile, uint grfMode, uint dwAttributes,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool fCreate,
        System.Runtime.InteropServices.ComTypes.IStream? pstmTemplate);
}
