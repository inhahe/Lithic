// Tests for the Worker while it cannot back anything up, and for the selection
// bloat that made each of its passes expensive (see the 2026-10-18 entry on the
// Worker reading and writing gigabytes with no backup drive connected, in
// known-issues.md):
//
//   A. The catalog.
//      A1 GetBackupSetsChangeStampAsync moves after every write to the sets, this
//         connection's or another's, and holds still otherwise.
//      A2 GetAllBackupSetsAsync writes nothing (sorting the rows in SQLite put
//         them through a temp file) and still returns the sets in name order.
//   B. SourceSelection.RemoveRedundantEntriesInExcludedFolders.
//      B1 what it removes and what it keeps, on a hand-built tree;
//      B2 on random trees, it never changes whether any path is included, and
//         removes nothing outside an excluded folder;
//      B3 with --catalog <copy of a real catalog.db>, the same on real sets.
//   C. The Worker's loop, run for real on a temp catalog with a destination that
//      can be switched off.
//      C1 a missing destination is logged once and looked at once per poll, the
//         sets are not re-read at every pass, and file changes do not wake a loop
//         that can back nothing up;
//      C2 new folders inside an excluded tree are not pinned, others still are;
//      C3 when the destination returns, the waiting backup runs;
//      C4 a source on a drive letter with nothing behind it flags no reconcile
//         and is logged once;
//      C5 a full backup that throws is not started again at once;
//      C8 while the app works on a set, the Worker starts no run on it, stops
//         one that is going, and carries on after.
//      C11 with "create subdirectory", the Worker backs up into the subfolder.
//      C12-C14 a set with live records outside its backup folder is refused and
//         held by the full backup, a continuous one and a rename.
//      C15 two sets that back up to one folder are refused and held.
//      C16 a file another program keeps to itself is tried again later; C17 so
//          is one held during a full scan.
//      C18 an exclusion saved during a full backup keeps out the files it has not
//          reached; the app is told each file it copies, and that it ended.
//      C19 one removed starts a full backup, which picks up what it kept out.
//      C21 a folder unticked during a full backup is left out of it, and so is a
//          change already queued in it.
//      C20 a set switched off while another set's backup holds the pass is not
//          backed up when its turn comes.
//      C22 a full backup that finds nothing to back up removes expired versions;
//          a continuous one says how many it removed, too.
//   D. HeldFileRetries, the schedule of those tries: escalation, giving up,
//      a change starting the tries over, a run ending them, a full
//      destination ending none, a run that throws putting them off.
//   E. What the app is told of the runs (BackgroundRunBoard, BackgroundRunPipe).
//
// Build with -p:OldCode=true to compile only what also builds against the code
// before the change (A2 and C), and watch it fail there.

using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using LithicBackup.Core.Interfaces;
using LithicBackup.Harness;
using LithicBackup.Core.Models;
using LithicBackup.Infrastructure.Data;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;
using LithicBackup.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

Console.OutputEncoding = System.Text.Encoding.UTF8;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "  ✓ " : "  ✗ FAIL: ") + msg);
    if (!cond) failures++;
}

// --touch <catalog> <set id>: the child process A1 starts, to write one set from
// another process.
if (args.Length == 3 && args[0] == "--touch")
{
    using var touched = new SqliteCatalogRepository(args[1]);
    var set = (await touched.GetBackupSetAsync(int.Parse(args[2])))!;
    set.LastBackupUtc = DateTime.UtcNow;
    await touched.UpdateBackupSetMetadataAsync(set);
    return 0;
}

// --catalog <path>: also run B3 on a copy of that catalog.
// --part A|B|C|D|E: run only that part (B3 runs whenever --catalog is given).
string? realCatalog = null;
string? onlyPart = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--catalog" && i + 1 < args.Length)
        realCatalog = args[++i];
    else if (args[i] == "--part" && i + 1 < args.Length)
        onlyPart = args[++i].ToUpperInvariant();
}
bool Run(string part) => onlyPart is null || onlyPart == part;

string root = ScratchFolder.Create("lithic_idle_");
var stampedSetIds = new List<int>();
string Bs = "\\";

try
{
    if (Run("A"))
        await PartA();
    if (Run("B"))
    {
#if !OLD_CODE
        PartB();
#endif
        PartWatchRoots();
    }
    if (Run("C"))
        await PartC();
#if !OLD_CODE
    if (Run("D"))
        PartD();
    if (Run("E"))
        await PartE();
#endif
#if !OLD_CODE
    if (realCatalog is not null)
        await PartB3(realCatalog);
#endif
}
finally
{
    // The Worker keeps its full-scan stamps in the real ProgramData folder.
    foreach (int id in stampedSetIds)
    {
        try { File.Delete(FullScanStamp.PathFor(id)); } catch { }
    }
    Check(ScratchFolder.Delete(root), $"the harness leaves no scratch folder behind ({root})");
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

// ---------------------------------------------------------------------------
// A. The catalog
// ---------------------------------------------------------------------------

async Task PartA()
{
    Console.WriteLine("A. The catalog");
    string dir = Path.Combine(root, "a");
    Directory.CreateDirectory(dir);
    string catalogPath = Path.Combine(dir, "catalog.db");

    using var repo = new SqliteCatalogRepository(catalogPath);
    using var other = new SqliteCatalogRepository(catalogPath);

    var zeta = await repo.CreateBackupSetAsync(NewSet("zeta", Path.Combine(dir, "z")));
    var alpha = await repo.CreateBackupSetAsync(NewSet("Alpha", Path.Combine(dir, "a1")));

#if !OLD_CODE
    long s0 = await repo.GetBackupSetsChangeStampAsync();
    long s1 = await repo.GetBackupSetsChangeStampAsync();
    Check(s0 == s1, "A1 the stamp holds while nothing writes");

    await repo.UpdateBackupSetMetadataAsync(zeta);
    long s2 = await repo.GetBackupSetsChangeStampAsync();
    Check(s2 != s1, "A1 this connection's own write moves it (data_version does not report those)");

    long o0 = await other.GetBackupSetsChangeStampAsync();
    long o1 = await other.GetBackupSetsChangeStampAsync();
    // A real change: SQLite does not rewrite a row whose bytes are unchanged, so
    // writing a set back as it was commits nothing another connection can see.
    alpha.LastBackupUtc = DateTime.UtcNow;
    await repo.UpdateBackupSetAsync(alpha);
    long o2 = await other.GetBackupSetsChangeStampAsync();
    long o3 = await other.GetBackupSetsChangeStampAsync();
    Check(o0 == o1 && o2 != o1 && o3 == o2,
        $"A1 another connection's write moves it once, and it holds after ({o0}, {o1} -> write -> {o2}, {o3})");

    var created = await other.CreateBackupSetAsync(NewSet("made-elsewhere", Path.Combine(dir, "m")));
    long s3 = await repo.GetBackupSetsChangeStampAsync();
    Check(s3 != s2, "A1 a set created by another connection moves it");
    await other.DeleteBackupSetAsync(created.Id);
    long s4 = await repo.GetBackupSetsChangeStampAsync();
    Check(s4 != s3, "A1 a set deleted by another connection moves it");

    // The GUI and the Worker are separate processes.
    var psi = new System.Diagnostics.ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        psi.ArgumentList.Add(typeof(Rig).Assembly.Location);
    foreach (var a in new[] { "--touch", catalogPath, zeta.Id.ToString() })
        psi.ArgumentList.Add(a);
    var toucher = System.Diagnostics.Process.Start(psi)!;
    await toucher.WaitForExitAsync();
    long s5 = await repo.GetBackupSetsChangeStampAsync();
    Check(toucher.ExitCode == 0 && s5 != s4, $"A1 a write by another process moves it (child exit {toucher.ExitCode})");
#endif

    // A selection big enough that SQLite's sort could not keep it in memory:
    // 40,200 nodes, about 8 MB of JSON.
    var big = NewSet("middle", Path.Combine(dir, "big"));
    var bigRoot = big.SourceSelections![0];
    for (int i = 0; i < 200; i++)
    {
        var child = new SourceSelection { Path = $@"{bigRoot.Path}\c{i:D3}", IsDirectory = true, IsSelected = null };
        for (int j = 0; j < 200; j++)
            child.Children.Add(new SourceSelection
            {
                Path = $@"{child.Path}\some-reasonably-long-folder-name-{j:D3}",
                IsDirectory = true,
                IsSelected = true,
            });
        bigRoot.Children.Add(child);
    }
    await repo.CreateBackupSetAsync(big);
    int jsonBytes = JsonSerializer.Serialize(big.SourceSelections).Length;

    var before = Io.Counters();
    var all = await repo.GetAllBackupSetsAsync();
    var after = Io.Counters();
    ulong written = after.WriteTransferCount - before.WriteTransferCount;
    ulong read = after.ReadTransferCount - before.ReadTransferCount;

    Check(written < 64 * 1024,
        $"A2 reading the sets writes nothing ({written:N0} bytes written, {read:N0} read, for {jsonBytes:N0} bytes of selection)");
    var names = all.Select(s => s.Name).ToList();
    Check(names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal)) && names.Count == 3,
        $"A2 the sets still come back in name order ({string.Join(", ", names)})");

#if !OLD_CODE
    // SQLite still pages through each selection to reach the options column
    // stored after it; what the options-only read saves is parsing the trees.
    long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
    var options = await repo.GetAllBackupSetOptionsAsync();
    long optionsAllocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
    allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
    _ = await repo.GetAllBackupSetsAsync();
    long setsAllocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
    Check(options.Select(o => o.Name).SequenceEqual(names)
          && options.All(o => o.JobOptions?.Schedule?.Mode == ScheduleMode.Continuous),
        "A3 the options-only read returns every set, in name order, with its options");
    Check(optionsAllocated < 1024 * 1024,
        $"A3 and parses no selection tree ({optionsAllocated:N0} bytes allocated, against {setsAllocated:N0} for the whole sets)");
#endif
}

// ---------------------------------------------------------------------------
// B. Removing redundant entries inside excluded folders
// ---------------------------------------------------------------------------

#if !OLD_CODE
void PartB()
{
    Console.WriteLine("B. Removing redundant entries inside excluded folders");

    static bool PrunesDebug(string d)
        => string.Equals(Path.GetFileName(d.TrimEnd('\\')), "debug", StringComparison.OrdinalIgnoreCase);

    SourceSelection D(string path, bool? selected, bool auto, params SourceSelection[] children) => new()
    {
        Path = path, IsDirectory = true, IsSelected = selected, AutoIncludeNewSubdirectories = auto,
        Children = children.ToList(),
    };
    SourceSelection F(string path, bool selected) => new() { Path = path, IsDirectory = false, IsSelected = selected };

    var roots = new List<SourceSelection>
    {
        D(@"R:\proj", true, true,
            D(@"R:\proj\keep", true, true),
            D(@"R:\proj\target", null, true,
                D(@"R:\proj\target\debug", null, true,
                    D(@"R:\proj\target\debug\.fingerprint", null, true,
                        D(@"R:\proj\target\debug\.fingerprint\a1", true, true),
                        D(@"R:\proj\target\debug\.fingerprint\a2", true, true)),
                    D(@"R:\proj\target\debug\mine", false, true)))),
        // A ticked folder that backs up only what it lists.
        D(@"R:\only", true, false,
            D(@"R:\only\debug", true, true)),
        // A partial folder without auto-include.
        D(@"R:\part", null, false,
            D(@"R:\part\debug", true, true)),
        // Inside an excluded folder, but narrower than "everything".
        D(@"R:\x", null, true,
            D(@"R:\x\debug", true, false,
                D(@"R:\x\debug\a", true, true))),
        D(@"R:\y", null, true,
            D(@"R:\y\debug", true, true),
            // A tree that lists a file without its folder.
            D(@"R:\y\sub", null, true,
                F(@"R:\y\sub\debug\f.txt", true))),
        // Left expanded in the editor: where the user looked.
        D(@"R:\z", null, true,
            Expanded(D(@"R:\z\debug", null, true,
                D(@"R:\z\debug\pin", true, true)))),
    };

    static SourceSelection Expanded(SourceSelection node)
    {
        node.IsExpanded = true;
        return node;
    }

    int nodesBeforeCount = Flatten(roots).Count();
    int counted = SourceSelection.CountRedundantEntriesInExcludedFolders(roots, PrunesDebug);
    Check(counted == 6 && Flatten(roots).Count() == nodesBeforeCount,
        $"B1 counting finds the six and changes nothing (counted {counted})");

    int removed = SourceSelection.RemoveRedundantEntriesInExcludedFolders(roots, PrunesDebug);
    var left = Flatten(roots).Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

    Check(removed == 6, $"B1 removes the six redundant entries (removed {removed})");
    Check(left.Contains(@"R:\z\debug") && !left.Contains(@"R:\z\debug\pin"),
        "B1 a folder left expanded in the editor stays, though what it lists can go");
    Check(!left.Contains(@"R:\proj\target\debug\.fingerprint") && !left.Contains(@"R:\proj\target\debug\.fingerprint\a1"),
        "B1 pinned build folders inside debug go");
    Check(left.Contains(@"R:\proj\target\debug\mine") && left.Contains(@"R:\proj\target\debug"),
        "B1 an unticked folder inside debug stays, with the folders above it");
    Check(left.Contains(@"R:\proj\keep") && left.Contains(@"R:\proj\target"),
        "B1 entries outside any excluded folder stay");
    Check(left.Contains(@"R:\only\debug"), "B1 a child of a folder that backs up only what it lists stays");
    Check(left.Contains(@"R:\part\debug"), "B1 a child of a partial folder without auto-include stays");
    Check(left.Contains(@"R:\x\debug") && left.Contains(@"R:\x\debug\a"),
        "B1 a folder that backs up only what it lists stays, inside debug too");
    Check(!left.Contains(@"R:\y\debug") && !left.Contains(@"R:\y\sub\debug\f.txt"),
        "B1 a ticked debug folder, and a file listed without its folder, go");
    Check(SourceSelection.RemoveRedundantEntriesInExcludedFolders(roots, PrunesDebug) == 0,
        "B1 a second pass finds nothing");

    // B2: random trees. Whether a path is included must come out the same for
    // every path, and nothing outside an excluded folder may go.
    var rng = new Random(20261018);
    int mismatches = 0, outsideRemovals = 0, trials = 4000, totalRemoved = 0, uncovered = 0;
    string? firstMismatch = null;
    var probes = RandomTrees.Probes();

    bool InsideDebug(string path, bool isDirectory)
    {
        string? d = isDirectory ? path : Path.GetDirectoryName(path);
        for (; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
            if (PrunesDebug(d)) return true;
        return false;
    }

    for (int t = 0; t < trials; t++)
    {
        var tree = RandomTrees.Generate(rng);
        var nodesBefore = Flatten(tree).Select(n => (n.Path, n.IsDirectory)).ToList();
        var included = probes.Select(p => SourceSelection.IsPathIncluded(tree, p)).ToArray();

        int n = SourceSelection.RemoveRedundantEntriesInExcludedFolders(tree, PrunesDebug);
        totalRemoved += n;

        var nodesAfter = Flatten(tree).Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, isDir) in nodesBefore)
            if (!nodesAfter.Contains(path) && !InsideDebug(path, isDir))
                outsideRemovals++;

        var includedAfter = probes.Select(p => SourceSelection.IsPathIncluded(tree, p)).ToArray();
        for (int i = 0; i < probes.Count; i++)
        {
            if (included[i] != includedAfter[i])
            {
                mismatches++;
                firstMismatch ??= $"{probes[i]}: {included[i]} -> {includedAfter[i]}";
            }
        }
        uncovered += RandomTrees.UncoveredByWatchRoots(tree, probes);
    }

    Check(totalRemoved > trials / 4, $"B2 the random trees exercise removal ({totalRemoved} nodes removed over {trials} trees)");
    Check(mismatches == 0, $"B2 no path changes inclusion ({mismatches} changed{(firstMismatch is null ? "" : "; first: " + firstMismatch)})");
    Check(outsideRemovals == 0, $"B2 nothing outside an excluded folder is removed ({outsideRemovals} removed)");
    Check(uncovered == 0, $"B2 after removal, the watch roots still cover every included path ({uncovered} not covered)");
}
#endif

// B4: compiles against the old code too.
void PartWatchRoots()
{
    Console.WriteLine("B4. Watch roots cover every path the selection includes");
    var rng = new Random(4);
    var probes = RandomTrees.Probes();
    int uncovered = 0, trials = 4000;
    string? first = null;
    for (int t = 0; t < trials; t++)
    {
        var tree = RandomTrees.Generate(rng);
        int n = RandomTrees.UncoveredByWatchRoots(tree, probes, out var example);
        uncovered += n;
        first ??= example;
    }
    Check(uncovered == 0,
        $"B4 every included path lies under a watch root, so its drive is read and a fallback watcher sees it "
        + $"({uncovered} not covered over {trials} trees{(first is null ? "" : "; first: " + first)})");
}
#if !OLD_CODE

async Task PartB3(string catalogPath)
{
    Console.WriteLine($"B3. Real catalog ({catalogPath})");
    string copy = Path.Combine(root, "real-catalog.db");
    File.Copy(catalogPath, copy);
    if (File.Exists(catalogPath + "-wal"))
        File.Copy(catalogPath + "-wal", copy + "-wal");

    using var repo = new SqliteCatalogRepository(copy);
    foreach (var set in await repo.GetAllBackupSetsAsync())
    {
        if (set.SourceSelections is not { Count: > 0 } || set.JobOptions is null)
            continue;

        var prune = DirectoryBackupService.BuildDirectoryPruneFilter(
            set.JobOptions.ExcludedExtensions, set.JobOptions.TierSets) ?? (_ => false);
        string json = JsonSerializer.Serialize(set.SourceSelections);
        var original = JsonSerializer.Deserialize<List<SourceSelection>>(json)!;
        var pruned = JsonSerializer.Deserialize<List<SourceSelection>>(json)!;

        int nodes = Flatten(original).Count();
        int removed = SourceSelection.RemoveRedundantEntriesInExcludedFolders(pruned, prune);
        int jsonAfter = JsonSerializer.Serialize(pruned).Length;

        // Every listed path, a file directly in each listed folder, and one in
        // a folder nobody listed.
        int mismatches = 0, probesTried = 0;
        foreach (var node in Flatten(original))
        {
            var candidates = node.IsDirectory
                ? new[] { node.Path, node.Path + Bs + "__probe__.txt", node.Path + Bs + "__probe__" + Bs + "x.txt" }
                : new[] { node.Path };
            foreach (var p in candidates)
            {
                probesTried++;
                if (SourceSelection.IsPathIncluded(original, p) != SourceSelection.IsPathIncluded(pruned, p))
                    mismatches++;
            }
        }

        Console.WriteLine($"     \"{set.Name}\": {nodes:N0} entries, {removed:N0} removable; selection JSON {json.Length:N0} -> {jsonAfter:N0} bytes");
        Check(mismatches == 0, $"B3 \"{set.Name}\": no path changes inclusion ({mismatches} of {probesTried:N0} probes changed)");
    }
}
#endif

// ---------------------------------------------------------------------------
// C. The Worker's loop
// ---------------------------------------------------------------------------

async Task PartC()
{
    Console.WriteLine("C. The Worker's loop with its destination missing");

    // C1-C3 -----------------------------------------------------------------
    {
        string dir = Path.Combine(root, "c");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        string fingerprint = Path.Combine(src, "proj", "target", "debug", ".fingerprint");
        Directory.CreateDirectory(Path.Combine(src, "keep"));
        Directory.CreateDirectory(fingerprint);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "keep", "one.txt"), "one");

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections =
            [
                new SourceSelection
                {
                    Path = src, IsDirectory = true, IsSelected = true, AutoIncludeNewSubdirectories = true,
                    Children = [ new SourceSelection { Path = Path.Combine(src, "keep"), IsDirectory = true, IsSelected = true } ],
                },
            ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
            set.JobOptions.ExcludedExtensions = ["**/debug/**"];
        });
        rig.Destination.Connected = false;

        await rig.Worker.StartAsync(CancellationToken.None);

        // Twelve seconds without a destination, with a file changing every 100 ms
        // and, part-way, a new folder and thirty new build folders.
        var end = DateTime.UtcNow.AddSeconds(12);
        int k = 0;
        while (DateTime.UtcNow < end)
        {
            File.WriteAllText(Path.Combine(src, "keep", $"churn{k % 20}.txt"), k.ToString());
            if (k == 20)
            {
                Directory.CreateDirectory(Path.Combine(src, "newdir"));
                for (int i = 0; i < 30; i++)
                    Directory.CreateDirectory(Path.Combine(fingerprint, $"fp{i:D2}"));
            }
            k++;
            await Task.Delay(100);
        }
        File.WriteAllText(Path.Combine(src, "keep", "late.txt"), "late");
        // Let the last pass with these changes finish before reading the counts.
        await Task.Delay(TimeSpan.FromSeconds(6));

        int warnings = rig.Log.Count("destination drive not connected");
        int probes = rig.Destination.Calls;
        int reads = rig.Catalog.Count(nameof(ICatalogRepository.GetAllBackupSetsAsync));
        Console.WriteLine($"     over 18 s: {warnings} warning(s), {probes} destination probe(s), {reads} read(s) of the sets, "
                          + $"{rig.Catalog.Count(nameof(ICatalogRepository.UpdateBackupSetAsync))} selection write(s)");

        Check(warnings == 1, $"C1 the missing destination is logged once ({warnings} times)");
        Check(probes <= 6, $"C1 it is looked at about once per 5 s poll ({probes} times in 18 s)");
        Check(reads <= 4, $"C1 the sets are not re-read at every pass ({reads} reads)");
#if !OLD_CODE
        // Each pass asks whether the sets have changed, and so does each run, which
        // then looks at the destination.
        int passes = rig.Catalog.Count(nameof(ICatalogRepository.GetBackupSetsChangeStampAsync)) - probes;
        Check(passes <= 7, $"C1 file changes every 100 ms do not wake a loop that can back nothing up ({passes} passes in 18 s)");
#endif

        var saved = (await rig.Repo.GetBackupSetAsync(rig.SetId))!;
        var savedPaths = Flatten(saved.SourceSelections!).Select(n => n.Path).ToList();
        int debugEntries = savedPaths.Count(p => p.Contains(Bs + "debug", StringComparison.OrdinalIgnoreCase));
        Check(savedPaths.Contains(Path.Combine(src, "newdir"), StringComparer.OrdinalIgnoreCase),
            "C2 a new folder outside the excluded tree is still pinned");
        Check(debugEntries == 0, $"C2 nothing inside the excluded debug tree is pinned ({debugEntries} entries)");

        // C3: the destination comes back.
        rig.Destination.Connected = true;
        bool copied = await WaitUntil(() => FindFile(dst, "late.txt") is not null, TimeSpan.FromSeconds(60));
        Check(copied, "C3 once the destination is back, the waiting backup runs and copies a file changed while it was away");
        Check(rig.Log.Count("is connected again") == 1, "C3 its return is logged once");
        // The safety net was due and a reconcile was pending: one scan serves both.
        await Task.Delay(TimeSpan.FromSeconds(8));
        int scans = rig.Log.Count("Starting backup for");
        Check(scans == 1, $"C3 one full scan settles both the overdue safety net and the pending reconcile ({scans} scans)");

        await rig.DisposeAsync();
    }

    // C4 --------------------------------------------------------------------
    {
        char? free = null;
        for (char c = 'Z'; c >= 'G'; c--)
        {
            if (!Directory.Exists($"{c}:\\")) { free = c; break; }
        }

        if (free is null)
        {
            Check(false, "C4 needs a drive letter with nothing behind it");
        }
        else
        {
            string dir = Path.Combine(root, "c4");
            string dst = Path.Combine(dir, "dst");
            Directory.CreateDirectory(dst);
            string gone = $@"{free}:\not-plugged-in";

            var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
            {
                set.SourceSelections = [ new SourceSelection { Path = gone, IsDirectory = true, IsSelected = true } ];
                set.SourceRoots = [gone];
                set.JobOptions!.TargetDirectory = dst;
            });
            rig.Destination.Connected = true;

            await rig.Worker.StartAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(14));

            int fallback = rig.Log.Count("file-system watcher fallback");
            int noSource = rig.Log.Count("no source location is currently available");
            Console.WriteLine($"     over 14 s with source {gone}: {fallback} fallback message(s), {noSource} no-source warning(s)");
            Check(fallback == 0, $"C4 a drive that is not there is not watched as a fallback volume, so no reconcile is flagged ({fallback} messages)");
            Check(noSource == 1, $"C4 its absence is logged once ({noSource} times)");

            await rig.DisposeAsync();
        }
    }

    // C5 --------------------------------------------------------------------
    {
        string dir = Path.Combine(root, "c5");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        rig.Sources.Throw = true;

        await rig.Worker.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(14));

        int attempts = rig.Sources.Calls;
        Console.WriteLine($"     over 14 s with every full backup throwing: {attempts} attempt(s)");
        Check(attempts == 1, $"C5 a full backup that throws is not started again at once ({attempts} attempts in 14 s)");
#if !OLD_CODE
        Check(rig.Log.Count("no full backup of it starts for 1 minute") == 1, "C5 the wait is logged with the failure");

        // An edit to the set ends the hold.
        rig.Sources.Throw = false;
        var edited = (await rig.Repo.GetBackupSetAsync(rig.SetId))!;
        edited.JobOptions!.ExcludedExtensions.Add("*.never");
        await rig.Repo.UpdateBackupSetMetadataAsync(edited);
        bool retried = await WaitUntil(() => rig.Log.Count("Starting backup for") > 0, TimeSpan.FromSeconds(20));
        Check(retried && rig.Log.Count("was edited") == 1,
            "C5 editing the set lets its full backup start again at once, without waiting out the hold");
#endif
        await rig.DisposeAsync();
    }

    // C7 --------------------------------------------------------------------
    // A set with no history whose selection is a partial folder that
    // auto-includes new ones, sharing its destination with a set that backs up
    // another part of that folder: the untracked-destination probe must look
    // only where this set writes, not under the whole folder.
    {
        string dir = Path.Combine(root, "c7");
        string src = Path.Combine(dir, "src");
        string mine = Path.Combine(src, "mine");
        string other = Path.Combine(src, "other");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(mine);
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(mine, "a.txt"), "mine");

        // Another set's backup of src\other, where the engine lays it out.
        string drive = char.ToUpperInvariant(other[0]).ToString();
        string otherCopy = Path.Combine(dst, drive, other.Substring(3));
        Directory.CreateDirectory(otherCopy);
        File.WriteAllText(Path.Combine(otherCopy, "x.txt"), "theirs");
        bool laidOut = DirectoryBackupService.FindBackupContent(dst, new[] { other }) is not null;

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections =
            [
                new SourceSelection
                {
                    Path = src, IsDirectory = true, IsSelected = null, AutoIncludeNewSubdirectories = true,
                    Children =
                    [
                        new SourceSelection { Path = mine, IsDirectory = true, IsSelected = true },
                        new SourceSelection { Path = other, IsDirectory = true, IsSelected = false },
                    ],
                },
            ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;

        await rig.Worker.StartAsync(CancellationToken.None);
        bool ran = await WaitUntil(() => rig.Log.Count("Starting backup for") > 0, TimeSpan.FromSeconds(30));
        int refused = rig.Log.Count("Not backing up");
        Check(laidOut, "C7 the other set's copy sits where the untracked probe would look for it");
        Check(ran && refused == 0,
            $"C7 a destination shared with another set is not taken for this set's own untracked backup (ran {ran}, refused {refused})");
        await rig.DisposeAsync();
    }

    // C6 --------------------------------------------------------------------
    {
        string dir = Path.Combine(root, "c6");
        string srcA = Path.Combine(dir, "a"), srcB = Path.Combine(dir, "b");
        foreach (var d in new[] { srcA, srcB, srcA + "-dst", srcB + "-dst" })
            Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(srcA, "one.txt"), "a");
        File.WriteAllText(Path.Combine(srcB, "one.txt"), "b");

        void Configure(BackupSet set, string name, string src)
        {
            set.Name = name;
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = src + "-dst";
        }

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, s => Configure(s, "c6-a", srcA));
        await rig.AddSetAsync(stampedSetIds, s => Configure(s, "c6-b", srcB));
        rig.Destination.Connected = true;

        await rig.Worker.StartAsync(CancellationToken.None);
        bool settled = await WaitUntil(
            () => rig.Log.Count("Backup completed for \"c6-a\"") + rig.Log.Count("Nothing to back up for \"c6-a\"") > 0
                  && rig.Log.Count("Backup completed for \"c6-b\"") + rig.Log.Count("Nothing to back up for \"c6-b\"") > 0,
            TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromSeconds(6));

        int watchA0 = rig.Log.Count("Watching \"c6-a\" via file-system watcher fallback");
        int watchB0 = rig.Log.Count("Watching \"c6-b\" via file-system watcher fallback");
        if (watchA0 == 0 || watchB0 == 0)
        {
            Console.WriteLine("     C6 skipped: this volume has a readable change journal (run unelevated to use the fallback)");
        }
        else
        {
            Directory.Delete(srcA, recursive: true);
            await Task.Delay(TimeSpan.FromSeconds(8));
            int watchB1 = rig.Log.Count("Watching \"c6-b\" via file-system watcher fallback");
            Check(settled && watchB1 == watchB0,
                $"C6 a fallback root that goes costs the other set no reconcile ({watchB1 - watchB0} flagged)");

            // Back again: its set reconciles (its watcher's error, when the folder
            // went, already flagged that), and it is watched once more, so a file
            // written after the reconcile is backed up by the continuous path.
            Directory.CreateDirectory(srcA);
            File.WriteAllText(Path.Combine(srcA, "back.txt"), "again");
            bool reconciled = await WaitUntil(() => FindFile(srcA + "-dst", "back.txt") is not null, TimeSpan.FromSeconds(60));
            File.WriteAllText(Path.Combine(srcA, "later.txt"), "later");
            bool watched = await WaitUntil(() => FindFile(srcA + "-dst", "later.txt") is not null, TimeSpan.FromSeconds(30));
            int watchB2 = rig.Log.Count("Watching \"c6-b\" via file-system watcher fallback");
            Check(reconciled && watched && watchB2 == watchB0,
                $"C6 when it returns it is reconciled and watched again, and the other set is left alone "
                + $"(reconciled {reconciled}, watched {watched}, other set flagged {watchB2 - watchB0} times)");
        }

        await rig.DisposeAsync();
    }

#if !OLD_CODE
    // C8 --------------------------------------------------------------------
    // While the app works on a set (ICatalogRepository.HoldSetInApp) the Worker
    // gives way: it starts no run on the set, stops one that is going, keeps the
    // work, and carries on after, instead of waiting for the set's write lock,
    // which the app does not give up: a wait as long as the app's backup, with
    // every other set's backup held behind it.
    {
        string dir = Path.Combine(root, "c8");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        const int fileCount = 4000;
        for (int i = 0; i < fileCount; i++)
            File.WriteAllText(Path.Combine(src, $"f{i:D5}.txt"), new string('x', 512) + i);
        int Copied() => Directory.EnumerateFiles(dst, "*.txt", SearchOption.AllDirectories).Count();

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;

        // Held from the start: nothing runs, and nothing is even announced.
        int announced = 0;
        var markerWatch = new FileSystemWatcher(rig.Repo.DataDirectory, "*.backingup") { IncludeSubdirectories = true };
        markerWatch.Created += (_, _) => Interlocked.Increment(ref announced);
        markerWatch.EnableRaisingEvents = true;
        var hold = rig.Repo.HoldSetInApp(rig.SetId);
        await rig.Worker.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(12));
        markerWatch.Dispose();
        int started = rig.Log.Count("Starting backup for");
        int waits = rig.Log.Count("wait: Lithic Backup is working on it");
        Check(started == 0 && Copied() == 0,
            $"C8 while the app holds the set, the Worker starts no backup of it ({started} started, {Copied()} copied)");
        Check(waits == 1, $"C8 the wait is logged once ({waits} times)");
        Check(announced == 0, $"C8 and announces no run it then drops ({announced} run markers created)");

        // Let go: the full backup runs. Take the set again while it is copying.
        hold.Dispose();
        bool copying = await WaitUntil(() => Copied() >= 200, TimeSpan.FromSeconds(90));
        hold = rig.Repo.HoldSetInApp(rig.SetId);
        bool paused = await WaitUntil(() => rig.Log.Count("paused: Lithic Backup is working on it") > 0, TimeSpan.FromSeconds(10));
        int copiedAtPause = Copied();
        await Task.Delay(TimeSpan.FromSeconds(4));
        int copiedLater = Copied();
        Check(copying && paused, $"C8 a backup that is going stops within seconds when the app takes the set (copying {copying}, paused {paused})");
        Check(copiedLater == copiedAtPause && copiedAtPause < fileCount,
            $"C8 and copies nothing more meanwhile ({copiedAtPause}, then {copiedLater}, of {fileCount})");
        Check(rig.Log.Count("Backup failed for") == 0, "C8 a stop for the app is not counted as a failure");

        // Let go again: it carries on and finishes.
        hold.Dispose();
        bool finished = await WaitUntil(() => Copied() == fileCount, TimeSpan.FromSeconds(180));
        Check(finished, $"C8 when the app lets go, the backup carries on and finishes ({Copied()} of {fileCount})");
        Check(rig.Log.Count("is done with") >= 1, "C8 and the Worker says the app is done with the set");
        await rig.DisposeAsync();
    }

    // C9 --------------------------------------------------------------------
    // A resolver's change (a volume identity, a drive letter) is saved on the
    // catalog's current copy of the set, not the Worker's, which can be hours
    // old. Written back whole, the Worker's copy undid what had been saved since.
    {
        string dir = Path.Combine(root, "c9");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        bool edited = false;
        rig.Destination.Mutate = options =>
        {
            if (options.DestinationVolumeId == "moved")
                return false;
            if (!edited)
            {
                // The user saves an edit after the Worker read the set.
                edited = true;
                var saved = rig.Repo.GetBackupSetAsync(rig.SetId).GetAwaiter().GetResult()!;
                saved.JobOptions!.ExcludedExtensions.Add("*.edited-meanwhile");
                rig.Repo.UpdateBackupSetAsync(saved).GetAwaiter().GetResult();
            }
            options.DestinationVolumeId = "moved";
            return true;
        };

        await rig.Worker.StartAsync(CancellationToken.None);
        bool ran = await WaitUntil(() => edited && rig.Log.Count("Starting backup for") > 0, TimeSpan.FromSeconds(60));
        await rig.DisposeAsync();
        using var check = new SqliteCatalogRepository(Path.Combine(dir, "catalog.db"));
        var after = (await check.GetBackupSetAsync(rig.SetId))!.JobOptions!;
        Check(ran && after.DestinationVolumeId == "moved", $"C9 the resolver's change is saved (\"{after.DestinationVolumeId}\")");
        Check(after.ExcludedExtensions.Contains("*.edited-meanwhile"),
            "C9 and an edit saved after the Worker read the set survives it");
    }

    // C10 -------------------------------------------------------------------
    // A set with no history whose destination already holds its backup is
    // refused - and held, so its row in the app says its automated backups are
    // paused. A log line alone left it unbacked-up with nothing on screen.
    {
        string dir = Path.Combine(root, "c10");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "mine");
        string drive = char.ToUpperInvariant(src[0]).ToString();
        string copy = Path.Combine(dst, drive, src.Substring(3));
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, "a.txt"), "an older backup of it");

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool refused = await WaitUntil(() => rig.Log.Count("Not backing up") > 0, TimeSpan.FromSeconds(60));
        bool held = await WaitUntil(
            () => rig.Repo.GetBackupSetAsync(rig.SetId).GetAwaiter().GetResult()!.JobOptions!.HoldAutomatedBackups,
            TimeSpan.FromSeconds(10));
        Check(refused && rig.Log.Count("Starting backup for") == 0, "C10 a set with no history over a destination holding its backup is refused");
        Check(held, "C10 and held, so the app shows its automated backups as paused");
        Check(File.ReadAllText(Path.Combine(copy, "a.txt")) == "an older backup of it", "C10 nothing was copied over the backup");
        await rig.DisposeAsync();
    }

    // C11 -------------------------------------------------------------------
    // With "create subdirectory", the Worker backs up into the subfolder, as the
    // app always did. It used the destination itself, so one set's catalog held
    // copies in two trees, and Cleanup, which also looked in the destination
    // itself, could delete another set's files there.
    {
        string dir = Path.Combine(root, "c11");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");
        string drive = char.ToUpperInvariant(src[0]).ToString();
        string inSub = Path.Combine(dst, "Sub", drive, src.Substring(3));
        string inDst = Path.Combine(dst, drive, src.Substring(3));

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true, AutoIncludeNewSubdirectories = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
            set.JobOptions.CreateSubdirectory = true;
            set.JobOptions.SubdirectoryName = "Sub";
        });
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool scanned = await WaitUntil(() => File.Exists(Path.Combine(inSub, "one.txt")), TimeSpan.FromSeconds(60));
        Check(scanned, "C11 the Worker's full backup writes into the subfolder");
        // A new set has no earlier-versions index yet: building it is a full scan
        // under the write lock, minutes on a large set, and the log says so.
        bool indexed = await WaitUntil(() => rig.Log.Count("indexing its earlier versions") > 0, TimeSpan.FromSeconds(30));
        Check(indexed, "C11 its first full backup logs that it is indexing the set's earlier versions");
        File.WriteAllText(Path.Combine(src, "two.txt"), "two");
        bool continuous = await WaitUntil(() => File.Exists(Path.Combine(inSub, "two.txt")), TimeSpan.FromSeconds(60));
        Check(continuous, "C11 and so does its continuous backup");
        Check(!Directory.Exists(inDst), "C11 nothing is written beside the subfolder");
        await rig.DisposeAsync();
    }

    // C12-C14 ---------------------------------------------------------------
    // A set whose catalog has live records in a folder other than its backup
    // folder - here beside its subfolder, where the Worker wrote before it
    // honoured "create subdirectory" - is refused and held by each of the
    // Worker's three paths: a backup in the backup folder would not find those
    // copies, and each changed file's earlier versions would lose their files.
    // Each path gets its own rig, because the first refusal holds the set and
    // stops the others.
    async Task<(Rig Rig, string Src, string InSub)> SubfolderRigAsync(string name)
    {
        string dir = Path.Combine(root, name);
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");
        string drive = char.ToUpperInvariant(src[0]).ToString();
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true, AutoIncludeNewSubdirectories = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
            set.JobOptions.CreateSubdirectory = true;
            set.JobOptions.SubdirectoryName = "Sub";
        });
        rig.Destination.Connected = true;
        return (rig, src, Path.Combine(dst, "Sub", drive, src.Substring(3)));
    }
    // A live record of a file the old Worker copied beside the subfolder.
    async Task RecordBesideSubfolderAsync(Rig rig, string src)
    {
        var set = (await rig.Repo.GetBackupSetAsync(rig.SetId))!;
        var disc = await rig.Repo.CreateDiscAsync(new DiscRecord
        {
            BackupSetId = rig.SetId, Label = set.JobOptions!.TargetDirectory!, SequenceNumber = 1,
            MediaType = MediaType.Directory, Status = BurnSessionStatus.Completed, CreatedUtc = DateTime.UtcNow,
        });
        string drive = char.ToUpperInvariant(src[0]).ToString();
        await rig.Repo.CreateFileRecordAsync(new FileRecord
        {
            DiscId = disc.Id, SourcePath = Path.Combine(src, "old.txt"),
            DiscPath = Path.Combine(drive, src.Substring(3), "old.txt"), SizeBytes = 3, Hash = "",
            SourceLastWriteUtc = DateTime.UtcNow, BackedUpUtc = DateTime.UtcNow,
        });
    }
    bool Held(Rig rig) => rig.Repo.GetBackupSetAsync(rig.SetId).GetAwaiter().GetResult()!.JobOptions!.HoldAutomatedBackups;
    const string ElsewhereLine = "are recorded in";

    {
        // C12: at the full backup.
        var (rig, src, inSub) = await SubfolderRigAsync("c12");
        await RecordBesideSubfolderAsync(rig, src);
        await rig.Worker.StartAsync(CancellationToken.None);
        bool refused = await WaitUntil(() => rig.Log.Count(ElsewhereLine) > 0, TimeSpan.FromSeconds(60));
        bool held = await WaitUntil(() => Held(rig), TimeSpan.FromSeconds(10));
        Check(refused && rig.Log.Count("Starting backup for") == 0,
            "C12 a set with records beside its subfolder is refused at its full backup");
        Check(held, "C12 and held, so the app shows its automated backups as paused");
        Check(!Directory.Exists(inSub), "C12 nothing is written into the subfolder");
        await rig.DisposeAsync();
    }
    {
        // C13: at a continuous backup of a changed file, once records turn up elsewhere.
        var (rig, src, inSub) = await SubfolderRigAsync("c13");
        await rig.Worker.StartAsync(CancellationToken.None);
        bool first = await WaitUntil(() => File.Exists(Path.Combine(inSub, "one.txt")), TimeSpan.FromSeconds(60));
        await RecordBesideSubfolderAsync(rig, src);
        File.WriteAllText(Path.Combine(src, "two.txt"), "two");
        bool refused = await WaitUntil(() => rig.Log.Count(ElsewhereLine) > 0, TimeSpan.FromSeconds(60));
        bool held = await WaitUntil(() => Held(rig), TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromSeconds(3));   // in case a copy were on its way
        Check(first && refused && held, "C13 a continuous backup is refused and the set held");
        Check(!File.Exists(Path.Combine(inSub, "two.txt")), "C13 and the changed file is not copied");
        await rig.DisposeAsync();
    }
    {
        // C14: at a rename. The moves come from the USN journal, which an
        // unelevated harness cannot read, so the move is queued on the stopped
        // Worker's state and the apply step called directly.
        var (rig, src, inSub) = await SubfolderRigAsync("c14");
        await rig.Worker.StartAsync(CancellationToken.None);
        bool first = await WaitUntil(() => File.Exists(Path.Combine(inSub, "one.txt")), TimeSpan.FromSeconds(60));
        await rig.Worker.StopAsync(CancellationToken.None);
        await RecordBesideSubfolderAsync(rig, src);
        File.Move(Path.Combine(src, "one.txt"), Path.Combine(src, "renamed.txt"));
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        var states = (System.Collections.IDictionary)typeof(BackupWorker).GetField("_sets", Private)!.GetValue(rig.Worker)!;
        object state = states[rig.SetId]!;
        var moves = (List<UsnMove>)state.GetType().GetProperty("PendingMoves")!.GetValue(state)!;
        moves.Add(new UsnMove(Path.Combine(src, "one.txt"), Path.Combine(src, "renamed.txt"), false));
        await (Task)typeof(BackupWorker).GetMethod("RunMovesAsync", Private)!.Invoke(rig.Worker, [state, CancellationToken.None])!;
        Check(first && rig.Log.Count(ElsewhereLine) > 0 && Held(rig), "C14 a rename is refused and the set held");
        Check(File.Exists(Path.Combine(inSub, "one.txt")) && !File.Exists(Path.Combine(inSub, "renamed.txt")),
            "C14 and the copy in the subfolder is not moved");
        Check(moves.Count == 1, "C14 the move stays queued for when the set is sorted out");
        await rig.DisposeAsync();
    }

    // C15 -------------------------------------------------------------------
    // Two sets that back up to one folder - saved before that was refused - are
    // not backed up: either's retention and purges could delete the other's files.
    {
        string dir = Path.Combine(root, "c15");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        var partner = await rig.Repo.CreateBackupSetAsync(new BackupSet
        {
            Name = "its partner", SourceRoots = [], CreatedUtc = DateTime.UtcNow, DefaultMediaType = MediaType.Directory,
            JobOptions = new JobOptions { TargetDirectory = dst },
        });
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool refused = await WaitUntil(() => rig.Log.Count("backs up to the same folder") > 0, TimeSpan.FromSeconds(60));
        bool StillHeld() => rig.Repo.GetBackupSetAsync(rig.SetId).GetAwaiter().GetResult()!.JobOptions!.HoldAutomatedBackups;
        bool held = await WaitUntil(StillHeld, TimeSpan.FromSeconds(10));
        Check(refused && held && rig.Log.Count("Starting backup for") == 0,
            "C15 a set whose folder another set shares is refused and held");
        Check(Directory.GetFileSystemEntries(dst).Length == 0, "C15 and nothing is written there");

        // The partner is given a folder of its own, and this set is never touched:
        // its hold, which was this service's, ends with its reason.
        partner.JobOptions!.TargetDirectory = Path.Combine(dir, "partner-dst");
        await rig.Repo.UpdateBackupSetAsync(partner);
        bool released = await WaitUntil(() => !StillHeld(), TimeSpan.FromSeconds(60));
        Check(released && rig.Log.Count("no longer shares its backup folder") > 0,
            "C15 once the other set has a folder of its own, this one's automated backups resume");
        await rig.DisposeAsync();
    }
#endif

    // C16 -------------------------------------------------------------------
    // A file the continuous backup can't read, because another program keeps it
    // to itself, is tried again later. Nothing else would bring it back: the
    // program, closing it unchanged, leaves no journal record.
    {
        string dir = Path.Combine(root, "c16");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true, AutoIncludeNewSubdirectories = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool scanned = await WaitUntil(() => FindFile(dst, "one.txt") is not null, TimeSpan.FromSeconds(60));
        Check(scanned, "C16 the Worker's full backup ran");

        string held = Path.Combine(src, "held.txt");
        File.WriteAllText(held, "kept to itself for a while");
        bool failed;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            failed = await WaitUntil(
                () => rig.Log.Count("held by another program; trying again in 00:00:30") > 0,
                TimeSpan.FromSeconds(60));
        }
        Check(failed, "C16 a file another program keeps to itself fails, to be tried again in 30 s");
        Check(FindFile(dst, "held.txt") is null, "C16 and is not in the backup yet");
        bool retried = await WaitUntil(() => FindFile(dst, "held.txt") is not null, UntilLastTry(rig));
        Check(retried, "C16 let go unchanged, it is backed up by the retry");
        await rig.DisposeAsync();
    }

    // C17 -------------------------------------------------------------------
    // The same for a file held while the set's full scan reads it: the scan's
    // failure schedules the tries too.
    {
        string dir = Path.Combine(root, "c17");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(src, "one.txt"), "one");
        string held = Path.Combine(src, "held.txt");
        File.WriteAllText(held, "kept to itself through the scan");
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true, AutoIncludeNewSubdirectories = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        bool failed;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await rig.Worker.StartAsync(CancellationToken.None);
            failed = await WaitUntil(
                () => FindFile(dst, "one.txt") is not null
                      && rig.Log.Count("held by another program; trying again in 00:00:30") > 0,
                TimeSpan.FromSeconds(60));
        }
        Check(failed, "C17 the full scan backs the rest up, and fails the held file, to be tried again in 30 s");
        bool retried = await WaitUntil(() => FindFile(dst, "held.txt") is not null, UntilLastTry(rig));
        Check(retried, "C17 let go unchanged, it is backed up by the retry");
        await rig.DisposeAsync();
    }

#if !OLD_CODE
    // C18, C19 --------------------------------------------------------------
    // The exclusion list is followed as it is saved: a rule added stops a full
    // backup that is going from copying what it excludes, and a rule removed has
    // the files it kept out backed up, though nothing about them has changed.
    {
        string dir = Path.Combine(root, "c18");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        string junk = Path.Combine(src, "m_junk");
        string last = Path.Combine(src, "z_last", "last.txt");
        Directory.CreateDirectory(junk);
        Directory.CreateDirectory(Path.GetDirectoryName(last)!);
        Directory.CreateDirectory(dst);
        const int junkCount = 6000;
        for (int i = 0; i < junkCount; i++)
            File.WriteAllText(Path.Combine(junk, $"j{i:D5}.obj"), new string('x', 256) + i);
        File.WriteAllText(last, "last");
        int Junk() => Directory.EnumerateFiles(dst, "*.obj", SearchOption.AllDirectories).Count();

        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;

        // The app, listening.
        string pipe = BackgroundRunPipe.Name + ".test-" + Guid.NewGuid().ToString("N");
        using var stopPipe = new CancellationTokenSource();
        var told = new ConcurrentQueue<IReadOnlyList<BackgroundRun>>();
        var serving = BackgroundRunPipe.ServeAsync(rig.Board.Running, rig.Board.WaitForRunAsync, stopPipe.Token, null, pipe);
        var following = BackgroundRunPipe.FollowAsync(told.Enqueue, stopPipe.Token, pipe);

        await rig.Worker.StartAsync(CancellationToken.None);
        bool copying = await WaitUntil(() => Junk() >= 200, TimeSpan.FromSeconds(90));
        async Task SaveExclusionsAsync(Action<List<string>> edit)
        {
            var saved = (await rig.Repo.GetBackupSetAsync(rig.SetId))!;
            edit(saved.JobOptions!.ExcludedExtensions);
            await rig.Repo.UpdateBackupSetMetadataAsync(saved);
        }
        await SaveExclusionsAsync(e => e.Add(@"*\m_junk\*"));
        bool finished = await WaitUntil(() => rig.Log.Count("Backup completed for") > 0, TimeSpan.FromSeconds(120));
        int junkCopied = Junk();
        Check(copying && finished && junkCopied < junkCount && FindFile(dst, "last.txt") is not null,
            $"C18 an exclusion saved during a full backup keeps the rest out ({junkCopied} of {junkCount} copied), and the backup goes on");
        Check(rig.Log.Count("were left out of this backup") == 1 && rig.Log.Count("changed to leave out less") == 0,
            $"C18 which is logged ({rig.Log.Last("were left out of this backup")})");

        bool ended = await WaitUntil(() => told.LastOrDefault() is { Count: 0 }, TimeSpan.FromSeconds(10));
        var texts = told.SelectMany(t => t).ToList();
        var files = texts.Where(t => t.Text.StartsWith("Backing up")).ToList();
        Check(texts.Count > 0 && texts.All(t => t.SetId == rig.SetId) && files.Count > 0
              && files.All(t => t.Text.Contains(": " + src + Bs, StringComparison.OrdinalIgnoreCase)),
            $"C18 meanwhile the app is told which file is being backed up, by its full path ({files.LastOrDefault()?.Text})");
        Check(ended, "C18 and that nothing is, once it is done");

        // Nothing under the folder changes from here on: only the rule does.
        await Task.Delay(TimeSpan.FromSeconds(6));
        int scansBefore = rig.Log.Count("Starting backup for");
        await SaveExclusionsAsync(e => e.Clear());
        bool picked = await WaitUntil(() => Junk() == junkCount, TimeSpan.FromSeconds(120));
        Check(picked && rig.Log.Count("changed to leave out less") == 1,
            $"C19 removing it has a full backup pick up what it kept out ({Junk()} of {junkCount} there)");
        await Task.Delay(TimeSpan.FromSeconds(12));
        int scans = rig.Log.Count("Starting backup for") - scansBefore;
        Check(scans == 1, $"C19 one full backup, not one after another ({scans})");

        // Removed while the set is switched off: once it is on again.
        async Task SwitchAsync(bool on)
        {
            var saved = (await rig.Repo.GetBackupSetAsync(rig.SetId))!;
            saved.JobOptions!.Schedule!.Enabled = on;
            await rig.Repo.UpdateBackupSetMetadataAsync(saved);
            await Task.Delay(TimeSpan.FromSeconds(7));
        }
        await SaveExclusionsAsync(e => e.Add("*.skip"));
        await Task.Delay(TimeSpan.FromSeconds(7));
        File.WriteAllText(Path.Combine(src, "kept-out.skip"), "kept out");
        await SwitchAsync(on: false);
        await SaveExclusionsAsync(e => e.Clear());
        await Task.Delay(TimeSpan.FromSeconds(7));
        bool notYet = FindFile(dst, "kept-out.skip") is null;
        await SwitchAsync(on: true);
        bool pickedLater = await WaitUntil(() => FindFile(dst, "kept-out.skip") is not null, TimeSpan.FromSeconds(60));
        Check(notYet && pickedLater, $"C19 removed while the set is switched off, once it is on again (not before {notYet}, then {pickedLater})");

        stopPipe.Cancel();
        await Task.WhenAll(serving, following);
        await rig.DisposeAsync();
    }

    // C21 -------------------------------------------------------------------
    // The same for a folder unticked: the full backup that is going leaves the
    // rest of it out, and a file of it whose change was queued before the save, to
    // be backed up once it has been quiet for a while, is not backed up after it.
    {
        string dir = Path.Combine(root, "c21");
        string src = Path.Combine(dir, "src");
        string dst = Path.Combine(dir, "dst");
        string kept = Path.Combine(src, "z_kept"), dropped = Path.Combine(src, "m_dropped");
        Directory.CreateDirectory(kept);
        Directory.CreateDirectory(dropped);
        Directory.CreateDirectory(dst);
        const int droppedCount = 6000;
        for (int i = 0; i < droppedCount; i++)
            File.WriteAllText(Path.Combine(dropped, $"d{i:D5}.obj"), new string('x', 256) + i);
        File.WriteAllText(Path.Combine(kept, "kept.txt"), "kept");
        SourceSelection Folder(string path, bool ticked) => new() { Path = path, IsDirectory = true, IsSelected = ticked };
        SourceSelection Tree(bool withDropped) => new()
        {
            Path = src, IsDirectory = true, IsSelected = null, AutoIncludeNewSubdirectories = false,
            Children = [ Folder(dropped, withDropped), Folder(kept, true) ],
        };
        int Dropped() => Directory.EnumerateFiles(dst, "*.obj", SearchOption.AllDirectories).Count();
        Rig rig = null!;
        async Task SaveSelectionAsync(BackupSet saved, bool withDropped)
        {
            saved.SourceSelections = [ Tree(withDropped) ];
            await rig.Repo.UpdateBackupSetAsync(saved);
        }

        rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ Tree(true) ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
        });
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool copying = await WaitUntil(() => Dropped() >= 200, TimeSpan.FromSeconds(90));
        await SaveSelectionAsync((await rig.Repo.GetBackupSetAsync(rig.SetId))!, withDropped: false);
        bool finished = await WaitUntil(() => rig.Log.Count("Backup completed for") > 0, TimeSpan.FromSeconds(120));
        int copied = Dropped();
        Check(copying && finished && copied < droppedCount && FindFile(dst, "kept.txt") is not null
              && rig.Log.Count("excluded or unticked since it was planned") == 1,
            $"C21 a folder unticked during a full backup is left out of the rest of it ({copied} of {droppedCount} copied)");

        // Ticked again and settled; then a change in each folder, which wait in the
        // queue for a destination that is away, and unticked while they do.
        await SaveSelectionAsync((await rig.Repo.GetBackupSetAsync(rig.SetId))!, withDropped: true);
        await Task.Delay(TimeSpan.FromSeconds(12));
        rig.Destination.Connected = false;
        File.WriteAllText(Path.Combine(kept, "queued-kept.txt"), "kept");
        File.WriteAllText(Path.Combine(dropped, "queued-dropped.txt"), "dropped");
        bool queued = await WaitUntil(() => rig.Log.Count("destination drive not connected") > 0, TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromSeconds(6));
        await SaveSelectionAsync((await rig.Repo.GetBackupSetAsync(rig.SetId))!, withDropped: false);
        rig.Destination.Connected = true;
        bool keptCame = await WaitUntil(() => FindFile(dst, "queued-kept.txt") is not null, TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromSeconds(8));
        Check(queued && keptCame && FindFile(dst, "queued-dropped.txt") is null,
            $"C21 and a change queued in it before it was unticked is not backed up (queued {queued}, the other's came {keptCame})");
        await rig.DisposeAsync();
    }

    // C22 -------------------------------------------------------------------
    // Versions expire whether or not files change, so a full backup with nothing
    // to back up removes them too.
    {
        string dir = Path.Combine(root, "c22");
        string src = Path.Combine(dir, "src"), dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        static VersionTierSet Keep(int? versions) => new() { Name = "Default", Tiers = [ new VersionRetentionTier { MaxVersions = versions } ] };
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, set =>
        {
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = dst;
            set.JobOptions.TierSets = [ Keep(1) ];
        });
        var service = new DirectoryBackupService(rig.Repo, new FileScanner(rig.Repo), new VersionRetentionService(rig.Repo));
        for (int v = 0; v < 4; v++)
        {
            File.WriteAllText(Path.Combine(src, "f.txt"), new string('v', 100 + v));
            await service.ExecuteAsync(new BackupJob
            {
                BackupSetId = rig.SetId, TargetDirectory = dst, TierSets = [ Keep(null) ],
                Sources = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ],
            }, dst, null, null, CancellationToken.None);
        }
        int Earlier() => Directory.EnumerateFiles(dst, "f.txt.v*", SearchOption.AllDirectories).Count();
        int before = Earlier();
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);
        bool idle = await WaitUntil(() => rig.Log.Count("Nothing to back up for") > 0, TimeSpan.FromSeconds(60));
        bool removed = await WaitUntil(() => rig.Log.Count("2 earlier version(s) its retention settings no longer keep were removed") > 0, TimeSpan.FromSeconds(20));
        Check(before == 3 && idle && removed && Earlier() == 1 && rig.Log.Count("Backup completed for") == 0,
            $"C22 a full backup with nothing to back up removes the versions that expired ({before} earlier, then {Earlier()}; idle {idle}, said {removed})");
        File.WriteAllText(Path.Combine(src, "f.txt"), new string('w', 200));
        bool said = await WaitUntil(() => rig.Log.Count("1 earlier version(s) its retention settings no longer keep were removed") > 0, TimeSpan.FromSeconds(150));
        Check(said && Earlier() == 1 && rig.Log.Count("Continuous backup for") > 0,
            $"C22 and a continuous backup says what it removed ({Earlier()} earlier, said {said})");
        await rig.DisposeAsync();
    }

    // C20 -------------------------------------------------------------------
    // The sets are read at the top of a pass, and one set's backup can hold the
    // pass for hours. What was saved meanwhile about the set whose turn comes next
    // must count when it comes.
    {
        string dir = Path.Combine(root, "c20");
        void Configure(BackupSet set, string name)
        {
            string src = Path.Combine(dir, name);
            Directory.CreateDirectory(src);
            for (int i = 0; i < 3000; i++)
                File.WriteAllText(Path.Combine(src, $"f{i:D5}.txt"), name + i);
            set.Name = name;
            set.SourceSelections = [ new SourceSelection { Path = src, IsDirectory = true, IsSelected = true } ];
            set.SourceRoots = [src];
            set.JobOptions!.TargetDirectory = src + "-dst";
        }
        var rig = await Rig.CreateAsync(Path.Combine(dir, "catalog.db"), stampedSetIds, s => Configure(s, "c20-a"));
        await rig.AddSetAsync(stampedSetIds, s => Configure(s, "c20-b"));
        rig.Destination.Connected = true;
        await rig.Worker.StartAsync(CancellationToken.None);

        // Whichever goes first; the other is switched off while it copies.
        bool Started(string name) => rig.Log.Count($"Starting backup for \"{name}\"") > 0;
        await WaitUntil(() => rig.Log.Count("Plan for") > 0, TimeSpan.FromSeconds(60));
        string first = Started("c20-a") ? "c20-a" : "c20-b", second = first == "c20-a" ? "c20-b" : "c20-a";
        var other = (await rig.Repo.GetAllBackupSetsAsync()).Single(s => s.Name == second);
        bool inTime = !Started(second);
        other.JobOptions!.Schedule!.Enabled = false;
        await rig.Repo.UpdateBackupSetMetadataAsync(other);
        bool done = await WaitUntil(() => rig.Log.Count($"Backup completed for \"{first}\"") > 0, TimeSpan.FromSeconds(120));
        await Task.Delay(TimeSpan.FromSeconds(8));
        Check(inTime && done && !Started(second),
            $"C20 a set switched off while another's backup holds the pass is not backed up after it (in time {inTime}, done {done})");
        await rig.DisposeAsync();
    }
#endif
}

#if !OLD_CODE
// ---------------------------------------------------------------------------
// E. What the app is told
// ---------------------------------------------------------------------------

async Task PartE()
{
    Console.WriteLine("== E. What the app is told of the runs ==");
    string? Text(BackgroundRunBoard b, int set) => b.Running().SingleOrDefault(r => r.SetId == set)?.Text;

    var board = new BackgroundRunBoard();
    var waiting = board.WaitForRunAsync(CancellationToken.None);
    bool idle = !waiting.IsCompleted && board.Running().Count == 0;
    var run = board.Start(7);
    Check(idle && !waiting.Wait(100) && Text(board, 7) is null, "E1 a run that has reported nothing is not up");
    run.OnStep("Scanning source files...");
    Check(waiting.Wait(1000) && board.WaitForRunAsync(CancellationToken.None).IsCompleted
          && Text(board, 7) == "Scanning source files...",
        "E1 its first report puts it up, and wakes who waits for one");

    run.Report(new ScanProgress { CurrentDirectory = @"C:\src\docs", FilesFound = 1234 });
    Check(Text(board, 7) == $@"Scanning ({1234:N0} files found): C:\src\docs", $"E2 the scan names its folder ({Text(board, 7)})");
    run.Report(new BackupProgress { StatusMessage = "Checking files against the catalog", PhaseFilesDone = 3, PhaseFilesTotal = 9, CurrentFile = @"C:\src\c.txt" });
    Check(Text(board, 7) == @"Checking files against the catalog (3 of 9): C:\src\c.txt", $"E2 a check its count and file ({Text(board, 7)})");
    run.Report(new BackupProgress { CurrentFile = @"C:\src\a.txt", BytesTotalAll = 1000 });
    Check(Text(board, 7) == @"Backing up: C:\src\a.txt", $"E2 the copy its file ({Text(board, 7)})");
    run.Report(new BackupProgress { CurrentFile = @"C:\src\b.txt", BytesTotalAll = 1000, OverallPercentage = 37.4, CurrentFileActivity = "Checking for duplicates" });
    Check(Text(board, 7) == @"Checking for duplicates (37%): C:\src\b.txt", $"E2 and how far the run has got ({Text(board, 7)})");
    run.Report(new BackupProgress { CurrentFile = @"C:\src\b.txt", BytesTotalAll = 1000, OverallPercentage = 99.7 });
    Check(Text(board, 7) == @"Backing up (99%): C:\src\b.txt", $"E2 without saying 100% before the end ({Text(board, 7)})");
    run.Report(new BackupProgress { CurrentFile = @"C:\src\b.txt", BytesTotalAll = 1000, OverallPercentage = 37.4, CurrentFileActivity = "Checking for duplicates" });
    run.Report(new BackupProgress { Advisory = "slow" });
    Check(Text(board, 7) == @"Checking for duplicates (37%): C:\src\b.txt", "E2 an advisory changes nothing");

    run.Report(new BackupProgress { StatusMessage = "Finalizing..." });
    bool notAtOnce = Text(board, 7)!.EndsWith("b.txt");
    await Task.Delay(1200);
    Check(notAtOnce && Text(board, 7) == "Finalizing...", "E3 a step that names no file replaces the file only once it lasts");
    // Worded for a run in the app; in the Worker, the app is who has the lock.
    run.Report(new BackupProgress { StatusMessage = DirectoryBackupService.WaitingForOtherWriterMessage });
    Check(Text(board, 7) == "Waiting for the app to finish with this set", $"E3 waiting for the app says so ({Text(board, 7)})");

    var second = board.Start(8);
    second.Report(new BackupProgress { CurrentFile = @"C:\other\x.txt" });
    Check(board.Running().Count == 2, "E4 each set has its own");
    second.Dispose();
    second.Dispose();
    bool lingers = Text(board, 8) == @"Backing up: C:\other\x.txt";
    await Task.Delay(2300);
    Check(lingers && Text(board, 8) is null && Text(board, 7) is not null, "E4 one that ended stays up a moment, naming its last file, then goes");
    var third = board.Start(9);
    third.OnStep("Applying retention rules...");
    third.Dispose();
    Check(Text(board, 9) is null, "E4 one that named no file goes at once");
    run.Dispose();

    // Over the pipe. A file name can hold what no text can.
    string pipe = BackgroundRunPipe.Name + ".test-" + Guid.NewGuid().ToString("N");
    var told = new ConcurrentQueue<IReadOnlyList<BackgroundRun>>();
    using var stopFollowing = new CancellationTokenSource();
    var following = BackgroundRunPipe.FollowAsync(told.Enqueue, stopFollowing.Token, pipe);
    await Task.Delay(500);
    Check(told.IsEmpty, "E5 with no service running, nothing is said");
    using (var stopServing = new CancellationTokenSource())
    {
        var errors = new ConcurrentQueue<Exception>();
        var served = new BackgroundRunBoard();
        var serving = BackgroundRunPipe.ServeAsync(served.Running, served.WaitForRunAsync, stopServing.Token, errors.Enqueue, pipe);
        bool found = await WaitUntil(() => told.LastOrDefault() is { Count: 0 }, TimeSpan.FromSeconds(12));
        Check(found, "E5 a service that starts later is found, running nothing");
        var over = served.Start(5);
        string odd = "C:\\src\\caf\u00E9 \"q\" \uD83D\uDE00 \uD800.txt";
        over.OnFile("Backing up", odd);
        bool heard = await WaitUntil(() => told.LastOrDefault() is [{ SetId: 5 } r] && r.Text.StartsWith("Backing up: C:"), TimeSpan.FromSeconds(3));
        Check(heard && told.Last()[0].Text.Contains("caf\u00E9 \"q\" \uD83D\uDE00"), $"E5 a run is told as it starts ({told.LastOrDefault()?.FirstOrDefault()?.Text})");
        for (int i = 0; i < 100_000; i++)
            over.OnFile("Backing up", $@"C:\src\{i}.txt");
        int before = told.Count;
        for (int i = 0; i < 40; i++)
        {
            over.OnFile("Backing up", $@"C:\src\later{i}.txt");
            await Task.Delay(50);
        }
        int updates = told.Count - before;
        Check(updates is >= 2 and <= 7, $"E6 at the display's pace, whatever the files' ({updates} updates in two seconds)");
        stopServing.Cancel();
        await serving;
        bool cleared = await WaitUntil(() => told.LastOrDefault() is { Count: 0 }, TimeSpan.FromSeconds(3));
        Check(cleared && errors.IsEmpty, $"E7 a service that stops leaves nothing up ({errors.Count} errors)");
    }
    stopFollowing.Cancel();
    await following;
}

// ---------------------------------------------------------------------------
// D. HeldFileRetries
// ---------------------------------------------------------------------------

void PartD()
{
    Console.WriteLine("== D. HeldFileRetries ==");
    var t0 = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
    var delays = HeldFileRetries.Delays;
    // What a run failed: each path, and whether another program held it.
    Dictionary<string, bool> Failed(params (string Path, bool Held)[] files) =>
        files.ToDictionary(f => f.Path, f => f.Held, StringComparer.OrdinalIgnoreCase);
    const string a = @"C:\src\a.doc", b = @"C:\src\b.doc", c = @"C:\src\c.doc";

    var r = new HeldFileRetries();
    var first = r.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    Check(r.DueUtc(a) == t0 + delays[0] && first.Tries.Single() is { Held: true, Chronic: false } t1 && t1.Delay == delays[0],
        $"D1 held once, a file is tried again after {delays[0]}");
    // Each try fails at the time it falls due.
    var times = new List<TimeSpan?> { r.DueUtc(a) - t0 };
    for (int i = 1; i < delays.Count; i++)
    {
        var tried = r.DueUtc(a)!.Value;
        r.Record([a], Failed((a, true)), stoppedEarly: false, tried);
        times.Add(r.DueUtc(a) - tried);
    }
    Check(times.SequenceEqual(delays.Select(d => (TimeSpan?)d)),
        $"D2 held again, after each delay in turn ({string.Join(", ", times)})");
    var last = r.Record([a], Failed((a, true)), stoppedEarly: false, r.DueUtc(a)!.Value);
    Check(r.DueUtc(a) is null && r.IsGivenUp(a) && last.GivenUp.Single() == (a, false),
        $"D3 held at all {delays.Count + 1} tries, it is given up");
    r.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    Check(r.DueUtc(a) is null, "D4 given up, a run that finds it held again schedules nothing");
    r.Changed(a);
    var again = r.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    Check(r.DueUtc(a) == t0 + delays[0] && !r.IsGivenUp(a) && again.Tries.Single().Chronic,
        "D4 but a change starts its tries over, now marked as a file held before");

    var s5 = new HeldFileRetries();
    s5.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    s5.Record([a], Failed(), stoppedEarly: false, t0);
    Check(s5.DueUtc(a) is null, "D5 a run that gets through it ends its tries");

    var s6 = new HeldFileRetries();
    s6.Record([b], Failed((b, true)), stoppedEarly: false, t0);
    s6.Record([b], Failed((b, true)), stoppedEarly: false, t0);
    s6.Changed(b);
    Check(s6.DueUtc(b) is null, "D6 a change of a held file drops its scheduled try");
    s6.Record([b], Failed((b, true)), stoppedEarly: false, t0);
    Check(s6.DueUtc(b) == t0 + delays[0], "D6 and a run that then fails it starts its tries over");

    var s7 = new HeldFileRetries();
    s7.Record([b, c], Failed((b, true), (c, true)), stoppedEarly: false, t0);
    s7.Record([b, c], Failed((c, true)), stoppedEarly: true, t0);
    Check(s7.DueUtc(b) == t0 + delays[0], "D7 a run stopped by a full destination ends no file's tries");
    s7.Record([b, c], Failed((c, true)), stoppedEarly: false, t0);
    Check(s7.DueUtc(b) is null && s7.DueUtc(c) is not null, "D7 one that got through all its files ends those it did not fail");

    var s8 = new HeldFileRetries();
    s8.Record([b], Failed((b, true)), stoppedEarly: false, t0);
    s8.Record([c], Failed(), stoppedEarly: false, t0);
    Check(s8.DueUtc(b) == t0 + delays[0], "D8 a run leaves the tries of the files it did not try");

    var s9 = new HeldFileRetries();
    s9.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    var t9 = t0 + TimeSpan.FromMinutes(5);
    s9.Postpone([a, b], t9);
    Check(s9.DueUtc(a) == t9 + delays[0] && s9.DueUtc(b) is null,
        "D9 a run that throws puts a scheduled try off by its delay, and schedules no other");
    var t9b = t9 + delays[0];
    s9.Record([a], Failed((a, true)), stoppedEarly: false, t9b);
    Check(s9.DueUtc(a) == t9b + delays[1], "D9 without counting it as a failure");

    var s10 = new HeldFileRetries();
    s10.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    var t10 = t0 + delays[0];
    var other = s10.Record([a, b], Failed((a, false), (b, false)), stoppedEarly: false, t10);
    Check(s10.DueUtc(a) == t10 + delays[1] && s10.DueUtc(b) is null && other.Tries.Single() is { Held: false },
        "D10 a scheduled file failing otherwise (its destination gone) is tried again; one never held is not");

    var s11 = new HeldFileRetries();
    s11.Record([a, b], Failed((a, true), (b, true)), stoppedEarly: false, t0);
    s11.Record([b], Failed((b, true)), stoppedEarly: false, t0 + delays[0]);
    Check(s11.Due(t0 + delays[0]).SequenceEqual([a]) && s11.NextDueUtc(_ => true) == t0 + delays[0]
          && s11.NextDueUtc(p => p != a) == t0 + delays[0] + delays[1],
        "D11 Due and NextDueUtc say which tries fall due when, of the files asked about");
    s11.Remove(a);
    Check(s11.DueUtc(a) is null, "D12 a file no longer the set's is forgotten");

    var s13 = new HeldFileRetries();
    s13.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    var early = s13.Record([a], Failed((a, true)), stoppedEarly: false, t0 + TimeSpan.FromSeconds(5));
    Check(s13.DueUtc(a) == t0 + delays[0] && early.Tries.Count == 0,
        "D13 a failure before its try falls due (a scan's, another run's) leaves the try as it is");
    s13.Record([a], Failed((a, true)), stoppedEarly: false, t0 + delays[0]);
    Check(s13.DueUtc(a) == t0 + delays[0] + delays[1], "D13 and the try, failing, counts");

    // A long scan, begun before the try fell due and recorded after: judged by
    // when it began, so it is not the try.
    var s14 = new HeldFileRetries();
    s14.Record([a], Failed((a, true)), stoppedEarly: false, t0);
    var late = s14.Record([a], Failed((a, true)), stoppedEarly: false,
        t0 + TimeSpan.FromMinutes(2), startedUtc: t0 + TimeSpan.FromSeconds(1));
    Check(late.Tries.Count == 0 && s14.DueUtc(a) == t0 + TimeSpan.FromMinutes(2) + delays[0],
        "D14 a run begun before the try fell due is judged by its start, however long it took, "
        + "and the try that fell due meanwhile is put off by its delay, not run at once");
}
#endif

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

static BackupSet NewSet(string name, string sourceRoot) => new()
{
    Name = name,
    SourceRoots = [sourceRoot],
    CreatedUtc = DateTime.UtcNow,
    DefaultMediaType = MediaType.Directory,
    SourceSelections = [ new SourceSelection { Path = sourceRoot, IsDirectory = true, IsSelected = true } ],
    JobOptions = new JobOptions
    {
        TargetDirectory = sourceRoot + "-dst",
        Schedule = new BackupSchedule { Enabled = true, Mode = ScheduleMode.Continuous, PollIntervalSeconds = 5 },
    },
};

static IEnumerable<SourceSelection> Flatten(IEnumerable<SourceSelection> nodes)
{
    foreach (var n in nodes)
    {
        yield return n;
        foreach (var c in Flatten(n.Children))
            yield return c;
    }
}

static string? FindFile(string dir, string name)
{
    try
    {
        return Directory.EnumerateFiles(dir, name, SearchOption.AllDirectories).FirstOrDefault();
    }
    catch (DirectoryNotFoundException)
    {
        return null;
    }
}

/// <summary>
/// How long a file let go waits for its retry: the delay of the try it was
/// given last, and some. A run that finds it held before that try is due (the
/// reconciling scan the watcher fallback starts just after the first, the
/// harness not being elevated for the journal) leaves the try as it is.
/// </summary>
static TimeSpan UntilLastTry(Rig rig)
{
    string? last = rig.Log.Last("trying again in ");
    var delay = last is not null
                && TimeSpan.TryParse(last[(last.LastIndexOf("trying again in ", StringComparison.Ordinal) + 16)..].TrimEnd('.'), out var d)
        ? d
        : HeldFileRetries.Delays[0];
    return delay + TimeSpan.FromSeconds(45);
}

static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan timeout)
{
    var end = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < end)
    {
        if (condition()) return true;
        await Task.Delay(250);
    }
    return condition();
}

/// <summary>Random selection trees over a small namespace, and every path in it.</summary>
static class RandomTrees
{
    private static readonly string[] Names = ["a", "debug", "b"];
    private const string Root = @"R:\r";

    /// <summary>A random tree rooted at R:\r: any state, any auto-include flag,
    /// files, an occasional expanded folder, and now and then a file listed two
    /// levels down without its folder.</summary>
    public static List<SourceSelection> Generate(Random rng) => [Dir(rng, Root, 0)];

    private static SourceSelection Dir(Random rng, string path, int depth)
    {
        var node = new SourceSelection
        {
            Path = path, IsDirectory = true,
            IsSelected = rng.Next(3) switch { 0 => true, 1 => false, _ => null },
            AutoIncludeNewSubdirectories = rng.Next(2) == 0,
            IsExpanded = rng.Next(8) == 0,
        };
        if (depth < 3)
        {
            foreach (var n in Names)
                if (rng.Next(2) == 0) node.Children.Add(Dir(rng, $@"{path}\{n}", depth + 1));
            if (rng.Next(3) == 0)
                node.Children.Add(new SourceSelection { Path = $@"{path}\f.txt", IsDirectory = false, IsSelected = rng.Next(2) == 0 });
            if (rng.Next(6) == 0)
                node.Children.Add(new SourceSelection { Path = $@"{path}\debug\g.txt", IsDirectory = false, IsSelected = true });
        }
        return node;
    }

    /// <summary>Every folder to depth 4 under R:\r, and two files in each.</summary>
    public static List<string> Probes()
    {
        var probes = new List<string>();
        void Add(string dir, int depth)
        {
            probes.Add(dir);
            probes.Add($@"{dir}\f.txt");
            probes.Add($@"{dir}\g.txt");
            if (depth == 4) return;
            foreach (var n in Names) Add($@"{dir}\{n}", depth + 1);
        }
        Add(Root, 0);
        return probes;
    }

    public static int UncoveredByWatchRoots(List<SourceSelection> tree, List<string> probes)
        => UncoveredByWatchRoots(tree, probes, out _);

    /// <summary>How many probes the tree includes that lie under none of its
    /// watch roots (<see cref="SourceSelection.CollectSelectedRoots"/>).</summary>
    public static int UncoveredByWatchRoots(List<SourceSelection> tree, List<string> probes, out string? example)
    {
        var roots = SourceSelection.CollectSelectedRoots(tree);
        int uncovered = 0;
        example = null;
        foreach (var p in probes)
        {
            if (!SourceSelection.IsPathIncluded(tree, p))
                continue;
            bool covered = roots.Any(r => p.Equals(r, StringComparison.OrdinalIgnoreCase)
                                          || p.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
            if (!covered)
            {
                uncovered++;
                example ??= p;
            }
        }
        return uncovered;
    }
}

/// <summary>A Worker on its own temp catalog, with fakes it can be driven through.</summary>
sealed class Rig
{
    public required SqliteCatalogRepository Repo { get; init; }
    public required CountingCatalog Catalog { get; init; }
    public required SwitchableDestination Destination { get; init; }
    public required SwitchableSources Sources { get; init; }
    public required ListLogger<BackupWorker> Log { get; init; }
    public required BackupWorker Worker { get; init; }
    public required int SetId { get; init; }
#if !OLD_CODE
    public required BackgroundRunBoard Board { get; init; }
#endif

    /// <summary>
    /// Create a catalog holding one continuous set, configured by <paramref name="configure"/>,
    /// and a Worker over it. Set ids start far above any real set's, because the
    /// Worker keeps its full-scan stamps in the real ProgramData folder; the ids are
    /// added to <paramref name="stampedSetIds"/> so the caller can delete them.
    /// </summary>
    public static async Task<Rig> CreateAsync(string catalogPath, List<int> stampedSetIds, Action<BackupSet> configure)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        var repo = new SqliteCatalogRepository(catalogPath);
        using (var conn = new SqliteConnection($"Data Source={catalogPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO sqlite_sequence(name, seq) VALUES ('BackupSets', $seq)";
            cmd.Parameters.AddWithValue("$seq", 900_000 + Random.Shared.Next(90_000));
            cmd.ExecuteNonQuery();
        }

        var set = Template();
        configure(set);
        set = await repo.CreateBackupSetAsync(set);
        stampedSetIds.Add(set.Id);

        var (proxy, counter) = CountingCatalog.Wrap(repo);
        var destination = new SwitchableDestination();
        var sources = new SwitchableSources(new SourceResolver(new Win32VolumeResolver()));
        var log = new ListLogger<BackupWorker>();
        var service = new DirectoryBackupService(repo, new FileScanner(repo), new VersionRetentionService(repo));
#if OLD_CODE
        var worker = new BackupWorker(log, proxy, service, destination, sources);
#else
        var board = new BackgroundRunBoard();
        var worker = new BackupWorker(log, proxy, service, destination, sources, board);
#endif

        return new Rig
        {
            Repo = repo, Catalog = counter, Destination = destination, Sources = sources,
            Log = log, Worker = worker, SetId = set.Id,
#if !OLD_CODE
            Board = board,
#endif
        };
    }

    /// <summary>A continuous set with a 5 s poll, before the test configures it.</summary>
    private static BackupSet Template() => new()
    {
        Name = "idle-test",
        CreatedUtc = DateTime.UtcNow,
        DefaultMediaType = MediaType.Directory,
        JobOptions = new JobOptions
        {
            Schedule = new BackupSchedule { Enabled = true, Mode = ScheduleMode.Continuous, PollIntervalSeconds = 5 },
        },
    };

    /// <summary>Add another set to the catalog; call before starting the Worker.</summary>
    public async Task AddSetAsync(List<int> stampedSetIds, Action<BackupSet> configure)
    {
        var set = Template();
        configure(set);
        set = await Repo.CreateBackupSetAsync(set);
        stampedSetIds.Add(set.Id);
    }

    public async Task DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Worker.StopAsync(stop.Token);
        Worker.Dispose();
        Repo.Dispose();
    }
}

/// <summary>Forwards to a real catalog and counts calls by method name.</summary>
public class CountingCatalog : DispatchProxy
{
    private ICatalogRepository _inner = null!;
    private readonly ConcurrentDictionary<string, int> _calls = new();

    public static (ICatalogRepository Proxy, CountingCatalog Counter) Wrap(ICatalogRepository inner)
    {
        var proxy = Create<ICatalogRepository, CountingCatalog>();
        var counter = (CountingCatalog)(object)proxy;
        counter._inner = inner;
        return (proxy, counter);
    }

    public int Count(string method) => _calls.TryGetValue(method, out int n) ? n : 0;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _calls.AddOrUpdate(targetMethod!.Name, 1, (_, n) => n + 1);
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>Every set's destination, connected or not as the test says; when
/// connected, each set's own target directory.</summary>
sealed class SwitchableDestination : IDestinationResolver
{
    private int _calls;
    public volatile bool Connected;
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Applied to the options before answering, as a volume-identity backfill would be; true when it changed them.</summary>
    public Func<JobOptions, bool>? Mutate;

    public DestinationResolution Resolve(JobOptions options)
    {
        Interlocked.Increment(ref _calls);
        bool changed = Mutate?.Invoke(options) ?? false;
        return Connected
            ? new DestinationResolution(options.TargetDirectory, IsConnected: true, LetterChanged: false, options.TargetDirectory, MetadataChanged: changed)
            : new DestinationResolution(null, IsConnected: false, LetterChanged: false, options.TargetDirectory, MetadataChanged: false);
    }
}

/// <summary>The real source resolver, which can be made to throw.</summary>
sealed class SwitchableSources(ISourceResolver inner) : ISourceResolver
{
    private int _calls;
    public volatile bool Throw;
    public int Calls => Volatile.Read(ref _calls);

    public SourceResolution Resolve(BackupSet set)
    {
        Interlocked.Increment(ref _calls);
        if (Throw)
            throw new IOException("simulated failure");
        return inner.Resolve(set);
    }
}

/// <summary>Keeps every log message, and echoes warnings and errors.</summary>
sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public int Count(string fragment)
        => _entries.Count(e => e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    /// <summary>The last message containing <paramref name="fragment"/>, or null.</summary>
    public string? Last(string fragment)
        => _entries.LastOrDefault(e => e.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase)).Message;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        string message = formatter(state, exception);
        _entries.Enqueue((logLevel, message));
        if (Environment.GetEnvironmentVariable("IDLE_TEST_VERBOSE") == "1" || logLevel >= LogLevel.Error)
            Console.WriteLine($"       [{logLevel}] {message}");
    }
}

static class Io
{
    [StructLayout(LayoutKind.Sequential)]
    public struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static IoCounters Counters()
    {
        GetProcessIoCounters(GetCurrentProcess(), out var c);
        return c;
    }
}
