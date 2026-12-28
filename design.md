# Lithic Backup — design

Companion to `README.md` (which describes features from the user's side) and
`known-issues.md` (open bugs and tech debt, plus write-ups of fixed ones worth
remembering). This file records **how the pieces fit together and which
invariants a change has to respect** — read it before making a change whose
effects might not stay inside the file you're editing.

## Projects

```
LithicBackup.sln
├── LithicBackup.Core            Models, interfaces, exceptions. No I/O.
├── LithicBackup.Infrastructure  File scanning, dedup engines, IMAPI2 disc
│                                burning, the SQLite catalog
├── LithicBackup.Services        Backup orchestration, restore, retention,
│                                directory backup, planning, consolidation
├── LithicBackup                 WPF desktop application (GUI)
└── LithicBackup.Worker          Windows Service for scheduled/continuous runs
```

`src\Directory.Build.props` holds the single `<Version>` every project under
`src\` inherits; `installer\build-installer.ps1` reads the same value, so the MSI
`ProductVersion` cannot drift from the assembly version. See `CLAUDE.md`.

Every project targets .NET 10 (`net10.0-windows`), as do the harnesses under
`tools\`. The installer's custom action alone targets .NET Framework 4.7.2, which
Windows Installer hosts (`installer\CustomActions`). The MSI publishes the app
self-contained, so users need no .NET runtime. Packages float within their .NET 10
servicing line (`10.0.*`), with `Microsoft.Data.Sqlite.Core` referenced directly so
that range governs it. The root `Directory.Build.targets` makes NU1603 an error in
every project, harnesses included: a restore that cannot get the versions asked for
fails rather than taking another major version (known-issues.md, "the Sqlite package
could change major version"). It is a `.targets` file because a harness may opt
out of `Directory.Build.props` (below) but must not opt out of this.

`tools\` holds stand-alone console harnesses (this project has no unit-test
project — measurement and verification live there). `src\Directory.Build.props`,
which stamps the shipping version, is not on their search path; some also set
`ImportDirectoryBuildProps=false`, which would keep a props file added to the root
off them too. `tools\Directory.Build.targets` imports the root one, which it would
otherwise hide, and compiles the code the harnesses share (`tools\Shared`) into
every one of them.

**A harness removes its scratch folder, and checks that it did.** Each run makes
its own (`ScratchFolder.Create`, under `%TEMP%`, named for the harness and its
process) and ends with `Check(ScratchFolder.Delete(root), ...)`, after disposing
every catalog it opened there: an open SQLite file keeps the folder, and a delete
whose failure is swallowed left hundreds of folders behind, one per run. A run
that throws or is killed leaves its folder; the next run of the same harness
removes the folders whose process is gone. `Delete` refuses any folder `Create`
did not make, and never follows a junction out of one.

**A harness that constructs `App` must set `App.SkipStartupForTests` first.**
WPF's `Application` constructor queues `OnStartup` for the first dispatcher pump,
`Run()` or not, and `App.OnStartup` starts the entire application: the
single-instance lock, the real catalog, a main window, a tray icon, background
monitors, an update check. `tools\editor_save_test` ran a second, full Lithic Backup
that way for a whole session before it came to light. With the real app already
open, the harness's copy woke that window and shut the harness down.

**A harness that runs a backup must give it a real set.** Since the catalog split
into per-set databases, the file-dedup index lives in the set's own database. A
`BackupJob` with `BackupSetId = null` backs up without deduplicating anything, and
reports no error. `dir_dedup_test` and `dedup_estimate_test` failed on every
dedup check for that reason alone while dedup itself worked. The app never runs a
backup without a set.

## Two processes, one dataset

The GUI and the Worker service are separate processes that share the catalog and
the machine-global settings. Anything that changes shared on-disk state must work
when the other process is running.

* **Shutdown handshake.** An MSI upgrade cannot kill either process (integrity
  levels), so it *asks*: `SignalLithicShutdown` sets a named event each listens
  on. GUI: `Global\LithicBackup.Shutdown`, falling back to the session-local
  `LithicBackup.Shutdown` (`App.xaml.cs`). Worker:
  `Global\LithicBackup.Worker.Shutdown` (`ShutdownSignalListener.cs`). The GUI is
  tried on `Global\`, then `Session\<n>\` for each running GUI's session, then the
  bare name, so the handshake also reaches GUIs older than the fix. The action
  itself runs impersonated as the invoking user in that user's session.
  **The action cannot load at all without
  `installer\CustomActions\CustomAction.config`** — that file was missing from
  1.0.11 through 1.0.55, so this whole mechanism was silently dead. Full reasoning
  in `CLAUDE.md`.
* **Settings come in two kinds, in two files.** `MachineSettings` govern backups
  (memory budget, disc staging, continuous timing), so the Worker must see them:
  one file, `C:\ProgramData\LithicBackup\settings.json`, beside the catalog for the
  same reason the catalog is there. A new setting the Worker uses goes here, and
  must be meaningful (or harmless) in a service with no UI. `UserSettings` are one
  user's app preferences (prompts, update checks, layout), in that account's
  `%LOCALAPPDATA%`; the Worker, as LocalSystem, would read the system profile's
  copy, so nothing it needs may live there.
  * **Only the app writes the machine file, and replaces it in one step**
    (`AtomicFile.TryReplace`: a rename with POSIX semantics), flushed to the disk
    first and from a temporary file of its own, so no reader sees part of one,
    even after a crash, and two saves at once cannot mix. An ordinary replacing
    move fails while any handle has the file open, and a virus scanner opens each
    new file: back-to-back saves under a reader failed after a second of retries.
    The POSIX rename goes through while handles that share delete access are
    open; the readers here share it and copy the bytes out before parsing.
  * **Read it where it is used, never from a copy kept since startup**: another
    account's app may have saved since, and a Worker pass can run backups for
    hours. The Worker and the GUI's job building read through a
    `MachineSettingsReader`, refreshed before each job: one file-time query when
    nothing changed. The settings dialog reads the file when it opens, saves this
    user's preferences whatever becomes of the shared file, saves the shared one
    off the UI thread, and gives Windows' reason if that fails.
  * **An unreadable file is not the defaults.** `TryLoad` tells a missing file
    (the defaults apply) from one that cannot be read; the reader then keeps the
    settings it last read, the Worker logs it and the GUI's status line shows it,
    once each, and the next look tries again.
  * **A running backup follows the file, not the defaults** (`LiveMemoryPolicy`):
    it keeps the job's own memory budget until the file is written after that
    budget was read. The job carries that write time
    (`BackupJob.MemoryBudgetWrittenUtc`), so a save made while it was being
    planned, which can take minutes, is followed from the run's first look.
  * **The app carries the machine settings over once**, on its first start without
    the machine file, from its own per-user file, where they used to be kept under
    the same names; with several accounts, the first to start wins. The Worker
    never seeds the file: its per-user file is the system profile's, which nothing
    writes. `UserSettings` writes back fields it does not know, so the old ones
    survive a carry-over that failed, to be tried at the next start; once the
    machine file exists the app drops them, so they cannot come back, however old,
    if it is ever deleted. A save also deletes temporary files a crash left more
    than a minute ago.
  * **Widening the shared folder's ACL changes nothing when it is already
    widened.** Setting it makes Windows re-apply the inherited part to every file
    beneath, and it runs at every start and every settings save.
* **Writes to a set take turns, and the Worker gives way.** Every write to a set's
  database first takes a cross-process lock file (`set-<id>.db.writelock`,
  `SqliteSetDatabase.AcquireCrossProcessWriteAsync`). A waiter polls every 25 ms.
  A backup holds the lock for a whole commit batch (500 files, a file of 100 MB
  or more, or 30 s: see "A copy is recorded only once it is on the disk") and
  takes it back within microseconds of releasing it. So the Worker's
  continuous run used to shut the GUI out for as long as it lasted: hours on a
  large one, with the GUI's backup showing its previous status throughout. A
  waiter now leaves `set-<id>.db.writelock.wait-<pid>`, refreshed each second. The
  Worker (`SqliteCatalogRepository.YieldWritesToWaitingProcesses`, set in its
  `Program.cs`) steps aside at its next acquisition while a fresh marker from
  another process exists. It ignores markers more than 5 s old and gives way for
  at most 2 minutes at a time. Nor does it make the waiter sit out the rest of
  its batch: a run asks `ShouldGiveWayToWaitingWriter` between files, at most
  every quarter second, and commits and steps aside when it is told to
  (`GiveWayIfWaitedForAsync`). A waiter gets in after the file being copied
  (`write_lock_fairness_test` §4). The GUI never gives way, so the backup the
  user is watching goes first. `BeginTransactionAsync`'s `onWaitingForOtherProcess`
  lets a backup say that it is waiting.
* **The Worker flushes volumes for the app.** Making a backup's copies durable
  before a commit takes flushing the destination's volume, which only an elevated
  process may do; the app asks the Worker over `\\.\pipe\LithicBackup.FlushVolume`,
  and falls back to flushing file by file when nobody answers. See "A copy is
  recorded only once it is on the disk".
* **The Worker tells the app what it is backing up.** Its runs are not the app's,
  so a set being backed up in the background showed nothing on its row. The app
  now listens on `\\.\pipe\LithicBackup.BackgroundRuns` (`BackgroundRunPipe`; both
  pipes are served by `LocalPipeServer`) and shows each run at the end of the
  row's status line (`BackupSetRowViewModel.ServiceRunText`).
  * The runs report to `BackgroundRunBoard` as they would to a progress panel,
    at every file. The server reads the board at the `ProgressCadence` and sends
    a line only when it changed; with nothing running, or nobody listening, it
    waits and costs nothing. Not a file beside the catalog, which would be
    written twice a second for as long as a backup lasts, each write a record in
    the journal the Worker reads.
  * Most continuous backups copy a file or two in well under a second. So a run
    stays on the board for two seconds after it ends, naming its last file, and a
    step that names no file ("Finalizing...") replaces the file only once it has
    lasted a second.
  * The line wraps, and grows by a line when a path needs one, then keeps that
    height until the run ends (`Behaviors.KeepHeight`). Setting two lines aside
    would move every row below it at the start and end of each run.
* **Opening a set must not need the write lock.** Every process runs
  `SetSchema.sql` when it first opens a set, while the other may be mid-run. So
  the script is `CREATE ... IF NOT EXISTS` only, which is a no-op on an existing
  database and needs no write lock. The `SchemaVersion` row is inserted by the
  constructor only when missing. An `INSERT` takes the write lock even when it
  inserts nothing, and it made an open wait on the Worker, failing after the
  30 s busy timeout.

## Persistent stores

Three SQLite databases, with very different roles. Confusing them is the main
hazard when touching storage code.

| File | Location | Role | Losable? |
|---|---|---|---|
| `catalog.db` + `sets\set-<id>.db` | `C:\ProgramData\LithicBackup` | **Real data.** What has been backed up, where, in what form, at what version. | **No** — losing it means the backup can't be restored or extended incrementally |
| `sizecache.db` | `%LOCALAPPDATA%\LithicBackup` | Per-directory sizes, for the source tree | Yes — pure cache |
| `filehashcache.db` | same | Per-file SHA-256, keyed by path+size+mtime | Yes — pure cache |

**The catalog is shared, the caches are per-user.** The catalog sits under
`CommonApplicationData` (`CatalogLocation.RootDirectory`) because the GUI and the
Worker service must see the *same* one; when both used `LocalApplicationData` the
service, running as LocalSystem, quietly kept its own. `Resolve()` migrates a
pre-existing per-user catalog on first run, and `IsInsideAppDataDirectory` makes
the backup engine skip that whole directory unconditionally — the databases are
open for writing by the running process, so backing them up both wastes space and
fails on file locks.

### A trimmed projection must not reach a whole-row writer

`GetActiveFilesForClassificationAsync` loads five columns per row so Cleanup's
scan can hold millions of them in memory. `UpdateFileRecordAsync` writes
thirteen. Feed the first into the second and every column the reader skipped is
silently overwritten with a default: `Hash` blanked, the
IsZipped/IsSplit/IsDeduped/IsFileRef flags cleared — those are how restore knows
a file's storage form — and `Version` set to 1, because `FileRecord.Version`
defaults to 1 rather than 0 and so reads as plausible instead of empty.

Cleanup's purge did exactly this. It never corrupted anything only because
`DiscId` defaults to 0 and file writes route to a set database via the disc's
owner, so disc 0 threw before any SQL ran. That is luck, not design — the visible
symptom was a cleanup that always failed, and the invisible one would have been a
catalog quietly rewritten.

**Either return a type the whole-row writer cannot accept, or give the caller a
column-specific write.** The purge only ever meant "tombstone these rows", so it
now calls `MarkFileRecordsDeletedByIdsAsync`, which sets `IsDeleted` by id and
touches nothing else. Trimming a read is a local optimisation with a non-local
blast radius: the question is never "does this caller read the column", it is
"does anything downstream write it back".

### The catalog is a master plus one database per set

`catalog.db` is a small **master**: `BackupSets`, `DiscOwners` (which set owns
which disc), `UsnCursors` (per *volume*, not per set), and the schema version.
Each set's bulk records — its files — live in their own `sets\set-<id>.db`, so a
set's data can be dropped, copied, or repaired by the file, and one enormous set
does not slow queries for the others. `SqliteCatalogRepository` routes per-set
calls through `GetSet(id)` and holds `_masterGate` only for master work.

**The master still carries the pre-split tables**, and this is a live trap rather
than dead weight: `001_InitialSchema` creates `Discs`, `Files`, `FileChunks` and
`DeduplicationBlocks` in *every* catalog, new ones included, and `Discs` declares
`BackupSetId INTEGER NOT NULL REFERENCES BackupSets(Id)`. Any set old enough to
have rows there is anchored by a real foreign key.

Two rules follow, both learned from a set that could not be deleted at all:

* **Deleting a set must clear the legacy rows first**, children before parents
  (`FileChunks`/`DeduplicationBlocks` → `Files` → `Discs` → `DiscOwners` →
  `BackupSets`), all in one transaction. Miss them and the delete dies on
  `SQLite Error 19: FOREIGN KEY constraint failed`.
* **Drop `sets\set-<id>.db` only after that transaction commits.** The reverse
  order destroys data on failure: the file is already gone when the master delete
  throws, leaving a set that still appears in the list but has lost its entire
  catalog. Failing *after* the commit merely orphans a file, which is harmless —
  set ids come from `AUTOINCREMENT` and are never reused.

And a UI rule, because this stayed invisible for several attempts: **a delete
that fails must say so in a dialog.** The user confirmed a permanent, destructive
action in a modal dialog; answering Yes and watching the set reappear, with the
only explanation on a status line, reads as "delete is broken".

**Inside a set database, express "rows owned by this set" as a correlated
`EXISTS`, never as `DiscId IN (SELECT Id FROM Discs WHERE BackupSetId = ?)`.**
The IN-form reads like a cheap filter and is not one: SQLite materialises it into
a LIST SUBQUERY plus a bloom filter, which is a full `SCAN Discs` on *every
execution of the statement*. A cleanup running one such statement per source path
spent two days at 58 MB/s of reads against 0.2 MB/s of writes without finishing.
`Discs.Id` is `INTEGER PRIMARY KEY`, so `EXISTS (SELECT 1 FROM Discs d WHERE
d.Id = Files.DiscId AND d.BackupSetId = $setId)` is one rowid seek per candidate
row — measured **772x** faster — and it leaves the planner free to drive off
`SourcePath` rather than `DiscId`. Ordinary joins (`INNER JOIN Discs d ON
f.DiscId = d.Id`) were always fine; they resolve through the same rowid. Only the
IN-form is the trap.

Every disc in `set-<id>.db` does belong to that set, so the predicate is in
practice a tautology — **keep it anyway.** The invariant is relied on for *speed*,
never for *correctness*: enforced per row, a stray foreign disc row cannot widen
an `UPDATE`. And note that `IX_Discs_BackupSetId` — which the per-set schema was
missing although the master always had it — buys only **1.25x** on its own,
because the IN-form still materialises every id. It is worth having for genuine
`WHERE BackupSetId = ?` lookups; it is not a substitute for the rewrite.

The two caches are **derived state and must always be treated as such**: any
entry may be missing, stale, or wrong-but-validatable, and the code must recompute
rather than trust. That is what makes Settings ▸ Caches safe to offer.

### Cache design (`ViewModels\DirectorySizeCache`, `FileHashCache`, `CacheMaintenance`)

Both caches follow the same shape, and the shape matters:

* **On-demand point lookups, never a bulk load.** The key is the table's primary
  key, so a lookup is one index seek. Both classes previously read their whole
  table into a `Dictionary` up front; on a 538 MB database that cost ~6 s before
  the first directory could expand. Any future change that reintroduces
  "load everything first" reintroduces that stall — see the write-up in
  `known-issues.md`.
* **A bounded in-memory memo in front**, which caches *misses* as well as hits
  (a cold scan over never-hashed files would otherwise re-query for every one),
  dropped wholesale on overflow rather than evicted one at a time.
* **Writes buffered and flushed in batches**, held separately from the memo so
  dropping the memo can never lose a write.
* **Failure is not fatal.** If the database cannot be opened the cache degrades
  to a session-only memo. A cache must never fail a backup.
* **Keys are compared `Ordinal`**, matching SQLite's binary-collation primary
  key. A case-insensitive memo in front of a case-sensitive table would serve a
  remembered miss under the wrong casing.
* **Tables are `WITHOUT ROWID`.** A text primary key on a rowid table stores every
  path twice (table b-tree + automatic index); measured 34% larger on real data.
  Existing databases stay in the old layout until compacted.

**No single owner.** `SizeComputeScheduler` constructs its own
`DirectorySizeCache`, and one scheduler exists per open backup-set editor, so
several instances of the same cache can be live at once over one file. This is
why `CacheMaintenance` cannot notify owners directly and instead bumps a static
generation counter that every instance checks under its own lock
(`InvalidateLiveInstances`). **If you add another cache, it needs the same
counter**, or maintenance will leave it serving rows that no longer exist and
holding statements prepared against a dropped table.

**Automatic pruning is a bound, not a policy.** The background prune only fires
above 1 GiB of *used* bytes and evicts at random. Random is deliberate: there is
no recency column, and ordering by the primary key would evict the same
alphabetical prefix forever. Targeted cleanup is the user-driven compaction.

**Size gates must measure used bytes, not file bytes.** SQLite never shrinks a
file on delete (freed pages go to the freelist), so `page_count` alone as a loop
condition never terminates. Use `page_count - freelist_count`.

### A control belongs beside what it changes, and absent when there is nothing to change

Cleanup's "Categories per row" sat at the top of the page, above the scan
buttons. It was therefore the first thing visible on opening Cleanup — offering
to arrange results that did not exist yet — and once results did arrive it was
separated from them by the entire action grid. It now docks immediately above the
category cards and is hidden until there is at least one.

The trap in implementing that: `Categories` is populated by **two independent
paths** — the catalog scan builds its categories off-thread and assigns them
straight onto the collection, while the purge and edit paths go through
`RebuildCategories`. A `HasCategories` notification raised at one mutation site
would have left the control hidden after the *scan*, which is the case that
matters. Drive that kind of flag off `ObservableCollection.CollectionChanged`
rather than from each call site: a third path is easy to add and easy to forget.

### Text the app adds to a filename must not look like part of it

Cleanup disambiguates rows that share a filename by appending the backup time —
`config.yaml (backed up 2026-08-31 20:42)`. Concatenated into one string in one
colour, that reads as though the file were really called that. The annotation is
now a separate `OrphanedFileInfo.Annotation` / `OrphanedNodeViewModel.Annotation`
and is rendered in its own `Run` in `TextSecondaryBrush`.

**Keep it as data, not as a string the view pulls apart.** Sorting, searching and
copying a name should never need to know how to strip a suffix back off — and the
old form had already leaked into the sort: the tree ordered by `DisplayName` and
therefore by the appended timestamp, so the key is now `(DisplayName, Annotation)`
to reproduce it. `tools\cleanup_display_test` pins both halves: that name +
annotation still composes to the exact previous string, and that 500 shuffled row
sets order identically under the old and new keys.

The leading space belongs in `AnnotationDisplay`, not in whitespace between the
two `Run` elements. XAML collapses inter-element whitespace into a single space,
which works right up until someone reformats the file.

Volume displays (`E: (no label)`, `E: — MyDisc` in the Test Disc picker) are
deliberately *not* covered: a volume label is not a filename, and nothing there
risks being read as one.

### An inferred check must never promote a folder, and a stale copy must never be saved

Both halves were learned from the same set, twice, the second time costing a
1.2 TB copy of C:.

**Tristate promotion counts genuine selections only.** Under a partial folder with
auto-include-new on, the editor draws every unlisted child checked and flags it
`_isAutoIncludeDerived` — the scanner does cover them, so that display is right.
But a recompute that treats those inferred checks as selections promotes the
parent to *full*, and a full parent re-lists every child as an explicit selection
on the next open. Closing the editor used to save every time, so that was a
selection that widened itself with no clicks at all. (It no longer saves unasked
— see *The editor saves only when told to* — but the rule stands on its own: a
user who does click Save must not save a promotion they never made.)
`AllChildrenGenuinelySelected` is the rule:
a child counts toward promotion only if it is selected *and not derived*. This is
the view-model form of the model-level rule below; the 352ba73 revert removed the
model pass and left this one.

**A child's default follows coverage, not its parent's checkbox.** A folder saved
as *ticked, auto-include off, these children listed* backs up exactly the listed
children: for any folder with children, `IncludesUnlistedDescendants` looks only at
the auto-include flag, and the scanner treats ticked and partial alike. Turning
auto-include off on a ticked folder is the designed way to get this shape (its
current children are pinned so later ones stay out), and 1.3.1's promotion left
it behind on sets that never asked for it. `CreateChildNode` used to give every
unlisted child of a ticked folder the tick, unflagged, so `ToModel` wrote it out:
one open and close of the editor turned J:'s D:\ from 95 folders into all 309,
recycle bin included, and E:\ into every item on the drive down to `pagefile.sys`.
The restore now flags such a folder (`_unlistedChildrenExcluded`, from
`CoversListedChildrenOnly`), creates its unlisted children unticked, reads its
children at open even when it is collapsed, and reveals its checkbox only after
recomputing it from them. So it shows *partial* when anything unlisted is on disk,
and *ticked* with no flip on expand when nothing is. A click on the folder, or
on an ancestor whose push reaches it, is a whole-folder choice and clears the
flag. `CollectCoveredEntries` and `CollectSelectedRoots` descend into the same
shape instead of claiming the whole folder. Before this, adding a folder under
it never counted as "added", and the Worker watched the whole drive.

**A tick or an untick is about the whole folder, however deep it has been
opened.** `PropagateSelection` pushes either through every loaded descendant
(`IncludeSubtree` / `ExcludeSubtree`). Both release the narrower saved state
beneath. A collapsed folder restored from a saved entry is written back from that
entry verbatim (`ToModel`'s `_restoredModel` fallback, which keeps a never-opened
subtree lossless). Its deferred restore also re-applies that entry on first
expand. So a click that only changes the checkbox is lost. It shows, but the save
writes the old entry, and the next expand re-applies its exclusions. The tick used
to reach one level down and release
nothing, so a ticked folder could back up only part of itself. Orphan entries are
the exception to "release": they are turned into whole-folder ticks, not dropped,
because under auto-include off an unlisted entry is not covered. The clicked
folder's own release happens synchronously in the setter, because the push-down
runs later in a settle pass and an expand in between would re-apply the old
choices.

**Edit and back up from the catalog, not from memory.** A window that read a set
hours ago holds an old copy of it. `RefreshFromCatalogAsync` re-reads the set into
the *same* instance, because the row and every other holder share that
reference, and every GUI path that writes a set from memory calls it first: the
editor, a GUI backup (`RunIncrementalFlowAsync`), Change Destination and Remap
Source Drive. Without this, a selection corrected elsewhere is displayed stale and
then saved straight back — which happened within twelve minutes of a manual fix.
Standalone Largest Files goes one better and never writes its own copy at all: it
applies its change to a fresh read and writes that.

**Write only what you meant to change.** `UpdateBackupSetAsync` rewrites every
column from the object it is handed, selection included.
`UpdateBackupSetMetadataAsync` writes everything except `SourceSelectionJson`. A
caller that is recording a timestamp, a destination, a volume identity or an
exclusion pattern has no business carrying a selection with it — use the metadata
write. Reserve the full write for code whose purpose is to change the selection.
The same shape of bug was fixed for file rows earlier (a partial projection
reaching a whole-row writer); this is the backup-set version of it.

**Test the regression against the old code, not just the new.** The widening test
passes on the fix; what makes it worth keeping is that, with the fix reverted, it
reproduces the incident verbatim — `cycle 2 saves: FULL, 5 listed`. A test that
would also have passed on the bug proves nothing.

### The editor saves only when told to

Nothing done in the backup-set editor reaches the catalog until the user clicks
**Save**, or answers **Yes** when closing with unsaved changes. **Cancel**
discards the whole edit, confirming first only if something changed. Closing
with ✕ and no changes writes nothing; with changes it asks Save / Don't Save /
Cancel. A forced shutdown (installer, Windows ending the session) neither prompts
nor saves.

It used to auto-save every checkbox change 300 ms after it was made, and to save
on every close. No and Cancel therefore discarded nothing but settings, and any
stray click went straight to the catalog, where the Worker acts on it — one click
on the tick-box column's header while it is mixed selects every drive in full.

How it holds:

- **A private copy.** `StartEditFlow` edits `CloneBackupSet(shared)`, a deep copy
  made through the catalog's own JSON serialization, never the instance the
  row and `SelectedBackupSet` hold. A discarded edit therefore cannot linger in
  memory for some later metadata write to persist. After a save, `SaveAllAsync`
  copies what it wrote back into the shared instance.
- **One writer.** `SaveAllAsync` is the only place the editor writes the set. Its
  callers are the Save button, Yes at the close prompt, and "save first" before a
  seed. It drains the tree's deferred checkbox work (`FlushPendingEditsAsync`)
  before reading the tree, since only the Save button did that before.
  During File > Exit, `SaveBeforeExit` writes synchronously, because an exiting
  process does not wait for an async save, and nothing is auto-saved any more to
  cover for it.
- **One definition of "changed".** `HasRealUnsavedChanges` decides whether
  Cancel, ✕ and Seed need to ask. It is the event-based dirty flag, confirmed
  against the toggled-paths mark and the settings snapshot, so programmatic churn
  never raises a prompt.
- **Seeding is the exception, and says so.** It writes file records immediately
  (Cancel cannot undo that), against the destination shown on screen. With unsaved
  changes it asks to save first; it used to save silently.
- **Largest Files belongs to the edit it was opened from.** Opened from the editor
  (`deferPersistence`), each include/exclude toggle becomes an edit of the
  editor's exclusion list (`ExclusionToggled` → `ApplyExclusionToggle`): shown
  there, counted as unsaved, and kept or dropped with everything else. It used to
  write the catalog on every click without reaching that list, so the editor's
  next save put the old list back. On its own, its toggles wait for its Save
  button. Closing with unsaved toggles asks, through `IConfirmClose`, which
  `TaskWindow` consults on every close.
- **The reconcile follows what was saved.** The post-close purge/back-up offer
  compares against `savedState`, the copy frozen at the last save, not against
  the live copy, which may also hold edits made after that save and then
  discarded.
- **A set can be edited while it is being backed up**
  (`BackupSetRowViewModel.CanModify`), since the backup follows what is saved
  ("A rule or an untick counts from when it is saved"). Not while a seed, a history
  clear, a removal or a consolidation holds it (`BusyActivity`): those go by the
  set as it was when they began. Three things make it safe:
  - *The offers wait on the row.* They need the set to themselves, so while it is
    busy, or shows a finished backup's results, they become its `FollowUp`
    (`EditFollowUp`), shown as a link once it is free. So does the retention offer
    of an edit that also added folders, once the backup of their files is started.
    They do not open when the backup happens to end: no background event may put a
    dialog in front of the user. Another edit saved before the link is clicked is
    taken in: one offer, from before the first edit to what is saved now. It lives
    in memory; after a restart, the next full backup and Cleanup do its work.
  - *The backup folder is not moved from under a backup* (`BackupFolderHeldAsync`): the
    run writes on to the folder it began with, and the records would be in two.
  - *A save writes back what is not the editor's to change* as the catalog has it
    then (`CarryStoredStateAsync`): the automation hold, and when the set was last
    backed up.

The cost: folder expand/collapse state, stored in the selection as `IsExpanded`,
is remembered only when a save happens. A no-change close used to persist it as
a side effect of saving everything.

`tools\editor_save_test` drives the real editor, message boxes included, against a
throwaway catalog, and counts every write (86 checks, the missing-entry cases
included). Built against the pre-change editor, 37 of the 60 checks that compiled
there at the time failed.

### A saved choice for something that isn't on disk is kept, shown, and never re-derived

A selection is kept by path, so a folder that is deleted, moved, or on a drive that
isn't plugged in keeps its entry, and a folder that reappears at that path is backed
up (or excluded) as before. That is deliberate: a folder that is only temporarily
gone must not fall out of the backup. What the editor must do about such entries:

- **Show them.** A saved entry whose path is gone is a real row
  (`CreateMissingNode`), dimmed and labelled "(not found)", or "(not connected)" for
  a top-level drive or share. That includes a whole source: dropping a top-level
  entry the editor couldn't find is how an unplugged drive used to be deleted from
  its set by the next save. Existence is checked off the UI thread, because an
  offline share can take seconds to answer. The row holds the saved entry exactly,
  never reads the disk, and never reports a size.
- **Never re-derive its state.** A missing folder's children are only its saved
  exceptions, not everything that was in it, so they cannot say what the folder
  itself should be: "all of it except tmp" has one child, tmp, unticked. The node
  keeps its saved state. It does count towards its parent's state; leaving it out
  is what used to untick a folder whose only ticked child had gone, dropping both.
- **Keep what the user chose when a row vanishes mid-session.** When a re-read
  (`ReconcileChildrenAsync`) finds a row gone, the row stays as "not found" if it
  carries a saved or user-made choice (`_hasExplicitState`). A row that only
  inherited its state from its parent goes. A missing row whose folder returns
  becomes a live row with its saved choice.
- **Keep the reconcile away from them.** Edits to missing rows go to
  `MissingFolderEditCount`, never `ChangedSelectionPaths`. The post-save reconcile
  offers to purge the backed-up copies of anything dropped from the selection, and
  for a folder that no longer exists those can be the only copies left. The editor's
  unsaved-changes check counts both.
- **Forget in one go, conservatively.** "Forget them" (`ForgetMissingAsync`) removes
  the missing rows and prunes missing entries from never-expanded folders' saved
  sub-selections (`PruneMissing`). It re-checks every path first, and leaves alone
  any source that isn't connected, together with everything under it: an unplugged
  drive has lost nothing. The count on the bar (`CountMissing`) uses the same rules,
  computed from what would be saved.

### Never widen a selection to "repair" a tristate

1.3.1 added a model-level pass that promoted a partial directory to
fully-selected when every child it *listed* was selected. It was withdrawn the
same day.

The saved model contains only nodes the user has touched, so a partial parent's
listed children are **not** the complete set. `C:\` was stored partial with six
listed children, all selected, against 64 actual subdirectories on the volume -
so the "repair" quietly added the whole drive to a backup set.

The reasoning behind it ("an unlisted child inherits its parent, so
every-listed-child-selected cannot conceal an exclusion") is exactly backwards
under a *partial* parent, where unlisted children are excluded by definition.

The rule this leaves behind: **a tristate correction may only ever narrow a
selection** - selected to partial when a listed child is excluded - never widen
it. Over-selecting a source is a data-volume and privacy problem, not a cosmetic
one, and it is strictly worse than the checkbox-flip it was trying to fix. Any
future attempt must be tested against a node whose recorded children are a
strict subset of what is on disk.

### Page Up/Down/Home/End follow the mouse, not the focus

`Behaviors\ListPagingKeys` installs one class handler on `Window` at startup so
those four keys scroll whichever list the cursor is over. WPF gives them only to
the keyboard-focused control, which suits editors and not this app: most of its
lists are read, not edited, and clicking into a results tree to gain focus also
changes the selection - not what someone who just wants to scroll is asking for.

**It adds behaviour and never replaces it**, which is the whole reason it is safe
to register app-wide. Two guards do that work:

* **Focus in a text editor - do nothing.** All four keys are caret keys there.
* **Focus inside an `ItemsControl` - do nothing**, and let WPF run. That moves
  the *selection*, which is right for a focused list and deliberately not what
  the hover path does (hovering scrolls, like the wheel).

Modified combinations (Ctrl+Home, Shift+PageDown) are left alone entirely.

Target resolution walks **outwards** from the cursor to the first ScrollViewer
that still has somewhere to scroll, so an inner list beats the page around it and
a list at its limit hands off to its container - the same rule `BubbleScrollWheel`
applies to the wheel. If the cursor is over no list, it falls back to the only
scrollable list in the window, and does nothing when there are two or more:
guessing is worse than no response.

A class handler, not a per-control attached property, because there are nineteen
views and the twentieth would have been forgotten.

### Rewriting a destructive path needs a frozen oracle, not a careful reading

`DestinationWalker` decides which files Cleanup offers to **delete**, so the three
optimisations applied to it — one directory sweep instead of two, parallel across
directories, no per-file string — are held to producing byte-identical verdicts.
`tools\dest_walk_test\OriginalWalk.cs` keeps the pre-optimisation algorithm
verbatim from git and both are run over the same generated trees, comparing the
result *sets* entry by entry rather than their counts. The trees deliberately
include the case that would destroy data if misjudged: a `.fileref`/`.dedup`
manifest materialised back into a plain file, whose bytes are real backup content
that no longer matches its catalog path exactly.

Keep that oracle frozen. Its only value is disagreeing when the real walker
changes meaning; "tidying" it to match the new code destroys the test.

**Enumerate a directory once.** `GetFiles()` followed by `GetDirectories()` is two
full FindFirstFile/FindNextFile sweeps of the same directory;
`GetFileSystemInfos()` returns both in one, partitioned on
`FileAttributes.Directory`.

**Compose hash keys from spans, not concatenations.** `DiscPathKey` was already
allocation-free inside while its caller built `dir + "\" + name` for every file
just to hash it — and two more strings for the `.fileref`/`.dedup` probes. A
tracked file needs no string at all; materialise the path only for entries that
land in a result list.

**And benchmark on the medium that matters.** The 13.77x measured here is on a
warm temp directory, which is precisely where halving the enumeration sweeps helps
least. A cold USB spinning destination should do better — so that figure is a
floor, and quoting it as a ceiling would be the wrong lesson.

### Never test one path against a list of roots

`orphanedDirPaths.Any(p => IsPathUnderRoot(path, p))` reads as a filter and is an
O(files x directories) nested loop. Four classification phases used it, and
`IsPathUnderRoot` allocates a string per comparison to append a separator.
Measured live: "Detecting excess versions" advanced at **21 files/sec** against
2,854,931 rows — about 36 hours for one phase, single-threaded, with the whole
thread pool parked and the catalog already in memory.

Use `DirectoryPrefixSet`: hash the roots and walk the *path's own ancestors*, so
cost tracks path depth rather than root count. Measured **3,718x** at 40,000
directories, widening as that count grows. It memoises the last directory it
answered for, which collapses per-file cost to per-directory because rows arrive
ordered by SourcePath — so it is deliberately **not thread-safe**; give each
consumer its own.

**Rewriting a hot predicate demands an equivalence test, not a reading of the
code.** A randomised pass over 60,000 cases caught a divergence every hand-picked
case had missed: for a root stored with a trailing separator, the original rule
reports the bare path as *outside* it. That is probably a bug in the original —
and a performance change is still the wrong place to fix it. The quirk is
preserved, documented, and asserted, and the one-root rule now lives in exactly
one place so the scalar and set forms cannot drift.

**Also: find out whether a slow phase is doing I/O before restructuring its
I/O.** The obvious theory here was to bulk-read the catalog and the directory
listings into memory and compare there. Both were already done exactly once; the
entire cost was in-memory string work. A ten-sample stack dump of the live
process named the method immediately — cheaper than any amount of reasoning about
the architecture.

**Report a rate, not just a percentage.** "2% complete" invites waiting. "21
files/sec against 2.8M rows" is 36 hours, and ends the discussion.

### Long phases must name what they are doing

The catalog scan's deleted-file check was reported as a hang. It was not hung:
it was running a phase that reported nothing, so the UI sat on a finished-looking
`(2,583,781 of 2,583,781)` for minutes while real work continued. Measured on the
live process at the time: 1,829 metadata ops/s sustained, i.e. plainly busy.

Three rules came out of it, and they generalise to any phase here:

* **Never leave a gap between the last `Bump` and the next `SetPhase`.** That gap
  is indistinguishable from a freeze, and the more expensive the gap the more
  convincing the illusion.
* **Count the thing the user is waiting on.** This phase now counts *files
  checked*, not directories probed, because files are the unit that takes the
  time.
* **Name the current path.** `ClassifyProgress.SetCurrent` is written by every
  worker without a lock (a reference store is atomic; which thread wins does not
  matter) and shown by the UI timer. A phase that genuinely does stall then names
  the path it stalled on, instead of leaving a number to be interpreted.
* **The full path, and all of it visible.** Progress names a file or folder by
  its full path, never `Path.GetFileName`, `DirectoryInfo.Name` or a
  destination-relative path. `index.html` says nothing about which one, or where.
  The displays that show it wrap (`TextWrapping="Wrap"`) instead of
  `TextTrimming="CharacterEllipsis"`, which cuts off the end of a path, and the end
  is the file name. The lines that change on every file (the progress panel, the
  main window's per-set line, both restore windows) keep a two-line `MinHeight`
  so the layout doesn't jump as paths change length. Tree rows, whose position
  already implies the path, still show just the name. Test:
  `tools\targeted_progress_test` §8.

**The same illusion came back in the purge**, which is why this is stated as an
invariant and not a one-off fix. `PurgeSelected` counted *work items*
(directories) while the cost is per *catalog row*; one directory carrying
hundreds of thousands of paths pinned the display at `97,059/97,187` for two days
with no way to show movement inside it. The denominator is now rows and the
counter advances inside the per-path work (chunked at `PurgePathChunkSize`), not
only between items. When adding a phase, ask what the **unit of cost** is and
count that — the unit of iteration usually is not it.

**And it came back a third time, in the backup itself** — the checks a directory
backup makes before copying its first file. See "A targeted run shows the same
progress as any other backup" below.

**A step with nothing to count still shows it is going.** Verify Integrity
(`VerifyService`) runs each step on a task of its own: loading the catalog,
scanning the sources, checking each record. `ReportingAsync` reports a snapshot
of the step as it starts and then at the `ProgressCadence` until it ends:
"Step n of 3", a count, a percentage where the total is known (the load counts
`GetFileRecordCountAsync` records, the scan against the catalog's live paths as
"about"), and the step's elapsed time. So the line moves even while the step
waits for the catalog, or hashes one large file. The load reads unsorted
(`inPathOrder: false`), since sorting every record before the first is most of
the read and Verify needs no order. Test: `tools\verify_progress_test`; the
window's own start, `tools\editor_save_test` §24.

### When creating a name is the whole cost, say so

A backup into the j: set copied 1.8 GB in nine hours. Its process ran one core
flat out with almost no I/O, and every stack sample sat in `File.Move` after a
copy's write. The destination folder held 1.4 million files whose names all began
"unknown artist - ", on a drive with 8.3 short-name creation on: Windows looks
for an unused short alias for every new long name, and in that folder it took
**779 ms per file** (7 ms in an empty folder on the same drive; **4.2 ms** in the
same folder once `fsutil 8dot3name set G: 1` had turned short names off). The
copy creates two names per file - its `.lbtmp` and the promotion over it - and
that was the entire run. Nothing on screen said so; the estimate read
"~1492:01:56", whose tilde the user took for a minus sign.

* **`SlowFileCreationMonitor`** times exactly that - the temp file's open plus
  the promotion (`OpenTemp`, `Promote`) - in every plain copy. An average of
  250 ms over 32 files warns once per run: on a line of its own in the panel
  (`BackupProgress.Advisory`, kept up until the next run, and appended to the
  row's result line), and through `DirectoryBackupService.Advisory`, which the
  Worker logs as a warning at once rather than when a days-long run ends. The odd
  slow file does not trigger it.
* **`ShortNameSetting.IsCreationEnabled`** asks the volume through a handle to the
  folder (`FSCTL_QUERY_PERSISTENT_VOLUME_STATE`), which needs no elevation where
  `fsutil` is refused. When short names are on, the warning gives the command;
  otherwise it names the drive, its connection, or an antivirus scanner.
* **Time left is said as people read it**: "about 05:30", "about 30:00:00", and
  past two days "about 62 days" (`FormatRemaining`), never "~", and never below
  zero - a phase that finds more files than it counted on clamps rather than
  going negative.

Pinned by `tools\targeted_progress_test` §18, which also checks
`ShortNameSetting` against the short name Windows actually gives a new file.

### One cadence for every progress display

`ProgressCadence` (Core) holds the one interval at which progress reaches the
screen, `IntervalMs` = 500 ms, two updates a second, and every display and every
throttled reporter uses it — the GUI's view models, the service layer, the polls
of the Coverage and Largest Files scans. It lived in `ViewModelBase`, out of the
services' reach, so they kept private copies, and two displays drifted (150 ms,
1 s). A loop that could report after every item asks `ProgressCadence.IsDue()`
after each one and reports when it says so: that holds the pace whether items
take microseconds or seconds, which a report every N items does not. The backup
engine's phases use it, as do the duplicate scans. About fifteen older loops
still keep their own stopwatch against `IntervalMs`: the catalog reconcile, the
purge, the main window's scans and deletes, Cleanup, the seed import and the size
scan. That is the same check by hand, worth converting when next touched.
`DestinationWalker`'s is shared between threads, which `ProgressCadence` is not.

### Probe and classify in one pass, one directory per work item

The deleted-file check probes a directory and classifies it in the same work
item, 16 at a time. Splitting those into "probe everything, then classify
everything" is the obvious refactor and is wrong three ways: it holds every
directory's filename set alive at once (the largest transient in the scan), it
puts all the reporting in the first half and all the cost in the second, and it
invites hoisting the per-file `File.Exists` fallback into a flat parallel pool.

That last one is the subtle one. The fallback must stay **inside** its
directory's work item. Each thread then walks one directory whose index it has
just read, so its metadata is already in cache; a flat pool would scatter 16
threads across the volume instead. Measured live: **1,829 metadata ops/s against
76 physical read ops/s**, so ~96% of checks never reach the platter — the cost is
per-call overhead (syscall, filter drivers, path parsing) on the calling thread,
not head movement. That is why this parallelises well even though `D:` is a
spinning disk, and for the few checks that do miss cache, SATA NCQ reorders a
16-deep queue into a shorter sweep than 16 serial requests would produce.

### Cache maintenance (Settings ▸ Caches)

User-driven compaction: drop entries whose path is gone, rebuild the table
`WITHOUT ROWID` if it is still the legacy shape, then reclaim. Four rules hold it
together, each of which cost a measurement to learn:

* **Unreachable ≠ gone.** A drive that is merely unplugged answers "missing" for
  every path on it. Sweeping it would evict that whole drive in one pass — and a
  disconnected backup drive's *hashes* are terabytes of re-reading. Every key's
  root is checked once (`RootAvailability`); an unreachable root is skipped
  entirely and reported back to the user, never swept.
* **Sorted keys, with subtree skipping.** A directory found missing makes every
  key beneath it missing too, so a deleted tree costs one probe instead of
  thousands. This is what makes the sweep finish at all — a first attempt that
  probed *random* paths extrapolated to about a day.
* **Probes run concurrently.** The sweep is pure disk latency, not work: a cold
  metadata lookup measured 47 ms with essentially no CPU. Sixteen at a time
  measured 235 probes/s against 21 on one thread. `ProbeParallelism` is capped
  there deliberately — 32 buys only 20% more and makes the drive unresponsive to
  everything else.
* **`VACUUM` is only half of reclaiming.** In WAL mode it rewrites the database
  *through the log*, so it finishes with a shrunken file and a log just as large
  beside it, and `Microsoft.Data.Sqlite` pools connections so disposing one does
  not fold the log back. Always follow it with
  `PRAGMA wal_checkpoint(TRUNCATE)`. Measured before that was added: the file
  went 514 MB → 233 MB and left a 269 MB `-wal`, so a run that freed 281 MB
  reported 23.5 MB.

Everything runs off the UI thread with `IProgress<string>` and a
`CancellationToken`; deletes are committed in batches, so stopping part-way keeps
whatever finished. Verified by `tools\cache_maint_test`, which compacts a copy of
a real cache and compares surviving rows against the untouched original field by
field.

Measured end-to-end on the real 1.5M-row cache: **1,035 s**, 517 MB → 234 MB,
388,745 rows dropped. (The same run before the probes were parallelised: 1,852 s.)
**A sweep is inherently a long operation** — any change here should keep it
cancellable, resumable-by-repetition, and off the UI thread, rather than trying
to make it fast enough to block on.

## Source selection and the size column

`SourceSelectionNodeViewModel` builds the tree. Expansion enumerates **one level
only**; recursive totals come from the cache or are computed in the background by
`SizeComputeScheduler`.

`ComputeDirectorySizeCached` walks a whole subtree and writes a row for every
directory it passes — so asking for one drive's size populates the cache with
every directory beneath it. Two separate payoffs, worth keeping straight:

* a row carrying `RecursiveSize` lets a total display with **no walk at all**;
* the deep rows make a *recompute* cheap, because an unchanged directory (own
  `LastWriteTimeUtc`) skips its file enumeration. The traversal still happens.

**Known limitation:** a cached recursive total is validated only against the
directory's *own* mtime, which does not change when a file deep inside a
descendant grows. Totals can therefore lag until the scheduler recomputes.

**A row has two halves, written by different passes, and they need separate
validity stamps.** `DirLastWriteUtc` validates the direct-file figures;
`FilteredDirLastWriteUtc` validates the filtered recursive totals. Conflating
them is not a tidiness question — it produced a cache that could never hit. The
filtered walk does not measure the direct-file figures, so when it created a row
it stamped `DirLastWriteUtc` with `DateTime.MinValue`, which no
`stamp >= currentLastWrite` test can ever satisfy, and every later write
preserved that MinValue. On the real cache **814,458 of 2,515,306 rows (32.4%)**
were inert, re-enumerated in full on every pass forever. Stamping the *real*
mtime there would have been just as wrong the other way: it would validate direct
sizes that pass never measured. If you add a third kind of total, give it its own
stamp.

Stamp from the mtime read **before** the walk, never after. An mtime read
afterwards is newer than the data it describes, so a directory modified during
the walk produces a row that validates and serves a stale total indefinitely.
Reading first is self-correcting: the stamp is merely too old, so the next pass
recomputes.

**A background job needs an owner and a way to stop.** `SizeComputeScheduler` is
per-editor and is disposed from `dialog.Closed`. It had no token, no stop
condition and no `IDisposable`, so closing the editor left a full-volume
enumeration running against a window that no longer existed — its worker's
closures rooting the entire node tree — and each reopen added another scheduler
over the same cache file. One was found still walking after two days. The token
is checked **inside the recursive walk**, not merely between queue items: one
walk of a large volume is hours on its own. And a cancelled scheduler must clear
its queues and refuse to restart, because `EnsureWorkerRunning` deliberately
restarts on the empty-queue race and will otherwise resurrect the worker forever.

## Cleanup's results are resizable in three ways, and the reason matters

Reading a path in the results tree is a width problem, and there are three levers,
all now user-controlled:

* **The Files and Size columns are draggable** (splitters on their left edges in
  the header; widths shared with every row through the `CleanupColumnLayout`
  resource object, persisted). Directory is a star column, so whatever they give
  up it takes.
* **The dividers between category cards are draggable** — the cards flow in a
  `WrapPanel` with a per-card `WidthOverride`, so widening one pushes its
  neighbour along. Double-click a divider to return that card to its share.
* **Categories per row (1-3)** as a quick preset, persisted.

**Measure the space that is actually left, not the column total.** The first
attempt at this dismissed column resizing on the grounds that reclaiming Files
and Size buys "only ~136px" of a ~160px name column — an 85% gain, seemingly not
worth building. That was the wrong quantity. The tree indents **19px per level**,
so at five levels deep the name column has ~65px of *usable* width, and handing
back 136px takes it to ~201px: **three times** the readable space. A gain that
looks marginal against the whole column is decisive against what remains after
the indent.

**Horizontal scrolling inside a card was rejected for a reason that only applies
to one implementation of it.** Content-sizing the name column and sharing it with
`SharedSizeGroup` would jitter under virtualization, because a shared group
measures only *realised* rows. But an explicitly-sized name column has nothing to
measure, so a row wider than the card would simply scroll. It is not implemented
because the two levers above cover the cases seen so far — not because it cannot
work. If deep trees still run out of room, that is the next thing to build.

## Modality is a concurrency decision, not a cosmetic one

In WPF `ShowDialog` disables **every other window in the application** — the
main window with every other set's row, and the task windows that exist precisely
so work can run side by side — so a modal progress dialog silently reverses that
design for as long as it is up. A long phase is therefore never modal:
`ProgressDialog` is always shown with `Show`.

What a modal dialog used to protect is one set, and the set's row protects it
without stopping anything else. Work that changes a set holds the set's row
(`BeginRowWork`; see "Catalog-writing work holds the set's row"), which refuses
exactly the operations that would conflict with it, on that set alone, and holds
the set against the Worker. A task window already open on the set when such work
starts is not disabled either, so each one that acts on the set asks the row
first (`DescribeBusy`) and refuses while it is held: Verify and its repair, Restore
and Test Disc's re-burns (`DescribeHeldRow`, which a backup does not count for: a
window opened during one has been warned, and may run beside it), and Cleanup's
purge, which deletes what a backup writes and so refuses during one too
(`DescribeBusyRow`). The removals after an edit (the files of dropped sources, the
earlier versions new retention settings no longer keep) and Remap Source Drive's
two writes run through `RunOnRowAsync`. The remap rewrites the set as stored once
it holds the row, not as read before its dialogs, and changes the set the app holds
only once it is saved; it refuses a set an editor is open on, since the editor's
save would put the old drive back. `RunOnRowAsync` runs the work off the UI
thread, puts its progress on the row's status line, prefixed with what it is, and
drops a report still queued when the work ends, which could otherwise land over
the row's next work. An import holds the row of the set it creates
(`BackupSetTransfer.ImportAsync`'s `onCreated`), the moment the set exists. It
shows its progress in its own modeless window, which it needs because its first
step comes before there is a set. That window is owned by the main window, never
by a dialog open over it: a window closes with its owner, and closing the import's
cancels it.

The dialog closes after awaiting the work, marshalled through the dispatcher —
the continuation resumes on whatever context captured the await, which is the UI
thread in the app but is not guaranteed to be. Verified both orderings, including
the race where the work finishes before `Show()`: each returns the right result and
leaves zero windows open. `tools\editor_save_test` 23, 25, 28 and 29 freeze each
kind of work by holding the set's write lock, and check that it holds the row and
that no window is disabled meanwhile.

## After a selection edit, back up what was named — do not go looking for it again

The post-edit flow walks the folders you just ticked and knows every file in them.
It used to hand that list to the ordinary Backup entry point, which threw it away
and re-derived the same answer by scanning the whole selection and diffing against
the catalog. Measured across 41 full runs in one month, "Starting backup" ->
"Plan for":

| set | runs | median | min | max |
|---|---|---|---|---|
| I: | 21 | **699 s** | 195 s | 18,539 s |
| J: | 20 | **1,086 s** | 289 s | 16,810 s |

So adding a folder meant a median ~12-minute wait (worst case over five hours)
before the files started copying, to rediscover a list already in hand.

`RunIncrementalFlowAsync` now takes an optional `onlyThesePaths`. Everything
before the scan is unchanged — drive-letter following, source and destination
availability, job construction — and then it calls
`DirectoryBackupService.ExecuteTargetedAsync`, the same entry point continuous
backup uses for USN-reported changes. That still applies the set's exclusion rules
and still compares every candidate against the catalog; it simply does not hunt
for candidates.

**A targeted run is scoped, and the prompt must say so.** It copies the listed
files and nothing else; other pending changes wait for continuous backup or the
next scheduled run. Both review prompts now state their scope explicitly ("Back up
ONLY these files", "Delete ONLY these backed-up copies … your source files are not
touched"), because a button that does less than its name suggests is only safe if
it says which less.

The ordinary **Backup** button still means everything: it passes no path list and
takes the full scan.

**A targeted run shows the same progress as any other backup.** It fills the row's
inline progress panel (`BurnProgressViewModel`) exactly as a full directory backup
does. It hands a progress reporter and the panel's pause event through
`ExecuteTargetedAsync` to `ExecuteAsync`, which reports each file as it starts, the
byte totals, and 100% at the end. It used to run behind a `ProgressDialog` whose
reporter was never passed down: `ExecuteTargetedAsync` gave `ExecuteAsync`
`progress: null`, so the run said "Copying N file(s)…" and nothing more until it
finished. `tools\targeted_progress_test` pins the reports, Pause and Cancel against
the real engine. Anything new that copies files must take both, or the user is left
guessing whether it is working.

**So does everything it does before the first file is copied.** Adding a folder
of 2,671,103 files sat on "Checking 2,671,103 file(s) against the catalog..." at
0.0% for **15 min 55 s** (measured from the log and the run's disc record): a stat
of every candidate, a catalog lookup of every one, then — inside `ExecuteAsync`,
under the same line — the same lookup again and a lookup of deleted history, with
Pause ignored throughout. Each of these is now a **phase** that counts files:

| phase | where | when |
|---|---|---|
| Checking files against the catalog | `ExecuteTargetedAsync` | always |
| Analyzing files for deduplication | `ExecuteAsync` | block dedup on |
| Checking which files might be duplicates | `ExecuteAsync` | file dedup on, block dedup off |
| Verifying backup | `ExecuteAsync`, after the copy | verify after backup on |
| Applying retention rules | `ExecuteAsync`, after the copy | retention scoped to the run (targeted runs) |
| Removing expired versions | `ExecuteAsync`, after the copy | retention found versions to remove |

Verification used to send a status report per file, unthrottled: over millions
of files, millions of posts to the UI thread. A full backup's retention reads the
whole set in one query and still shows only "Applying retention rules...".

**A targeted run's retention reads only the files it gave a second or later
version** (`pathsWithHistory`: those the copy found an earlier version of). A
first version leaves no previous one to prune, so reading the other files' records
could never remove anything. It used to read every file the run wrote, a path at a
time: for 2.67M new files, 2.67M queries and as many `FileRecord` objects, silent,
for nothing.

`PhaseProgress` reports a phase as `BackupProgress.PhaseFilesDone` of
`PhaseFilesTotal`, with `StatusMessage` naming it and `CurrentFile` the file it is
on, at the `ProgressCadence`, starting with "0 of N" the moment the phase begins.
The panel shows "*phase* (*done* of *total*)...", the bar at the phase's own
percentage, the file, and under the bar the phase's files per second, the time
elapsed and the time left.

Catalog lookups go in batches (`LookupBatch`) sized from the rate of the calls so
far to take about 100 ms each. A call holds the set's connection, and the count and
Pause are serviced only between calls, so one must stay well inside a progress
interval; yet its fixed cost should vanish into its seeks. On the 5.7M-row set a
seek takes 15-60 µs when its pages are cached and 1.5-3.6 ms when they are not, a
hundredfold apart, and 9 ms has been seen with the Worker writing to the same set.
That is why the size is measured, not fixed: a fixed 1,000 would hold the count
and Pause for seconds on a cold cache.

**Each version is numbered as it is written, from the catalog under the write
lock.** The copy loop reads every file's last version (`GetLastVersionAsync`: the
newest live record, or failing that the newest deleted one, which a reappearing
file continues from) inside the transaction it writes in. That transaction holds
the set's cross-process write lock, so no other process can add a version of the
path between the read and the write. The run used to number every file from one
lookup made before its copy loop. The Worker's continuous backup commits between
a long run's transactions, and when it backed up a file the run was still to
reach, the run gave that file the same version number again, and moving the
current copy into `_prev` overwrote the older version's copy there
(`File.Move(..., overwrite: true)`). The check before copying still looks each
candidate up, but only to decide whether it is new or changed. One indexed seek
a file (19-36 µs warm on the 5.7M-row set) is noise beside the copy it numbers,
and it made a whole pre-copy pass ("Looking up earlier versions") unnecessary.
`targeted_progress_test` §14 has another writer add a version between the check
and the copy, and at a commit boundary, and checks every version's number and
content.

**Anything learned under the write lock is good only until the run lets it go.**
A run lets go at every commit (every 500 files or 30 s, and in the Worker whenever
another process waits for the set), and another writer can write between two of
them. So: version numbers are read per file under the lock (above).
The file-level dedup memo of "hash -> a plain copy holding it" is emptied whenever
the lock is taken back (`ReacquireLockAsync`), because the copy it names may have
been pruned. Pause commits and lets the lock go before waiting
(`WaitOutPauseAsync`, also called by the copy helpers between chunks): held, it
stalls every other writer of the set, the Worker's whole poll loop included.
Mid-file that hands the lock back after the file's number was read, so on
resuming the number is checked again: if another writer has recorded a version of
the file meanwhile, the partial copy is abandoned and the file starts over with a
fresh number and a fresh read (`VersionTakenException`). A new number follows the
highest any record of the path has, tombstoned ones included
(`GetLastVersionAsync`'s `HighestVersion`). A live chain can sit below a newer
tombstoned record, and that record still owns its number. The live record is still
the copy that moves to `_prev`.
Verification, which runs after the last commit, skips a file whose last version is
no longer the one this run wrote. A cancel throws `BackupCanceledException`,
carrying the files that had failed and whether the copy had finished.

**Progress is throttled by holding back, never by dropping.** The row panel
(`BurnProgressViewModel.OnBackupProgress`) shows at most one data report per half
second. It used to throw the rest away, and the report thrown away could be the one
naming a new file: a big file that started just after a small one left the small
file's name on screen for as long as the big one took. It now keeps the newest
held-back report and shows it when the interval is up. Equally, **a long phase of
work on one file must report**, not just the copy. Reading a file to hash it
before deciding whether to copy it (whole-file duplicate detection) is as slow as
the copy for a big file and used to say nothing. It now reports with
`BackupProgress.CurrentFileActivity` = "Checking for duplicates", which the panel
shows in place of "Copying files...".

## "What does this selection cover" has two answers, and only one is precise

`SourceSelection` offers two collectors, and picking the wrong one is silent:

| | selected FILE becomes | for |
|---|---|---|
| `CollectSelectedRoots` | its **containing directory** | file-system watchers — you can only watch a directory |
| `CollectCoveredEntries` | **the file itself** | anything asking what the selection actually covers |

The coarsening is lossy in a way that compounds, because both then reduce to
*minimal* roots. One ticked file at `D:\registrybackup.reg` yields the root
`D:\`, which absorbs every other `D:\…` entry as "already covered". Measured on
a real set: **299 entries instead of 2,546 — 88% of the selection swallowed by a
single stale file node**, for a file that no longer existed on disk.

The post-edit diff used the coarsening collector, so `newRoots` and `oldRoots`
were identical no matter which folders were ticked, `added` was always empty, and
the "back up what you just added" flow was never called. Adding a 12 GB folder
produced a scan and then nothing. It now uses `CollectCoveredEntries`; a file path
can swallow nothing, since nothing is prefixed by `"somefile.ext\"`.

**A separate, genuine difference worth knowing** (it was my first and wrong
explanation for the above, so it is recorded to stop it being reached for again):
`CollectCoveredEntries` only collects **fully**-selected nodes, while
`IsPathIncluded` additionally covers unlisted descendants of a
**partially**-selected directory whose auto-include-new is on. (`CollectSelectedRoots`,
which answers "where do I watch", returns such a directory as a root itself: see
"Auto-include must not pin what can never be backed up".) That can make a
newly-added root whose files were already considered included — a real case, just
not this one, since `D:\` here is partial with auto-include **off**. The flow now
reports that case instead of returning silently.

**If you add a third place that decides coverage, say which of the two questions
it is answering** — "where do I watch" or "what is in the set" — because they
give different answers and neither is wrong.

## A source scan must not walk what it will never back up

Exclusions were applied per FILE, and the scanner recursed into every
subdirectory regardless — so a set excluding `**/build/**`, `**/debug/**`,
`**/target*/*` still walked every directory of every build tree, rejecting the
files one at a time. On a spinning disk at ~3.4 ms per directory operation, that
was the bulk of the scan.

`GlobMatcher.CreateDirectorySubtreeFilter` answers the stricter question — is
EVERY file anywhere beneath this directory excluded — and `FileScanner` skips
those subtrees. Measured on a real tree with the real pattern set: **69.4 s ->
10.8 s, 6.4x**, with the resulting file list **identical** (0 lost, 0 gained).

**Being wrong here means a file is silently never backed up, so the predicate is
conservative by construction:**

* only patterns ending `/*` or `/**` qualify; the part before becomes an anchored
  regex matched against the directory. `**/debug/**` prunes a `debug` directory;
  `**/debug/*.obj` prunes nothing, because it excludes only some of the files.
* filename-only patterns (`*.raw`) never prune — a directory can hold any name.
* zero-tier tier sets prune only when they have no `FileExemptPatterns`, since an
  exemption can re-include a file deep inside.
* `/**` alone is refused rather than pruning everything.
* **Soundness depends on `*` crossing separators** in this GlobMatcher (`*` ->
  `.*`). That is what makes `dir/*` cover `dir/a/b/c`. If `*` is ever changed to
  stop at a separator, this must change with it or it will prune subtrees whose
  deeper files are not excluded.

**And the progress counter must not be able to look stopped.** `FilesFound`
counts only files that will be backed up, so crossing a large excluded tree pins
it at one number for hours; that is what "stuck at 657,774 files scanned" was —
a healthy scan with nothing to report. `ScanProgress` now carries
`DirectoriesScanned` and the UI shows it alongside. A progress indicator that can
legitimately freeze is not a progress indicator.

## A walk follows links, but never back into its own path

Every walk of a source tree follows directory links (junctions, symbolic links,
mounted folders): the scan (`FileScanner`), the editor's size walks
(`SourceSelectionNodeViewModel.ComputeDirectorySize*`), the walk of folders just
added to a selection (`MainViewModel.EnumerateFilesUnderRoots`) and the Worker's
walk of a folder that appeared (`LinkLoopGuard.EnumerateFiles`). They must make
the same choice, or the editor's sizes stop describing the backup.

A walk is a depth-first search of a directed graph whose nodes are directories
and whose edges are subdirectory entries, a link's edge going to its target.
Without links it is a tree. A link to the folder holding it, or to any folder
above that on the walk's path, is a back edge, and following it never ends:
`C:\a\b\loop` -> `C:\a` gives `C:\a\b\loop\b\loop\...` until the path is too
long for Windows, backing the same files up under each longer path (.NET's own
recursive enumeration does exactly this). `LinkLoopGuard`, one per walk, refuses
those links and only those. Every other link is followed, so its files are backed
up under the link's path, including a link to a folder that is also selected
(finite duplication, by choice: what is selected is backed up).

Directories are compared by final path (`GetFinalPathNameByHandle`), so `subst`
drives, mounted folders and links reached through links are seen for what they
are. The walk's path is split by the links it went through; within each stretch
the folders are one chain of real directories, so a target above any of them is
above the deepest, and the guard keeps only that one's final path per followed
link (the holding folder's) plus the current folder's. Plain folders cost
nothing; a link costs two handle opens. The guard works from the paths the walk
reached things by, not from visiting order, so it serves recursive walks and
.NET's queue-based enumeration alike, and `Seed` records the links among a
walk's start and its ancestors, so a selected folder inside a junction is
treated the same as when reached from above. A listed selection entry is walked
whatever it is (the selection says so), so a loop link ticked on its own backs
its target up once under its path, and nothing again through it.
`tools\link_loop_test` and editor_save_test 20c pin all of this.

## Build the answer, not a copy of the question

The destination scan needs, per disc path, one bit — is any record still active,
meaning the file on disk is properly tracked — and, only for paths where every
record is deleted, one source path to display. It used to get there by
materialising every row (`List<(DiscPath, IsDeleted, SourcePath)>`) and then
building a `Dictionary<string, List<DestPathRecord>>` on top, so the rows were
held twice over and a `List` object existed per path.

Measured on a real 2,810,190-row set:

| shape | peak |
|---|---|
| rows materialised + a record list per path | **1,751 MB** |
| aggregated as the rows arrive | 754 MB |
| …and keyed by a 128-bit path hash | **164 MB** |

with identical verdicts on every path at each step.
`ICatalogRepository.ForEachDiscPathEntryAsync` streams the rows to a callback and
`DestPathState` holds the aggregate, whose source-path field is nulled the moment
an active record appears — so most of the strings become garbage as they are read.
`Services/DiscPathKey` then removes the path strings themselves.

**Hashing a key you will make deletion decisions from needs an argument, and
"the odds are tiny" is the weakest one available.** The real argument here is
that the aggregation is *collision-safe by construction*: active wins, and
nothing ever clears it, so a file whose own path has an active record reads back
as active whatever collides with it. Every collision outcome is "miss an orphan",
never "offer a real backup for deletion". The birthday bound (≈1.2e-26 at 128
bits over 2.8M paths) is then a footnote, and measurement confirmed 0 collisions
and 0 changed verdicts across 2,803,602 real paths.

**What that argument depends on, so do not break it:** if a future change ever
lets a *deleted* record overwrite an active one for the same key, collisions stop
being safe and this becomes a way to delete live backups. Keep "active wins"
unconditional.

**The general shape: a lookup should hold what the question reduces to.** If you
find yourself keeping records so a later pass can reduce them, reduce them on the
way in — and if what remains is still mostly the keys, ask whether the keys
themselves need to be there.

## Anything that can move while nobody is watching must log

Only the Worker logged its backups, so a backup started from the GUI left no
trace on disk. When a task window vanished during one, there was no record that a
backup had even started, and the cause had to be inferred from reading the code
rather than read off a log line. `MainViewModel` now writes start, finish
(flagging errors) and nothing-to-do through `CrashLogger.Log`, into the same
daily log the Worker uses.

## Each task owns a window; nothing may navigate on the user's behalf

Task flows — Cleanup, Restore, Verify, Coverage, Test Disc, Largest Files, Find
File, Catalog-free Restore — each open in their **own non-modal top-level
window** (`Views/TaskWindow`, opened and tracked by
`Services/TaskWindowManager`). They set no `Owner` and do appear in the taskbar,
so a multi-hour scan can sit behind the main window and survives it being
minimised.

**Why, and what it replaced.** They used to be swapped into the main window's
`CurrentView`. That made the current task a piece of *global* state, so any code
that assigned `CurrentView` destroyed whatever the user was doing — and two
places did, as part of a backup's lifecycle rather than a navigation:
`StartBurn` reset the view so the row's progress panel would be visible, and
`ShowNoOpCompletion` did the same. Starting a backup therefore silently
discarded a running Cleanup destination scan; observed once, after several
hours of scanning.

**The rule: a backup starting or finishing must never change what the user is
looking at.** More generally, no background event may navigate. If a piece of UI
needs to be seen, it appears where it belongs and waits.

The main window's content area holds the set list and nothing else; it has no
slot a flow could be put in. If you add a task flow, give it a window — do not
reintroduce an inline view, because the moment one exists the global-state hazard
is back.

**Concurrency between windows is policed, not assumed.** Several task windows may
be open at once, which means two of them can act on one backup set.
`TaskKind` records what each flow does (`WritesCatalog`, `WritesDestination`,
`ReadsDestination`) and `TaskWindowManager` uses it to:

* refuse a **second window of the same task on the same set** — it focuses the
  existing one instead, since two Cleanups purging one catalog is not something
  the catalog is built for;
* **warn and ask** before opening a task whose access conflicts with another
  window already open on that set, or with a **backup running** for it (a
  running backup is a writer too, even though it has no window).

Read-only pairs (Coverage alongside Cleanup) open silently. Adding a flow means
declaring its access honestly; understating it is how you get two writers on one
catalog with no warning.

**A task window asks before it loses unsaved edits.** A flow that holds edits
until its own Save implements `IConfirmClose`, and `TaskWindow.OnClosing` asks
it on every close — the flow's Close button and the window's ✕ alike, since both
end up in `Window.Close()`. With nothing unsaved it must return true without
asking. A forced shutdown never asks (unsaved edits are dropped, as in the set
editor). During File > Exit the close cannot be refused, so the flow is told to
offer only Save / Don't Save. Largest Files is the only such flow today.

## Exclusion rules are an invariant of the catalog, not a step in one code path

A file is excluded from a set by any of: a user glob in `ExcludedExtensions`, a
tier set with **zero** tiers, or a hard exclusion (the app's own data directory,
and `VolumeMetadataPaths`). All three live in one place —
`DirectoryBackupService.BuildExclusionFilter` — because a second copy of the
logic in the Cleanup view had already drifted from it once.

**`VolumeMetadataPaths` is everything in a volume root that is never user
data:** NTFS's metadata (`$Extend` and friends, which enumeration never shows),
and Windows' own per-volume items: `$Recycle.Bin`, `System Volume Information`,
and the paging, hibernation and swap files. The recycle bin is the same garbage as
`$Extend\$Deleted` by another route, namely what the user threw away. Before it was
listed, any set with a whole drive selected backed it up. One run was set to copy
216,208 files (21 GB) out of `D:\$Recycle.Bin`, most of them invisible even in the
Recycle Bin window because their `$I` index files were gone. It matches the first
component after the root only, so a user folder that merely shares a name deeper
down is ordinary data. Hard exclusions are also pruned from scans
(`BuildDirectoryPruneFilter`) and left out of the editor's tree, so the tree never
offers a checkbox for something no backup would include. Copies made before an
item joined the list are released the way everything is: through Cleanup's
excluded-files category.

**The invariant: no path may enter or stay in the catalog without passing that
filter.** Every route by which a path can become tracked must apply it:

| Route | Where the filter is applied |
|---|---|
| Full scan (manual, scheduled, verify) | `FileScanner.ScanAsync(…, isExcluded)` |
| Continuous backup of changed paths | `ExecuteTargetedAsync`, per candidate |
| **Rename/move fast path** | `MoveTargetedAsync`, per landing path |

The third one is easy to miss and was missed: a relocation *copies nothing*, so
it never reaches the copy path's filter, and the worker's own endpoint test
(`PathBelongsToSet`) answers a different question — is this inside the
**selection** — which has nothing to say about exclusion globs. A file renamed
into an excluded directory was therefore relocated on the destination and its
catalog row repointed at the excluded path, leaving it backed up in defiance of
the rule. It now returns `TargetedMoveOutcome.ExcludedAtDestination` and is
released like a move out of the selection. See the exclusion-vs-rename entry in
`known-issues.md`.

**So: if you add a fourth route by which a path can be tracked, it applies the
filter too** — including routes that only rewrite a `SourcePath` without copying
bytes, which are exactly the ones where the omission is invisible until a
Cleanup scan contradicts the backup.

### A rule or an untick counts from when it is saved, not from the next run

A run used to compile the rules as it was planned and hold them, and its
selection, to its end. On a large set that is hours of copying a folder the user
has excluded or unticked, often because the run was seen to be copying it. (Saved
is when it counts: the editor and Largest Files write nothing before their Save.)

* **`LiveExclusions` follows the set as saved through a scan and a copy**, for a
  backup of the set (`BackupJob.FollowSavedExclusions`). It reads the set as the run
  starts, and looks every second, which is one `PRAGMA` while the catalog's change
  stamp holds. In the app it seldom does while the Worker is busy (the Worker's
  journal cursors are in the same database), so a look reads the set: measured,
  4 ms with a 0.6 MB selection and 32 ms with 5 MB. Any other job keeps its own
  rules and selection: the editor's size check runs on edits not saved yet.
* **Only an edit takes a file out for its selection.** A planned file goes when the
  selection the run was planned from includes it and the saved one does not, so a
  file on the run's list for another reason stays. What is newly ticked is not
  added: the plan is made, and the editor offers those files itself. Asked only
  once the selections differ (`SourceSelection.SameChoices`), 0.2 ms a file with
  4,000 folders side by side. A scan does not enter a folder the saved selection
  leaves out whole (`LeavesOutDirectory`).
* **The Worker asks again as it backs a queued change up** whether the file is the
  set's (`IsBackupCandidate`), not only as it queues it: a change can wait in the
  queue for hours.
* **The file being read or copied is stopped too.** Its reads and writes take
  `LiveExclusions.Reading.Token`, not the run's. A copy cut short takes its temp
  file with it, and leaves the versions already backed up as a failed copy would:
  recorded where they are. Pass that token to any new read of a source file in
  the copy loop, and expect it to fire at any await: `StoreBlockAsync` heeds it
  only between blocks, since part of a block under its name would pass for it.
* **What is newly excluded or unticked is left out, not failed**, and counted in
  `BackupResult.FilesExcludedSincePlanned`, which the Worker and the app log. Copies
  already on the destination stay, as when any rule is added: Cleanup lists them,
  and the editor offers to remove those of dropped folders.
* **How many versions are kept goes by the set as saved, too**
  (`LiveExclusions.Retention`), since a version pruned by settings the user has
  changed to keep it cannot be brought back. The pass looks once more before it
  decides (`RefreshAsync`), and does nothing if that fails; and it stops, before
  the next deletion, when the tier sets change. The next full backup does the
  rest. Whatever else a run does that cannot be undone asks the same way.
  **A pass that can stop anywhere removes references before plain copies**: its
  last-plain-copy guard takes an expired `.fileref` for gone, so a copy removed
  before a reference that then stays would leave it nothing to resolve to.
* **A rule removed calls for a full scan of a continuous set.** The journal
  reported the files it kept out while they were excluded, and will not again, so
  they would wait for the daily safety-net scan. `ExclusionRules.MayLetInWhatWasKeptOutBy`
  decides, on the safe side: it says no only when the new rules cannot let in
  anything the old ones kept out. Other sets find the files at their next
  scheduled backup. An edit made while the scan runs has a second one follow it
  (`RulesLoosenedSincePlan`), since the first had passed some folders already. One
  made while the service is not running is not seen as an edit, there being
  nothing to compare with, and waits for the safety-net scan.
* **A disc set's run leaves the file off** if it is excluded by the time its disc
  has been staged. A disc already burned keeps it, as does a file split over
  discs once its first part is placed.

Tests: `tools\live_exclusions_test` (the engine), `worker_idle_test` C18–C19 and
C21 (the real loop), `disc_test_harness` (discs).

## Cleanup's categories have to cover every way a backup becomes garbage

Nothing removes a backup automatically. The full backup computes
`diff.DeletedFiles` — catalogued source paths the scan didn't find — but
**only its count is used**: the number is logged and shown, and no row is
touched. That is deliberate (a deleted source keeps its backup and version
history until the user asks), and it makes **Cleanup the only route by which a
backup is ever released**. So a gap in Cleanup's categories is not cosmetic: it
is backup content that nothing in the product can ever find.

The categories divide the work between two scans, and the division is the trap:

| scan | sees | blind to |
|---|---|---|
| catalog scan | **active** rows, classified against the sources | anything whose row is already deleted |
| destination scan | files on the destination with **no active row** | anything whose row is still active |

A file with an **active row whose source is gone** must therefore be caught by
the catalog scan, because the destination scan skips it by design — an active
row means "properly tracked".

**A directory-level test does not establish a file-level fact.** "Deleted from
disk" used to ask only `Directory.Exists(parentDir)`, so moving a folder's
*contents* elsewhere and leaving the folder behind (even just one remaining
subfolder) left every one of those files with an active row, a live copy on the
destination, and no category willing to name it. Measured on a real set: 174
files / 4.8 GB in one folder. The check now reads the directory's file names
once and tests each catalogued file against them, confirming a miss with
`File.Exists` before offering anything for deletion.

**Unreachable is not deleted — and this rule now has three sites.** A drive that
is merely unplugged answers "missing" for every path on it, so a source-side
classification must probe each root once and skip unavailable ones wholesale
(reporting them), exactly as `CacheMaintenance` does for its sweep and
`CatalogReconcileService` does for the destination. Getting this wrong on the
source side would offer the whole volume for deletion.

**Probing is latency, so probe concurrently.** A cold directory open measured
58.6 ms on this machine's volumes; 139,470 of them serially is over two hours.
Reading the names as well costs 64.0 ms — **+9%** — which is what makes per-file
detection affordable. Sixteen at a time, the same figure `CacheMaintenance`
measured for the same kind of work.

## A purge acts on an old scan, beside writers that are not old

Clean Selected deletes what a scan found, and the scan can be hours old. Meanwhile
the set's row could back it up or seed it, and the Worker could back it up on its
own schedule. The purge's catalog half runs in one transaction under the set's
cross-process write lock, which keeps a writer out of *that* half only: the lock
is taken per batch, and a backup copies a file before it records it, so a copy
made during the disk half, at a path the purge then deletes, ended as a live
record with nothing behind it. Every guard below exists because of one of those
writers.

**The row.** The purge holds the set's row exactly as a seed does
(`BeginRowWork` with `BusyActivity` "being cleaned up", through `RowWorkHooks`,
because Cleanup is a task window and cannot reach `MainViewModel`), so nothing
can be started from the row until it ends, the row's Abort cancels it, and each
stage is shown there as well as in both of the window's status lines. It is
refused while the row is busy. Closing the window mid-purge asks first
(`IConfirmClose`); the purge carries on with the row as its only display.

**The Worker: two markers and a handshake.** `HoldSetForCleanup` writes
`set-N.db.cleaning`; each Worker run on the set holds `set-N.db.backingup`
(`StartSetRun`). Both are refreshed every 5 s and ignored once 30 s stale, so a
process that died cannot hold a set for good. Each side **announces before it
checks** - the Worker takes its marker and then looks for a cleanup, the purge
takes its marker and then looks for a run - so of two that start together at
least one sees the other, and the Worker always gives way: it drops its marker
and keeps its work queued. A full or targeted run that is already going watches
for the cleanup marker every second and cancels itself (`SetRun.StoppedForCleanup`
tells that apart from shutdown: the run returns DidNotRun, or requeues its paths,
rather than counting as a failure with backoff). The purge waits for the run's
marker to go before it touches anything, and that wait is cancellable and changes
nothing. Relocations are not stopped - they are quick renames over a queue that is
cleared as they start - so the purge just waits for them. A journal drain inside
a full scan backs up the scanned set under the scan's run (`SetState.ActiveRun`);
it must not announce itself again or end the marker. Markers are best effort: one
that cannot be written is the state of things before markers existed, and must
not stop the work.

**Re-checks under the lock.** Inside the transaction, before anything is retired:
every record written since the earlier of the two scans began
(`GetRecordsWrittenSinceAsync`; `BackedUpUtc` is round-trip UTC text, so a text
comparison is a time comparison) names a source path backed up again since; those
paths are not tombstoned, and neither their stored copies nor anything written
since is deleted. The one exception is the file of an excess version retired by
id: a newer version only makes it more excess, and version numbers are never
reused. That check cannot see a seed, which records what it adopts under the
files' own times, so after retiring everything, still under the lock, the purge
asks which of the files it is about to delete a live record still points at
(`FindDiscPathsInUseAsync`, one pass over the live rows' `DiscPath`, since that
column has no index) and deletes none of them. That rule needs no knowledge of
what ran since; it is the invariant itself.

**A row is what is purged.** The file rows under a directory have checkboxes, and
used to be display-only: a part-ticked directory was purged whole, unticked files
included, and a directory unticked itself but part-ticked by a ticked
subdirectory was purged too. `GetCheckedSelections` now takes an item's own
selection from its file rows, and `Restrict` narrows the item to what the ticked
rows stand for: a source path (with its stored files, attributed through the
scan's records), a record id, or a stored path. A stored file that cannot be
attributed is in no part and is never deleted on a row's behalf; a catalog-side
item without a path list, which would be purged by directory prefix, purges
nothing when part-ticked. The unticked rest stays listed, unticked, and
`SettleCheckState` makes a rebuilt tree's boxes agree with its items - they used
to show ticked over an unticked leftover, and Clean Selected then did nothing.

**One operation at a time in the window** (`IsBusy`). Scan catalog, scan for
exclusions, scan destination, Analyze, Apply and Clean Selected each wait for any
of the others. A catalog scan used to block the rest while a reconcile or a
destination scan blocked only itself, so Clean Selected could run during Apply
and a catalog scan during either. Nothing is gained by overlapping them: they
walk the same drive, and the two writers act on lists the others produce.

**Reconcile's Apply writes only what it re-checked.** Apply acts on records read
at Analyze, which can be long before, and wrote them back whole through
`UpdateFileRecordAsync` - undoing whatever had happened since: a row Cleanup had
retired came back to life (and its manifest was deleted), and a row a backup had
moved into the history was retired at, or flipped to, its old path. It now uses
`FlipFileRefToPlainIfUnchangedAsync` and `MarkFileRecordDeletedIfUnchangedAsync`,
which write two columns and one, and only where the row is still live at the
path Analyze read; anything else is skipped and counted. That holds whatever
changed the row - this window, the row, or the Worker - so it needs no
coordination of its own. The rule generalises: **a record read some time ago may
be used to find a row, never to overwrite it.**

A row is pruned only when `FileReach.Look` says that its file is gone, at Analyze
and again at Apply, and for a reference that every recorded copy of its content is
too. `TargetPresent` covers a destination that is away as a whole; this covers a
link inside it whose drive is. What cannot be told is counted (`OutOfReach`) and
said.

Pinned by `tools\excess_versions_test` §12 and §13, against real backups and a
real destination scan; reverting the selection rule fails six of §12's checks,
and reverting Apply fails four of §13's.

## A configured destination is not a present one

A backup set's destination is a saved **path string** (`JobOptions.TargetDirectory`).
Having one configured says nothing about whether the removable drive is plugged
in, the share is up, or the letter still points at the same volume. Anything that
is about to change the catalog on the strength of what the destination contains
must ask `DestinationFilePurger.IsAvailable` first.

This matters because **absence is not an error** down at the filesystem: `File.Delete`
on a path under an unplugged drive raises nothing that a caller distinguishes
from "already gone", so a purge against a missing destination completes with zero
deletions **and zero failures** — the exact signature of a purge that had nothing
to do. The catalog half, meanwhile, succeeds unconditionally, because it is local.

The failure mode is therefore not "an error was swallowed" but "half a two-part
operation ran and reported success". And it is not symmetric: the surviving half
tombstones rows, and every catalog-side category classifies only ACTIVE files, so
those files leave the catalog scan permanently and remain visible only to the
destination scan's catalog-deleted category.

`CatalogReconcileService` had guarded this since it was written; the purge did
not, for months. **When adding an operation that pairs a catalog write with a
destination write, the guard goes at the top of the operation, not inside the
destination half.**

## A set's backup lives in one folder, and only `BackupRoot` names it

With "Create subdirectory" a set's backup lives in `Destination\Subfolder`; its
records' `DiscPath`s are relative to that folder, and each disc record is
labelled with it. `JobOptions.BackupRoot(livePath)` (and `BackupRootFor`, for an
editor's unsaved fields) is the one place that combines the two. It used to be
done by hand at each site, and three got it wrong by using the destination
itself:

* **the Worker** (`ResolveDestinationAsync`): its scheduled and continuous runs
  wrote into the destination itself while the app's wrote into the subfolder, so
  one set's catalog held copies in two trees;
* **Cleanup**: it scanned the destination itself and deleted there - the set's own
  stored files were missed, and another set backing up to that folder could lose
  copies at matching paths;
* **the removal of dropped sources** after an edit, likewise.

A data-loss bug that needed only a non-default checkbox and two sets sharing a
destination. Cleanup's availability check uses the backup folder too: until the
first backup makes it, nothing can be there to clean, and refusing is the safe
answer. Connection is still judged on the destination (the resolver's), since the
subfolder does not exist before the first run. Change Destination relabels discs
labelled with the old backup folder and, for Worker runs before the fix, with the
old destination itself. Pinned by `tools\excess_versions_test` §21 (Cleanup
deletes in the subfolder and never the same path beside it) and
`tools\worker_idle_test` C11.

**Nothing works in the backup folder while live records belong to another.**
`ICatalogRepository.FindLiveRecordsOutsideAsync` returns the label of a disc
holding live records whose folder is not the set's backup folder. That happens
when the subfolder setting or name changed, when the destination was retyped in
the editor rather than moved with Change Destination, or when an older Worker
wrote beside the subfolder (above). A backup into the backup folder would not find
those copies, so each changed file's earlier versions would lose their files.
Cleanup, removing dropped sources and the retention offer delete in the backup
folder, so they would retire those records and leave their files behind. Reconcile
would see them as missing and prune them. So:

* **the Worker** refuses the set at all three of its paths (full, targeted,
  moves), holds its automated backups and logs once (`RefuseUnusableBackupFolderAsync`);
  moves stay queued;
* **backing up in the app** explains in a "Backup Folder Changed" box, and so does
  **removing dropped sources**, which asks before its review rather than after;
* **the retention offer** is not made, and the status bar says why;
* **the editor** asks ("Change Backup Folder") before a save that moves the
  backup folder (destination, "Create subdirectory", subfolder name) while files
  are recorded outside the new one: on the Save button, at Yes on the close
  prompt (No keeps the editor open) and before seeding. Yes at the close prompt
  cancels that close and runs what the Save button runs, once `Closing` has
  returned, so the catalog is never waited for inside the handler, and a failure
  leaves the editor open with the edits. The save at File > Exit cannot ask and
  is left to the refusals;
* **Cleanup** treats the backup folder as unusable, with a banner saying why: no
  purge, destination scan or reconcile. The same banner tells a backup folder that
  does not exist while the folder above it does (a subfolder before the first
  backup) from a drive that is not connected.

What each says about the way out is one text, `RecordsElsewhere.Advice`. Records
just above a subfolder can mean that "Create subdirectory" was turned on after
backing up (turn it off), or that the set has backups both there and in the
subfolder, from a Worker before 1.18 (clear the history, seed from the
subfolder). The advice names both rather than guessing.

Each asks again at the moment it acts, and Cleanup raises its busy flag before
asking, so that a second click cannot start a second purge. A failed check counts
as a refusal. "Another folder" ignores the drive letter, since a drive followed to
a new letter is relabelled by nothing. `JobOptions.SameFolderOnAnyDrive` is the one
definition, called by everything that compares: the catalog check reads the set's
few distinct labels and compares them in C#, then looks for live records only
under labels that differ. SQLite's `NOCASE` folds ASCII letters only, so a SQL
copy of the rule would disagree with it on a name like "Ärger". Change Destination
relabels by the same rule (`MainViewModel.RelabelDiscsAfterMoveAsync`), so a set
recorded under two letters of one folder comes out of a move whole. The way out is
the message's: move with Change Destination, put the subfolder setting back, or
clear the set's history and start afresh. A set with records both in and beside
its subfolder has only the last.

**Another set's backup folder inside this one is not Cleanup's.** The destination
scan skips every other set's backup folder that lies strictly inside this set's,
since their files are in no catalog it reads and would all be offered as
untracked. Pinned by `tools\excess_versions_test` §22, `tools\worker_idle_test`
C12-C14 and `tools\editor_save_test` §26.

**A backup folder belongs to one set.** Two sets in one folder would each list the
other's files as untracked in Cleanup, offered for deletion. With the same
records, as the old Copy "Backup history" option made them, either set's purges
and retention delete files the other still records. And backups of the same files
would number their versions apart in one tree.

`JobOptions.SharesBackupFolderWith` says what "the same folder" is: the same
volume, by identity when both sets know it and otherwise by drive letter, since
rotating backup drives can hold one folder name at one letter, and the same folder
on it. On one volume the folders compare relative to its root (from
`DestinationSubpath`), so a volume reached through a mount folder and through a
letter is one volume. Paths compare as Windows resolves them (`JobOptions.SamePath`:
`GetFullPath`, so "..", doubled separators and trailing dots or spaces are
disregarded). One folder inside another is not the same folder.
`BackupFolderOwners.FindOther` finds the owner from every set's options, read
without their selection trees.

Every check compares a candidate whose identity has been looked up on this
computer (`MainViewModel.ResolvedCopy`), and the identity it was judged by is
saved with it. The editor's save captures a missing one, and Copy saves the
options it checked. Left for the next backup, the identity would come from
whichever drive had the letter by then. An identity this computer cannot resolve
is not kept on import (`BackupSetTransfer.LocalizeDestination`). A disk can carry
its GUID to another computer (the author's 6 TB drive did, and its imported set
followed it from `I:` to `F:`, which the import's closing message now says), and
such an identity is kept. One that does not resolve is dropped: it would never
resolve here, leaving the destination "not connected" for good, and it would
compare as another volume. It is not looked up from the path at the import, since
that letter may be another disk's here, but at the set's next save or backup,
once the user has checked the destination. A drive unplugged during the import
cannot be told from a foreign GUID, and loses its identity too. Source identities
are left as exported: one that does not resolve is skipped, and the paths are used.

Nothing gives a set a folder another set has:

* **the editor** refuses on every save path, for a new set or a changed folder,
  but not for an unchanged one, since editing is how two sets saved before the
  rule are separated. File > Exit closes open editors first, while they can still
  refuse (`App.ExitApplication`). A Yes at an editor's prompt saves as the Save
  button does and then carries the exit on (`ClosingEditorsForExit`); an editor
  that stays open, after Cancel or a refused save, keeps the app running;
* **Change Destination** refuses before its confirmation;
* **Import** refuses a set whose folder is already here, before importing;
* **Copy** refuses in its dialog as soon as the destination names a set's folder,
  by path, and against the catalog by volume when the dialog closes. A refusal
  there brings the dialog back with its choices. It suggests a folder named for
  the copy beside the original's, taken by no set
  (`MainViewModel.SuggestedCopyFolder`); the suggestion follows the copy's name
  until the destination is edited. A new folder is made when the set is created,
  since a share has no volume identity and counts as connected only while its
  folder exists. The copy never carries the original's subfolder, and its old
  "Backup history" option is gone: it only worked with the original's own folder;
* **Seed from Existing Backup** refuses a folder another set shares: the seed
  would record that set's files as this one's and file some of them away.

Every check that reads a volume or the catalog runs off the UI thread, since the
path can be a slow share.

**Two sets that already share a folder** are held as for records elsewhere (the
same three places). The Worker refuses and holds both, and lifts a hold it put on
for sharing once the set shares no folder: separating them usually means changing
the other set, which leaves this one untouched. A hold from before a restart is
not known to be the service's, and the row's Resume link ends it. The app refuses
to back either up, to remove dropped sources, and the retention offer
(`MainViewModel.BackupFolderRefusalAsync`, "Backup Folder Shared"). Cleanup treats
the folder as unusable, and so does a check that fails, which says so. All say the
way out (`BackupFolderOwners.SharedAdvice`): delete a set that is a copy of the
other, or clear one set's history and give it a folder of its own.

The editor also stops putting a changed destination back. It used to save the new
path with the old volume identity, from which the resolver rebuilt the old path at
the next backup. A destination that differs from the editor's own copy of the
options is a change, and loses the identity, which the save captures again from
the new path. One that a drive's letter change moved while the editor was open is
not a change, and keeps it. Pinned by `tools\excess_versions_test` §23,
`tools\editor_save_test` §21 and §27, `tools\worker_idle_test` C15 and
`tools\history_transfer_test` 1.

## An empty catalog is not an empty destination

The engine numbers a file's versions from the catalog (`GetLastVersionAsync`,
`HighestVersion + 1`) and files the superseded copy at `{drive}_prev\rel.v{N}`.
Every path to a catalog that knows less than the destination - a set imported
without its history, re-created by hand, cleared with Clear Backup History, or
seeded by a seed that skipped `_prev` - restarts that numbering at 1 over a
destination whose `.v1`, `.v2`, … already exist. The `_prev` move used
`File.Move(..., overwrite: true)`, so each later change silently destroyed one old
version. That is how the first two sets ever moved to a new computer behaved:
"Never backed up", then the Worker began a 1.6 TB re-copy a minute after the
import (see known-issues.md). Four defences, each sufficient for part of it:

* **The engine never overwrites a version file it does not own.** At the `_prev`
  move, a version file already at the record's number belongs to no record (the
  catalog's only record of that number says its copy is at the current path), so
  the catalog and the drive disagree, and **which file holds the record's
  content decides what happened**. If the current copy matches the record (hash,
  or size for a record seeded without one), the `.vN` is history the catalog
  never had: the copy is filed under the first number above both
  `HighestVersion` and every `.vN` on disk and the record renumbered to match.
  If instead the existing `.vN` matches, the catalog is *behind* the drive - the
  old computer backed up again after its history was exported, or a batch was
  uncommitted when the snapshot was taken - so the record is pointed at its `.vN`
  unchanged and the newer, unrecorded current copy becomes a version record of
  its own under the fresh number. (Renumbering in that case labelled the newer
  bytes with the old hash; the review of this change caught it.) Either way the
  new copy is numbered after the fresh number and the move is `overwrite:
  false`. Cost: three `File.Exists` probes per versioned write, plus one read of
  the current copy only when they find a collision.
* **History travels with an export.** `BackupSetTransfer` writes a zip of
  `backupset.json` plus `history.db`, a `VACUUM INTO` snapshot taken through its
  own read-only connection (the set's connection would hold its gate for the whole
  copy, and cannot `VACUUM` at all while a backup's transaction is open on it).
  Import `ATTACH`es the snapshot to the new set's connection and copies all four
  tables in one transaction. **Only disc ids are remapped**: they are global
  (allocated from the master's `DiscOwners`, in one transaction - a directory set
  gets a disc per run, continuous runs included, so tens of thousands is normal),
  while file, chunk and block ids are local and are kept, which only an empty
  target can guarantee - hence the emptiness check. A failed history import
  deletes the set it created: a set claiming a last-backup time with no records is
  the trap this exists to close. Settings-only exports stay the old plain JSON, so
  older versions can still read them; the two are told apart by the zip magic.
* **The catalog-empty check** (`DirectoryBackupService.FindUntrackedBackupAsync`):
  no file records at all (one `EXISTS` probe) **and** a file under the destination
  path of one of the set's own selected roots, current or `_prev`. Scoped to the
  set's roots on purpose: sets sharing a destination folder with different
  sources, or pointed at a folder of unrelated files, never trigger it. The GUI
  asks (seed / back up anyway / cancel) before its scan; the Worker refuses and
  logs once per destination, because "copy it all again" is not a choice to make
  on the user's behalf. Once the catalog has a single record the check is free and
  never fires, which is also why no "user confirmed" flag is needed.
* **The automated-backup hold** (`JobOptions.HoldAutomatedBackups`). Set by
  import, Clear Backup History and seeding, honoured by the Worker's
  `ReloadBackupSetsAsync` (`active` excludes held sets), cleared by the first full
  backup the GUI completes (including one that found nothing to copy) or the
  row's Resume link. Seeding needs it for a reason of its own: the seed commits
  in batches, so a Worker full scan that started mid-seed would treat every path
  not yet reached as new. It is written straight to the catalog from a fresh read;
  the editor's Save writes back whatever the catalog holds at that moment
  (`CarryStoredStateAsync`) rather than its own copy's value, which re-paused a set
  released while the editor was open, and `SnapshotEditorSettings` blanks it so it
  cannot pose as an unsaved edit. On
  release the Worker moves its in-memory clocks up to `LastBackupUtc` (only on
  release: `LastBackupUtc` is bumped by targeted runs too, and timing the safety
  net from it is exactly what `LastFullScanUtc` exists to avoid).

**Where a source path is stored** below a destination, a disc's staged tree or
a restore's destination: one mapping, `SourcePaths.Split` (Core), which backup,
disc staging and restore all use, since a file comes back where it was stored
only if they agree. A drive's path goes under its letter (`C:\Users\f` under
`C`, `Users\f`); a share's under `_` with its server and share
(`\\srv\docs\f` under `_`, `srv\docs\f`): its rest alone would be rooted, which
`Path.Combine` takes for the whole path, and two shares' files would meet. The
seed reads `_` back as shares, and the editor's seed ticks each share's top
folders as sources (`SelectSeededFoldersAsync`), as it ticks a drive's; whether
they can be reached is asked off the UI thread, of each share once and every
share at once: the first question to a server that does not answer takes some
20 seconds (Windows then remembers it for a while).

**The seed** now walks each drive folder and its `{drive}_prev` twin together,
folder by folder, so all stored forms and versions of one source path are in hand
at once; it records each version under its own number (backup time = the version
file's write time, which is when it was copied - copies do not carry the source
timestamp - and what retention ages it by), numbers the current copy after them,
and commits whole paths in batches so a cancel can never leave a path
with history but no current copy (a re-run skips paths already present and would
never fill the gap). A file's source path comes from where it sits, never from a
`.fileref`'s own `SourcePath`: relocation moves manifests without rewriting it, so
after a rename it named the old file. After a seed it ticks the folders it found
only for a set with no sources yet; in an existing set that widened the selection.

**Two stored forms at one current location are two versions.** `index` and
`index.fileref` side by side were written by different backups. The newest (by
write time, which is when it was copied) is the current copy; each older one is
moved into `{drive}_prev` under the next free number and recorded, as the engine
would have filed it. All hashing is done before any move, so a cancel cannot
strand a moved file unrecorded; a file that cannot be moved stays where it is,
untracked, and is counted. The seed used to keep the plain form whatever its age
and leave the other untracked: on one real destination 23,190 `.fileref`s, every
one an older pointer to EMPTY content (git's index and `.claude.json` are briefly
zero bytes while being rewritten), which Cleanup's destination scan then listed as
untracked straight after the seed. Keeping "plain first" could also record a stale
plain copy as current, or leave out a plain copy that another file's `.fileref`
needs for its content. They came from continuous backup applying a rename OVER a
backed-up file (git's `index.lock` -> `index`) as a move: `MoveTargetedAsync`
relocated the renamed file's `.fileref` beside the target's plain copy and merged
the two chains. It now falls back when the target path already has a backup (any
record, live or not, so no two chains ever share a path), which backs the target up
as its next version; only a case-only rename, the same file, still relocates.
Two forms of one numbered HISTORY version (`x.v3` and
`x.v3.fileref`) cannot both be version 3, so there one is still kept (plain, then
`.dedup`, then `.fileref`) and the other left untracked.

**Catalog-writing work holds the set's row, wherever it was started.** Seeding,
Clear Backup History, the removals after an edit, Remap Source Drive and an
import (for the set it creates) call `BeginRowWork`/`EndRowWork`: the row goes into
`IsRunning` with `BusyActivity` set ("seeding"), its scan-phase status line shows
the progress, and `ScanCts` is a token linked to the editor's own, so the row's
Abort stops it. Reusing `IsRunning` rather than adding a flag is the point: every
per-set command, `RunIncrementalFlowAsync`, the task-window conflict check and
`LoadBackupSetsAsync` already treat a running row as untouchable, so a backup
cannot start mid-seed from any path (the editor is modeless, and the post-edit
"back up added folders" offer reaches the backup flow without the row's button).
The reverse holds too: seeding or clearing is refused while the row is running a
backup. The work outlives the editor - Save and ✕ close it, the work carries on on
the row - so the seed must not touch the editor's tree once it has closed
(`editorClosed`), and the row is released before anything that could still throw.
The post-save reconcile prompts are skipped while the row is busy. A duplicate
analysis is read-only and blocks nothing; if the editor closes mid-run it moves to
the row's `BackgroundWorkText` line with Stop (`CarryDedupAnalysisToRow`).
Pinned by `tools\editor_save_test` §15, which freezes a seed by holding the set's
cross-process write lock. Cleanup's purge holds the row the same way, and also
holds the set against the Worker; see "A purge acts on an old scan, beside
writers that are not old".

**Restore follows the destination, not the disc label.** A directory backup's
disc record is labelled with the destination folder as it was when that run
happened, and restore found files only through that label. Nothing relabels
discs when the drive is followed to a new letter or the set is imported where the
drive has another letter (Change Destination relabels only discs matching the
path it changes from), so every version backed up before such a change failed to
restore with "Backup folder not found". `RestoreService.FindDiscRootAsync` keeps
the label when its folder exists and otherwise falls back to the set's current
destination, where the files sit at the same relative paths.

## "No tiers" means two opposite things, so it has one definition

A tier set with no tiers either **excludes** its files from backup (any set but
Default: the "None" set, or a custom set emptied) or **backs them up with no
history** (Default, the fallback for unmatched files: the engine's
`keepVersions` is false, so the current copy is overwritten in place). Every
check goes through `VersionTierSet.ExcludesFromBackup` / `KeepsNoHistory`; never
test `Tiers.Count == 0` alone. The per-file exclusion filters (engine
`BuildExclusionFilter`, editor `GetExcludeFilter`) did exactly that. They only
consult the resolver once some set excludes by pattern - but a "None" set with
patterns is the norm, and then an emptied Default excluded **every file no other
set matched**: on a real set, everything outside a list of text and code
extensions would have stopped being backed up, and Cleanup would have listed
their backups under "matches configured exclusion" for deletion. Pinned by
`tools\excess_versions_test` §7, which fails against the old check.

**Earlier versions of no-history files are excess, but are removed only after
review.** Removing Default's tiers stops new versions, but the retention pass skips
a path whose tiers are empty, so the versions it already had would stay for good
(88 GB on one real set). `VersionRetentionService.FindVersionsNotKept` counts every
earlier version of a `KeepsNoHistory` file as not kept, newest included (the
tiered rule "never delete the newest earlier version" exists to keep a rollback,
which a set that keeps none has declined). Automatic retention deliberately still
skips them: an edit to one setting should not have the next backup delete tens of
gigabytes unreviewed. Two places offer them for review: Cleanup's Excess Versions,
and the editor straight after a retention change (below). Excluded files'
versions stay the exclusion category's.

**One tier walk.** `VersionRetentionService.SelectExpired` is the tier rule
(youngest tier first; per tier keep its newest `MaxVersions`; never the file's
newest earlier version), and `FindVersionsNotKept` is the policy around it for
review (an empty Default's versions too; an excluded file's never). The backup's
retention pass, Cleanup's Excess Versions and the editor's offer all go through
them. There were two hand copies of the walk; Cleanup's said it "replicates"
the engine's, which is how copies drift.

**Every full backup runs the retention pass, one with nothing to copy too**
(`DirectoryBackupService.RemoveExpiredVersionsAsync`): versions expire by age, and
by a setting made stricter, whether or not files change. So the app and the Worker
call the engine with an empty plan as well. (A targeted run looks only at the
paths it wrote.) The pass reads the earlier versions through their index: 65,000 on
a real set take 0.5 s, or 3 s when not in memory, after a source scan of minutes.
It does not touch the destination unless one has expired. A run with nothing to
copy has not touched it before then either, which asks two things of the pass:
- The drive may have been unplugged since the scan began. `FileReach.Look` tells a
  file that is gone from one out of reach by the reason it could not be opened: its
  folder says that it has no such file, or it cannot be asked. Two questions
  (`File.Exists`, then its folder) would leave a moment for the drive to come back
  in, and a mount folder or a junction is still listed when the drive it leads to
  is away. A folder found out of reach is not asked about again in that pass, the
  versions elsewhere still go, and the run says how many it could not delete.
- It begins a `DestinationWrites` of its own, for the copies it makes of expired
  content that a reference still needs. Without one their flush fails, and the
  expired version stays, to be copied again by every run.

**Earlier versions have an index of their own.** `IX_Files_ActivePrevious` is a
partial index on live rows whose `DiscPath` contains `_prev` (a superset of
`HistoryPaths.IsPreviousVersion`, the first-segment test, applied to what it
returns). They are a small minority: 21,919 of 12,255,940 rows on one real set,
where a full scan for them took 112 s - and every full backup's retention pass
read the whole set to find them. The query must use the index's predicate word
for word, or SQLite cannot prove the index covers it (`tools\excess_versions_test`
§19 checks the plan). **It is not in `SetSchema.sql`**: that script runs on
every open and must never need SQLite's write lock on an existing database,
while building this index is a full scan under it. The first reader builds it
(`EnsurePreviousVersionIndexAsync`) under the set's cross-process write lock, so
the other process's writers wait on the lock file, with no timeout, rather than
failing on the busy timeout. Built once per set database; a caller can say why
it waits (`onIndexing`): the backup engine's retention pass shows
`DirectoryBackupService.IndexingEarlierVersionsMessage` on its progress line, and
the Worker logs it, since its first full backup after an upgrade otherwise sat
silently on "Applying retention rules" for minutes with the set locked. Seen from
inside a caller's transaction, the index is never remembered as built, since it may
be that transaction's own uncommitted build, which a rollback removes; the check
is a cheap read next time. The in-use check (`FindDiscPathsInUseAsync`) reads
once. It reads through the index, building it if needed, when asked only about
earlier versions' paths, and reads every live row when asked about any other path.

**After a retention change, the editor offers the versions it no longer keeps.**
Without it they stayed until the user happened to open Cleanup (an emptied
Default's for good). On a save whose retention settings differ from the editor's
as it opened, `OfferToRemoveVersionsNoLongerKeptAsync` reads the set's earlier
versions through the index, applies `FindVersionsNotKept`, drops the copies a
`.fileref` needs, and shows the rest in the review tree. "Differ" compares
`RetentionSignature`s of options built **through the editor** at both ends
(`EditorJobOptions`, the same path `SyncSettingsToJobOptions` writes by): from the
stored options, a load-and-save round trip that normalised anything would have
offered removals after every save. It runs after the source reconcile, whose
removals can take some of the same versions, is independent of
`ReconcileAfterEditMode` (that setting gates a source scan that can take hours;
this one reads an index, and the review tree is itself the question), and is
skipped while the set is busy. The purge holds the set's row like the removal of
dropped sources, then, in one transaction: re-reads the records by id
(`GetLiveDiscPathsAsync`: one retired since is left alone, one a rename moved is
deleted where it now is), retires them through `RetireRecordsKeepingNeededCopiesAsync`,
and keeps any file a live record still points at; files are deleted after the
commit. Pinned by `tools\editor_save_test` §25.

**Cleanup must not delete a copy a `.fileref` needs.** A `.fileref` stores no
bytes; it resolves by hash to an active plain copy. The engine's retention pass
promotes a reference before deleting the last plain copy of its content; Cleanup's
purge copies nothing, so it holds such copies back instead, via
`ICatalogRepository.GetNeededContentCopiesAsync` (one per content, the newest;
none when the reference is being deleted too). It asks twice. At scan time,
against the Excess Versions list, so what is shown is what will go. And again in
the purge, **inside its catalog transaction** (which holds the set's write lock,
so no reference can appear in between), against everything being deleted in every
ticked category (`RecheckNeededCopiesAsync`): an excess copy can be listed because a
second plain copy survives, and that second copy can be in "deleted from disk",
ticked too; and a backup between scan and Clean can make a new `.fileref` to a
listed copy (a reverted file). Only excess versions can be held back. This
applied to tiered excess versions all along; making the newest earlier version
deletable made it likely, since that is the usual anchor.

**A reference resolves to a copy whose file is there.** A content can have several
plain copies recorded, and a record can outlive its file. Every resolver of a
`.fileref` goes through `PlainContent.FirstExistingAsync`: the first of the
content's recorded plain copies, in path order
(`ICatalogRepository.GetActivePlainContentPathsByHashAsync`), whose file exists.
That covers restore, Verify, Cleanup's reconcile, the engine's own checks and the
backup's choice of anchor. Taking the first recorded copy, whatever became of its
file, made Verify call intact references broken and restore fail on them. It also
made the backup write each new duplicate as a reference to a file that was gone,
broken from birth. Now a duplicate whose every recorded copy is gone is stored
with its real bytes, and the references already pointing at that content resolve
to it again. Pinned by `tools\excess_versions_test` §24.

**A path that comes back continues its chain, and revives only what can be read
back.** Retiring a path's records keeps their copies on the drive: the Worker does it
when a file moves out of the set (`BackupWorker.MarkMovedOutAsync`), which a program
that saves by renaming the old file away first can trigger if a poll lands between the
rename and the write. When a later backup finds a file at a path whose newest record is
retired, `ReviveChainAsync` (from `ExecuteCoreAsync`, before the file is read) makes live
again what of the chain can be read back. The test is the newest record, not the newest
live one: the guard that retired the path may have kept an earlier version live for
another file's reference. The candidates are the retired records under `_prev` and the
newest record wherever it is stored; an older retired record at the current location
describes bytes since overwritten. Each must pass `CanReviveAsync`:

- a plain copy is re-read and hashed, since Verify's repair retires a copy whose bytes
  changed and reviving it unread would undo the repair;
- a `.dedup`'s manifest must match the record and all its blocks be in the store;
- a `.fileref`'s content must be empty or have a live plain copy whose file is there.

Plain copies go first, then references, which may resolve to a copy just revived, the
newest included. If the newest record is revived the file is then an ordinary changed
or unchanged one. If not, the path is `resurrecting` from that record, whatever older
version is live: its numbering continues, its copy is filed under `_prev` (un-deleted
there only if it passes `CanReviveAsync` after all, as a copy found at its own `.vN`
can), and the file is copied afresh, plain when nothing live holds its content. Taken
as the head, a live earlier version would make the bad copy at the current path look
like a newer one the catalog never recorded, and the backup would record it.

The guard on retiring only protects a copy against references outside the retired
records. A reference retired with its copy and then revived alone was left resolving
to nothing. Under 1.17.0, a program's saves did this to `big.ftsl` on the author's set:
all ten earlier versions were retired, and the reference revived in place pointed at one
of them. It also happened to review worktrees that were removed and made again. Pinned
by `tools\excess_versions_test` §25.

**A seed records no reference whose content is not on the drive.** A backup written
by an older build can hold `.fileref` manifests whose plain copy is gone. Recorded as
backed up, such a reference restores nothing, and no backup would ever copy its file
again. After recording and hashing, a seed retires the references it recorded whose
content has no live plain copy recorded
(`ICatalogRepository.RetireSeededReferencesWithoutContentAsync`). Retired, they keep
their version numbers, which the stored files' names still use; a row deleted outright
would let a later backup adopt such a manifest again as a live reference. A re-run
skips only paths with live records, so it records them again: a record that an earlier
seed of the same files already retired is then deleted instead, and re-running adds no
rows. Each such file is the next backup's to copy, as one whose copy was pruned for
being missing is, and the seed's summary counts them
(`SeedOutcome.ReferencesWithoutContent`), outside the files and versions it imported.
A stopped seed checks nothing: the copy a reference resolves to may be in a folder the
walk had not reached, and Verify finds whatever stays broken. The check is of recorded
copies, not their files, which a seed has just found; Verify judges files. Pinned by
`tools\excess_versions_test` §26.

**A retired copy a reference needs comes back.** A set whose references broke before
the guards existed has live references whose content's only copy is retired, often
with its file still there. `ContentAnchors` takes candidate retired plain copies and,
for each content, makes live the newest one that is needed and still holds it, in two
steps. It is needed when a live reference resolves to its content and no live plain
copy whose file is there does. It still holds the content when its file hashes to the
record's hash. A candidate at a file's current location counts only if it is that file's
newest record, since an older one there describes bytes the next backup of the file may
write over unawares. `CheckCopiesAsync` reads and hashes the candidates before the set's
write lock is taken, recording each file's size and write time. `ReviveCheckedAsync`
then runs inside the caller's write transaction (without one it throws:
`ICatalogRepository.OwnsWriteTransaction`). It rechecks only cheap facts, so the lock is
held briefly: the record is still retired as it was, still needed and allowed where it
is, and its file has the same size and write time. No backup can change a copy between
that recheck and the revival. Two callers, each passing only what is at risk:

- Verify's repair passes the retired copies (`ICatalogRepository.GetRetiredPlainCopiesAsync`,
  which reads every record because no index covers retired ones) of the contents its
  broken references cannot find. It leaves alone the files whose references it mended:
  no copy is needed, and for a file whose source is gone it is the only way back. Once copies are given back the repair
  runs to the end, window closed or not.
- Cleanup's purge passes the retired records at the "deleted in the catalog" files
  ticked. That category is decided by stored path alone, and it would otherwise delete
  the last copy of such content.

A copy made live is an ordinary live record: Cleanup lists one whose source is gone,
and its guard keeps it while a reference needs it. Pinned by
`tools\excess_versions_test` §27.

**Empty content needs no copy** (`Core.EmptyContent`). A backup stores an empty file
plain, never as a `.fileref`: there are no bytes to share, and a manifest is larger than
the file. Older builds did write such references, thousands on the author's set, all
resolving to one empty file. One whose anchor goes is still not broken: restore writes
the empty file, as do the catalog-free restore and `tools\lithic_restore.py`, and
Verify, reconcile, the seed's check, the revival of copies and the backup's post-copy
check pass it by. They all ask `PlainContent.LocateAsync`, which says where a reference's
content is: nowhere needed, a copy's path, or nowhere (`ResolvesAsync` for a yes or no).
A backup's test is the hash, not the size. Pinned by `tools\excess_versions_test` §28.

**Verify reports a wrong anchor for itself and for every reference to it.** With
"Verify file contents", each plain copy is hashed once however many records share it,
and its actual hash is kept, so every record that resolves to it is compared with its
own expected hash. A corrupt anchor reached first through a reference was once reported
only for that reference: Verify's repair then retired the reference alone, and the next
backup revived it against the same bad copy. Pinned by `tools\excess_versions_test` §29.

**Overwriting in place retires the old record.** With no history the new copy
replaces the old one at the same path, and the old live record must be marked
deleted in the same batch (`replacedRecord` in `ExecuteCoreAsync`). It stayed
live, claiming the old content at a path that then held the new bytes: a
`.fileref` to the old content restored the new bytes (restore does not re-hash),
a later file with the old content became a reference to nothing, and the stale row
counted as a surviving copy in Cleanup's guard. Before the overwrite,
`EnsureContentReachableAsync` gives the bytes to a reference that needs them
(promotes it at once; retention does the same a batch at a time). If that fails,
the old copy is kept as an earlier version rather than overwritten. A stored file left under another name when the
storage form changes (plain to `.fileref`, say) is deleted. This path used to run
only for an empty Default with no exclusion set, which is why nobody hit it.

**Directory pruning respects first-match order.** `BuildDirectoryPruneFilter`
skips a whole subtree for an excluding set's patterns, but tier sets are
first-match: a set that keeps history and comes earlier can claim files inside
(`x\tmp\a.docx` under `*.docx` ahead of `*\tmp\*`). Patterns of excluding sets are
collected only until the first non-Default set that keeps history; "None" is
always second, so the normal case prunes as before.

**Cleanup's later phases skip exactly the files other categories offer.** They
skipped every file under a removed or deleted-from-disk item's directory. A
deleted-from-disk item can be a folder that still exists with one file missing,
so its present files could show no excess version, catalog duplicate or manual
exclusion match (`AlreadyOfferedFilter`; every such item lists its paths).

**Tier edits are edits.** They live inside the tier sets - `TierSetViewModel.Tiers`
and each `RetentionTierViewModel` - where the editor's dirty flag never looked,
so adding or removing a tier or changing its numbers left Save disabled and the
close prompt silent (the edit was lost on closing). `TierSetViewModel.TiersEdited`
reports them, and the editor subscribes to every tier set it holds. A change in
the NUMBER of tiers also invalidates the cached exclusion filter, since it can
turn a set into an exclusion set. Pinned by `tools\editor_save_test` §16.

## Export and import show their progress, and stop when told

Both run in a modeless `ProgressDialog` with the step, a bar and Cancel, and end in a message
saying where the file went (with an offer to show it in Explorer) or what was
imported. An export with history once ran for minutes with only a status-bar
line, and the file appears under its name only once complete, so a user could
not tell a running export from a failed one. The steps report at the
`ProgressCadence`:
- **copying the history**: `VACUUM INTO` is one statement, but it writes its
  file as it goes, to about the size of the pages it copies (96% of them in a
  measured run), so `BackupSetTransfer` polls the file's length against
  `GetSetHistorySizeBytes` — the pages in use, `(page_count - freelist_count) *
  page_size`, since free pages are not copied and the file length would
  overstate it. The copying connection carries an SQLite progress handler that
  returns non-zero once the token is cancelled, so a cancel stops the statement
  part-way with `SQLITE_INTERRUPT`, wherever in its run it lands (unlike
  `sqlite3_interrupt`, which is lost if it arrives before the statement
  starts); `history_transfer_test` §10 checks the stop is far quicker than the
  rest of the copy;
- **compressing / extracting**: a counted stream copy instead of
  `CreateEntryFromFile` / `ExtractToFile`;
- **importing the records**: until the first records go in (creating the set,
  waiting for the set's write lock, which a backup may hold, sizing the
  history) the step says "preparing" over a marquee; then the `INSERT ...
  SELECT` of files, chunks and dedup blocks goes 50,000 source row ids at a
  time, inside the one transaction, so the count moves and a cancel rolls the
  whole import back.

Each step ends with a report at 100%, so the line never shows a step
unfinished while the next is getting ready. Each export and import is logged
(start, end, size, duration, cancel).

While a set exports, its row is `IsExporting`, which disables only Delete and
a second Export of it: the export holds its database file open, so a delete
would leave the file behind. Everything else may go on, a backup included,
since `VACUUM INTO` reads a snapshot; the set is not held against the Worker
either. An export's temporary files are named per run (`<file>.<guid>.partial`
and `.history.partial`), so two exports to one file cannot delete each other's.

An import holds the row of the set it creates from the moment the set exists,
before its history goes in: a reload of the list meanwhile (a backup of another
set finishing) would otherwise show a half-made set that could be backed up,
modified or deleted. A cancelled or failed import deletes its set, and its row,
if a reload added one, is removed at once (`EndImport`): released, it would offer
the set's actions until the next reload. One import
runs at a time: two at once could each find the same backup folder free and both
take it. The Import button is unavailable meanwhile, and an opened `.lithic` is
refused before it is offered, at once: opened files wait for each other's offers
(`_openedFilesGate`), not for each other's imports, though files opened together
are imported one after another. The folder is checked before the import starts and
again just before the set is created (`ImportAsync`'s `refuseFolder`): extracting
a history takes minutes, and another set can be given the folder meanwhile.

On a real exit, `MainWindow` calls `RunningWork.CancelAndWait`, which cancels
the work of every progress dialog and Cleanup's purge, and waits for that and for
the work of held rows (`RunOnRowAsync`), up to 10 seconds, to unwind. A process
that simply ends runs no `finally`: an export would leave gigabytes of temporary
files beside the export, an import a set that claims a history its rolled-back
transaction never wrote, and a removal its catalog changed without its files
deleted. A purge, stopped or killed, leaves nothing its next scan cannot finish;
stopped, it lets go of the set at once rather than when its hold goes stale.

## Opening a `.lithic` file reaches the one running window

The installer associates `.lithic` with `LithicBackup.exe "%1"` (component
`ExportFileAssociation`, non-advertised, so plain HKCR rows that uninstall
removes). The app is single-instance per session, so a double-click while it runs
starts a second process that must hand the file over and exit. It writes the
path to `%LOCALAPPDATA%\LithicBackup\open-requests\` (`OpenRequestQueue`: one file
per request, written under a temporary name and renamed so it is never read half
written) and then sets the existing "show window" event. The running app, on that
event or at the end of its own startup, takes every queued request and offers
each in turn (`MainViewModel.OfferOpenedFilesAsync`: what the file holds, then
Yes/No, then the ordinary import). A folder rather than a pipe because nothing
has to be listening at the moment of the hand-over - the running app may still be
on its splash screen - and requests opened together queue in order. Requests older
than ten minutes are dropped unread, so one left behind by a crash does not pop up
later. The GUI runs unelevated, so opening a file never prompts for elevation, and
the queue is per user, as the single-instance names are per session.

## A drive row's size is provisional until its children are sized

Drive rows take their size from `DriveInfo` (used space) so the tree shows
something at once. That figure comes with no file count. A drive is **never
walked on its own**, for its totals or for its filtered totals: the size
scheduler has a single worker, and a whole-drive walk - every drive in the
tree, the backup drive and network shares included - would hold it for minutes
at every open, ahead of the folders the user is looking at and of the plan
check. Instead, once every child the drive lists has a total, the drive takes
their sums (`TakeTotalsFromChildren`, run as each child's total lands and once
its children are listed), and the same for the filtered totals under the
scheduler's filter. While that is under way (the drive is expanded) its count
says "Working..."; while it is not, the count is blank and the size stays the
used space, with or without a filter. The sums describe what the tree lists.

**Calculate size** needs a fully selected drive's totals: an expanded one is
summed from its children, which it sizes; one that is not is walked
(`WalkInsteadOfSummingChildren`). A partly selected one is not needed itself,
only its children. Every size walk leaves out a volume root's own items
(`VolumeMetadataPaths`: the recycle bin, System Volume Information, the page,
hibernation and swap files), which the tree does not list and the backup never
copies, and re-reads a root's direct entries rather than trusting a cached
total. A walk that is cancelled (the editor closed mid-walk) returns and stores
nothing: a swallowed cancellation would leave partial sums cached as totals.

## Continuous backup and full scans interleave; they do not run concurrently

The Worker is **one sequential poll loop** — `CheckSchedules` → `CheckContinuous`
→ sleep — so `await RunFullBackupAsync(...)` parks every other kind of backup for
the scan's whole duration. Measured on the author's machine: full scans average
62–110 minutes and have reached **17.8 hours**, and across the twelve longest of
them exactly **zero** continuous backups fired.

Keep it sequential. Two runs on one set race on version numbering, disc
allocation and dedup refcounts, and the per-set `.writelock` prevents SQLite
corruption without preventing any of those. What a long run must not do is *stop
the world*, and the fix for that is a yield point, not a thread:

* **`ExecuteAsync` exposes a commit-boundary hook.** Its periodic commit is the
  one moment in a long run when the catalog is committed and no transaction,
  per-set gate or cross-process lock is held, so a caller can safely do its own
  catalog work there. The scan is *paused* at a safe point, never raced.
* **The hook must be told what the run owns.** `versionInfo` is resolved once,
  before the copy loop, so anything that writes one of the run's paths from
  inside the hook leaves it assigning a version computed from a stale snapshot.
  The handler receives `pathsThisRunWillWrite` and stays off them. A *different*
  set is fine — its own database, its own snapshot.
* **Hook the time-bounded commit only**, not the pre-large-file flush: a run that
  hits many large files in a row would otherwise call the handler in a tight loop.
* **Some work does not belong at a commit boundary at all.** Scheduling another
  scan, or rewriting the set's selection, is recorded and handed to the next poll.

**A long scan used to invalidate the journal it was running to repair.** Nothing
read the USN journal while a scan held the loop, and a 32 MB journal on a busy
volume does not survive hours — so the scan ended, the wrap was detected, and
another full scan was scheduled. The commit-boundary drain breaks that loop, and
the Worker now grows undersized journals to 512 MB (only ever growing: the journal
is shared with Windows Search and others, and shrinking destroys their history).

**"Did not run" and "ran but some files failed" are different answers.** Collapsing
them into a bool is what silently discarded the failed files' queued deltas, whose
journal records had already been consumed and whose cursor had already advanced.
Only a clean scan supersedes the queue. But the reconcile flag is cleared whenever
the scan *ran*, failures included — leaving it set starts another whole-tree scan
on the next poll, and one permanently unreadable file then loops forever. Failed
files are recovered by keeping their queued deltas, which costs one targeted retry.

**A file another program held is tried again.** A run that fails a file because
another program kept it to itself (a sharing or lock violation, or let go at
every read: `FailedFile.Category` is `Locked`) has the Worker try it again after
30 s, 2 min, 10 min and 1 h (`HeldFileRetries`, one per set in
`SetState.HeldRetries`). Nothing else would: a program that keeps a file it has
just saved, then closes it unchanged, leaves no journal record. A due try is
queued like a change, ready at once, unless the file has left the selection;
the loop wakes for it, and so does the journal drain inside another set's long
full scan (not for a set waiting to reconcile, as the loop does not).

- A run that backs the file up ends its tries. One that fails it again
  schedules the next, whatever failed it, once it has a try scheduled: a
  destination unplugged during the try is found back by the next. A failure
  before the try falls due (a full scan's, the reconciling scan that follows it
  when the journal is not to be had) leaves the try as it is: only the tries
  count, so runs that overlap cannot spend a file's tries in seconds. A run is
  judged by when it began, a long scan reading a file well before it ends; a
  try that fell due while such a run went on is put off by its delay, not run
  straight after a run that has just found the file held.
- A change of the file starts its tries over, even once given up: a document
  saved while its program holds it must be tried until that program lets go.
- A run stopped by a full destination ends no file's tries, not knowing which
  it reached. A run that throws, or is refused, puts each try off by its delay
  without counting it, so that a persisting fault can't keep it falling due.
- A full run ends only the tries of the files in its plan, not those its drain
  scheduled meanwhile; a queued change it found held, now with a try, is left
  to that try.
- Failing at every try since its last change, a file is given up until it
  changes again. The cost falls on a file some program always holds and often
  writes (a registry hive, a mailbox, a virtual disk): a failing try or two at
  each change. Given up once, it is logged quietly (Debug) after that.

Continuous sets only. The schedule is in memory; the whole-tree scan is the
net. `worker_idle_test` C16 holds a new file exclusively until a targeted run
has failed it, C17 through the first full scan; each then lets it go unchanged
and waits for the retry to back it up. Part D tests the schedule's rules.

**Continuous sets still need a periodic whole-tree scan.** They were given none,
on the reasoning that the journal reports everything. It does not: a plain
single-file delete is skipped by `ExecuteTargetedAsync`, a file that failed is
dropped after its retry (or, held by another program, after its last try), and a journal that silently stops advancing looks exactly
like "nothing changed". Time it from the last **full scan**, never from the last
run — every targeted continuous backup bumps the latter, so the busiest sets would
be the ones that never qualified.

## The Worker gives way to the app, set by set

The app never steps aside for the Worker on a set's write lock
(`YieldToWaitingWriters` is the Worker's alone: the work the user is watching
goes first). That is right for the lock, and it made a Worker run that wanted a
set the app was backing up wait for the whole of that backup. Because the loop is
sequential (above), so did everything else the Worker had to do. Measured: a
journal drain inside the i: set's full backup made a quick update of the j: set,
which waited for j:'s lock from 13:37 to 16:48 behind a backup in the app, and the
i: backup sat with it at zero CPU and zero I/O.

So the app says when it is working on a set, and the Worker does not ask for the
lock at all:

* **`HoldSetInApp`**, a marker beside the set's database like the cleanup one
  (refreshed every 5 s, ignored once 30 s stale), is held by `MainViewModel` while
  the set's row is *working* (`BackupSetRowViewModel.IsWorking`: running and not
  yet complete) and not paused. Not merely running - a finished backup's panel
  keeps the row running until it is dismissed, and with failed files on it nobody
  may dismiss it for days; the same predicate decides when Cleanup and the editor's
  post-save removal refuse a busy set. Not paused - a paused backup commits and
  gives the write lock up precisely so other writers can go on, and the Worker is
  one; resuming takes the set back and the Worker stops within a second. The
  review window before a backup is modal and inside the run, so the Worker waits
  while you review; you are about to back that set up anyway.
* **The Worker treats it as it treats a cleanup** (`AppWorkOn`): `StartSetRun`
  checks first without announcing anything, then announces the run and checks
  again, and returns null if the app has the set - the caller keeps the work
  queued, exactly as for a destination that is not connected, and the set's runs
  are not attempted again for two seconds (`WaitForApp`), so a held set costs
  the loop nothing: announcing and dropping a run at every pass made a marker
  each time, which woke the loop again.
  A run already going watches every second and cancels itself
  (`SetRun.StoppedForApp`); a full run returns DidNotRun, a targeted one requeues
  its paths, and neither counts as a failure with backoff. A journal drain inside
  another set's full scan therefore skips the held set and the scan carries on;
  and when the app takes the *scanning* set, the drain's targeted run of another
  set, linked to the scan's token, is cancelled with it and requeues its paths
  too (any cancellation does).
* Moves are announced but not stopped (quick renames over a queue cleared as they
  start); the app's backup waits on the lock for them, briefly.

Pinned by `tools\worker_idle_test` C8, on the real loop: held from the start,
nothing runs; taken mid-copy, the run stops (715 of 4,000 files) and copies nothing
more; let go, it finishes.

## The Worker's loop must cost nothing while it cannot act

The loop runs a pass at every poll and at every push wake-up, and the USN waiters
fire on any change to a watched volume, up to four times a second each. So
whatever a pass does, a busy machine does it several times a second. On
2026-10-18, with both backup drives unplugged, that came to 70 MB/s of reads and
35 MB/s of writes against the Worker's own catalog (known-issues.md). These rules
keep a pass cheap:

* **The sets are read only when they may have changed.**
  `ICatalogRepository.GetBackupSetsChangeStampAsync` moves after every write the
  repository makes to the sets, and whenever `PRAGMA data_version` moves, which
  reports every other connection's commits, the other process's included, but
  never the connection's own: hence the counter beside it. The Worker's reload
  compares the stamp before reading. It asks at the top of a pass, in the journal
  drain, and before each run (`StartSetRunAsync`): one set's scan can hold a pass
  for hours, and a set edited, switched off, held or deleted meanwhile must not
  be backed up as it was when the pass began (`worker_idle_test` C20). It suits
  the Worker because the GUI writes the catalog rarely; it does not suit the
  GUI, because the Worker commits its journal cursors to the same database at
  nearly every pass, which moves every other connection's `data_version`. So the
  GUI's `DestinationSpaceMonitor`, which needs only each set's destination,
  reads `GetAllBackupSetOptionsAsync`: the options without the selection trees,
  as a type no whole-set writer takes. That saves parsing the trees, not reading
  them: the options column comes after the selection in the row, and SQLite
  reaches it only by paging through the selection's overflow pages. Keeping
  selections small is what keeps it cheap. SQLite does not rewrite a row whose
  bytes are unchanged, so writing a set back as it was moves no other
  connection's stamp, correctly.
* **SQLite never sorts the sets.** A row carries the set's selection tree, and
  `ORDER BY` sorts whole rows: past its cache, through a temp file. Measured: 9.2
  MB of rows cost 18.4 MB read and 9.2 MB written per read. `GetAllBackupSetsAsync`
  sorts in code.
* **A run that cannot start blocks the set until the next poll.** A destination
  that is not connected, no source available, a destination holding a backup the
  set does not track: each lasts until something outside the Worker changes, while
  the reconcile flag, an overdue schedule and queued changes all survive the
  attempt. `BlockRuns` holds the set's runs for one poll interval. A full backup
  that throws holds the set's *full* backups for 1, 2, 4 … minutes, up to an hour,
  but not its targeted runs, so continuous protection carries on while a
  safety-net scan keeps failing (a set whose *reconcile* is failing backs up
  nothing else meanwhile, as it never has before its reconcile runs). An edit to
  the set's options or selection ends that hold early: it may be the fix. A
  blocked set's only wake-up deadline is the end of its block (its overdue queue
  and its reconcile must not set the pace), and while every continuous set is
  blocked the loop ignores push wake-ups. Each condition is logged when it starts
  and when it ends, not at each attempt.
* **One full scan settles every reconcile pending when it starts.** The schedule's
  or the safety net's full backup runs first in a pass, and a set reconnected
  after a day usually has both that and a reconcile due: before, the second
  whole-tree scan began the moment the first ended (`SettleReconcile`). A clean
  scan clears only the changes and moves queued before it began. The drain queues
  more while it runs, and leaves some of them to the scan: its own paths, even when
  they change again after it copied them, and every move. Those stay queued.
* **An absent volume is not a volume without a journal.** "No usable journal" is
  cached only for a volume that is there, so a drive plugged in later is read
  through its journal. Treating an unplugged drive as a fallback volume flagged a
  reconcile at every service start and watched nothing.
* **Fallback watchers come and go one root at a time.**
  `FileSystemMonitorImpl.Watch` keeps the watchers of roots that stay, stops those
  of roots that are gone, and starts one for a root that exists and is not
  watched. Only the sets with a root that just started are flagged for a
  reconcile, since only there did no watcher see what changed; restarting every
  watcher whenever one root came or went cost every fallback set a full scan. It
  runs at every pass, so a watched root is looked at on disk only after its
  watcher reports an error, which is how a deleted root or a vanished volume shows.

### Auto-include must not pin what can never be backed up

`SourceSelection.MaterializeDirectory` pins each folder created under an
auto-include parent, building the folders between as *partial* nodes, and a
partial auto-include node pins every later folder created under it. So once a
build tree has been reached, every folder each build creates is pinned: cargo
makes new fingerprint, incremental and deps folders on every build. In the J: set
26,732 of 31,289 entries lay inside `debug` and `release` trees that the set's own
rules exclude; without them its selection JSON shrinks from 7.1 MB to 0.76 MB.

The Worker therefore pins nothing inside a tree its rules exclude entirely
(`IsPinCandidate`, through `SourceSelection.IsInsidePrunedDirectory`, the
bottom-up form of the prune filter, needed because the journal hands over deep
paths directly). It queues no changed file its rules exclude (`IsBackupCandidate`)
and no move with both ends inside such trees. And after each reload it removes the
entries already there, in the continuous sets it pins into, with
`SourceSelection.RemoveRedundantEntriesInExcludedFolders`.

**Removing entries must not lose a drive's watch root.** The Worker reads only
the drives its watch roots (`CollectSelectedRoots`) are on, and a partial folder
that auto-includes new ones used to give no root: a set whose only entries on a
drive were pins under such a folder would have stopped reading that drive once
they went. Such a folder is now a watch root of its own, which is also what a
fallback watcher needs to see the folders it would adopt. Checked on random
trees: every included path lies under a watch root, before and after removal.
Watch roots answer "where do I watch", not "where does this set write": the
untracked-destination probe (`FindUntrackedBackupAsync`, from the Worker and the
GUI) takes `CollectCoveredEntries`, since probing a whole partial folder would
find another set's files in a shared destination and refuse the set forever.

**The removal rule is what makes the removal safe, so keep it exact.** A node goes
only when its parent includes unlisted descendants and the node, and everything it
lists, include everything beneath them. Then no path's inclusion changes, even if
the exclusion rule is deleted later: what the node said, its parent still says.
Explicit exclusions, folders that back up only the children they list, the
children of parents that do not auto-include, and folders left expanded in the
editor are choices, and stay. Checked on
4,000 random trees and on both real sets (0 of 111,534 probes changed). The one
thing lost is what pinning exists for: if the parent's auto-include is turned off
later, those folders drop out with it, which costs nothing for folders whose files
are excluded anyway.

## A copy is recorded only once it is on the disk

A write is done once its bytes are in the Windows cache; the lazy writer puts them
on the disk seconds later. A drive lost in between takes them, and the rename that
promoted them, and a catalog that has recorded them says they are backed up when
they are not. Nothing re-copies them until the source changes. (The WD 6 TB USB
drive dropped off its bus 11 times in two days, each time mid-run; see
known-issues.md.) So whatever a commit records about a destination, it is on the
disk first:

* **The journal.** Each place that writes or renames something on a destination
  calls `DestinationWrites.Note(path)`: the promote of a copy, the move of the
  current copy into `_prev`, `.fileref`/`.dedup` manifests, dedup blocks, a
  materialised copy, the seed's moves into the history, a relocation's renames.
  The journal is an `AsyncLocal` that `DestinationWrites.Begin(destination)` sets
  for a run, a seed and a relocation, so concurrent runs keep their own and the
  write sites need no parameter. **A new place that writes to a destination must
  note it:** an unnoted write is committed without being flushed, and nothing
  says so. `durability_test` §7 checks that every record a run commits is of a
  file flushed before the commit.
* **Every commit makes the journal durable first** (`MakeDurableAsync`): the batch
  commits, the commit before a large file, the commit a pause makes, the final
  commit, and the commit a failing or cancelled run makes on its way out to save
  its progress. If the flush fails, the commit does not happen, the way-out one
  included (that is the case of the drive that has just gone), and what was noted
  stays noted, so a later attempt flushes it again. The next run copies the batch
  again.
* **A batch that rolls back leaves the disk ahead of the catalog,** and the next
  run must not be misled by what it left:
  * *Its moves into `_prev`.* The `_prev` move's "catalog is behind the drive"
    case files the record under its `.vN` when the current path holds another
    copy, as after a crash. When the current path holds nothing
    (`FollowMissingCurrentCopyAsync`), the record follows its copy to its `.vN`,
    or goes there all the same, so it never shares the current path with the new
    copy. (When another file has that `.vN` name, the record is retired.)
  * *Its new copies and blocks,* whose names may have survived without their
    data. The way-out path records exactly what it could not make durable, the
    journal's pending paths (`SuspectWrites`, beside the catalog, one file per
    destination, shared by the sets that back up there). A copy at a current
    path on that list is not recorded as a version of its own: it is deleted,
    and the source copied afresh. A block on it is written again when next
    needed, rather than taken as stored. Rewriting goes to a temporary file,
    flushed, then renamed over the block, since committed manifests may already
    resolve to it. A path leaves the list once a run has written it again and
    made that durable. Runs read the list when they start and write back their
    changes when they end, merged under an exclusive open.
  * *A reference given new bytes.* When a file that keeps no history is
    overwritten in place, a `.fileref` resolving to its old bytes is made a
    plain copy first. That change is committed before the overwrite, and only
    then is the reference's manifest deleted. A batch rolled back later cannot
    make it a reference again with nothing to resolve to.
* **Some writes are made durable at once, not at the commit:** a write that
  something irreversible follows. A `.fileref` given the bytes of the last
  plain copy of its content, before that copy is deleted or overwritten
  (`Promotion`), has its new copy flushed first
  (`DestinationWrites.MakeDurableNowAsync`, in `FinishPromotionsAsync`). If
  that fails, the old bytes are kept and the new copy is taken back. A new path
  that copies bytes and then deletes their source must do the same. Retention
  makes its promotions' copies as it goes, and holds back the expired copies
  they come from, along with any other expired copy of the same content. It
  finishes them in batches of up to 256, or 1 GB of copies:
  - one flush;
  - then the records, in one transaction holding the set's write lock;
  - then the manifests and the expired copies.

  Each reference is checked again under that lock, because another writer may
  have backed the file up since the promotion was planned. When it has, that
  promotion is abandoned and its source kept. The batch is also finished before
  a pause is waited out, when other writers may come in. A copy is made through
  a temporary file of its own and never replaces a file already at its path.
  It is taken back only while it is still the file the run made: same file
  index, length and write time, not creation time, which NTFS hands to a file
  reusing a just-freed name. A no-history overwrite does its one promotion at
  once, inside the run's own batch.

  Retention's deletions run under the set's write lock, 256 at a time, with
  each plain copy's guard checked again there. Without that, two passes (the
  app's and the Worker's) could each count the other's copy as the survivor
  and delete both. A copy whose content would be left only in references then
  stays, for the next pass to promote. A copy the catalog lists but the disk
  has lost is no survivor.
* **The seed and the moves flush before they take the set's write lock:** what
  they record was renamed before the transaction, so the lock is held for the
  inserts only. A run's batches flush under the lock, which they hold
  throughout anyway.
* **The flush** (`DestinationFlush`). The volume each written path is on is found
  from the folder it was written in, by handle (`DurableFlush.VolumeOf`,
  `GetFinalPathNameByHandle`, as `\\?\Volume{GUID}\`). A drive letter would
  mislead: it says nothing through a junction or a mount point, and Windows will
  not resolve a subst drive's at all. Each volume is flushed whole with one
  `FlushFileBuffers` on the volume, one flush of the device's cache, whatever the
  batch held. That needs an elevated process. The Worker is one (LocalSystem) and
  flushes for itself. For the app, which usually is not, the Worker flushes on
  request (`VolumeFlushPipe`, `\\.\pipe\LithicBackup.FlushVolume`, served by
  `VolumeFlushServer`). The request is the volume's name, never a path: the
  service's logon session does not see the user's subst and network drives, and
  the server refuses anything that is not a volume name. Its flushes run one at
  a time and are shared: requests that arrive while a volume is being flushed
  wait for the next flush, which covers them all. So a crowd of connections
  costs at most two flushes of a volume, and one thread. What no volume flush
  covers is flushed file by file, one device flush each: a network share, a
  file system without volume names, or no service answering (which is then not
  asked again for a minute). This is done after checking that the destination
  is still there, and a copy that is gone with its folder fails the flush. A
  folder that will not flush (a renamed one, on a file system that refuses)
  fails it too. So does a file that another process keeps open without sharing
  writes, such as a preview handler or a scanner. It is retried for most of a
  second first: until it is let go, it cannot be opened to be flushed.
* **A drive that comes back.** A USB drive that drops off and comes back under
  the same letter has lost what was in the cache, yet its paths work again, and a
  flush then succeeds, flushing none of what was lost. So a run holds the root
  of every volume it writes to (`VolumeWatch`; a root cannot be deleted): the
  destination's from `Begin` on, and another reached through a junction from
  the run's first write there. When the root may not be opened (an ACL that
  admits users to a folder only), the folder written in is held instead. So it
  is for a destination on a share, which has no volume name. A commit, after its flush, first checks that
  each handle still works: a handle from before the drop never works again. A
  watch whose volume went is renewed at the first write after a durable point,
  when the loss cost nothing. One that cannot be held then fails the commit,
  which cannot tell what the volume lost. Untested: it takes pulling the drive.
* **Batches are larger, because each commit costs a flush:** 500 files, a file of
  100 MB or more, or 30 s (they were 50, 10 MB and 30 s). The flush writes out
  synchronously whatever the lazy writer has not yet written. Over a longer batch
  the lazy writer has written most of it in the background, so the flush is a
  smaller share of the run. A longer batch holds the set's write lock longer, so
  the Worker now lets a waiting writer in between files (see "Writes to a set take
  turns, and the Worker gives way").

`durability_test` covers the pieces and the runs:
- subst drives, junctions and read-only files;
- the pipe against a server in its own process, and its shared flushes;
- a run, a seed, a folder move, retention's promotions and a no-history
  overwrite, each with a flush that records what it is given or fails;
- what the next run makes of a batch that rolled back: a missing current copy,
  a copy and blocks left behind.

`DirectoryBackupService.CommitBatchSize` is public so harnesses can reach a
commit boundary.

## Reading a file must not stand in its program's way

Lithic reads the files it backs up while their programs go on using them, and
the Worker reads a file moments after it changes, while its program may be busy
with it still. A read must never make that program fail.

**Every read of a source file goes through `SourceFile`
(`Infrastructure\FileSystem\SourceFile.cs`)**, with one of two sharing modes
(`Core\SourceFileSharing.cs`):

- `WhileInUse` (`ReadWrite | Delete`) for the directory backup: the program may
  write, rename and delete the file meanwhile. Copies, hashes, prefix hashes,
  block dedup and the whole-file buffer all use it.
- `Unchanging` (`Read | Delete`) where the bytes must not change under the read:
  disc staging (copies, zips, split snapshots, consolidation and re-burns), the
  estimator's and the GUI's hashes. No writer can open the file meanwhile; one
  that tries makes the read let go of it, as below.

Copies and blocks Lithic stored are read with a plain `FileStream`: no program
owns them, so there is no one to give way to.

Sharing delete access lets a program rename or delete a file Lithic is reading.
It does not let it rename another file over it, as editors save, nor open it
exclusively: Windows refuses those while any handle is open (`Access is
denied`). So the reading handle also holds a read-handle oplock. Windows breaks
it when another program renames, deletes or replaces the file, opens it
exclusively, or (under `Unchanging`) opens it to write, holding that program
back until the handle closes; the read closes the handle at once and the
program goes ahead. The oplock is on the reading handle itself, not on a second
handle of its own: a `SafeHandle` closes only once no other thread is inside a
call on it, so with two handles the oplock's could close first while a read was
under way, and the program, let through, would find Lithic's reading handle
still open (measured: the rename over the file then fails).

Measured (probes, 2026-11-22):

- Those operations break the oplock to its read caching only, and wait for the
  close. An open to read doesn't break it.
- A write breaks it to nothing and doesn't wait, so the read carries on, but the
  break must be acknowledged at once: left unacknowledged, it holds back every
  later rename, delete, rename over the file and exclusive open until the read
  ends. `ReadOplock` acknowledges it and takes a new oplock, granted even while
  the writer keeps the file open: at once after an occasional write, but only
  every 250 ms while writes keep coming (a download, a busy log), since each
  would break it again. In between, a rename over the file is refused.
- A pending request is cancelled when the thread that issued it exits, the
  handle's binding to .NET's completion port notwithstanding (its completion is
  kept off the port), and thread-pool threads exit when idle, in the middle of
  a long read. Every request is issued on a thread that lives as long as the
  process (`ReadOplock.IssuingThread`); another is started when all are busy,
  so a request the file system takes its time over holds up only its own read.
- Between opening the handle and the request being granted (microseconds), a
  rename over the file or an exclusive open is refused. `FILE_FLAG_OPEN_REQUIRING_OPLOCK`
  doesn't close that window: with it, such an operation is refused just the
  same.
- No oplock is granted while another program holds a byte-range lock within
  the file, shared or exclusive (one past its end, or the file being open for
  writing, doesn't prevent one); the read asks again every 250 ms as it goes. A file system without oplocks reads without one.
- Neither doing nothing at a break nor acknowledging it is enough: doing nothing
  holds a plain rename back until the read ends, and acknowledging lets that
  through but still leaves a rename over the file failing.
- The request's completion is kept off the completion port .NET binds the
  handle to for its own reads (the low bit of the event in its `OVERLAPPED`),
  whose callback would take that `OVERLAPPED` for one of its own.

A read let go throws `SourceFileWantedException`, and is started again:

- The directory backup loop starts that file again from a fresh look at it
  (`StatCandidate`): a replaced file is backed up as it now is, its scan's size
  and time being the old file's, and a renamed or deleted one is left to the
  scan that finds it where it went, without counting as a failure. A file the
  block-dedup pre-pass let go is started again the same way when the loop
  reaches it.
- One-shot reads (disc staging, zips, split snapshots, consolidation and
  re-burn copies, the estimator) go through `SourceFile.ReadAsync` or
  `StartingOverAsync`, which open the file afresh and run the read again.
- The GUI's duplicate scan skips the file instead: its hash is cached under the
  scan's size and time, which a file taken meanwhile no longer has.

Each waits before starting over (`SourceFile.StartOverDelay`: 100 ms, 300, 900),
so that the operation the file was let go for has run: opened again at once,
the file would be held again before a rename over it, resumed by the close,
had run, and a program saving in steps (the file renamed away, a new one renamed
into place) would be caught between them, the file looking gone. Each starts a
file over `SourceFile.MaxStartsOver` (3) times at most; after that
the let-go is a failure like an unreadable file's, so a big file its program
saves every few seconds cannot hold a run for ever. The Worker tries such a
file again later, as it does any file another program held (see "A file another
program held is tried again"). A let-go
costs a restart even when the program will be refused anyway by another
program's handle; Lithic can't tell.

Only the burn-in-place lock (`BackupOrchestrator`) still keeps a file from
being renamed or deleted: the burner opens it again by its path.

**What is recorded is what was read.** `WhileInUse` lets a file change between
two reads of it, and a source read after a burn may no longer be what was
burned:

- The plain copy is hashed as it is copied, and records that hash, not the one
  an earlier read took to look for duplicates: it names this copy's content for
  every later duplicate (`SetContentPath`) and for verification.
- The block writer (`WriteNewBlocksAsync`, the engine's own read with a sink
  that stores each block) names each block by the hash of the bytes it read,
  not the pre-pass's, and the manifest and the record describe that read. A block stored under another's name would be restored for every
  file that refers to that name, and never rewritten, the name being taken.
- Disc backups record the hash and size taken as each file was staged (copied,
  zipped, or for burn-in-place hashed through its lock), never a read of the
  live source after the burn, which, let go, would also roll the burned disc's
  records back.

`tools\rename_while_read_test` renames, deletes, replaces and writes to files
while the backup reads them, from the backup's own progress callback, on the
copy path, the hash-first path and the block-dedup pre-pass; writes to a file
and then renames another over it within one read; renames a file no oplock can
be taken on (another program holds a byte-range lock on it); changes files
between the dedup pre-pass and the main loop's read; has `SourceFile.ReadAsync`
start an `Unchanging` read again for a writer and for a rename over the file;
and renames over a file whose read was opened, and later written to, on
threads that have exited. Mutation runs, each of which makes it fail: no oplock
(the replace is refused); no delete sharing (the file with no oplock can't be
renamed, as `git gc` found); no acknowledgment of a write's break (the rename
over the written file waits for the read); no new oplock after it; requests
issued on the calling thread; the manifest describing the pre-pass's read; the
plain copy recording the earlier read's hash; the pre-pass swallowing a
let-go.

## A disc set: blank discs, consolidation, and the versions re-burns record

**The disc each burn goes on** is settled before the disc is staged, from what
is planned for it, so that a wait for a blank disc holds no source file
(in-place staging locks each file it stages until the burn), and checked again
once it is staged, before the software and the catalog, which go by it: the
disc settled on is then read once, for its type in the records and its room for
the catalog. A backup appends only to an open disc of its own set still in use:
the disc in the drive names its set and itself in its identity file
(`DiscIdentity`, `LithicBackup-Disc.id`, read through
`IDiscBurner.ReadDiscFileAsync`: the mounted volume first, which is cheap and,
the file being in the first session, shows it even when it lags a later one;
IMAPI's import of the disc's own file system, which reads all of it, when the
volume lacks it). Another
set's disc, one written by other software or before discs carried an identity,
and one any session of which is bad, retired or closed, are not appended to: a
blank disc is asked for (`OwnOpenDiscInDriveAsync`, which the plan asks too,
packing a first disc at the drive's free space only for a disc it will append
to, and the run asks again once the disc is staged). A session appended to the
set's disc that fails its read-back closes that disc in the catalog: kept, its
earlier sessions needed, appended to no more.

**A physical disc's identity.** Each fresh disc's first session carries the
identity file: the set's identity (`GetSetDiscIdentityAsync`, kept in the set's
own database, `SetIdentity`, and so carried by its history snapshot and import)
and the disc's own (`DiscRecord.PhysicalDiscId`, recorded on every session of
it, the appended ones taking the identity read off the disc). Consolidated,
replacement and repair discs are fresh, so they carry one too. The plan keeps a
sector for it on every fresh disc. The discs in use, and so the set's limit,
count physical discs (`GetIncrementalDiscCountAsync`); a record without an
identity, from before, counts as a disc of its own. A set database made before
the column gets it on opening (two processes doing so at once tolerated).
Imported, a history snapshot's identity replaces any the set had, so its discs
are the set's to append to; but beside the set it came from, or beside a set
that cannot be read (which may be it), the set takes a new identity, the discs
staying the other's. That check runs once the import is committed, so nothing
in it undoes the import. What reads a disc checks it is the one it wants
(`DiscIdentity.RefusedByIdentity`: an identity naming another disc refuses it,
and so does a drive without one when the record's disc carries one; one that
cannot be read refuses nothing): every set's discs are numbered from Disc-001,
so a label is not enough, and the same path on another disc holds other
content. The in-app restore holds a disc to that and more (`DiscIdentity.Holds`,
below), and restores nothing from one that is not it, saying so; Test Disc
(`VerifyDiscAsync`) refuses one (`WrongDiscException`, naming the disc by the
label written on it), so it reports no files missing and offers no re-burn for
a disc that was never this one, and its drive is picked by the identity first. The restores put a file at its name one
way (`RestoredFiles`, the catalog's restore and the catalog-free one alike):
written to `name.lithic-part` (a unique short name for a name too long for
that; a stale one, read-only as a copy off a disc is, cleared first), hashed as
it is written (a split file's, written at offsets, read back once whole),
checked against the recorded hash where there is one (none for a record seeded
without hashing, nor for the catalog-free restore's plain files), and only then
put there, dated as its source was (`FileRecord.SourceLastWriteUtc`; the
catalog-free restore, which has no record, takes a plain file's own date): a
file restored where it was is then not backed up again as changed. Over a file
already there it goes with `File.Replace`, which keeps that file's creation
time, security and other streams (a read-only one, as earlier builds restored
off a disc, made writable first). A wrong copy throws, never replacing the file
at the destination, and is kept as `name.lithic-damaged`; a later restore of
the file removes that, if it can (the file is restored either way). Written
fresh, a restored file is not read-only. A name too long for `.lithic-part`
takes a short temporary name drawn from it, so a killed restore's is found by
the next. Nothing to check against, a file is not hashed. A split file's
temporary file is made, its whole size, when its first chunk is read, and goes
as soon as the file is given up, or however the restore ends, a cancel
included; one whose chunks do not cover it end to end is not restored (what
they leave out would be zeros).

**The in-app restore asks for its discs, and falls back to other copies**
(`RestoreService.RestoreAsync`, run off the UI thread). Of each file it
restores one version, the newest of those it is given (the set's whole list
gives every version and copy of a path). An empty file (its hash
`EmptyContent`'s, or none recorded) is restored first, needing no disc.
Every other file to restore is a target, restored in rounds: each round
restores every target left from the copy it has now, reading each disc once,
for its whole files and its chunks of split files alike (`DiscWork`). A
physical disc's sessions (one per backup appended to it, sharing its
`PhysicalDiscId`) are one disc to the restore: read one after another,
counted together, asked for once, by its first session's label (the only one
it carries, `DiscRecord.FirstSessionOf`), and skipped once. The discs to be
had without asking go first (in a drive, a directory set's folder, a root
given earlier in the restore that still holds it), then those asked for
through the `DiscInsertRequest` the caller gives (`DiscNeeded`: the label,
the identity, how many files, some of the paths on it); a disc holding only
chunks of split files already given up is not asked for. Whether a drive or
folder holds the disc is one rule, `DiscIdentity.Holds`, the restore's and
the prompt's alike, for a root however it came (`DiscIdentity.VolumeLabelOf`
tells a drive's from a folder): its identity must not refuse it
(`DiscIdentity.RefusedByIdentity`, Test Disc's rule too: an identity file
naming another disc does; a drive without one does when the disc carries one;
a folder need not, copied without it; one that cannot be read refuses
nothing); of a sample of the paths read off it, spread over them
(`DiscIdentity.SpreadSample`), its identity naming the disc, some must be
there (one gone fails alone; none there is another session's folder), and
with no identity to say, at least half (one path another disc happens to
share does not make it this one); with neither identity nor paths, a drive's
volume name (`DiscVolumeName.Names`). A disc given that is not it, or
cannot be read, is asked for again, saying why (the same disc given twice,
and it is given up; another put in the same drive is another answer). A disc
skipped, or not to be found, is not looked for again in that restore. A
target whose copy is not had, or not right (unreadable, its hash differs),
goes on to its next copy: another the set has of its content, by hash, in any
form but a file reference (plain, zipped, split; any path's, a
consolidation's, a replacement disc's, the original's;
`GetActiveCopiesByHashAsync`, looked up once a content a restore), without a
hash its own version's at its path, the newest first, until it is restored or
has none. A destination that fails ends its tries, no other copy faring
better: everything done there (its folder made, a stale temporary file
cleared, each write, flush and close through `DestinationStream`, the read
back of a split file, the file put in place) fails, refused, full, gone, or a
name it cannot take (`RestoredFiles.AtDestination`), as a
`RestoreDestinationException`. A file is dated as its source was if the
destination can hold the date (not before 1601, nor before 1980 on FAT): one
it cannot is no reason to lose content checked whole, and the file goes in
place undated, which is said. The errors are one line per disc not had, with
the files it kept back, and one per file whose copies were found but not
right; the warnings (`RestoreResult.Warnings`), one line per disc whose copies
were unreadable or wrong for files restored from other copies (a disc to be
tested, or a directory set's folder to be verified), one per set of discs a
split copy's chunks came off whose whole was wrong, and one for the files not
dated. The app asks with `DiscInsertPrompt`: an `InsertDiscDialog`, shown as
the blank-disc one is (`ModelessPrompt`, which both use, the answer not held
up by a look still going), that meanwhile looks for the disc every second or
so in the optical drives (`DiscIdentity.MountedDiscs`), saying why a disc in
one that could be taken for it (its label's, or naming it:
`DiscIdentity.CouldBeTakenFor`) is not it, and, with the simulated burner, on
its shelf, whose sessions are folders of their own. What the restore found
wrong with what was given (`DiscNeeded.Problem`, about answers only: the
drives are the prompt's to look in) is said until a look has news; a look
that fails says nothing new. It continues as soon as the disc is found, or
takes a folder given (refusing one that is not it), Skip goes on without the
disc, the window closed too, and Stop stops the restore.
`tools\disc_prompt_test` drives it. A run stages in a folder
named by the set's identity and the disc number.

Each disc is burned with its label as its volume name (`BurnOptions.VolumeName`, `DiscVolumeName.For`: upper case, any other character `_`, at most 15, the characters IMAPI takes for every file system, so Disc-001 is DISC_001); a session appended to a disc keeps its first session's, the label written on it. A name its file system does not take is refused before anything is written, by the simulated burner as by the real one. A drive's volume label names a disc when it is that volume name, or the label itself (`DiscVolumeName.Names`: Test Disc's pick and warning, the restore's last resort for a disc without an identity). On an ISO 9660-only disc (8.3 names) the app's own files are named to fit: the
identity `LBDISC.ID`, the catalog `LBC00007.DB` (by the disc's number), the
restore script `LBRESTOR.PY`, and the app as one zip, `LBAPP.ZIP`. A file that
cannot be read back off the disc is a read-back failure, as a mismatch is. A backup's first disc appends a session to the disc in the
drive when that disc is open (multisession) and has room for it, the room kept
for the catalog included (`DiscSessionStrategy.DecideAsync`, given the bytes).
Every other disc must be fresh: a backup's later discs (the plan fills each),
its first when the disc in the drive is closed, full or too small, each disc of
a consolidation, the retry of a disc abandoned part-written (it over-reported
its capacity), and the disc a Test Disc replacement or repair burns (the drive
holds the disc just tested). `BackupOrchestrator.EnsureBlankDiscAsync` waits
until the drive holds a blank disc big enough for the files, asking the user
through a `BlankDiscRequest` with the disc's label (the set's numbering) and
the reason (no disc or an unreadable one, not blank, too small), until they
cancel, or the run is cancelled (the request is given the run's token). A slot
with nothing left for it or after it asks for nothing. The app's request is
`BlankDiscPrompt`: a modeless `BlankDiscDialog`, so one run waiting for a disc
blocks no other set's panel, owned by the main window when that is shown (never
by a task window, whose closing would close it and stop the run), else
standing alone with a taskbar button; with the simulated burner on, its OK
inserts a blank simulated disc. Without a request a backup burns on whatever is
in the drive, and the others fail with the reason.

- Once a disc is burned it is recorded, a cancel notwithstanding: written and
  unrecorded, the next run would append the same paths to it. A burner tells a
  read-back's end apart from a burn's (`IDiscBurner.BurnAsync`): after the
  session is written, `ReadBackFailedException` (the session is wrong) or
  `ReadBackIncompleteException` (unchecked: cancelled, or the disc not readable
  again). A failed read-back sets the disc aside and burns the slot once more on
  a blank disc, as a disc that held less than it claimed is (`ReplanFromHere`);
  a second failure ends the run. An unfinished one, in a backup, records the
  disc all the same, then stops the run if it was cancelled, or reports the disc
  as burned and not read back. A consolidation's disc is closed, so nothing will
  append to it, and an unfinished read-back leaves it unrecorded: the discs it
  would retire go on its word. A run that burned all its discs is finished, a
  late cancel notwithstanding.
- A run stages in a folder per set and disc number: another set's run may
  stage a disc of that number meanwhile, and the set's next run stages that
  disc there again, clearing what a run that died left.
- The disc in the drive is never erased: nothing says which disc it is, and
  the records of the files on it would point at nothing. Nothing in the app
  erases a disc; `RewriteCount` stays in the schema for the catalogs that have
  it, unread.
- IMAPI never reports a formatted rewritable disc (DVD+RW, BD-RE) physically
  blank; `Imapi2DiscBurner` takes one as blank when IMAPI's heuristic says it
  is. An empty drive reports `MediaType.Unknown`.
- The simulated burner models the swap (`InsertBlankDisc`: the sessions on the
  disc in its drive, apart from the numbered discs on its shelf), closing (a
  disc burned without multisession has no free space, takes no further
  session, and a burn onto it fails), and the file system a session shares
  with the disc's earlier ones (a path one of them holds cannot be added, as
  IMAPI refuses it after importing them).

**A run's discs** (`PlanAsync`, `ExecuteAsync`).

- A fresh disc holds the set's capacity override, or else what one like the
  disc in the drive holds, or else what the set's own discs held, or else a
  BD-R's 25 GB (`FreshDiscCapacity`; `BackupPlan.FreshDiscCapacityBytes`). The
  run's first disc is packed at what the open disc in the drive has free; a
  file it cannot hold opens a fresh-sized disc (`BinPacker`), rather than being
  split from the open disc's free space, and empty files do not hold the small
  disc open on their own.
- The plan keeps room for what is burned beside the files
  (`DiscAllocation.ReservedBytes`, out of the disc's capacity, never on top of
  it): the software on every disc, the catalog on the last (`PackKeepingRoom`:
  the set's history now, an eighth more, 256 KB, and each file the run adds by
  its path, `RecordBytesEstimate`: a path is kept in the row and four indexes,
  and past about 1,000 bytes takes an overflow page in each; measured over
  catalogs of 167- to 1,348-byte paths, 9 bytes a byte of path and 400 more
  keep 1.3 to 1.5 times what the catalog takes), the re-plan after a disc that
  held less than it claimed included, and a disc past the plan
  (`ExtraDiscCapacity`, out of what the disc really holds). A file that
  fits a disc whole only without the catalog stays whole. A catalog with no room
  left on the run's last disc (what the plan kept, and no more than the disc settled on
  holds) is left out, and reported as a failed item once the disc is recorded
  (a disc re-planned may carry it after all); so is a run none of whose discs
  got it, its last planned disc's files all dropping out at staging. This
  computer's catalog has it all. The software goes on fresh discs only: an
  appended session would meet its paths on the disc's earlier one.
- A disc record's `Capacity` is what the disc holds: the fresh capacity
  planned, no more than the disc in the drive's total, and less after a disc
  held less than it claimed; never what its files could fill, nor an appended
  session's share. `FreshDiscCapacity` reads it back.
- A disc the run opens beyond its plan (to finish a split, or for files put
  off) holds a fresh disc's worth, less the room the plan's last disc keeps
  (`RoomKept`): it may turn out to be the last, and carry the catalog.
- Discs are numbered by those burned. A planned disc whose files all dropped
  out (gone, or taken into an earlier disc's gap) burns nothing, takes no
  number and asks for no disc. A file taken into an earlier disc's gap is
  placed (or failed) there, never again where it was planned. The catalog goes
  on the last disc burned: nothing carried on or put off, and nothing left of
  the later discs' plans still to burn (there, and for a consolidation
  unchanged). It is named by its disc and the run's UTC time
  (`LithicBackup-Catalog-Disc-007-20261123T221500123Z.db`): a session appended
  to an open disc, the set's or another set's, must not meet an earlier
  session's copy.
- The catalog on a disc knows the disc it is on. Exported while the disc is
  staged, it is given the disc's own records before the burn
  (`ICatalogRepository.OpenHistorySnapshot`, an `IHistorySnapshot`), by the
  same `RecordDiscAsync` that records them in the catalog after the burn (both
  are `IDiscRecordSink`s; only the catalog's writing changes the run's state),
  and left in one rollback-journal file, readable from the disc.
- A file found changed at staging goes on as it now is: into a gap on the same
  disc, or else onto the next disc the run opens. Found changed a fourth time,
  it is failed ("kept changing"): a file that never stops changing would
  otherwise open disc after empty disc.
- A file split across discs is recorded hidden (`IsDeleted`) until its last
  chunk is: a run stopped between its discs leaves its older version the one
  restore reads, and the next run backs it up again.

**Consolidation** (`PlanConsolidationAsync`, `ConsolidateAsync`). A disc set's
discs in use (`DiscRecord.IsInUse`, counted by `GetIncrementalDiscCountAsync`:
written, neither bad nor retired; each session of a multisession disc counts,
the catalog having no notion of the physical disc) grow with each backup. Past
the set's `MaxIncrementalDiscs`, the app offers to consolidate after a clean
disc backup, when that would leave fewer discs in use: the backup's panel stays
running while it plans and asks (its Cancel skips the offer), then runs the
consolidation and reports both, the backup as succeeded however the
consolidation ends. "Consolidate Discs..." in the set's menu does it at any
time, the row running from the planning on. The panel stays up until dismissed:
what was retired, and what the retired discs still hold, is said nowhere else.

- It retires discs, and moves only what is on them. A disc is pinned when it
  holds a file's latest version (its record, or a split chunk of it) whose
  source no longer holds it, by size and time (`Staying`: changed or gone). Each
  physical disc (`PhysicalDiscOf`: its sessions together) retires whole when no
  session of it is pinned and its latest versions fill at most half of it. The
  open discs burned before discs carried an identity, which of them share a disc
  unknown, go together, and only when their latest versions take fewer fresh
  discs than they are records. A fuller closed disc stays: moving it
  would cost about the disc it frees. `ToMove` is the latest versions on the
  discs to retire, and, whatever retires, each whose copy is on a disc no
  longer in use (marked bad, its replacement never made) while its source
  still holds it (`Rescued`); `Worthwhile`, whether the discs to retire
  outnumber the fresh discs the move takes. A rescue alone is not offered after
  a backup: judged by size and time, it may never succeed (a source rewritten
  in place), and would be offered after every one; "Consolidate Discs..." does
  it. A consolidation interrupted part-way leaves its fresh discs,
  full and closed: the next one moves only what is left.
- It re-burns each version to move from its source, confirmed by the copy's
  hash as it is staged; one whose copy turns out not to be its version, or
  that changes between the plan and the burn, stays on its disc, and so keeps
  that disc.
- It is the main burn, `ExecuteAsync`, in a consolidating mode
  (`BackupPlan.Consolidating`): zipping, splitting and the catalog on the disc
  come with it; discs are fresh and closed, and always read back after the
  burn, whatever the set's option, since the discs retired go on their word;
  each copy keeps its version number, hash and backup time; a changed file is
  left out, never re-queued as it now is; and the set's last-backup time is
  not touched.
- Both copies of a moved version stay recorded; restore takes the newest record
  of the highest version, the fresh disc's.
- After the burn, which a cancel can stop, the catalog work runs to the end:
  each disc in use that need not stay is retired, `Superseded` (`DiscsToKeep`,
  given the discs holding a latest version): every session of a physical disc
  stays when any of them holds one, since retiring one session of a disc
  another needs would tell the user to throw the disc away. The unidentified
  open discs stay all together likewise, and the result counts those kept so
  (`OpenDiscsKept`). The app names a retired disc once, by its first session's
  label.
- The result says how many older versions the retired discs still hold:
  restorable only while they are kept.
- Chosen (2026-11-23) over consolidating from the old discs themselves, each
  inserted in turn, and over a hybrid of the two: no disc swapping, at the
  price of a changed file's latest version staying where it is until a later
  consolidation finds it older.

**A re-burn records the version it holds.** Test Disc's replacement of a bad
disc, and its repair of the files that failed, copy each file from its source.
A copy that still hashes to the original's version is recorded as that version,
with its backup time; one that hashes to the path's latest version, as that;
anything else as a new version after the latest (`ReburnedVersion`). Recorded
under the original's number whatever it held, a changed file's copy would stand
for content it isn't, and a repair adding one to it collides with any version
backed up since.

`tools\disc_test_harness` covers them: multi-disc-backup-asks-for-each-later-disc,
consolidation-moves-unchanged-latest-versions,
-keeps-every-open-disc-while-one-is-needed, -retires-closed-discs-one-by-one,
-leaves-full-closed-discs-alone, -leaves-a-copy-that-is-not-its-version,
-leaves-a-file-changed-after-planning, -stops-when-no-blank-disc-is-given,
-verifies-its-discs-whatever-the-set-says,
replace-disc-records-the-versions-it-holds, replace-disc-files-repair,
a-disc-whose-files-all-dropped-out-is-skipped,
a-file-grown-past-its-disc-goes-on-the-next,
a-split-file-stopped-between-discs-keeps-its-older-version,
a-blank-disc-too-small-is-asked-again,
a-run-appends-only-when-the-open-disc-has-room,
a-file-too-big-for-the-open-disc-goes-whole-on-a-fresh-one,
a-disc-opened-beyond-the-plan-holds-a-fresh-discs-worth,
a-wait-for-a-blank-disc-locks-no-source,
the-catalog-goes-on-the-last-disc-burned, the-plan-keeps-room-for-the-catalog,
the-catalog-on-the-last-disc-knows-that-disc,
a-plan-with-no-disc-in-the-drive-takes-the-sets-own,
a-file-that-fits-only-without-the-catalog-stays-whole,
a-consolidation-puts-the-catalog-where-it-ends,
a-run-says-when-no-disc-got-the-catalog,
a-re-plan-after-a-short-disc-keeps-room-for-the-catalog,
a-consolidation-rescues-what-is-only-on-a-bad-disc,
the-catalog-fits-the-disc-in-the-drive,
a-plan-keeps-the-catalogs-room-within-the-disc,
a-cancel-after-the-write-still-records-the-disc,
full-open-discs-are-not-moved-for-nothing,
the-software-goes-only-on-a-fresh-disc,
an-open-disc-without-room-for-the-catalog-is-not-packed-onto,
a-consolidation-cancelled-in-its-read-back-retires-nothing,
a-disc-failing-its-read-back-is-burned-again,
a-backup-appends-only-to-a-disc-of-its-own, the-sessions-of-one-disc-count-once,
a-disc-without-an-identity-is-not-appended-to,
consolidation-retires-one-physical-disc-of-several,
consolidation-keeps-a-disc-while-one-of-its-sessions-is-needed, and
a-staged-path-past-max-path-opens-for-the-burner.

**The app on disc** (`JobOptions.IncludeSoftwareOnDisc`, "Include the app" in
the set's options): each fresh disc carries a copy of the app's folder
(`CopySoftwareToStaging`), room kept for it. An appended session does not (its
paths would meet the earlier session's), so the open disc's first slot keeps no
room for it.

**The restore script on disc** (`JobOptions.IncludeRestoreScriptOnDisc`,
"Include the restore script", on by default): each fresh disc carries
`tools\lithic_restore.py`, built into the Services assembly as a resource
(`lithic_restore.py`, `LBRESTOR.PY` on an ISO 9660-only disc), room kept for
it, on appended sessions not. The script restores a disc set through the
newest catalog on the discs given that it can read (`choose_catalog`; one it
cannot is passed over, saying so), of one set: catalogs of more than one set
(each names its set, `SetIdentity`) are listed and one asked for, or the
restore stops (`one_sets_catalogs`), since the newest of another set's would
restore that set (`run_disc_restore`). Each file's latest active version, the
newest copy of the highest, as the app's restore picks it, and with `--prev`
each earlier one beside it as `name.vN.ext`, is taken from the first of that
version's copies (`restore_version`: a consolidation's, a replacement disc's,
the original) found on the discs given, the newest then asked for by the
label written on its disc (a multisession disc's first session's, the disc
asked for and declined once for all its sessions); found by path on the disc its record names (a disc given whose identity
file names another disc is passed over, the same path there holding other
content); names matched whatever their case, as a case-sensitive mount shows an
ISO 9660 disc's; zipped files unzipped, split files rejoined at their chunks'
offsets, file references resolved through the catalog by hash. Each file is
written to `name.lithic-part` (for a name too long to take that, a short name
of the process's own) and moved to its name only once whole and its
hash checked, so a failed one leaves nothing a rerun would skip; a copy that
cannot be read, or whose hash differs, is passed over for the next (every root
given that holds it, then, asking, each copy whose disc was not given), and
when none is right the last wrong one is kept as `name.lithic-damaged` (a
later restore of the file replaces it, or removes it once the file restores);
each root is searched as it is reached, a split copy's chunks taken from the
k-th root holding each on its k-th try, the roots holding each found once. An
error of the destination's (full, the file or its folder refused, or any failed
write to it, `Destination` raising `DestinationError`) is reported as it is, no
other copy tried; any other error reading a copy passes it over. A file is
hashed as it is written (a split one's chunks while they come in order), and
dated as its source was. A disc given alone without a catalog is known by its
identity file and the disc with the catalog asked for. A directory backup it
restores without a catalog, and without `sqlite3`, imported only if the Python
has it. The `the-restore-script-*` cases run it on the simulated discs.

**Long paths.** `Imapi2DiscBurner` opens each file it burns with
`SHCreateStreamOnFileEx`, which in a process with .NET's default manifest
refuses a path past MAX_PATH whatever the system's long-path setting, so it is
given the `\\?\`-prefixed path (`Win32LongPath`): a staged copy under a deep
source runs long.

## Threading rules that bite

* **Nothing on the UI thread may do I/O at startup.** `App.OnStartup` constructs
  the caches; their constructors must not touch the disk (connections open on a
  background task). A 1.65 s hash-cache load used to sit between launch and the
  first window.
* **Moving a stall off a constructor and onto the first lookup does not remove
  it** if every lookup takes the same lock — the first lookup is what the user
  waits for. Measure the first *use*, not construction.
* Long-running user-invoked work (cache compaction, scans, verification) belongs
  on a background task with `IProgress<T>` and a `CancellationToken`, reported in
  the view, and must survive being stopped part-way.
* **A cancel reaches a catalog read part-way.** `SqliteSetDatabase` reads rows
  through `Rows(cmd, ct)`, which checks the token before each row and, while
  the read runs, watches the connection (`SqliteCancellation`): an SQLite
  progress handler that aborts the statement once the token is cancelled. The
  watch matters as much as the check: a read ordered by source path sorts the
  whole set before its first row (`USE TEMP B-TREE FOR ORDER BY`), which no
  check between rows reaches. A new read with a token in hand uses it. **Reads
  only:** a write aborted inside a transaction rolls the whole transaction back
  and leaves the connection in autocommit; `Rows` asserts a SELECT. The export's
  `VACUUM INTO` is watched too, safely, on a connection of its own.
* **A task window's flow stops with the window.** `TaskWindowManager` disposes
  a flow that is `IDisposable` when its window closes, however it was closed;
  Cleanup, Verify, Coverage, Largest Files and Find File cancel their work
  there. A purge, a write the user confirmed, carries on, on its own token.
  Deleting a set closes its task windows first (`CloseForSet`), and does not
  go ahead if one is kept open.
* **Await catalog calls; don't block on them.** Work under a progress window
  awaits (`ProgressDialog.RunAsync` takes async work). The UI thread may await
  a set's catalog call directly: every way into a set's gate
  (`SqliteSetDatabase.LockAsync`, `WriteLockAsync`) first hops off a thread
  with a SynchronizationContext, since the catalog's async methods do their
  SQLite work before they first truly await, and a read of millions of rows
  ran on the UI thread. Awaiting inside a catalog transaction is safe: its
  owner is an `AsyncLocal` flow token, which survives an await or a hop, and
  its locks are not thread-bound. Only saving at exit blocks, because the
  process will not wait for an async save.
* **A deleted set stays deleted for the session.** `DeleteBackupSetAsync`
  marks the set deleted, and only after releasing the master gate closes its
  database. `SqliteSetDatabase.CloseAsync` waits for whatever holds the set's
  gate, so a read under way finishes first. A call that reaches the set
  afterwards gets `BackupSetDeletedException`; neither a late caller nor a
  reader holding an old reference re-creates the database. The search across
  sets skips a set deleted under it.
* **"Everything under a folder" is a range on the NOCASE path index, bounded
  exactly: `'P\' <= path < 'P]'`.** `]` is the character after `\` in NOCASE
  order (which folds only ASCII letters), so the range holds the paths under P
  whatever they contain; no sentinel "above every character" exists, since a
  file name can hold U+10FFFF. The restore browser's skip-scan moves its
  inclusive cursor to `P]` past a folder and just past a file, and throws if
  it ever stops advancing. These queries name their index (`INDEXED BY`): a
  planner that cannot use it fails loudly instead of reading every file of the
  set per folder, as a join, an OR or a stray `ORDER BY` once led it to do.
  `tools\path_range_test` holds them to one meaning and checks the cost.

## Verifying changes

There is no unit-test project. The conventions are:

* `manual-test-checklist.md` for UI flows.
* `tools\<name>` console harnesses for anything measurable or mechanically
  checkable — e.g. `expand_probe` (times the real view-model expansion with no
  window attached), `treeview_bench` (times the real item template with a visual
  tree), `cache_maint_test` (runs the real `CacheMaintenance` against a copy of a
  real cache and verifies the rebuild is lossless).
* **Measure before attributing a performance problem.** The tree-expansion
  slowness was blamed twice on the XAML; a harness showed the XAML was fine and
  the cache was the whole cost. Both wrong theories are recorded in
  `known-issues.md` so they don't get re-proposed.
