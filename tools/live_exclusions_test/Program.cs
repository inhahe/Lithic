// A backup leaves out what its set does as saved, while it runs (LiveExclusions):
// what the exclusion rules match, and what is no longer ticked.
//
// A run can go on for hours, and what the user excludes meanwhile is often what
// it is seen to be copying.
//
//   1. ExclusionRules.MayLetInWhatWasKeptOutBy, which decides whether an edit
//      calls for a full scan: named cases, then random edits checked against what
//      the filters really do. It may say yes for nothing, never no wrongly.
//   2. A rule saved while the plan's scan runs keeps out what the scan had found
//      already and what it had not.
//   3. A rule saved while files are copied leaves out those not reached yet.
//   4. A rule saved while a file is being copied stops that copy: no temp file is
//      left, and the version backed up before can still be read back.
//   5. One saved while a file is being read to look for duplicates, the same.
//   6. One saved while a file is read for block deduplication, the same.
//   7. A rule saved between the plan and the run counts.
//   8. A targeted run's candidates are filtered by the saved rules.
//   9. A job whose rules are its own (a size check of unsaved edits) ignores the
//      saved ones.
//  10. A cancel is still a cancel.
//  11. A deduplication block is stored whole or not at all, and one left
//      part-written is not taken for the block.
//  12. The selection's tests: SourceSelection.IsPathIncluded and
//      LeavesOutDirectory against a plain reading of random trees, SameChoices.
//  13. A folder unticked while the scan runs, while files are copied and in the
//      middle of one, is left out like an excluded one; ticked again, it is not.
//      Everything unticked leaves out everything.
//  14. A folder newly ticked is not the running backup's, and a job of its own
//      keeps its selection.
//  15. How many versions are kept goes by the settings as saved when the backup
//      prunes. It stops pruning when they change, not when something else is
//      saved, and prunes nothing when they cannot be read. A pass that stops
//      part-way leaves every duplicate's reference the copy it resolves to.

using System.Reflection;
using System.Runtime.ExceptionServices;
using LithicBackup.Core;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;
using LithicBackup.Harness;
using LithicBackup.Infrastructure.Data;
using LithicBackup.Infrastructure.Deduplication;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "  ✓ " : "  ✗ FAIL: ") + msg);
    if (!cond) failures++;
}

// Longer than a run takes to see a save (it looks every second).
TimeSpan seen = TimeSpan.FromSeconds(2.5);

string root = ScratchFolder.Create("lithic_exclusions_");
try
{
    RulesCases();
    RulesAgainstTheFilters();
    await PlanCaseAsync();
    await CopyCaseAsync();
    await MidCopyCaseAsync();
    await MidHashCaseAsync(blocks: false);
    await MidHashCaseAsync(blocks: true);
    await BetweenCaseAsync();
    await TargetedCaseAsync();
    await OwnRulesCaseAsync();
    await CancelCaseAsync();
    await BlockStoreCaseAsync();
    SelectionTests();
    await UntickedCaseAsync();
    await TickedCaseAsync();
    await RetentionCaseAsync();
}
finally
{
    Check(ScratchFolder.Delete(root), $"the harness leaves no scratch folder behind ({root})");
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

// ---------------------------------------------------------------------------
// 1. Whether an edit of the rules may let files in
// ---------------------------------------------------------------------------

static VersionTierSet Default() => new() { Name = "Default", Tiers = [new VersionRetentionTier { MaxVersions = 3 }] };
static VersionTierSet None(params string[] patterns) => new() { Name = "None", FilePatterns = [.. patterns] };
static VersionTierSet Keeps(string name, params string[] patterns)
    => new() { Name = name, Tiers = [new VersionRetentionTier { MaxVersions = 5 }], FilePatterns = [.. patterns] };

void RulesCases()
{
    Console.WriteLine("=== 1. whether an edit may let in what was kept out ===");
    void Case(string what, bool expected, ExclusionRules older, ExclusionRules newer)
        => Check(newer.MayLetInWhatWasKeptOutBy(older) == expected, $"{what}: {(expected ? "yes" : "no")}");

    static ExclusionRules R(string[] patterns, params VersionTierSet[] tierSets) => ExclusionRules.Of(patterns, tierSets);
    var exempted = None("*.tmp");
    exempted.FileExemptPatterns.Add("keep*.tmp");

    Case("a pattern added", false, R(["*.log"]), R(["*.log", "*.tmp"]));
    Case("a pattern removed", true, R(["*.log", "*.tmp"]), R(["*.log"]));
    Case("a pattern edited", true, R(["*.log"]), R(["*.logs"]));
    Case("the same patterns in another order and case", false, R(["*.log", "*.tmp"]), R(["*.TMP", "*.log"]));
    Case("a pattern added to the excluding tier set", false,
        R([], Default(), None("*.tmp")), R([], Default(), None("*.tmp", "*.bak")));
    Case("a pattern removed from it", true,
        R([], Default(), None("*.tmp", "*.bak")), R([], Default(), None("*.tmp")));
    Case("an exemption added to it", true, R([], Default(), None("*.tmp")), R([], Default(), exempted));
    Case("an exemption removed from it", false, R([], Default(), exempted), R([], Default(), None("*.tmp")));
    Case("tiers given to it, so that it versions its files", true,
        R([], Default(), None("*.tmp")), R([], Default(), Keeps("None", "*.tmp")));
    Case("the set removed", true, R([], Default(), None("*.tmp")), R([], Default()));
    Case("a versioning set before it claiming more", true,
        R([], Keeps("Docs", "*.doc"), None("*.tmp")), R([], Keeps("Docs", "*.doc", "*.tmp"), None("*.tmp")));
    Case("a versioning set added after it", false,
        R([], Default(), None("*.tmp")), R([], Default(), None("*.tmp"), Keeps("Docs", "*.tmp")));
    Case("only how many versions are kept", false,
        R([], Default(), None("*.tmp")),
        R([], new VersionTierSet { Name = "Default", Tiers = [new VersionRetentionTier { MaxVersions = 9 }] }, None("*.tmp")));
    Case("a first excluding tier set", false, R([], Default()), R([], Default(), None("*.tmp")));
}

void RulesAgainstTheFilters()
{
    var options = new JobOptions { ExcludedExtensions = ["*.once"] };
    var inUse = ExclusionRules.Of(options);
    options.ExcludedExtensions = [.. options.ExcludedExtensions];
    bool same = ReferenceEquals(inUse, ExclusionRules.Of(options)) && inUse.AreFrom(options);
    options.ExcludedExtensions.Add("*.twice");
    Check(same && !inUse.AreFrom(options) && !inUse.Excludes("a.twice") && ExclusionRules.Of(options).Excludes("a.twice"),
        "the same rules are built once, and an edit in place makes others");

    var rng = new Random(20261226);
    string[] patterns = ["*.tmp", "*.log", "a*", @"*\build\*", @"*\build\keep\*", "*.t*", @"C:\src\x\*"];
    var probes =
        (from dir in new[] { @"C:\src", @"C:\src\build", @"C:\src\build\keep", @"C:\src\x" }
         from name in new[] { "a.tmp", "b.tmp", "a.log", "b.log", "c.txt", "d.doc" }
         select dir + "\\" + name).ToList();
    List<string> Some(int atMost) => [.. patterns.OrderBy(_ => rng.Next()).Take(rng.Next(atMost + 1))];
    VersionTierSet RandomTierSet(int i)
    {
        var ts = rng.Next(4) == 0 ? Default() : rng.Next(2) == 0 ? None() : Keeps("Keeps");
        if (!ts.IsDefault)
        {
            ts.Name += i;
            ts.FilePatterns = Some(2);
            ts.FileExemptPatterns = Some(1);
        }
        return ts;
    }
    ExclusionRules RandomRules(out List<string> excluded, out List<VersionTierSet> tierSets)
    {
        excluded = Some(2);
        tierSets = [.. Enumerable.Range(0, rng.Next(4)).Select(RandomTierSet)];
        return ExclusionRules.Of(excluded, tierSets);
    }

    int wrongNo = 0, letIn = 0, saidNo = 0;
    const int trials = 20_000;
    for (int t = 0; t < trials; t++)
    {
        var older = RandomRules(out var excluded, out var tierSets);
        ExclusionRules newer;
        if (rng.Next(3) == 0)
            newer = RandomRules(out _, out _);
        else
        {
            // One small edit, as a user makes: these are where a "no" is likely.
            excluded = [.. excluded];
            if (tierSets.Count > 0 && rng.Next(2) == 0)
            {
                int i = rng.Next(tierSets.Count);
                var was = tierSets[i];
                var edited = new VersionTierSet
                {
                    Name = was.Name, Tiers = was.Tiers,
                    FilePatterns = [.. was.FilePatterns], FileExemptPatterns = [.. was.FileExemptPatterns],
                };
                var list = rng.Next(2) == 0 ? edited.FilePatterns : edited.FileExemptPatterns;
                if (list.Count > 0 && rng.Next(2) == 0) list.RemoveAt(0);
                else list.Add(patterns[rng.Next(patterns.Length)]);
                tierSets = [.. tierSets];
                tierSets[i] = edited;
            }
            else if (excluded.Count > 0 && rng.Next(2) == 0) excluded.RemoveAt(0);
            else excluded.Add(patterns[rng.Next(patterns.Length)]);
            newer = ExclusionRules.Of(excluded, tierSets);
        }
        bool really = probes.Any(p => older.Excludes(p) && !newer.Excludes(p));
        bool said = newer.MayLetInWhatWasKeptOutBy(older);
        if (really) letIn++;
        if (!said) saidNo++;
        if (really && !said) wrongNo++;
    }
    Check(wrongNo == 0 && letIn > trials / 10 && saidNo > trials / 10,
        $"over {trials:N0} random edits, never a no when a file is let in ({wrongNo} wrong; {letIn:N0} let one in, {saidNo:N0} were a no)");
}

// ---------------------------------------------------------------------------
// Backups
// ---------------------------------------------------------------------------

async Task PlanCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 2. a rule saved while the scan runs ===");
    using var rig = await RigAsync("plan");
    rig.File(@"a\skip1.tmp");
    rig.File(@"a\one.txt");
    rig.File(@"b\skip2.tmp");
    rig.File(@"b\two.txt");
    rig.File(@"junk\deep\three.txt");

    // Saved, and seen, once the scan has been through a\ and before it enters b\.
    int sawJunk = 0;
    bool saved = false;
    var during = new Inline<ScanProgress>(p =>
    {
        if (p.CurrentDirectory.Contains("junk", StringComparison.OrdinalIgnoreCase)) sawJunk++;
        if (saved || !p.CurrentDirectory.EndsWith(@"\b", StringComparison.OrdinalIgnoreCase)) return;
        saved = true;
        rig.SaveRules("*.tmp", @"*\junk\*").GetAwaiter().GetResult();
        Thread.Sleep(seen);
    });
    var (diff, _, files) = await rig.Service.PlanAsync(await rig.JobAsync(), CancellationToken.None, during);
    var names = diff.NewFiles.Select(f => Path.GetFileName(f.FullPath)).Order().ToList();
    Check(saved && names.SequenceEqual(["one.txt", "two.txt"]) && files == 2,
        $"the plan holds only what the rules leave in ({string.Join(", ", names)})");
    Check(sawJunk == 0, "and a folder excluded before the scan reached it is not entered");
}

async Task CopyCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 3. a rule saved while files are copied ===");
    using var rig = await RigAsync("copy");
    for (int i = 0; i < 6; i++) rig.File($@"a\f{i}.tmp");
    rig.File(@"z\last.txt");

    var gate = new ManualResetEventSlim(true);
    int at = 0;
    var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
    {
        if (string.IsNullOrEmpty(p.StatusMessage) && p.CurrentFile.EndsWith(".tmp") && ++at == 3)
        {
            rig.SaveRules("*.tmp").GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }
    }), gate);

    // The third is named, then excluded before it is read.
    Check(result.Success && rig.Stored(".tmp").Count == 2, $"files not reached yet are left out ({rig.Stored(".tmp").Count} of 6 copied)");
    Check(rig.Stored("last.txt").Count == 1, "the rest of the run goes on");
    Check(result.FilesExcludedSincePlanned == 4, $"the result says how many ({result.FilesExcludedSincePlanned})");
    var records = await rig.Repo.GetAllFilesForBackupSetAsync(rig.SetId);
    Check(records.Count == 3, $"and the catalog records only what was copied ({records.Count} records)");
}

async Task MidCopyCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 4. a rule saved while a file is being copied ===");
    using var rig = await RigAsync("midcopy");
    string big = rig.File(@"a\big.bin", 40 << 20, seed: 1);
    rig.File(@"z\last.txt");
    var first = await rig.RunAsync();
    Check(first.Success && rig.Stored("big.bin").Count == 1, "a first version is backed up");
    byte[] v1 = File.ReadAllBytes(big);

    rig.File(@"a\big.bin", 60 << 20, seed: 2);
    rig.File(@"z\later.txt");
    long copiedAtSave = 0, copiedMost = 0;
    var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
    {
        if (!p.CurrentFile.EndsWith("big.bin") || p.CurrentFileActivity is not null || p.CurrentFileBytesWritten == 0) return;
        copiedMost = Math.Max(copiedMost, p.CurrentFileBytesWritten);
        if (copiedAtSave > 0 || p.CurrentFileBytesWritten < 10 << 20) return;
        copiedAtSave = p.CurrentFileBytesWritten;
        rig.SaveRules("*.bin").GetAwaiter().GetResult();
        Thread.Sleep(seen);
    }));

    Check(copiedAtSave > 0 && copiedMost == copiedAtSave,
        $"the copy stops where it was ({copiedAtSave:N0} bytes at the save, {copiedMost:N0} in all, of {60 << 20:N0})");
    Check(result.Success && result.FilesExcludedSincePlanned == 1 && result.FailedFiles.Count == 0, "it is no failure");
    Check(rig.Stored("later.txt").Count == 1, "the rest of the run goes on");
    Check(rig.Stored(".lbtmp").Count == 0, "no part of the copy is left on the destination");
    var live = (await rig.Repo.GetFileRecordsByPathAsync(rig.SetId, big)).Where(r => !r.IsDeleted).ToList();
    string? stored = live.Count == 1 ? Path.Combine(rig.Destination, live[0].DiscPath) : null;
    Check(stored is not null && File.Exists(stored) && File.ReadAllBytes(stored).AsSpan().SequenceEqual(v1),
        "the version backed up before is recorded where it is, whole");
}

async Task MidHashCaseAsync(bool blocks)
{
    Console.WriteLine();
    Console.WriteLine(blocks
        ? "=== 6. a rule saved while a file is read for block deduplication ==="
        : "=== 5. a rule saved while a file is read to look for duplicates ===");
    using var rig = await RigAsync(blocks ? "midblocks" : "midhash");
    void Configure(BackupJob j) { j.EnableFileDeduplication = !blocks; j.EnableDeduplication = blocks; }
    rig.File(@"a\big1.bin", 40 << 20, seed: 1);
    rig.File(@"a\big2.bin", 40 << 20, seed: 2);
    if (!blocks)
    {
        // A changed file is read whole first, to see whether its content is new.
        await rig.RunAsync(job: Configure);
        rig.File(@"a\big1.bin", 40 << 20, seed: 3);
        rig.File(@"a\big2.bin", 40 << 20, seed: 4);
    }
    var before = rig.Stored(".bin").ToDictionary(f => f, System.IO.File.GetLastWriteTimeUtc);
    rig.File(@"z\last.txt");

    string during = blocks ? "Analyzing files for deduplication" : "Checking for duplicates";
    long readAtSave = 0, readMost = 0;
    var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
    {
        if (!p.CurrentFile.EndsWith(".bin") || p.CurrentFileBytesWritten == 0
            || (p.CurrentFileActivity ?? p.StatusMessage) != during) return;
        readMost = Math.Max(readMost, p.CurrentFileBytesWritten);
        if (readAtSave > 0 || p.CurrentFileBytesWritten < 10 << 20) return;
        readAtSave = p.CurrentFileBytesWritten;
        rig.SaveRules("*.bin").GetAwaiter().GetResult();
        Thread.Sleep(seen);
    }), job: Configure);

    Check(readAtSave > 0 && readMost == readAtSave,
        $"the read stops where it was ({readAtSave:N0} bytes at the save, {readMost:N0} in all, of {40 << 20:N0})");
    var after = rig.Stored(".bin").ToDictionary(f => f, System.IO.File.GetLastWriteTimeUtc);
    Check(result.Success && result.FilesExcludedSincePlanned == 2 && before.Count == (blocks ? 0 : 2)
          && after.OrderBy(f => f.Key).SequenceEqual(before.OrderBy(f => f.Key)),
        $"neither file is backed up, and what was stored of them stays as it was "
        + $"({before.Count} stored before, {after.Count} after, {result.FilesExcludedSincePlanned} left out)");
    Check(rig.Stored("last.txt").Count == 1, "the rest of the run goes on");
}

async Task BetweenCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 7. a rule saved between the plan and the run ===");
    using var rig = await RigAsync("between");
    rig.File(@"a\one.tmp");
    rig.File(@"a\two.txt");
    var job = await rig.JobAsync();
    var (diff, _, files) = await rig.Service.PlanAsync(job, CancellationToken.None);
    await rig.SaveRules("*.tmp");
    var result = await rig.Service.ExecuteAsync(
        job, rig.Destination, null, null, CancellationToken.None, precomputedDiff: diff);
    Check(files == 2 && rig.Stored(".tmp").Count == 0 && rig.Stored("two.txt").Count == 1
          && result.FilesExcludedSincePlanned == 1,
        "the run leaves out the planned file it excludes, the first of the run too");
}

async Task TargetedCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 8. a targeted run ===");
    using var rig = await RigAsync("targeted");
    string skip = rig.File(@"a\one.tmp"), keep = rig.File(@"a\two.txt");
    var job = await rig.JobAsync();
    await rig.SaveRules("*.tmp");
    var result = await rig.Service.ExecuteTargetedAsync(job, rig.Destination, [skip, keep], null, CancellationToken.None);
    Check(result.Success && rig.Stored(".tmp").Count == 0 && rig.Stored("two.txt").Count == 1,
        "takes its candidates by the rules as saved, not as the job was made");
}

async Task OwnRulesCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 9. a job whose rules are its own ===");
    using var rig = await RigAsync("own");
    rig.File(@"a\one.tmp");
    rig.File(@"a\two.txt");
    await rig.SaveRules("*.txt");
    var job = await rig.JobAsync();
    job.FollowSavedExclusions = false;
    job.ExcludedExtensions = ["*.tmp"];
    var (diff, _, _) = await rig.Service.PlanAsync(job, CancellationToken.None);
    Check(diff.NewFiles.Select(f => Path.GetFileName(f.FullPath)).SequenceEqual(["two.txt"]),
        "keeps them, whatever is saved");
}

async Task CancelCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 10. a cancel while a file is being copied ===");
    using var rig = await RigAsync("cancel");
    rig.File(@"a\big.bin", 40 << 20, seed: 1);
    using var cts = new CancellationTokenSource();
    BackupCanceledException? cancelled = null;
    try
    {
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (p.CurrentFileBytesWritten > 10 << 20) cts.Cancel();
        }), ct: cts.Token);
    }
    catch (BackupCanceledException ex) { cancelled = ex; }
    Check(cancelled is { CopyFinished: false } && rig.Stored("big.bin").Count == 0, "ends the run as cancelled");
}

async Task BlockStoreCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 11. the block store ===");
    using var rig = await RigAsync("blocks");
    var store = typeof(DirectoryBackupService).GetMethod("StoreBlockAsync",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    string stopped = Path.Combine(rig.Destination, "stopped.blk");
    bool threw = false;
    try { await (Task)store.Invoke(null, [stopped, new ReadOnlyMemory<byte>(new byte[65536]), new CancellationToken(true)])!; }
    catch (OperationCanceledException) { threw = true; }
    Check(threw && !File.Exists(stopped), "a block stopped before it was written leaves no file of its name");

    // Two files of the same blocks, each with one of its own.
    var shared = new byte[4 * 65536];
    new Random(1).NextBytes(shared);
    byte[] Content(byte own) => [.. shared, .. Enumerable.Repeat(own, 65536)];
    string first = rig.File(@"a\first.bin"), second = rig.File(@"b\second.bin");
    File.WriteAllBytes(first, Content(1));
    File.WriteAllBytes(second, Content(2));
    static void Blocks(BackupJob j) => j.EnableDeduplication = true;
    await rig.RunAsync(job: Blocks);
    var stored = rig.Stored(".blk");
    foreach (var block in stored)
        using (var cut = new FileStream(block, FileMode.Open))
            cut.SetLength(block == stored[0] ? 0 : 1000);
    // Two more, so that what they share is a duplicate whatever the store holds.
    File.WriteAllBytes(rig.File(@"c\third.bin"), Content(3));
    File.WriteAllBytes(rig.File(@"d\fourth.bin"), Content(4));
    var result = await rig.RunAsync(job: Blocks);
    var whole = rig.Stored(".blk").Where(b => new FileInfo(b).Length == 65536
        && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(b)))
            .Equals(Path.GetFileNameWithoutExtension(b), StringComparison.OrdinalIgnoreCase)).ToList();
    Check(result.Success && stored.Count >= 4 && rig.Stored("third.bin.dedup").Count == 1 && rig.Stored("fourth.bin.dedup").Count == 1
          && whole.Count >= 4
          && rig.Stored(".lbtmp").Count == 0,
        $"blocks left part-written are written again when a file has them ({whole.Count} whole of {rig.Stored(".blk").Count})");
}

// ---------------------------------------------------------------------------
// 12-14. The selection
// ---------------------------------------------------------------------------

static SourceSelection Dir(string path, bool? selected, params SourceSelection[] children) => new()
{
    Path = path, IsDirectory = true, IsSelected = selected, AutoIncludeNewSubdirectories = false,
    Children = [.. children],
};

void SelectionTests()
{
    Console.WriteLine();
    Console.WriteLine("=== 12. what a selection includes ===");

    // The rules as they read, with no regard for speed.
    static bool Within(string path, string folder)
        => path.Equals(folder, StringComparison.OrdinalIgnoreCase)
           || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    static bool Included(IEnumerable<SourceSelection> level, string file, bool unlisted)
    {
        var node = level.FirstOrDefault(n =>
            n.IsDirectory ? Within(file, n.Path) : n.Path.Equals(file, StringComparison.OrdinalIgnoreCase));
        if (node is null) return unlisted;
        if (node.IsSelected == false) return false;
        if (!node.IsDirectory) return true;
        return Included(node.Children, file,
            node is { IsSelected: true, Children.Count: 0 } || node.AutoIncludeNewSubdirectories);
    }

    var rng = new Random(20261228);
    string[] names = ["a", "ab", "b", "B.txt", "a b"];
    SourceSelection RandomNode(string path, int depth)
    {
        bool folder = depth < 4 && !path.EndsWith(".txt") && rng.Next(5) > 0;
        var node = new SourceSelection
        {
            Path = rng.Next(6) == 0 ? path.ToUpperInvariant() : path,
            IsDirectory = folder,
            IsSelected = rng.Next(3) switch { 0 => false, 1 => true, _ => folder ? null : true },
            AutoIncludeNewSubdirectories = rng.Next(2) == 0,
            IsExpanded = rng.Next(2) == 0,
        };
        if (folder)
            foreach (var name in names.Where(_ => rng.Next(3) == 0))
                // Now and then listed without the folder between.
                node.Children.Add(RandomNode(
                    path.TrimEnd('\\') + "\\" + (rng.Next(8) == 0 ? "gap\\" : "") + name, depth + 1));
        return node;
    }
    var folders = new List<string> { @"C:\", @"C:", @"D:\x" };
    for (int depth = 0, from = 0; depth < 3; depth++)
    {
        int to = folders.Count;
        for (; from < to; from++)
            folders.AddRange(names.Where(n => !n.EndsWith(".txt")).Append("gap").Append("new")
                .Select(n => folders[from].TrimEnd('\\') + "\\" + n));
    }
    var files = folders.SelectMany(f => new[] { f, f.TrimEnd('\\') + "\\b.txt", f.TrimEnd('\\') + "\\f.dat" }).ToList();

    int differ = 0, unsound = 0, leftOut = 0, missed = 0;
    string? example = null;
    const int trials = 400;
    for (int t = 0; t < trials; t++)
    {
        List<SourceSelection> tree = [RandomNode(@"C:\", 0)];
        if (rng.Next(2) == 0) tree.Add(RandomNode(@"D:\x", 1));
        var included = files.Where(f => Included(tree, f, unlisted: false)).ToList();
        var said = files.Where(f => SourceSelection.IsPathIncluded(tree, f)).ToHashSet();
        if (!said.SetEquals(included)) { differ++; example ??= said.Except(included).Concat(included.Except(said)).First(); }
        foreach (var folder in folders)
        {
            bool anyIn = included.Any(f => Within(f, folder));
            bool leaves = SourceSelection.LeavesOutDirectory(tree, folder);
            if (leaves) leftOut++;
            if (leaves && anyIn) { unsound++; example ??= folder; }
            if (!leaves && !anyIn) missed++;
        }
        var again = System.Text.Json.JsonSerializer.Deserialize<List<SourceSelection>>(
            System.Text.Json.JsonSerializer.Serialize(tree))!;
        again[0].IsExpanded = !again[0].IsExpanded;
        again[0].Children.Reverse();
        if (!SourceSelection.SameChoices(tree, again)) differ++;
        if (again[0].Children.Count > 1)
        {
            // The same number of entries, one of them twice and another gone.
            var last = again[0].Children[^1];
            again[0].Children[^1] = again[0].Children[0];
            if (SourceSelection.SameChoices(tree, again) || SourceSelection.SameChoices(again, tree)) differ++;
            again[0].Children[^1] = last;
        }
        again[0].AutoIncludeNewSubdirectories = !again[0].AutoIncludeNewSubdirectories;
        if (SourceSelection.SameChoices(tree, again)) differ++;
    }
    Check(differ == 0, $"over {trials} random trees and {files.Count} paths, as the rules read ({differ} differ{(example is null ? "" : ", " + example)})");
    Check(unsound == 0 && leftOut > 1000, $"a folder said to be left out has nothing in it that is included ({unsound} of {leftOut:N0} wrong; {missed:N0} not noticed)");
}

async Task UntickedCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 13. a folder unticked while a backup runs ===");
    SourceSelection Tree(Rig rig, bool? a, bool? b) => Dir(rig.Source, null,
        Dir(Path.Combine(rig.Source, "a"), a), Dir(Path.Combine(rig.Source, "b"), b));

    using (var rig = await RigAsync("untick-scan"))
    {
        rig.File(@"a\one.txt");
        rig.File(@"b\deep\two.txt");
        await rig.SaveSelection(Tree(rig, true, true));
        int sawInside = 0;
        bool saved = false;
        var during = new Inline<ScanProgress>(p =>
        {
            if (p.CurrentDirectory.EndsWith("deep")) sawInside++;
            if (saved || !p.CurrentDirectory.EndsWith(@"\b")) return;   // a is done, b begun
            saved = true;
            rig.SaveSelection(Tree(rig, false, false)).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        });
        var (diff, _, files) = await rig.Service.PlanAsync(await rig.JobAsync(), CancellationToken.None, during);
        Check(saved && files == 0 && sawInside == 0,
            $"during the scan: neither what it had found nor what it had not is planned, and it is not entered ({files} planned)");
    }

    using (var rig = await RigAsync("untick-copy"))
    {
        for (int i = 0; i < 6; i++) rig.File($@"a\f{i}.txt");
        rig.File(@"b\last.txt");
        await rig.SaveSelection(Tree(rig, true, true));
        int at = 0;
        var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (!string.IsNullOrEmpty(p.StatusMessage) || !p.CurrentFile.Contains(@"\a\")) return;
            if (++at != 3) return;
            rig.SaveSelection(Tree(rig, false, true)).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(result.Success && rig.Stored(".txt").Count == 3 && rig.Stored("last.txt").Count == 1
              && result.FilesExcludedSincePlanned == 4,
            $"while files are copied: those not reached yet are left out, and the rest goes on "
            + $"({rig.Stored(".txt").Count - 1} of 6 copied, {result.FilesExcludedSincePlanned} left out)");
    }

    using (var rig = await RigAsync("untick-midfile"))
    {
        rig.File(@"a\big.bin", 40 << 20, seed: 1);
        rig.File(@"b\last.txt");
        await rig.SaveSelection(Tree(rig, true, true));
        long atSave = 0, most = 0;
        var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (!p.CurrentFile.EndsWith("big.bin") || p.CurrentFileBytesWritten == 0) return;
            most = Math.Max(most, p.CurrentFileBytesWritten);
            if (atSave > 0 || p.CurrentFileBytesWritten < 10 << 20) return;
            atSave = p.CurrentFileBytesWritten;
            rig.SaveSelection(Tree(rig, null, true)).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(result.Success && atSave > 0 && most == atSave && rig.Stored("big.bin").Count == 0
              && rig.Stored(".lbtmp").Count == 0 && rig.Stored("last.txt").Count == 1,
            $"in the middle of a file: its copy stops and goes ({atSave:N0} bytes at the save, {most:N0} in all)");
    }

    using (var rig = await RigAsync("untick-again"))
    {
        for (int i = 0; i < 3; i++) rig.File($@"b\f{i}.txt");
        rig.File(@"a\first.txt");
        await rig.SaveSelection(Tree(rig, true, true));
        bool done = false;
        var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (done || !p.CurrentFile.EndsWith("first.txt")) return;
            done = true;
            rig.SaveSelection(Tree(rig, true, false)).GetAwaiter().GetResult();
            Thread.Sleep(seen);
            rig.SaveSelection(Tree(rig, true, true)).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(done && result.Success && rig.Stored(".txt").Count == 4 && result.FilesExcludedSincePlanned == 0,
            $"ticked again before it is reached, it is backed up ({rig.Stored(".txt").Count} of 4)");
    }

    using (var rig = await RigAsync("untick-all"))
    {
        for (int i = 0; i < 6; i++) rig.File($@"a\f{i}.txt");
        await rig.SaveSelection(Tree(rig, true, true));
        int at = 0;
        var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (!string.IsNullOrEmpty(p.StatusMessage) || !p.CurrentFile.Contains(@"\a\") || ++at != 3) return;
            // As the editor saves it: no tree, and no roots.
            rig.Save(s => { s.SourceSelections = []; s.SourceRoots = []; }).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(result.Success && rig.Stored(".txt").Count == 2 && result.FilesExcludedSincePlanned == 4,
            $"everything unticked: nothing more is copied ({rig.Stored(".txt").Count} of 6 copied, {result.FilesExcludedSincePlanned} left out)");
    }
}

async Task TickedCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 14. a folder ticked while a backup runs, and a job of its own ===");
    using var rig = await RigAsync("tick");
    rig.File(@"a\one.txt");
    string added = rig.File(@"b\two.txt");
    var before = Dir(rig.Source, null, Dir(Path.Combine(rig.Source, "a"), true), Dir(Path.Combine(rig.Source, "b"), false));
    var after = Dir(rig.Source, null, Dir(Path.Combine(rig.Source, "a"), true), Dir(Path.Combine(rig.Source, "b"), true));
    await rig.SaveSelection(before);
    bool saved = false;
    var result = await rig.RunAsync(new Inline<BackupProgress>(p =>
    {
        if (saved || !p.CurrentFile.EndsWith("one.txt")) return;
        saved = true;
        rig.SaveSelection(after).GetAwaiter().GetResult();
        Thread.Sleep(seen);
    }));
    Check(saved && result.Success && rig.Stored(".txt").Count == 1, "what is newly ticked waits for the next backup");

    // As the app backs up the files of folders just added.
    var job = await rig.JobAsync();
    await rig.Service.ExecuteTargetedAsync(job, rig.Destination, [added], null, CancellationToken.None);
    Check(rig.Stored("two.txt").Count == 1, "which takes it");

    job = await rig.JobAsync();
    job.FollowSavedExclusions = false;
    await rig.SaveSelection(Dir(rig.Source, null, Dir(Path.Combine(rig.Source, "a"), false)));
    rig.File(@"a\three.txt");
    var (diff, _, _) = await rig.Service.PlanAsync(job, CancellationToken.None);
    Check(diff.NewFiles.Count == 1, "a job of its own keeps its selection, whatever is saved");
}

async Task RetentionCaseAsync()
{
    Console.WriteLine();
    Console.WriteLine("=== 15. how many versions are kept, changed while a backup runs ===");
    static VersionTierSet Keep(int versions) => new() { Name = "Default", Tiers = [new VersionRetentionTier { MaxVersions = versions }] };
    static Task SaveTiers(Rig rig, int versions) => rig.Save(s => s.JobOptions!.TierSets = [Keep(versions)]);
    async Task<Rig> WithVersionsAsync(string name, int files, int versions)
    {
        var rig = await RigAsync(name);
        await SaveTiers(rig, 50);
        for (int v = 0; v < versions; v++)
        {
            for (int f = 0; f < files; f++) rig.File($@"a\f{f}.txt", 200 + v, seed: 1000 * v + f + 1);
            await rig.RunAsync();
        }
        return rig;
    }
    static int Earlier(Rig rig) => Directory.EnumerateFiles(rig.Destination, "*.v*", SearchOption.AllDirectories).Count();

    using (var rig = await WithVersionsAsync("keep-more", files: 2, versions: 4))
    {
        await SaveTiers(rig, 1);
        rig.File(@"a\f0.txt", 300, seed: 77);
        bool saved = false;
        int before = Earlier(rig);
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (saved || !p.CurrentFile.EndsWith("f0.txt")) return;
            saved = true;
            SaveTiers(rig, 50).GetAwaiter().GetResult();
        }));
        Check(saved && before == 6 && Earlier(rig) == 7,
            $"raised during the copy: nothing the new settings keep is removed ({before} earlier versions, then {Earlier(rig)})");
        rig.File(@"a\f0.txt", 301, seed: 78);
        await SaveTiers(rig, 1);
        await rig.RunAsync();
        Check(Earlier(rig) == 2, $"and a backup by the old ones would have ({Earlier(rig)} left by one that keeps 1)");
    }

    using (var rig = await WithVersionsAsync("keep-more-late", files: 30, versions: 4))
    {
        await SaveTiers(rig, 1);
        rig.File(@"a\f0.txt", 300, seed: 77);
        bool saved = false;
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (saved || p.StatusMessage != "Removing expired versions" || p.CurrentFile.Length == 0) return;
            saved = true;
            SaveTiers(rig, 50).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(saved && Earlier(rig) >= 90, $"raised as it begins to remove them: it stops ({Earlier(rig)} of 91 left)");
        var gone = (await rig.Repo.GetAllFilesForBackupSetAsync(rig.SetId))
            .Where(r => !r.IsDeleted && !File.Exists(Path.Combine(rig.Destination, r.DiscPath))).ToList();
        Check(gone.Count == 0, $"with every version the catalog lists still there ({gone.Count} missing)");
    }

    using (var rig = await WithVersionsAsync("rule-late", files: 30, versions: 4))
    {
        await SaveTiers(rig, 1);
        rig.File(@"a\f0.txt", 300, seed: 77);
        bool saved = false;
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (saved || p.StatusMessage != "Removing expired versions" || p.CurrentFile.Length == 0) return;
            saved = true;
            rig.SaveRules("*.unrelated").GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(saved && Earlier(rig) == 30, $"an exclusion rule saved then does not stop it ({Earlier(rig)} left of 91, to keep 30)");
    }

    using (var rig = await WithVersionsAsync("unreadable", files: 2, versions: 4))
    {
        await SaveTiers(rig, 1);
        rig.File(@"a\f0.txt", 300, seed: 77);
        var catalog = FailsWhenArmed.Wrap(rig.Repo, nameof(ICatalogRepository.GetBackupSetsChangeStampAsync), out var failing);
        rig.Service = new DirectoryBackupService(
            catalog, new FileScanner(catalog), new VersionRetentionService(catalog), new BlockDeduplicationEngine());
        var result = await rig.RunAsync(new Inline<BackupProgress>(p => failing.Armed |= p.CurrentFile.EndsWith("f0.txt")));
        Check(result.Success && failing.Armed && Earlier(rig) == 7,
            $"settings that cannot be read when it would prune: nothing is removed ({Earlier(rig)} of 7 left)");
        failing.Armed = false;
        rig.File("later.txt");   // a run with nothing to copy prunes nothing
        await rig.RunAsync();
        Check(Earlier(rig) == 2, $"until they can ({Earlier(rig)} left)");
    }

    // a.txt and b.txt the same in every version, so that of each version one is a
    // plain copy and the other a reference to it.
    static void Deduplicated(BackupJob job) => job.EnableFileDeduplication = true;
    async Task<Rig> WithDuplicatesAsync(string name)
    {
        var rig = await RigAsync(name);
        await SaveTiers(rig, 50);
        for (int v = 0; v < 4; v++)
        {
            foreach (string file in (string[])["a.txt", "b.txt"]) rig.File(@"d\" + file, 200 + v, seed: 500 + v);
            await rig.RunAsync(job: Deduplicated);
        }
        await SaveTiers(rig, 1);
        rig.File(@"d\c.txt", 50, seed: 9);
        return rig;
    }
    static async Task<(int References, int Orphans)> ReferencesAsync(Rig rig)
    {
        var live = (await rig.Repo.GetAllFilesForBackupSetAsync(rig.SetId))
            .Where(r => !r.IsDeleted && File.Exists(Path.Combine(rig.Destination, r.DiscPath))).ToList();
        var plain = live.Where(r => !r.IsFileRef && !r.IsDeduped).Select(r => r.Hash).ToHashSet();
        var references = live.Where(r => r.IsFileRef).ToList();
        return (references.Count, references.Count(r => !plain.Contains(r.Hash)));
    }

    using (var rig = await WithDuplicatesAsync("stop-between"))
    {
        int before = Earlier(rig);
        bool saved = false;
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (saved || p.StatusMessage != "Removing expired versions") return;
            if (Earlier(rig) == before)
            {
                Thread.Sleep(ProgressCadence.IntervalMs + 100);   // so that the next one is reported too
                return;
            }
            saved = true;
            SaveTiers(rig, 50).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }), job: Deduplicated);
        int left = Earlier(rig);
        var (references, orphans) = await ReferencesAsync(rig);
        Check(saved && before == 6 && left is > 2 and < 6, $"stopped after the first few of a pass ({before} earlier versions, {left} left)");
        Check(references > 0 && orphans == 0, $"each reference left has the copy it resolves to ({references} left, {orphans} without)");
        await SaveTiers(rig, 1);
        rig.File("later.txt");
        await rig.RunAsync(job: Deduplicated);
        (references, orphans) = await ReferencesAsync(rig);
        Check(Earlier(rig) == 2 && references > 0 && orphans == 0,
            $"and the next pass does the rest ({Earlier(rig)} left, {orphans} of {references} without)");
    }

    using (var rig = await WithDuplicatesAsync("reference-held"))
    {
        string held = Directory.EnumerateFiles(rig.Destination, "*.v1.fileref", SearchOption.AllDirectories).Single();
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            await rig.RunAsync(job: Deduplicated);
        var (references, orphans) = await ReferencesAsync(rig);
        Check(File.Exists(held) && orphans == 0 && Earlier(rig) == 3 + 1,
            $"a reference that cannot be deleted keeps its copy ({Earlier(rig)} earlier versions left, {orphans} of {references} references without)");
        rig.File("later.txt");
        await rig.RunAsync(job: Deduplicated);
        Check(Earlier(rig) == 2, $"and both go at the next ({Earlier(rig)} left)");
    }

    using (var rig = await WithVersionsAsync("history-on", files: 1, versions: 1))
    {
        await rig.Save(s => s.JobOptions!.TierSets = [new VersionTierSet { Name = "Default" }]);   // no history
        rig.File(@"a\f0.txt", 300, seed: 77);
        rig.File(@"a\big.bin", 5 << 20, seed: 3);
        bool saved = false;
        await rig.RunAsync(new Inline<BackupProgress>(p =>
        {
            if (saved || !p.CurrentFile.EndsWith("big.bin")) return;
            saved = true;
            SaveTiers(rig, 50).GetAwaiter().GetResult();
            Thread.Sleep(seen);
        }));
        Check(saved && Earlier(rig) == 1, $"history turned on during the copy: a file reached after keeps its earlier version ({Earlier(rig)})");
    }
}

async Task<Rig> RigAsync(string name)
{
    string dir = Path.Combine(root, name);
    var rig = new Rig
    {
        Source = Path.Combine(dir, "src"),
        Destination = Path.Combine(dir, "dst"),
        Repo = new SqliteCatalogRepository(Path.Combine(Directory.CreateDirectory(dir).FullName, "catalog.db")),
        Other = new SqliteCatalogRepository(Path.Combine(dir, "catalog.db")),
    };
    Directory.CreateDirectory(rig.Source);
    Directory.CreateDirectory(rig.Destination);
    var set = await rig.Repo.CreateBackupSetAsync(new BackupSet
    {
        Name = name, SourceRoots = [rig.Source], CreatedUtc = DateTime.UtcNow,
        DefaultMediaType = MediaType.Directory,
        JobOptions = new JobOptions { TargetDirectory = rig.Destination },
    });
    rig.SetId = set.Id;
    rig.Service = new DirectoryBackupService(
        rig.Repo, new FileScanner(rig.Repo), new VersionRetentionService(rig.Repo), new BlockDeduplicationEngine());
    return rig;
}

/// <summary>Reports in place, on the run's own thread, so a test can hold the run where it reports.</summary>
sealed class Inline<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}

/// <summary>A catalog whose one named method throws while <see cref="Armed"/>; everything else passes through.</summary>
public class FailsWhenArmed : DispatchProxy
{
    private ICatalogRepository _inner = null!;
    private string _method = "";

    public volatile bool Armed;

    public static ICatalogRepository Wrap(ICatalogRepository inner, string method, out FailsWhenArmed failing)
    {
        var proxy = Create<ICatalogRepository, FailsWhenArmed>();
        failing = (FailsWhenArmed)(object)proxy;
        failing._inner = inner;
        failing._method = method;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (Armed && targetMethod!.Name == _method)
            throw new IOException($"simulated failure in {_method}");
        try
        {
            return targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>A set on its own catalog, with a second connection to save it through, as the other process would.</summary>
sealed class Rig : IDisposable
{
    public required string Source { get; init; }
    public required string Destination { get; init; }
    public required SqliteCatalogRepository Repo { get; init; }
    public required SqliteCatalogRepository Other { get; init; }
    public DirectoryBackupService Service { get; set; } = null!;
    public int SetId { get; set; }

    /// <summary>Write a source file of random bytes; returns its full path.</summary>
    public string File(string relative, int size = 100, int seed = 0)
    {
        string path = Path.Combine(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(seed == 0 ? relative.Length * 31 + relative[^5] + relative[2] : seed).NextBytes(bytes);
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Save the set with a change, as another process would.</summary>
    public async Task Save(Action<BackupSet> change)
    {
        var set = (await Other.GetBackupSetAsync(SetId))!;
        change(set);
        await Other.UpdateBackupSetAsync(set);
    }

    public Task SaveRules(params string[] patterns) => Save(s => s.JobOptions!.ExcludedExtensions = [.. patterns]);

    public Task SaveSelection(params SourceSelection[] roots) => Save(s => s.SourceSelections = [.. roots]);

    /// <summary>A job as the app and the Worker make one, from the set as saved now.</summary>
    public async Task<BackupJob> JobAsync()
    {
        var set = (await Repo.GetBackupSetAsync(SetId))!;
        return new BackupJob
        {
            BackupSetId = SetId,
            Sources = set.SourceSelections
                      ?? [new SourceSelection { Path = Source, IsDirectory = true, IsSelected = true }],
            TargetDirectory = Destination,
            ExcludedExtensions = set.JobOptions!.ExcludedExtensions,
            TierSets = set.JobOptions.TierSets,
            // Nothing is read into memory whole, so that a big file is copied from
            // its source, in chunks, as one too big for the budget is.
            MemoryBudget = new MemoryBudgetOptions { Mode = MemoryBudgetMode.Fixed, FixedGb = 0 },
            FollowSavedExclusions = true,
        };
    }

    public async Task<BackupResult> RunAsync(
        IProgress<BackupProgress>? progress = null, ManualResetEventSlim? pause = null,
        Action<BackupJob>? job = null, CancellationToken ct = default)
    {
        var made = await JobAsync();
        job?.Invoke(made);
        return await Task.Run(() => Service.ExecuteAsync(
            made, Destination, VersionRetentionService.DefaultTiers, progress, ct, pause));
    }

    /// <summary>The files on the destination whose names end so.</summary>
    public List<string> Stored(string ending)
        => [.. Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(ending, StringComparison.OrdinalIgnoreCase))];

    public void Dispose()
    {
        Repo.Dispose();
        Other.Dispose();
    }
}
