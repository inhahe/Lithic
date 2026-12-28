# LithicBackup — Known Issues & Tech Debt

## FIXED: Reconcile pruned the entries of files on a linked drive that was away (found and fixed 2026-12-28)

Found by a review of the fix below, which had to tell a deleted file from one out
of reach. Reconcile prunes a catalog entry whose file is missing from the
destination, and skips that when the destination is absent or empty. With a folder
inside it a junction or mount folder to another drive, and that drive away, the
destination was there and every file under the link looked missing: Analyze listed
them, and Apply marked them deleted, leaving the files on that drive untracked. It
asks `FileReach.Look` now, and says how many it left alone
(`excess_versions_test` 13).

## FIXED: a full backup with nothing to copy removed no expired versions (noticed and fixed 2026-12-28)

The retention pass was the last step of a run that returned before it when there
was nothing to copy, and the app and the Worker did not even call it then
("Nothing to back up"). So versions that expired by age, or that a stricter
setting no longer kept and the user declined to remove, stayed until a full
backup next copied something: in a set whose files had stopped changing, for
good, unless Cleanup's Excess Versions was run.

Every full backup runs the pass now (design.md, "Every full backup runs the
retention pass"). `excess_versions_test` 30, `worker_idle_test` C22 and
`editor_save_test` 32.

**With it, a hazard the pass already had:** it took a version's file not being
there for its deletion. With the drive unplugged after the copy, it retired the
records of versions still on it, which then took up space nothing listed but a
scan of the destination. It now goes by why the file cannot be opened
(`FileReach.Look`): only its folder saying that it has no such file counts. One
case stays: a junction made by drive letter inside the backup folder, when another
drive has that letter now, is followed to that drive, which lacks the file. To
tell them apart, the volume of each such link would have to be recorded.

**The first version of the fix freed nothing where a duplicate's reference needed
the expired content** (Opus review, max, of 29d55b8..78946d2). Such content is
first copied to the reference, and only a run that had copied files had set up
the flush that must come before the original goes. The flush failed, the copy was
taken back, and every run copied it again.

## FIXED: a backup pruned earlier versions by the retention settings it began with, not the saved ones (seen and fixed 2026-12-28)

Found by the Opus review (max) of a5ce403..62db104. A run took the set's tier
sets as it started and applied them at its end, which on a large set can be
days later. Raise how many versions are kept meanwhile, and it deleted the ones
the new settings keep, for good. The service's backups always could; editing a
set during a backup in the app, new in the same batch, would have made it
common. The other way round it was only late.

Pruning goes by the settings as saved at that moment, read again just before,
and stops when they are saved again; whether a file keeps any history is asked
as each is copied (`live_exclusions_test` 15: with the old behaviour put back,
a backup removes 5 of 7 versions the saved settings keep).

A pass that stops part-way must not leave a duplicate's reference without the
copy it resolves to. The pass took an expired reference for gone when it let its
copy go, and removed them in path order, so a stop between the two (the settings
changed; a cancel, before this too) left a version listed that could not be
restored. References go first now (Fable review, xhigh, of a5ce403..2f3434c;
`live_exclusions_test` 15).

## FIXED: a backup stopped while it wrote a deduplication block left part of the block, which later files then took for it (seen and fixed 2026-12-26)

Found by the Opus review (max) of 59e77b4..b940ccb. A block went into the
store under its final name as it was written, and a block counted as stored if a
file of that name existed. So a cancel, or a destination filling up, in the
middle of one left an empty or cut-off `_blocks/{hash}.blk`, and every file with
that block backed up from then on pointed at it instead of storing its own:
restored, it would have been damaged. Sets with block-level deduplication only.
Following the exclusion list would have made it common, since a rule can stop a
file at any moment.

A block is written whole or removed, and a file of another length than the block
is not taken for it, so one left behind by an earlier version is written again
the next time a file that has it is stored in blocks
(`live_exclusions_test` 11). Until then, Verify Integrity reports such a block
when it checks file contents, under the first file it meets that has it.

## FIXED: backup times were shown in UTC, and a row's "Last:" missed the background service's backups (seen and fixed 2026-12-26)

Seen while adding to the row's status line. The day a set was last backed up,
the Restore window's Backed-up column and Find File's last-backed-up time were
the catalog's UTC values, formatted as they are: hours off, and in the evening
the row named the next day. They are in local time now. The row's day was also
as of when the app last read the sets, so an app left open for a week went on
showing the day it was opened, however often the service had backed the set
up; the row reads its set again when a backup by the service ends, until it
says today (`editor_save_test` 30).

## FIXED: cancelling a disc backup while it staged a file asked what to do about the "failed" file (seen and fixed 2026-12-26)

Read in the code while making staging name its file. The staging loop's
catch-alls took the cancel for a failure of the file being copied, zipped,
hashed in place or split, and asked Skip, Retry, Zip or Abort before the run
could end. They leave a cancel of the run alone now
(`disc_test_harness`, a-cancel-while-staging-is-no-failed-file).

## FIXED: an exclusion did not reach a backup that was already running, or one waiting behind another set's (seen and fixed 2026-12-26)

The user asked for the exclusion list to be respected as soon as it changes,
suspecting it was not. It was not, in three ways:

- A run compiled the rules once, when it was planned. A full backup under way
  went on copying a folder excluded since, for hours on a large set.
- The Worker read the sets at the top of a pass, and a pass runs one set after
  another. A set edited while another set's scan held the pass was then backed up
  as it had been when the pass began: its old exclusions, and also its old
  selection and destination, even when it had been switched off, held or deleted
  meanwhile.
- A pattern removed from a continuous set brought nothing back until the daily
  safety-net scan: the journal had reported those files while they were excluded.

Now a run follows the saved rules, the file it is on included; the Worker reads the
sets again before each run; and a removed pattern has it run a full backup
(design.md, "A rule or an untick counts from when it is saved"). With the following switched
off, 14 checks of `live_exclusions_test` fail.

Since 2026-12-28 the same goes for a folder unticked in the source tree. A change
already queued in such a folder was also still backed up by the Worker, which
asked whether a file is the set's as it queued it and not again as it backed it
up; it asks then too (`worker_idle_test` C21).

## FIXED: a disc whose identity could not be read was taken to have none, and a date the destination cannot hold lost the file (seen and fixed 2026-11-23)

Found by the Opus review (xhigh) of 818f169..08e454c. Telling whether a disc
has an identity file used `File.Exists`, which says no on any error: the
right disc, its directory entry not to be read, was refused by Test Disc and
the restore as a disc without one; a root that cannot be looked in now
refuses nothing (disc_prompt_test, section 1). A recorded date the
destination cannot hold (before 1601; before 1980 on FAT) failed the file,
its content read and checked whole; the file goes in place undated now,
which the warnings say (the takes-another-copy and empty-files cases).

Also from that review:

- A disc without an identity was taken for the disc on one path of 16 being
  there, the 16 the first in order: one path another disc shares took it,
  and a copy of the second half of a disc was refused. The paths looked for
  are spread over the disc, and without an identity at least half must be
  there (an-in-app-restore-takes-a-copy-of-part-of-a-disc; section 1).
- The prompt said why the first disc in any drive was not it, a film in an
  earlier drive hiding another set's disc of its label; a look that failed
  cleared what was said; and what the restore found wrong with an answer was
  cleared by the first look. It says only of a disc that could be taken for
  the one asked for, a failed look says nothing new, and the restore's
  problem stays until a look has news (sections 5 and 7).
- Test Disc named an appended session by its own label, which no disc
  carries; it names the disc by its first session's (the multisession case).
- The warnings told a directory set's user to run Test Disc, and counted a
  split file's chunk discs as one disc named "Disc-001, Disc-002"; a folder is
  to be verified, and split files have a line of their own.
- The copies looked up once a content were cached under the hash lower-cased
  but queried as given; they are cached as queried.
- design.md still described the removed `DiscIdentity.MayBe`, and
  `RestoreAsync`'s contract did not say it restores the newest version of a
  path alone; both say what is so. A root's identity file is read once a
  check, not up to five times.

Not tested: the warnings' wording for directory sets and split files, and
the cache key's case (no record here carries an upper-case hash).

## FIXED: a disc with one file gone from it was refused whole, and damaged copies made up for went unsaid (seen and fixed 2026-11-23)

Found by the Fable review (xhigh) of d0e517c..818f169. The rule that a disc
must hold the file the restore reads off it (818f169) looked at one file:
the right disc, that file gone from it, was refused whole and called another
disc, every other file on it skipped. Some of a sample of its files must be
there now, one gone failing alone
(an-in-app-restore-reads-a-disc-a-file-is-gone-from). A file restored from
another copy, its own unreadable or wrong, was reported as nothing at all, so
a disc going bad went unnoticed; the restore's warnings name the disc
(the takes-another-copy case).

Also from that review:

- Each file of a disc not had looked up every copy of its content and kept
  them: K files of one content, K queries of K rows. Each content's copies are
  looked up once a restore (an-in-app-restore-looks-up-the-copies-of-one-content-once).
- While asking, the prompt said nothing of a wrong disc put in, and what it
  said at first went stale; it says why the disc in a drive is not it as it
  looks (disc_prompt_test, section 7).
- A split file's read back, and a date or name the destination cannot take,
  counted as the copy's fault, every other copy then read to fail the same
  way (the takes-another-copy case, undatable).
- Test Disc took a drive without an identity for a disc that carries one, and
  tested it against the wrong records; it is held to the restore's identity
  rule, an identity file that cannot be read refusing nothing.
- Given the same root twice, the restore gave the disc up, though one drive
  may hold another wrong disc the second time; it compares what is in it
  (an-in-app-restore-asks-again-for-another-wrong-disc-in-the-same-drive).
- Given every version of a path, the empty newest was written first and an
  older over it; it restores the newest version alone
  (an-in-app-restore-given-every-version-restores-the-newest).
- The progress report's disc, which nothing read, went; the simulated
  burner's volume names, kept in a dictionary of their own, are in each
  disc's manifest.

## FIXED: a restore took a disc without an identity for one that has one, and the script asked for a multisession disc by labels it never carried (seen and fixed 2026-11-23)

Found by the Opus review (max) of ebb359a..65a901e. A drive whose disc carries
no identity file was taken for a disc the catalog says carries one, on one of
its paths being there: an old disc gone bad in the drive was read in place of
its replacement, which was never asked for. A drive must now carry the
identity of a disc that has one; a folder need not, copied without it. The
restore script asked for a multisession disc by each session's label, and a
disc declined was asked for again under its other sessions'; it asks once, by
the label written on it
(the-restore-script-asks-for-a-multisession-disc-once-by-its-first-label).

Also from that review:

- A folder carrying the disc's identity but not the files the restore reads
  (a simulated disc's first session, a partial copy) was taken when given,
  though refused when remembered; `DiscIdentity.Holds` now asks for the file
  in every case, and its three special cases went (the multisession case).
- The empty files' pass took no cancel and reported no progress; an empty
  file recorded without a hash waited for its disc; and an empty file's error
  other than the destination's (a date no file can carry) ended the whole
  restore (an-in-app-restore-makes-empty-files-without-their-disc).
- Each split file's temporary file took its whole size before any of the
  round's whole files was written, and kept it once the file was given up; it
  is made at its first chunk, and goes once given up
  (an-in-app-restore-takes-no-room-for-a-split-file-before-it-must).
- The catalog-free restore made each file's folder outside the file's own
  error handling, so one it could not make ended the restore
  (a-catalog-free-restore-goes-on-past-a-folder-it-cannot-make).
- After Skip, the restore waited for a look in the drives already going,
  which a drive spinning up can make seconds (disc_prompt_test, section 6); a
  look that kept failing logged every 1.5 s, now once a prompt.
- A disc's first session was worked out in four places, and the restore had
  its own physical-disc key beside `DiscRecord.PhysicalDiscKey`: one of each
  (`DiscRecord.FirstSessionOf`). Dead code went.

## FIXED: every real disc was burned with the volume name DISCBURN (seen and fixed 2026-11-23)

`Imapi2DiscBurner` set `fsi.VolumeName = "DISCBURN"` for every burn;
`BurnOptions` carried no label. Explorer showed every disc as DISCBURN, and
no rule that tells a disc by its volume label ever matched a real one:
`DiscIdentity.Holds`' last resort (a disc with no identity file, and no file to
look for), the restore's "the disc labelled Disc-002 in the drive is another
disc", Test Disc's drive pick and its label warning, which fired for every
disc without an identity. Discs with an identity file were told by it. Each
disc is now burned with its label as its volume name, in the characters IMAPI
takes for every file system (Disc-001 as DISC_001: at most 15 of A to Z, 0 to
9 and _), a session appended to a disc with its first session's; a name its
file system does not take is refused before the burn, by the simulated burner
too; and every comparison goes through `DiscVolumeName.Names`
(each-disc-is-burned-with-its-label-as-its-volume-name). Discs burned before
keep DISCBURN: told by their identity file, or the files on them. The real
burner's naming is untested on hardware, as its other IMAPI calls are.

## FIXED: the in-app restore asked for a multisession disc by labels it never carried, and fell back to no zipped or split copy (seen and fixed 2026-11-23)

Found by the Opus review (max) of d0e517c..ebb359a, which made the in-app
restore ask for its discs and fall back to other copies. It asked, counted
and skipped per session record: a disc three backups were appended to was
asked for as Disc-003, a label it never carried, and skipped as Disc-001 was
asked for again as Disc-002 and Disc-003. A physical disc's sessions are now
one disc to the restore, asked for once by its first session's label
(an-in-app-restore-asks-for-a-multisession-disc-once-by-its-first-label).
Its other copies were looked up with a query that serves the file-reference
pool and leaves out zipped and split copies, so a set that zips its files
never found one; the restore has its own, `GetActiveCopiesByHashAsync`
(an-in-app-restore-takes-another-copy-zipped, -split).

Also from that review:

- A destination folder that could not be made, a stale part file that could
  not be cleared, and a write that failed in a stream's closing flush (any file
  under its 1 MiB buffer) counted as the copy's fault, so the restore went on
  asking for the discs of other copies, each failing the same way. Everything
  done at the destination goes through `RestoredFiles.PrepareDestination` and
  `DestinationStream`, one place deciding what is the destination's
  (an-in-app-restore-takes-another-copy-of-a-file). The flush is covered by
  that wrapper's construction, not by a case: a full disk is not made here.
- Empty files fell back through every empty file of the set, and asked for
  discs to make them; they need none
  (an-in-app-restore-makes-empty-files-without-their-disc).
- A folder given for a disc was forgotten, and asked for again for the disc's
  chunks, its other sessions and later rounds; it is kept for the restore
  (an-in-app-restore-asks-once-for-a-disc-given-as-a-folder).
- The whole files were read off every disc before the chunks were, so a disc
  holding both was asked for twice, a swap each time; each disc is read once a
  round (an-in-app-restore-reads-a-disc-once-for-its-files-and-chunks).
- The prompt's look for the disc could read a disposed token's source once
  answered, and end silently on an error other than a cancel; it looks through
  `ModelessPrompt`, whose token lives until the look ends, and an error in a
  look is logged and looked past.
- The prompt and the restore had two rules for which disc a drive holds, and
  three drive scans; there is one of each, in `DiscIdentity`. The prompt and
  the blank-disc prompt share `ModelessPrompt`.
- The restore's fallback lookups ran on the UI thread; the restore runs off it.

Found while fixing it: a folder given for a disc was taken for every session
of it, the simulated shelf keeping each session in a folder of its own; it is
taken only when it holds the session's file (the multisession cases). A disc
holding only chunks of a split file already given up was asked for
(an-in-app-restore-asks-for-no-disc-for-chunks-of-a-file-given-up).

## FIXED: files restored in the app were dated the moment of the restore (seen and fixed 2026-11-23)

Found by the Opus review (xhigh) of ed414c1..5662628, which made restores write
each file fresh (5662628): `File.Copy` had kept the source's last-write time,
and nothing set it on the new file, so a file restored where it was looked
changed to the next backup, which backed it up again, and every file lost its
date. Restored files are dated as their sources were when backed up (the
catalog's `SourceLastWriteUtc`; the catalog-free restore takes a plain file's
own date), the script's too, in both its modes (an assertion each in the
in-app, disc-set and directory-backup restore cases).

Also from that review:

- `File.Replace` refused a read-only file at the destination, as every file an
  earlier build restored off a disc is; it is made writable first.
- An earlier restore's `name.lithic-damaged` that could not be removed (open in
  an editor) made a restored file count as failed.
- A split file whose chunks did not cover it end to end, recorded without a
  hash, was put in place with zeros where its chunks were missing
  (a-split-file-whose-chunks-are-not-all-recorded-is-not-restored).
- A split file's temporary file was left when it could not be made (a full
  destination); a long name's took a new name each time, so a killed restore's
  was never found (the long-names case).
- A held file's failure judged early, whose try fell due while the run went on,
  left the try due, to be run straight after the run; it is put off by its
  delay (D14).
- The script let errors other than an OSError or a bad zip, reading a copy,
  stop the file rather than try the next copy (an unsupported compression
  method, say); and blamed a failed write that names no file (a drive pulled
  out) on the copy (a-write-error-is-the-destinations).
- Plain files in the catalog-free restore, with no hash to check, were hashed
  all the same; the script read each restored file back to hash it, and
  searched the roots again for every try. Neither does now.
- Dismissed: trying every mix of roots for a split copy's chunks. With no
  per-chunk hash, the tries grow as the roots to the power of the chunks.

## FIXED: files restored in the app came out read-only, and the catalog-free restore wrote unchecked over the destination (seen and fixed 2026-11-23)

Found by the Opus review (xhigh) of c84187c..ed414c1, with the fixes to its
other findings below. Files read off a disc carry the read-only attribute, and
the in-app restore copied it (`File.Copy`), so every file restored from a disc
set was read-only. Each file is now written fresh, hashing it as it goes
(`RestoredFiles.WriteHashingAsync`), and put over a file already there with
`File.Replace`, which keeps that file's creation time, security and other
streams (`File.Move` replaced it with a new file)
(an-in-app-restore-writes-over-a-stale-part-file-and-keeps-the-file-it-replaces).
The catalog-free restore wrote each file straight over the destination's; it
now goes through the same `RestoredFiles`, checking deduplicated and referenced
files against their manifests' hashes
(a-catalog-free-restore-replaces-no-file-with-a-damaged-copy).

Also:

- A stale `name.lithic-part`, read-only as a copy off a disc is, blocked the
  next restore of that file (the app's and the script's); it is cleared first.
- A split file's temporary files, pre-sized to the whole file, were left behind
  by a cancelled restore (a-cancelled-in-app-restore-leaves-no-part-file); and
  two split files with names too long for the suffix shared one, and the
  restore threw (two-split-files-of-long-names-restore-in-one-folder).
- A damaged copy found by the app was thrown away; it is kept as
  `name.lithic-damaged`, as the script keeps it, and removed once a later
  restore of the file succeeds (in both).
- The split-file check swallowed a cancel, turning it into an error per file.
- The script blamed a destination error (full, refused) on the copy, and went
  on to read every other copy and ask for discs; it reports it as it is
  (a-destination-error-is-not-blamed-on-the-copy). A split copy's chunks were
  read from the first root holding them only
  (a-split-copys-chunk-is-taken-from-the-next-root). Roots are searched as they
  are reached, not every copy on every root first.
- A held file's early failure was judged by when its run was recorded, so a
  long scan that read it before its try fell due still spent the try; it is
  judged by when the run began (D14).
- The in-app restore read every restored file back to hash it, doubling its
  reads; it hashes as it writes (a split file, written at offsets, is still
  read back once whole).

## FIXED: the in-app restore copied a damaged file over the destination's, unchecked (seen and fixed 2026-11-23)

Found by the Opus review (xhigh) of 5bc2408..c84187c. The restore copied each
file straight to its name, over whatever was there (the user's own copy,
say), with no check of its content: a disc gone bad, or a file of another
disc's, replaced it without a word. Each file, split files' too, is now
written to `name.lithic-part`, checked against its recorded hash, and moved to
its name only if right (`RestoreVerifiedAsync`); a wrong one is said, and the
destination's file is left as it was
(an-in-app-restore-replaces-no-file-with-a-damaged-copy).

Also from that review:

- **The restore script stopped at a copy it could not read** (a scratched
  disc's read error, a zip that is not one), not trying the other copies; and
  it tried a copy only on the first root that held it, so a damaged copy of a
  disc given before the disc itself shadowed it. Each copy is tried on every
  root holding it (a-copy-that-cannot-be-read-gives-way-to-the-next).
- **Asking, it asked only for the newest copy's disc**, which may be the one
  given and damaged; it now asks for each copy whose disc was not given
  (the-restore-script-asks-for-another-copys-disc).
- **Its damaged copy, `name.damaged`, could overwrite, or remove, a file of
  that name.** It is `name.lithic-damaged`, never written over a file the run
  did not make, and removed only by the run that made it
  (a-damaged-copy-is-kept-aside-not-restored).
- **A newer catalog with no set identity went with the one identified set**,
  restoring another set's files; once a set has an identity its catalogs carry
  it, so such a catalog is now treated as another set's
  (a-newer-catalog-of-no-set-is-not-taken-for-this-sets).
- **A killed run left an anonymous temporary file.** It is `name.lithic-part`,
  which says whose it is, and the next run writes over it.
- A split file's chunk on another disc was reported as "could not mount";
  Test Disc picks the drive whose identity names the disc before one by label,
  and gives no label warning when the identity settles it; an extra disc's
  capacity and room are reckoned once (`ExtraDisc`); each drive's identity file
  is read once; the disc harness maps each record to the shelf folder holding
  its files.
- The in-app restore fell back to no other copy of a version, the script
  doing so; it now does, and asks for the discs it needs (see design.md, "The
  in-app restore asks for its discs").

## FIXED: a held file's retries were spent by runs before its try fell due (seen and fixed 2026-11-23)

C17 holds a file through the Worker's first full scan, lets it go once that
scan has failed it (retry in 30 s), and waits 30 s + 45 s for the retry. Run
as a user, the Worker cannot open the USN journal and falls back to a watcher,
which starts a second, reconciling scan at once; when that scan read the file
before the test let it go, it failed it again, putting the next try 2 minutes
off, past the wait. It lost the race in every run in the main tree and won it
in every run in a second worktree (bisected to no commit: C17 passed at each).
That second failure should not have counted: `HeldFileRetries.Record` counted a
failure from any run, one before the file's try was due included, so runs that
overlap (a full scan and the reconciling scan straight after it, or a few more)
lengthened its delays and could give it up within a minute rather than over the
hour its schedule spans. A failure before its try falls due now leaves the try
as it is (D13), and C17 waits for the try it was given, as it did.

## FIXED: the in-app restore, and Test Disc, took another set's disc for this set's (seen and fixed 2026-11-23)

Found by the Opus review (xhigh) of the Fable-review fixes. Every set's discs
are numbered from Disc-001, and the restore found a mounted disc by its volume
label alone, then copied each file off it with no hash check: with another
set's Disc-001 in the drive, it restored that set's content at this set's
paths, saying nothing. Test Disc, which also picks the drive by label (or the
only drive), tested the other disc against this one's records, failed every
file, and offered a re-burn. Both now read the disc's identity file
(`DiscIdentity.MayBe`): the restore finds a disc by identity first, then by
label, and skips one that names another disc, saying so; Test Disc refuses it
(`WrongDiscException`) (an-in-app-restore-takes-no-file-from-another-disc).

Also from that review:

- **The restore script restored another set's catalog** when a newer disc of
  another set was among those given. Catalogs of more than one set are now
  listed and one asked for, or the restore stops with `--no-prompt`
  (the-restore-script-asks-which-set-to-restore).
- **A file whose newest copy was on a disc not given failed**, though another
  copy of its version (the original, under a consolidation's or a replacement
  disc's) was on one that was. Each copy is tried in turn
  (the-restore-script-takes-another-copy-of-a-version).
- **A file that failed its hash check was moved to its name**, so a rerun
  skipped it. It is checked before, the next copy tried, and the last wrong
  one kept as `name.damaged` (a-damaged-copy-is-kept-aside-not-restored).
- **A name within 15 characters of the longest failed to restore**, its
  temporary name being it plus `.lithic-partial`. The temporary name is short
  and the process's own (the-restore-script-restores-a-name-near-the-longest).
- **A Python built without `sqlite3` could not restore a directory backup**,
  the import having moved to the top. It is optional, and a disc set says why
  it needs it (the-restore-script-restores-a-directory-backup-without-sqlite).
- **`--map C:\=...` matched no drive** (the colon was stripped before the
  separator).
- **A disc past the plan, after a disc held less than it claimed, could keep
  more room than it held**, leaving 1 byte for files: its room is now what a
  disc of the size it really holds keeps (`RoomOn`, `ExtraDiscCapacity`).
- **The read-back's 50-failure cap was skipped** by the missing and wrong-size
  branches, so a wholly bad disc listed every file
  (a-source-gone-before-its-read-back-fails-the-check).
- **The disc harness restored a set from the wrong shelf discs**:
  `BuildLabelToRootAsync` gave the set's n-th disc record the n-th disc on the
  shelf, so a-disc-failing-its-read-back-is-burned-again restored from the disc
  set aside, not the one recorded, and passed by luck. The identity check made
  it fail; a shelf disc set aside, whose identity names a disc no record has,
  is now passed over.
- The editor's seed asks whether a share's folders exist once per share, every
  share at once (`SelectSeededFoldersAsync`). Windows remembers a server that
  did not answer, so the one-at-a-time checks cost about one timeout per server,
  not one per folder as the review supposed; untested for that reason.

## FIXED: the catalog's room was estimated at 1 KB a file, and a catalog can take far more (seen and fixed 2026-11-23)

`BackupOrchestrator.CatalogBytesEstimate` kept the set's history, an eighth
more, 256 KB, and 1 KB for each file the run records. A record keeps its
source path in the row and in four indexes, so it grows with the path:
3,003 files with 167-byte paths made a 4.1 MB catalog (1.37 KB a file), 2,000
with 353-byte paths 5.6 MB, and 300 with 1,348-byte paths 7.0 MB (23 KB a
file, each index's copy of a key that long taking an overflow page). A run of
many files with long paths kept too little room, and left its catalog off its
last disc (said in the run's failures). Each file is now estimated by its path
(`RecordBytesEstimate`, 9 bytes a byte of path and 400 more, and four pages
past 900 bytes), which keeps 1.3 to 1.5 times what those catalogs took
(the-catalogs-room-covers-records-of-long-paths, which fails on the old
estimate: 2.3 MB kept for a 5.6 MB catalog).

## FIXED: the disc-set restore script could restore the wrong content, or leave a part-written file that a rerun skipped (seen and fixed 2026-11-23)

Found by the Fable review (xhigh) of the physical-disc-identity work; each now
has a `tools/disc_test_harness` case that fails without its fix.

- **A file came off whichever disc given held its path**, though another disc
  of the set (a later backup's, a consolidation's) or another set's disc can
  hold other content there. Now the disc whose identity file names the record's
  disc is searched first, and one naming another disc is passed over
  (the-restore-script-takes-each-file-from-its-own-disc).
- **A file that failed part-way stayed at its name**, and a rerun with the
  missing disc skipped it as already restored. Each file is now written beside
  its name and moved there once whole (a-failed-restore-leaves-no-part-written-file);
  the directory-backup restore does the same.
- **With `--prev`, version 1 restored under the latest's name**, so it was
  skipped (or, with `--overwrite`, replaced the latest). Every earlier version
  now gets its `.vN` tag (the-restore-script-names-every-earlier-version).
- **One disc given without a catalog was read as a directory backup**,
  restoring its plain files as if they were the set's. It is now known by its
  identity file, and the script asks for the disc with the catalog
  (the-restore-script-wants-the-catalog-of-a-lone-disc).
- **A catalog that could not be read stopped the restore with a traceback.** It
  is passed over, with a warning, for the next newest
  (the-restore-script-passes-over-a-catalog-it-cannot-read).
- **`--map c=...` restored nothing**, the catalog's drive being `C`; and a drive
  mapped but not in the backup, or left out of `--map`, was not mentioned. Map
  drives are upper-cased, and both are reported.
- **A disc folder whose name held `[` found no catalog** (taken as a glob
  pattern); **on a case-sensitive mount** (Linux, an ISO 9660 disc's names in
  lower case) no file was found; and catalogs were opened by a case-folded path,
  which in a case-sensitive folder names no file
  (the-restore-script-reads-discs-whatever-their-names-case).

Also from that review, in the app:

- **A seed skipped a destination's `_` folder**, so a share's files were not
  adopted, and the editor ticked no share as a source. Both now read `_` as
  shares (a-network-source-stays-inside-backup-and-restore;
  `tools/missing_source_test` section 7). The three copies of the source-path
  mapping are one, `SourcePaths.Split`.
- **An imported history kept the set's own disc identity** when the set had one
  already, so the imported discs were not its to append to
  (an-imported-history-takes-its-discs-identity). And the check for another set
  holding that identity ran inside the catch that undoes a failed import: a set
  it could not read failed an import already committed, and released its discs'
  ids (an-import-beside-a-set-it-cannot-read-keeps-what-it-imported).
- **The read-back threw a source file that had gone** instead of failing the
  check (a-source-gone-before-its-read-back-fails-the-check).
- **A disc past the plan kept room for a catalog of the set's history alone**,
  not the run's records, and lost that room entirely once a disc had turned out
  smaller than it claimed (an-extra-disc-past-the-plan-keeps-room-for-the-runs-catalog).
- `Imapi2DiscBurner.ReadDiscFileAsync` read a disc's identity file through
  IMAPI's import of the whole file system before trying the mounted volume. The
  volume now comes first. Untested on hardware.

## FIXED: consolidation never ran, and as written would have mislabelled what it burned (seen 2026-11-22, fixed 2026-11-23)

**Fixed** (see design.md, "A disc set: blank discs, consolidation, and the
versions re-burns record"), choosing to consolidate from live sources only where
they still hold the recorded version. Nothing called `ConsolidateAsync`, though
the README advertised "Automatic consolidation". As written it burned each
file's live content under its old version, recorded every copy as version 1,
marked old discs `Superseded` (a status restore ignores), threw on any deleted
source, packed by recorded sizes against live ones, and counted every disc ever
written as in use, so a set once consolidated stayed over its limit.

## FIXED: a disc after a run's first was burned onto whatever disc was in the drive (seen and fixed 2026-11-23)

Nothing asked for a blank disc between the discs of a multi-disc run, nor for
Test Disc's replacement or repair, which burned onto the disc just tested. The
simulated burner, which numbered each burn as a disc of its own, never showed
it. Fixed by `EnsureBlankDiscAsync` (design.md, same section).

## FIXED: a re-burn recorded a changed file under the wrong version (seen and fixed 2026-11-23)

Replacing a bad disc recorded each copy as the version the bad disc held, even
when its source had changed since; repairing recorded it as that version plus
one, which could collide with a version backed up since. `ReburnedVersion` now
records the version the copy is.

## FIXED: a disc record was a session, not a disc (seen 2026-11-22, fixed 2026-11-23)

Each run appended to a multisession disc got a disc record of its own, and
nothing said which records shared a physical disc: the discs in use, the limit
and consolidation counted sessions, consolidation could retire open discs only
all together, and a backup appended to whatever open disc was in the drive,
another set's included, where it met that set's paths when both backed up the
same file. Each fresh disc's first session now carries an identity file
(`LithicBackup-Disc.id`) naming its set and itself; records carry the disc's
identity, the count is of physical discs, each retires whole, and a backup
appends only to an open disc of its own set (design.md, "A physical disc's
identity"). Discs burned before carry none: they are not appended to (the next
backup asks for a blank disc), count a record each, and retire together as
before. Reading the disc's volume for the file is hardware-untested.

## FIXED: every incremental backup's catalog met the last one's on an open disc (seen and fixed 2026-11-23)

Each run's last disc carried the catalog as `LithicBackup-Catalog.db` at its
root. A run appending a session to the open disc the last one left (the usual
incremental) imports that session's files first, so on a real drive IMAPI
refused the second file of the name, and the backup failed, with every later
append to that disc. The simulated burner wrote each session apart, so nothing
showed it. Found by a review; older than it. The catalog is now named by its
disc (`LithicBackup-Catalog-Disc-007.db`), and the simulated burner refuses a
path a disc's earlier session holds. Not yet confirmed on a real drive.

## FIXED: the catalog on a run's last disc left out that disc's own files (seen and fixed 2026-11-23)

`ExecuteAsync` exported the set's history while it staged the run's last
disc, and recorded that disc's files only after the burn: the copy burned on
the disc knew every disc but itself, so, imported on another computer, it
could not restore the files on the very disc it came from. The disc's records
are now written into the copy before the burn (`OpenHistorySnapshot`), by the
same code that records them in the catalog after it.

## FIXED: "include the software on each disc" had no way to be turned on (seen and fixed 2026-11-23)

`BackupJob.IncludeSoftwareOnDisc` was never set. It is now a set option,
"Include the app" (`JobOptions.IncludeSoftwareOnDisc`), and the open disc's
first slot, appended to without the software, keeps no room for it.

## FIXED: a staged path past MAX_PATH failed the burn (seen and fixed 2026-11-23)

`Imapi2DiscBurner` opened each staged file with `SHCreateStreamOnFileEx`, which
refuses a path past 260 characters in a process with .NET's default manifest,
long paths enabled on the system or not (tried on this machine, where they are).
It is now given the `\\?\`-prefixed path, which it opens
(a-staged-path-past-max-path-opens-for-the-burner). IMAPI's `AddFile` with such a
stream is hardware-untested.

## FIXED: a disc's plan kept no room for the catalog, and split files the open disc could not hold (seen and fixed 2026-11-23)

Found by a review of the consolidation batch, both older than it. The catalog
burned on a run's last disc was never counted, so a full disc overflowed (on a
real drive, a disc abandoned and the run re-planned at the observed capacity,
over and over). `PlanAsync` packed every disc at what the disc in the drive had
free, so any file bigger than that was split, splitting allowed or not. The
plan now keeps room for the catalog and the software, and packs only the first
disc at the free space.

## FIXED: a full rewritable disc was erased automatically (seen and fixed 2026-11-23)

`DiscSessionStrategy` chose `EraseAndRewrite` for a full rewritable disc in the
drive, taking it for the set's most recent disc, without anything saying it
was; the erase destroyed whatever disc it was, and the records of its files
pointed at nothing. The strategy no longer erases: a run asks for a blank disc
instead, and `SessionAction.EraseAndRewrite` is gone.

## FIXED: a run could lose, duplicate or half-record files between discs (seen and fixed 2026-11-23)

Found by a review of the consolidation batch, all in `ExecuteAsync`, all older
than it:

- A file found changed at staging went into a queue of its own disc's, dropped
  at that disc's end: unless a gap on the same disc took it, it was on no disc
  and in no failure list. Now it goes on the next disc.
- A file that never stopped changing, re-queued into a gap on its own disc,
  was retried forever. Now it is failed after three re-queues.
- A gap filled from a later disc's files left the file in that disc's plan too:
  it was burned twice, a second disc asked for to hold only it.
- A run stopped between the discs of a split file left a record of its new
  version, chunks missing, as the latest one restore read.
- A planned disc whose files all dropped out looped forever.
- `PlanAsync` packed every disc at what the disc in the drive had free.

## FIXED: IMAPI never reported a formatted rewritable disc blank (seen and fixed 2026-11-23)

`Imapi2DiscBurner` read only `MediaPhysicallyBlank`, which a formatted DVD+RW
or BD-RE never is, so such a disc, empty, was asked to be replaced by a blank
one forever. It now also takes `MediaHeuristicallyBlank`.

## FIXED: a network source's files went outside the destination, backed up and restored (seen and fixed 2026-11-23)

The same flaw as the staging folder's below, in two more places. A share's
path, `\\server\share\dir\file`, was cut at its root, leaving `\dir\file`,
which is rooted: `Path.Combine` takes it for the whole path. So a directory
backup (`DirectoryBackupService.GetRelativePath`) wrote a share's files to
`\dir\file` on the current drive instead of under the destination, and a
restore (`RestoreService.SplitSourcePath`) wrote them there instead of under
the destination chosen; two shares' files of the same rest met. Both now keep
the server and share below `_` (`_\server\share\dir\file`), as a disc stages
it; `tools/lithic_restore.py` reads `_` back as a share
(a-network-source-stays-inside-backup-and-restore). Records written before
keep their stored paths.

## FIXED: a network source was staged outside the staging folder (seen and fixed 2026-11-22)

**Fixed.** `BackupOrchestrator.GetRelativeStagingPath` keeps a network path's
server and share (`\\a\s\x.doc` → `_\a\s\x.doc`) and always returns a relative
path; `disc_test_harness`'s `staging-paths-stay-inside-and-apart` checks it,
and fails on the old mapping. Disc paths are recorded per file, so discs burned
before keep theirs.

**What it was.** A network path's rest after its root (`\\a\s`) begins with a
separator, so `Path.Combine("_", rest)` returned the rest itself, rooted:
`\\a\s\dir\x.doc` staged at `\dir\x.doc`, the current drive's root, outside the
staging folder (refused there without rights, or left behind by its clean-up),
and was burned at that path. Two shares with the same rest also met. Found
while reviewing `CopySourceAsync`, which deletes a refused copy.

## FIXED: while the Worker reads a file, no other program can rename or delete it (seen and fixed 2026-11-22, 1.21.0)

**Fixed.** Every read of a source file now shares delete access
(`SourceFileSharing`) and holds a read-handle oplock (`SourceFile`), which lets
the file go the moment its program renames, deletes or replaces it, or opens it
exclusively; the backup then starts that file again as it now is, or leaves it
if it is gone. Delete sharing alone, the fix proposed below, was not enough: it
let a rename or a delete through, but a rename over the file (how editors save)
still failed with "Access is denied". The check after the read proposed below
was not needed: the size and time recorded with a copy come from the scan,
before the read, so a file changed meanwhile shows as changed to the next scan.
See design.md, "Reading a file must not stand in its program's way";
`tools\rename_while_read_test` covers it, and fails (14 checks) with the old
sharing and no oplock. The block-dedup pre-pass also read with
`File.ReadAllBytesAsync`, which blocks writers as well: it uses the shared read
now.

An Opus review (max) of the first version found, and probes confirmed, that it
was not yet enough, and these were fixed in the same release:

- The oplock was held on a second handle, closed after the reading one; but a
  `SafeHandle` closes only once no other thread is inside a call on it, so a
  break during a read let the program through with the reading handle still
  open, and its rename over the file failed. The oplock is on the reading handle
  now.
- A write's break was not acknowledged: every later rename, delete, rename over
  the file or exclusive open then waited for the read to end. It is
  acknowledged, and a new oplock taken.
- No oplock was taken on paths over 260 characters (the second handle's
  `CreateFileW` had no long-path prefix); there is no second handle now.
- Under `Unchanging`, a writer's open breaks the oplock too, and none of those
  callers read again: disc staging, zips, split snapshots, consolidation and
  re-burns, the estimator now do (`SourceFile.ReadAsync`).
- Disc backups hashed each file's live source after the burn, and a let-go there
  rolled the burned disc's records back; they record the hash taken at staging.
  Consolidation and re-burns copied with `File.Copy`, standing in the program's
  way: they read through `SourceFile` too.
- The block-dedup pre-pass swallowed a let-go, leaving the file's stale scan; the
  main loop starts such a file again.
- Older than this change, but in what it touched: the block writer stored each
  block under the pre-pass's hash, and the plain copy recorded the hash an
  earlier read took, though the file could be written in between: blocks with
  the wrong bytes for their names, and copies anchoring duplicates whose content
  they don't hold. Each now names and records what it read.

A Fable review (xhigh) of the result then found, and a probe confirmed, that a
pending oplock request is cancelled when the thread that issued it exits, and
thread-pool threads exit when idle: a long read could lose its oplock, and a
rename over the file fail again. Every request is issued on one thread that
lives as long as the process now. A read let go also waits a moment before
starting over, so that the operation it gave way to has run first.

The entry as first written follows.

**Symptom.** `git gc` in `D:\mypage\inhahe.com`, a folder in set "backup to j:
(2tb usb3 ssd)", failed every time, four times running: "unable to rename
temporary file to '.git/objects/pack/.tmp-NNNN-pack-HASH.pack': Permission
denied", then "unable to unlink '.git/objects/pack/tmp_pack_XXXX': Invalid
argument", leaving 90 MB of temporary packs behind each time. The same repack
in a clone of that repository outside every backup set succeeded at once. The
Worker had auto-included the new `.git` folder a minute before ("Auto-included
new folder "D:\mypage\inhahe.com\.git" into set "backup to j: (2tb usb3 ssd)"
as a permanent selection", 12:18:31).

**Cause (read from the code; not yet traced at run time).** The continuous path
opens each source file with `FileShare.ReadWrite` (see the KeyNote fix of
2026-07-15 below) but without `FileShare.Delete`. While such a handle is open,
Windows refuses every other process's rename or delete of that file. Git writes
a pack under a temporary name and renames it into place the moment it is
complete, and by then the Worker, which saw a new file appear, is reading it.
Any program that saves by writing a temporary file and renaming it over the
original (editors, build tools, installers, git) can fail the same way whenever
its retries don't outlast the Worker's read of a large file.

**How to reproduce.** Put a folder in a continuous set, `git init` in it, commit
about 100 MB of files that don't compress (photos), and run `git gc`.
Procmon, filtered to the folder, should show the Worker's open handle on
`tmp_pack_*` when git's rename fails; that would confirm the cause.

**Proper fix.** Open the continuous path's source files with
`FileShare.ReadWrite | FileShare.Delete`, so that reading never stands in the
way of a rename or a delete. A file may then be renamed or deleted while it is
being read: the read carries on from the open handle, so the copy must be
treated like one of a file that changed during the read. After the read, check
that the path still names the same file (its file ID, size and time) and, if
not, discard the copy and leave the path to the next pass. `BackupOrchestrator`'s
deliberate read lock for disc burns is a separate case.

## FIXED: Verify reported 72,000 broken references on the author's 6 TB set (2026-10-25)

Read-only audits of the set's catalog (12.3 million records, 4.4 million live
references) found 70,384 live references, to 44,286 contents, with no live plain
copy recorded. All 70,384 are real. Three causes, all now closed:

- **A seed adopted references whose content was not on the drive.** 66,945 were
  recorded by the seed of 2026-10-18/19, from a backup written on another computer
  whose copies of that content were gone. Their manifests' hints name paths that no
  record has, some on drives the set no longer backs up. The seed now retires every
  reference it recorded whose content has no plain copy, and says how many
  (`SeedOutcome.ReferencesWithoutContent`; `tools\excess_versions_test` §26).
- **Copies retired and deleted while references still needed them.** Removals before
  d8684e9 (2026-10-20) retired records without the guard that keeps a live reference's
  last copy. Most of the remaining references written on 2026-10-18/19 point at such a
  copy, retired with its file gone.
- **A reference revived without its copy.** 20 references written since then (15
  contents) had their copy retired with them, and were then revived alone when their
  file came back (design.md, "A path that comes back continues its chain";
  `tools\excess_versions_test` §25). Every copy they need is still on the drive.

Every one of the 70,364 older references has its source file still in place at the
same size, so **Verify -> Re-backup missing files -> Back Up** recovers them all. That
is about 44 GB to copy. A backup after this fix also brings back the earlier versions
the repair retires, wherever their copies are intact.

Also fixed on the way, in every resolver of a `.fileref`: each one took the first
plain copy of its content the catalog recorded and looked no further. If that copy's
file had gone, Verify called the reference broken even when another copy was intact,
restore failed on it, and the backup wrote each new duplicate of that content as a
reference to the missing file. All now take the first recorded copy whose file exists
(`PlainContent.FirstExistingAsync`), and a duplicate whose every copy is gone gets real
bytes again (design.md, "A reference resolves to a copy whose file is there").

A broken reference whose copy was retired but is still on the drive now gets it back
instead of losing it (`ContentAnchors.ReviveCopiesAsync`; design.md, "A retired copy a
reference needs comes back"). Verify's repair does this before flagging anything, and
the reference's file is then left alone; it is the only way back for a file whose
source is gone. Cleanup's purge does it for the files ticked under "deleted in the
catalog", which it used to delete with the last bytes of such content. Pinned by
`tools\excess_versions_test` §27.

Two more found on the way. An empty file was stored as a `.fileref` (8,001 of them on
the set, all resolving to one empty file), and losing that one file would have broken
them all. Empty content needs no copy now (design.md, "Empty content needs no copy").
And Verify, with contents checked, reported a corrupt anchor only for the first
reference it met, so the repair retired that reference alone and the next backup revived
it against the same bad copy. It now reports the anchor and every reference to it
(design.md, "Verify reports a wrong anchor").

Also in Verify Integrity: the window no longer starts verifying on opening, so
"Verify file contents" can be chosen first. **Re-backup missing files** did its
work on the UI thread with no sign of progress, one catalog query per file (72,000
on this set), so the button only turned grey. It now runs off the UI thread and
the window says how far it has got.

## FIXED: with "Create subdirectory", the Worker and Cleanup used the folder above it (2026-10-25)

A set with "Create subdirectory" keeps its backup in `Destination\Subfolder`, and
backups started in the app, seeding, Verify, Coverage and Restore all used that
folder. The Worker's scheduled and continuous runs, Cleanup, and the removal of
dropped sources after an edit used the destination itself. So the Worker wrote a
second tree beside the app's under one catalog, and Cleanup missed the set's own
files while deleting whatever sat at the same relative paths in the destination
- another set's copies, if one backed up there. Found while building the editor's
retention offer; none of the author's sets uses the option. All of them now go
through `JobOptions.BackupRoot`. Pinned by `tools\excess_versions_test` §21 and
`tools\worker_idle_test` C11, each failing with its half of the fix reverted.

**Open, but guarded:** a set that used the option and was backed up by the Worker
before the fix keeps those copies in the destination itself. Their records still
restore, since each disc record names the folder it was written to. Such a set is
now refused by the Worker (and held), by backing up and removing dropped sources
in the app, by the retention offer and by Cleanup, each saying why (design.md,
"Nothing works in the backup folder while live records belong to another"). No build
since the fix writes such copies. To sort out a set that already has them, clear
its history and seed from the subfolder, then delete the stray tree by hand; every
refusal says so (`RecordsElsewhere.Advice`). Nothing does it for the user; no set
of the author's needs it.
The guard came out of the Opus review of the fix, which found that the fix alone
left these sets to lose their earlier versions quietly.

**Two sets with the same backup folder: refused since 1.18.0.** Two sets with one
destination and no subfolder (or the same subfolder) shared a backup folder, and
nothing stopped it: each set's Cleanup destination scan listed the other's files
as untracked, for deletion, and a pair made by Copy's "Backup history" option had
the same records, so either set's purges and retention could delete files the
other still recorded. Saving, Change Destination, Import and Copy now refuse a
folder another set has. Two sets that already share one are held: neither is
backed up and nothing is deleted from the folder until one of them has its own,
and the app, the background service's log and Cleanup say how (design.md, "A
backup folder belongs to one set"). Copy's "Backup history" option went with it:
it only worked by keeping the original's folder.

**Removed:** `BackupJobViewModel`, the old new-set wizard, which nothing
constructed, with its view, its template and `StartBurnForSavedSet`; its two
exclusion-pattern helpers moved into `MainViewModel`.

**FIXED: a destination changed in the editor was put back at the next backup.**
The editor saved the new path with the old volume identity, and the resolver,
which rebuilds the path from the identity, wrote the old path back. Found while
building the shared-folder check, which needs each set's real folder.

**FIXED (in 1.19.0, with the move to .NET 10): the Sqlite package could change
major version under a build.** `LithicBackup.Infrastructure` referenced
`Microsoft.Data.Sqlite` as `8.*`. On 2026-10-25 a restore picked 8.0.33 while
NuGet's cached listing of `Microsoft.Data.Sqlite.Core` stopped at 8.0.32, and
silently resolved Core 9.0.0 under it (warning NU1603 only), in the product and in
the harnesses. Every package now floats within its .NET 10 servicing line only
(`10.0.*`), so it still takes bug fixes. `Microsoft.Data.Sqlite.Core` is
referenced directly, so that range governs it, not the outer package's open-ended
">=". NU1603 is an error in every project (the root `Directory.Build.targets`).
If a stale listing trips it, clear the cache (`dotnet nuget locals http-cache
--clear`) and restore again.

## FIXED: every full backup read the whole set to find its earlier versions (2026-10-25)

The retention pass at the end of each full backup loaded every record of the
set (`GetAllFilesForBackupSetAsync`, tombstones included) and kept the earlier
versions among them. On the author's 6 TB set that is 12,255,940 rows (an
11.5 GB database) for 21,919 earlier versions; a plain scan for them took
112 s, before materialising millions of records the pass then discarded.
Earlier versions now have a partial index of their own (`IX_Files_ActivePrevious`),
built once per set by the first reader, and the pass reads only them. Found while
building the editor's offer to remove versions after a retention change, which
needed the same read to be quick.

## FIXED: Verify Integrity never verified; it sat on "Preparing verification..." (2026-10-24)

**Cause.** `VerifyIntegrityViewModel` started its run from its constructor,
through the method the Verify button also uses. That method refuses to start
while a run is loading, and the loading flag began `true`. So the first run
was refused, the window showed its initial "Preparing verification..." over a
spinning bar for ever, and Verify stayed unavailable, as it needs loading
false. It was so from the window's first version (d5aad45, 2026-07-11).

**Also:** once running, verification said "Loading catalog..." and
"Scanning source files..." with no count or time. The load sorted every record
before its first; the scan had no progress at all. Now each of its three steps
reports at the `ProgressCadence`: its number, its count, a percentage where the
total is known, the file or folder at hand, and its elapsed time. It does so
also while a step has nothing to count. The load reads unsorted.

**Tests.** `editor_save_test` §24 opens Verify Integrity from the main window
and requires it to finish. `tools/verify_progress_test` checks the steps'
reports, and that they keep coming while the set's catalog is held. Against
the old code, both fail: §24 still shows "Preparing verification...", and the
held catalog gets 1 report in 2 s.

## FIXED: a copy was recorded as backed up before its data reached the destination disk, so a drive that dropped off USB lost files the catalog said it had (seen 2026-10-22/23, fixed 2026-10-24)

**Seen.** The WD 6 TB USB drive (H:, set "backup to i: (wd 6tb usb3 hdd)") fell
off the USB bus 11 times between 2026-10-22 06:54 and 10-24 00:24, each time in
the middle of the Worker's continuous backup (a hardware fault, investigated
separately). Each drop logged, in the System log, `Ntfs` 50 "Delayed Write
Failed ... The data has been lost" and/or `Microsoft-Windows-Ntfs` 140 "failed
to flush data to the transaction log", naming backed-up folders such as
`H:\lithicbackup\D\youtube\philosophy\essays\free will` and
`H:\lithicbackup\D\visual studio projects\forward raytracer\scraps\lens`, as
well as `$Mft` and `$BitMap`. The Worker logged only the files whose copy was
still in flight ("A device which does not exist was specified"), which the
next run retries.

**Cause.** `CopyFileAsync`, `CopyFileWithHashAsync` and the other copy helpers
in `DirectoryBackupService` write through the Windows file cache and never
flush (`Flush(flushToDisk: true)` or `FlushFileBuffers`) before `Promote` and
the catalog commit. A copy has "succeeded" once its bytes are in the cache, and
the lazy writer puts them on the disk seconds later, longer under heavy
writing. A drive lost in between takes the data of the files completed in
those last seconds, and the rename that promoted them. The catalog still lists
them as backed up, and unless a check of the destination (the catalog
reconcile, Verify integrity) finds them, nothing re-copies them until the
source changes again. A file whose data was lost but whose name survived
(zeros or stale content where the bytes should be) only a content check finds.
The temp-file-and-rename scheme protects against a torn file, but not against
this.

**Fix.** Every commit that records something written to a destination makes
it durable first, and does not happen when it cannot. The design is in
design.md, "A copy is recorded only once it is on the disk". In short:

- Each place that writes or renames on the destination notes the path in the
  run's journal (`DestinationWrites`). The run flushes what is noted before
  each commit, including the commit a failing or cancelled run makes on its way
  out. A failed flush leaves the journal as it was, for the next attempt.
- The flush covers the whole volume in one go (`FlushFileBuffers` on
  `\\?\Volume{GUID}`). The Worker does it itself. For the app, which is usually
  not elevated, the Worker does it on request over a named pipe. Where neither
  can (a network share; no service answering), each file is flushed.
- The volume is found by handle, not by drive letter. The probe that settled
  the design showed why: a subst drive's letter resolves to no volume at all,
  the service's logon session sees neither the user's subst drives nor their
  network drives, and a junction leads to another volume than its letter's.
- Batches grew from 50 files / 10 MB / 30 s to 500 / 100 MB / 30 s, since each
  commit now costs a flush. So that the larger batch does not keep the app
  waiting, the Worker now lets a waiting app in between files.
- A batch that rolls back leaves the disk ahead of the catalog. The next run
  copes with each kind of leftover:
  - a record whose current copy was moved away follows it to its `.vN`;
  - a copy or a block that the failed batch wrote and could not make durable
    is not trusted (`SuspectWrites`, a list of those paths);
  - a reference promoted in the batch was committed before the overwrite that
    made it necessary.

**The re-check proposed above was not needed.** It was to catch the drive that
drops off and comes back, when a flush succeeds on the returned drive while
what was lost stays lost. Instead a run holds its destination folder open from
its start (`VolumeWatch`), and a commit checks that the handle still works. A
handle opened before the drop never works again, whereas a check of existence
and size would pass a file whose name survived and whose data did not.

**Tests.** `tools/durability_test` covers the pieces (subst drives, junctions,
read-only files, the pipe against a server in its own process). It also covers
a run, a seed and a folder move, with a flush that records what it is given or
fails. In each, every record a commit writes is of a file flushed before it,
and a failing flush stops the commit. Against the code with the bug put back,
three ways, it fails 7 to 12 checks:

- no flush before commits;
- the way-out commit not flushing;
- the journal emptied before its flush succeeded.

`write_lock_fairness_test` §4 checks that the app gets in mid-batch.

**Not tested: the drive that is pulled and comes back.** Testing it takes the
hardware; nothing here can make a volume go away without admin rights. The
handle check rests on file systems failing every request on a handle to a
dismounted volume. The Worker's log shows its open handles failing while the
drive was gone: its in-flight copies failed with "A device which does not exist
was specified". That they stay dead once it is back follows from how mounting
works, not from anything observed here: a returning drive is mounted anew, and
old handles belong to the mount that went.

**Limit.** Files are flushed one by one on a share, or when no service
answers. In that mode, a file that another process keeps open without
sharing writes (a preview handler, a virus scanner) cannot be opened to be
flushed. It is retried for most of a second. If it is still held, the
commit fails, and so does the run. That batch's writes are recorded as
suspect, so the next run copies them again.

**Repairing the H: backup now.** Once `chkdsk` has checked the volume, run
**Verify integrity** on the set with **Verify file contents** on: it re-hashes
everything stored on H: against the catalog and finds whatever these drops
lost.

## FIXED: test harnesses left their temp folders behind (seen 2026-10-21, fixed 2026-11-20)

Ten harnesses left their `%TEMP%\lithic_<name>_<guid>` folder behind on every
run (`case_rename_test`, `dest_space_test`, `dir_dedup_test`, `dedup_estimate_test`
(two), `continuous_interleave_test`, `missing_source_test`,
`purge_record_integrity_test`, `targeted_progress_test`, `selection_widening_test`,
`resurrection_test`): 286 folders, 712 MB, by 2026-10-21, and 194 more by
2026-11-20. Most deleted their folder while their catalog was still open, inside
`try { ... } catch { }`, so the delete failed unseen; `resurrection_test` and
`case_rename_test` never tried. `cache_maint_test` kept a 500 MB copy of the real
size cache between runs, and `disc_test_harness` its fixed-name folder.

**Fixed:** `tools\Shared\ScratchFolder.cs`, compiled into every harness by
`tools\Directory.Build.targets`. `Create` makes a run's folder, named for the
harness and its process, and first removes the folders of earlier runs of the
same harness whose process is gone: a run that throws or is killed (Ctrl+C runs
no `finally`) leaves its folder only until the next run. `Delete` clears SQLite's
pools, retries for two seconds, makes read-only entries writable (never through a
junction, which can lead out of the folder), says why when the folder stays, and
refuses any folder `Create` did not make. Every harness that makes a folder
disposes its catalogs, then checks `ScratchFolder.Delete`, so a leak fails the
run. `cache_maint_test` and `disc_test_harness` take a fresh folder per run and
remove it at the end, `cache_maint_test` in a `finally`. The fixed-name folders
the old versions left (`%TEMP%\lithic_cache_maint_test`, `%TEMP%\lithic-disc-harness`)
were deleted by hand on 2026-11-20; nothing refers to those names any more.
`cache_maint_test`, `expand_probe` and `treeview_bench` no longer opt out of
`Directory.Build.targets`, which was never needed and also dropped the root
NU1603 rule for them.

## FIXED: retention flushed the destination once for every reference it promoted (2026-10-24)

When retention deletes the last plain copy of some content that a `.fileref`
still resolves to, it first copies the bytes into that reference, and makes
the copy durable before deleting the old one. It flushed once per promotion:
a volume flush each, a pipe round trip plus a flush of the device's cache,
tens of milliseconds on a USB disk. A pass that pruned a thousand last copies
of referenced content spent a minute or more just flushing.

**Fix.** Retention makes the promotions' copies as it goes (`Promotion`,
`TryCopyForPromotion`). It holds back the expired copies they come from, along
with any other expired copy of the same content. Every 256 promotions, or 1 GB
of copies, it finishes them (`FinishPromotionsAsync`): one flush, then the
records, then the manifests and the expired copies go. When the flush fails,
every copy is taken back and every held-back copy is kept. A copy stopped
before it is finished is taken back too. The bound keeps the extra space the
copies take, until what they came from goes, to a gigabyte. Holding
promotions open opens windows that finishing each at once did not. So the
records change in one transaction under the set's write lock, each reference
checked again there. A batch is finished before a pause is waited out. A copy
never replaces a file at its path, and is taken back only while it is still
the file the run made (file index, length, write time). Retention's deletions
run under the set's write lock with each guard checked again, so two passes,
the app's and the Worker's, cannot each count the other's copy as the
survivor.

**Tests.** `durability_test` §20: five promotions in one pass take one flush,
made while every source was still there. When that flush fails, every
reference stays as it was, with nothing beside it, and every source is kept,
while an expired copy that needed no promotion still goes. §21: two expired
copies of one content wait on one promotion. §22: a stop during the flush
leaves every reference as it was and every source kept, and no record claims
a file that is gone. §23: a reference another writer moves meanwhile is not
promoted, and its source stays. Each fails with its fix taken out:
- finishing each promotion at once, as before, fails §20 (five flushes);
- not waiting fails §21 (an expired copy is left);
- record changes that cannot be stopped fail §22;
- no second check fails §23 (the source is deleted).

§24 checks that 257 promotions take two flushes. §25 checks that an expired
copy whose surviving copy goes meanwhile is kept. §26 checks that a stray
file where a reference's copy would go is left alone. Each fails with its fix
taken out:
- the boundary off by one fails §24;
- no re-check before deleting fails §25;
- overwriting the stray fails §26.

## FIXED: "files under this folder" read every file of the set, and missed names starting with an emoji (2026-10-21)

**Slow.** `GetFileRecordsUnderDirectoryAsync` serves the post-edit scan's
targeted path and folder renames in the Worker and `DirectoryBackupService`.
It read and filtered every file of the set for each folder it was asked
about: 52 ms for a 5-file folder among 300,010 records in `path_range_test`,
3 to 5 s per folder on a real 7.7M-row set. `IX_Files_SourcePath_NoCase`
serves exactly this, but the query's shape kept the planner off it. The
bundled SQLite (3.53.3), with no `sqlite_stat1`, walks every file by disc
for a join on `Discs`, scans the table for a range OR-ed with the exact
path, and walks the whole BINARY path index for an `ORDER BY SourcePath`.
The `LIKE` was not the cause: SQLite's LIKE optimisation does use the NOCASE
index (the count under a prefix, also a `LIKE`, was fast). Now two searches
of the NOCASE index joined by `UNION ALL` (the range under the folder, and
the path itself), the set checked with `EXISTS`, and no `ORDER BY`: 0.04 ms.

**Wrong.** The other reads of a folder bound their range with
`prefix + U+FFFF`: the latest record of each path, the count and size, the
restore browser's children, and now the count and the remap. The set
databases store UTF-8 and NOCASE compares its bytes, and every character
beyond U+FFFF (an emoji: `F0 ...`) sorts above `EF BF BF`. So a file or
folder whose name starts with one fell outside the range: missing from the
restore browser, from a restore of the folder, and from its counts. And the
restore browser's skip-scan, jumping past a subfolder to `sub\` + U+FFFF,
landed below such a name and listed the subfolder again, for ever. No
sentinel will do: NTFS allows even U+10FFFF in a name. The bound is now exact,
`'P\' <= path < 'P]'`, since `]` follows `\` in NOCASE order as in binary.

`path_range_test` holds all six reads to the same meaning: case variants,
the path itself, look-alike siblings (`a bar`, `a!`, `a]`), emoji names and a
name starting with U+10FFFF. It lists the parent of such a folder against a
deadline, and remaps an emoji prefix. It also checks the cost.

## OPEN: a directory backup can fail a file with "Permission denied: Access to the path is denied." once, then not again (seen 2026-10-21)

**Seen.** `history_transfer_test` §5 ("Backing up anyway never overwrites old
versions") failed once: its backup reported a failed file, `Permission denied:
Access to the path is denied.` The rerun, and every run before and since,
passed on the same code. The change under test (export/import progress)
touches nothing on the backup path.

**What the message says.** .NET writes "Access to the path is denied." without
a path when the failing call has only a handle, not a name, so the denial came
from an operation on a file already open, or from Windows refusing to open a
name that is *delete-pending*. A file deleted or renamed while another process
(Defender's real-time scan, the search indexer) still has it open stays
delete-pending until that handle closes, and opening or creating that name in
the meantime is refused with ERROR_ACCESS_DENIED. §5 writes a file and then
replaces it at the same path in quick succession, in `%TEMP%`, which those
scanners watch.

**Why it matters beyond the harness.** A real backup hits the same race when
it replaces a destination file a scanner has just opened. The file is
reported as failed and retried by the next backup, so nothing is lost, but the
run shows an error for a condition that lasts milliseconds.

**Next step.** The harness now names the file in its failure message (it
printed only the error). When it recurs, that says which operation it was: a
superseded copy being renamed to `.vN`, or the new copy being written. The
likely fix is a short, bounded retry (a few attempts over ~1 s) on
ERROR_ACCESS_DENIED and ERROR_SHARING_VIOLATION for destination writes and
renames in `DirectoryBackupService`, and `DescribeFileError` adding the path
when the exception's message lacks it.

**Seen again, likely the same cause (2026-10-21, evening):** once in a full
run, `settings_split_test` check 6 failed: 50 pairs of
`MachineSettings.Save` racing on one file in `%TEMP%`, and each side had at
least one failed save among its 50 ("saved False/False" adds up all 50
rounds, so not necessarily in the same round). The file still held one
version whole and no temporary file was left, so the atomic replace held; only
saves reported failure. It passed in the three runs before and the three
after. A save writes a temporary file, then replaces the settings file with
it, retrying the replace for about a second, so a failure means the file
stayed unreplaceable for longer than that. In the app that is the Settings
dialog's "Settings not saved" message: the dialog stays open, backups keep the
previous settings, and Save can be tried again. The test called `Save`, which
drops the reason; it now calls `TrySave` and prints the first failure's
message, so the next occurrence names it.

**Seen again, with its reason (2026-10-24):** check 6 failed in a full run,
"saved False/False", and the first failure was "settings.json stayed in use
for a second, or cannot be replaced: Access is denied." So it is the replace
itself (`File.Replace`/`MoveFileEx` onto a file that is there) failing with
ERROR_ACCESS_DENIED for over a second, not a sharing violation. What denies
it is not known yet. The likely candidates are the other save's replace in
flight (a target with a delete pending refuses access until its last handle
closes) and an antivirus scan holding the freshly written file. The next step
is to log the Win32 error and the attempt count of each retry, and to see
whether lengthening the retry, or retrying on ERROR_ACCESS_DENIED only while
the target is delete-pending, makes it go away.

**Seen again (2026-11-23):** `history_transfer_test` §5 failed once in a full
run, its file named: `src\sub\c.txt: Permission denied: Access to the path is
denied.` The test then passed thirteen times running. The path a failure
names is the source's whatever step failed. But §5's set is new (no records),
so its first backup moves nothing into `_prev`: the one destination step is
putting the new copy in place over the `c.txt` the test had just copied into
`%TEMP%` (`Promote`: `File.Move(temp, dest, overwrite: true)`), and a
`File.Move` is what throws .NET's path-less "Access to the path is denied."
(an open of the source or the temporary file would name its path). So the
likeliest cause is the original one: a freshly written destination file a
scanner still holds, or delete-pending, replaced in place.

**Next step, and why not by hand.** A failure should say which operation it
was and on which file. That was tried (fe32f8d) by setting a step label at a
few points across `ExecuteAsync`'s 800-line per-file block, and reverted
after its review (Opus, xhigh): such a label drifts from what throws (one
label covered reading the source, writing the temporary file and the replace;
destination steps before the move, and catalog work, were labelled as reading
the source). The robust form attaches the step where it throws: the copy
helpers (`CopyFileWithHashAsync`, `WritePlainFromBufferAsync`, `OpenTemp`,
`Promote`), the move into `_prev`, `ForceDeleteFile` and the source open each
wrap an I/O failure in one exception carrying the operation and the path,
copying the inner HResult; the per-file catch unwraps it before
`BackupErrorClassifier` (whose disk-full detection reads the type and HResult)
and `DescribeFileError`, which then names the file the step was on, looks for
its locker there, and adds the path when .NET's message lacks it. Every
caller of those helpers that tests exception types must be checked, and it is
backup code that writes the user's data: a task of its own, reviewed at max.
With it in, a bounded retry on the replace (ERROR_ACCESS_DENIED while the
target is delete-pending, or held) is the likely fix.

## FIXED: no backup set could be deleted in the session that created the catalog (2026-10-21)

**Symptom.** `DeleteBackupSetAsync` threw "SQLite Error 1: no such table:
FileChunks", so the set stayed. That included the set an import creates and
must delete again when its history import fails or is cancelled, so a cancelled
import left a set that claimed history it did not have.

**Cause.** The delete first clears the set's rows from the master database's
legacy per-file tables (`FileChunks`, `DeduplicationBlocks`, `Files`, `Discs`),
which predate per-set databases. The first open of a catalog runs the one-time
legacy migration, which drops those tables (`DropLegacyTables`). They come back
as empty shells only when the next launch re-runs migration 001. Until then each
of those DELETEs fails. A new install's first session is such a session. So is
every harness that builds a fresh catalog, which is how
`history_transfer_test` §10 found it, cancelling an import.

**Fix.** The delete clears only the legacy tables that exist (one
`sqlite_master` query). `history_transfer_test` §2 deletes a set in the session
that created its catalog. With the old unconditional DELETEs back, that check
fails with exactly the error above, and §10's cancelled import leaves its set.

## TECH DEBT: Cleanup's purge retires by source path, so it needs a "since the scan" baseline

`OrphanedDirectoriesViewModel.PurgeSelected` retires a deleted-from-disk or
excluded item's records by source path (`MarkFilesDeletedBySourcePathsAsync`),
which also reaches rows written after the scan. Keeping those safe takes
time-based bookkeeping: the scans' start stamps, `GetRecordsWrittenSinceAsync`,
and the `backedUpAgain` / `rewrittenDiscPaths` sets, plus a file-exists check for
files that came back unchanged. The stamp is the fragile part: a failed rescan
that advanced it (fixed in the review follow-ups of 7486fb6..79a9f31) silently
narrowed the protection.

Simpler, and safe by construction: retire the records the scan itself listed, by
id, only where each row is still as the scan read it (DiscPath and BackedUpUtc
unchanged; the `IfUnchanged` pattern reconcile already uses), and keep the
in-use check before deleting stored files. Rows written since are then untouched
without a baseline. Raised by the Opus review of that batch; not done there
because it rewrites the most dangerous path in the app, which deserves its own
change and review, with excess_versions_test §12-18 and
purge_record_integrity_test as its oracle.

## FIXED: a link that pointed back into its own folder was followed forever (2026-10-20)

The scan (`FileScanner`), the editor's size walks, and the Worker's walk of a
folder that appeared (a .NET recursive enumeration) all followed junctions and
directory symlinks, so a link to one of its own ancestors (`mklink /J C:\x\loop
C:\x`) recursed until the path was too long for Windows, backing the same files
up under `loop\loop\loop\...` on the way. Windows' own legacy junctions
(`Documents and Settings`, `Application Data`) deny listing, so they were never
followed; a user-made one was. The "you added a folder" walk went the other
way and skipped every link, so its targeted backup missed what the next full
scan then found.

Decided with the user: follow links, but never into the walk's own path. Every
walk now asks `LinkLoopGuard`, which compares final paths and refuses only a
link to the folder holding it or above (see design.md: "A walk follows links,
but never back into its own path"). A link to a folder that is also selected
still backs its files up a second time, under the link's path; that is finite,
and what the selection says. Pinned by `tools\link_loop_test` and
editor_save_test 20c, which fail without it.

## FIXED: a backup crawled at 0.8 s a file with nothing to say why, showed "~1492:01:56" left, and held the Worker for hours (2026-10-20, 1.15.0)

Reported: "in 8 hours it's only copied about 1 GB on the j: set, and the time left
says -1492:01:56". Three things, all found on the live run:

1. **Why it was slow.** The app's process ran one core flat out with almost no
   I/O; three stack samples were all in `File.Move`, after a copy's write. The
   destination folder (`D:\music creation\modarchive\samples\samples`) held 1.4
   million files named "unknown artist - …", on a drive (G:) with 8.3 short-name
   creation on. Creating a file there took **779 ms**, against 7 ms in an empty
   folder on the same drive. After `fsutil 8dot3name set G: 1`: **4.2 ms**. Not a
   Lithic bug, but Lithic said nothing. It now times name creation in every plain
   copy and, when that averages over 250 ms, says so once: on the progress panel,
   on the row's result line, and in the Worker's log, with the fsutil command when
   the volume makes short names (`SlowFileCreationMonitor`, `ShortNameSetting`).
2. **"-1492:01:56" was "~1492:01:56"** - about 62 days, correct at that rate, its
   tilde read as a minus sign. Long estimates now read "about 62 days"; none can
   be negative.
3. **The Worker sat for three hours.** Its i: full backup made a quick update of
   j: at a commit boundary, which waited for j:'s write lock - held by the app's
   backup, which by design never gives it up to the Worker - from 13:37 until the
   app's backup was cancelled at 16:38. The Worker runs one backup at a time, so
   everything waited. Now the app marks a set it is working on
   (`HoldSetInApp`), and the Worker treats that as it treats a cleanup: it starts
   nothing on the set, stops a run that is going within a second, keeps the work,
   and carries on after.

See design.md: "When creating a name is the whole cost, say so" and "The Worker
gives way to the app, set by set". Pinned by `tools\targeted_progress_test` §18
and `tools\worker_idle_test` C8.

## FIXED: a cleanup could delete what a backup was writing, and files the user had unticked; reconcile undid later changes (2026-10-20, 1.15.0)

Reported as: the purging stage looked finished (the line by Close stayed empty
until the first report, so the user might just press Close), and Backup and the
other row actions were still offered while it ran - "is this a risk?" It was, in
four ways, and two more turned up while fixing it:

1. **A backup from the row during the purge.** Nothing held the row. A backup
   writing the set while the purge retired its rows and deleted their files
   could record a copy at a path the purge then deleted: a live record with no
   file behind it. The purge now holds the row like a seed (Backup, Modify,
   Restore, Delete wait; Abort stops it; each stage shows on the row) and is
   refused while the row is busy.
2. **A background backup.** The Worker never knew. Its runs now announce
   themselves (`.backingup` marker), check for a cleanup (`.cleaning` marker)
   before they start, and a run already going stops within a second when a
   cleanup begins; the purge waits for it before changing anything. The catalog
   write lock alone could not do this: it is held per batch, and a copy is made
   before its record.
3. **Files backed up again since the scan.** The scan can be hours old. A file
   listed as deleted from disk that came back and was backed up again was
   tombstoned by path - its new record with it - and its new copy deleted. Now
   left alone, and counted in the summary.
4. **Untracked files a seed adopted since the destination scan** were deleted
   from under their new records. The purge now never deletes a stored file a live
   record points at (checked under the lock, after retiring; a seed records under
   the files' own times, so "written since the scan" cannot see it).
5. **Unticked file rows were purged anyway.** The rows under a directory had live
   checkboxes but were display-only: unticking a file left its directory
   part-ticked, and a part-ticked directory was purged whole. A directory
   unticked itself, with one subdirectory ticked, was purged too. Only the ticked
   rows are purged now; the rest stay listed, unticked.
6. **After a purge, an unticked leftover showed ticked** (its rebuilt tree's
   ancestors defaulted to ticked), and Clean Selected then did nothing.

7. **Reconcile's Apply undid changes made since its Analyze.** Asked next: why a
   catalog scan greys out the window's other buttons while a reconcile does not.
   The asymmetry was a bug in its own right (Clean Selected could run during
   Apply, a catalog scan during a destination scan or a reconcile); the window
   now runs one operation at a time. Behind it was a worse one: Apply wrote back
   whole the records it had read at Analyze, so a row cleaned up since came back
   to life (its manifest deleted), and a row a backup had moved into the history
   since was retired or flipped at its old path. Apply now changes only rows still
   live at the path Analyze read, and skips the rest.

Also: every stage now shows in both status lines, and closing the window
mid-purge asks first. See design.md, "A purge acts on an old scan, beside
writers that are not old". Pinned by `tools\excess_versions_test` §12 and §13.

## FIXED: a seed left thousands of `.fileref` files untracked (2026-10-19, 1.14.0)

Straight after seeding a set, Cleanup's destination scan listed 23,190 untracked
files on it - exactly the number the seed had logged as "duplicate stored copies
left untracked". Each was a `.fileref` beside a plain copy of the same file
(`.git\index` and `index.fileref`, `.claude.json` and `.claude.json.fileref`).
Inspected on the other set's drive, every such pointer was OLDER than the plain
copy and pointed at EMPTY content (SHA-256 `e3b0c442…`): those files are briefly
zero bytes while their programs rewrite them. The pairs came over from the old
computer's destination (dated before the move).

**Cause, reproduced:** continuous backup applied a rename OVER an already
backed-up file as a move. git writes `index.lock`, which a backup can catch while
still empty (so stored as a `.fileref` to empty content), and renames it over
`index`. `MoveTargetedAsync` relocated `index.lock.fileref` to `index.fileref` -
no collision with the plain `index`, so the move succeeded - and repointed its
records to `index`: two version chains under one path. The next change filed the
plain copy into `_prev` (its record had the higher number) and left the stale
pointer at the current location for good. When both copies were plain the move
collided and fell back, which is why only pointers piled up. A rename onto a path
that already has a backup now falls back (the target is backed up as its next
version, the vacated name retired); a case-only rename still relocates. Pinned by
`tools\excess_versions_test` §11, which yields `1p,1r,2p` without the fix.

The seed kept the plain form whatever its age and left the other untracked. For
these, that was the right copy and deleting the leftovers lost nothing; but it
could also have recorded a stale plain copy as current, or left out a plain copy
that another file's `.fileref` needs. Now the newest form is current and older
ones are moved into the history and recorded (design.md, "Two stored forms at one
current location are two versions"). Pinned by `tools\history_transfer_test` §6.

**Open:** destinations backed up by earlier versions can hold such pairs, and
their catalogs two chains under one path (`index.lock`'s, repointed to `index`).
Seeding sorts out the destination; an existing catalog is not repaired.

## FIXED: emptying Default could not be saved, would have excluded most files, and left its versions forever (2026-10-19, 1.13.0)

Reported as "it's retaining versions of files I don't have in my tiers": large
VMware files kept one earlier version each (52 GB for one VM). That was the
set's Default tier set - "any age, keep 1" - which covers every file no other tier
set matches; 88 GB of history on one set, 29 GB on the other. Trying to empty
Default turned up three faults:

- **Save never enabled.** Tier edits (removing or adding a tier, changing its
  days or versions) live inside the tier sets, which the editor's dirty flag did
  not watch. The close prompt missed them too, so the edit was lost on closing.
- **The save would have stopped most files being backed up.** The exclusion
  filters treated every no-tier set as an exclusion, Default included, as soon as
  any set excluded by pattern - and the set's "None" set did. Everything outside
  Custom 1's text and code extensions would have been skipped by the next backup,
  and offered for deletion by Cleanup as excluded. A dead Save button was the
  only thing in the way.
- **The versions already kept would never have gone.** The retention pass and
  Cleanup both skipped files whose tier set has no tiers.

Fixed: tier edits enable Save; `VersionTierSet.ExcludesFromBackup` /
`KeepsNoHistory` are the one definition every check uses; Cleanup's Excess
Versions lists every earlier version of a file that falls to an empty Default
(automatic retention still leaves them, by choice); and Cleanup no longer deletes
an earlier copy that a surviving `.fileref` needs for its content, a hazard its
excess-version purge always had. The README also described "None" wrongly, as
"no version history; overwritten in place". Pinned by `tools\excess_versions_test`
and `tools\editor_save_test` §16.

The review (Opus) of that fix found four more, all fixed in the same release:
- **Overwriting in place left the old record live** (high). With no history, the
  new copy replaced the old at the same path, but the old record stayed active,
  claiming the old content: a `.fileref` to it restored the new bytes, and a later
  file with that content became a reference to nothing. It used to need an empty
  Default AND no exclusion set, so it never came up; the exclusion fix made it the
  normal path. The old record is now retired, and a reference that needs the old
  bytes is given them first.
- **Cleanup's `.fileref` guard ran only at scan time, only on its own list.** The
  purge now re-checks inside its transaction against every ticked category.
- **Directory pruning ignored first-match order** (old): an excluding set's
  subtree was skipped even when an earlier set that keeps history matched files in
  it, which were then never backed up.
- **An empty Default was assumed when a set's tier list had no Default at all**
  (old or hand-edited data): Cleanup now lists versions as excess only for a
  Default that is really there and empty.

Also found while testing, older: Cleanup's later phases skipped every file in the
folder of a "deleted from disk" item, so a folder with one deleted file showed no
excess versions, catalog duplicates or manual-exclusion matches for the rest.

**Open:**
- Automatic retention still leaves the earlier versions of an emptied Default's
  files; they are removed only after review. By choice. Since 1.18.0 the editor
  offers that review itself, straight after the retention change is saved;
  Cleanup's Excess Versions remains the way to remove them later.
- Cleanup can hold back only excess versions. If the last plain copies of content
  a `.fileref` needs are all in other ticked categories (deleted from disk,
  removed from sources, excluded), the purge deletes them and that reference
  becomes unrestorable - as it always could.
- A tier list with no Default still makes the engine keep no history for
  unmatched files, while the editor shows such a set with the stock tiers.

## FIXED: the Worker never saw the settings the app saves (2026-10-18, 1.12.0)

Found while fixing the entry below. `UserSettings` lived in
`%LOCALAPPDATA%\LithicBackup\settings.json`, which is per user. The Worker runs as
LocalSystem, so it read the system profile's file
(`C:\Windows\System32\config\systemprofile\AppData\Local\LithicBackup`), which
nothing writes. Everything the Worker took from settings was therefore the
default, whatever the user chose in the app: the continuous timing rules (settle
times, maximum waits), the memory budget, and the disc staging mode. design.md,
the README and the code's own comments all said the settings were shared. The
catalog had had the same split and had moved to `CommonApplicationData`.

**Fix.** The settings that govern backups are `MachineSettings`, in
`C:\ProgramData\LithicBackup\settings.json`: written by the app, read by the GUI's
backups and the Worker. `UserSettings` keeps one user's app preferences. On its
first start without the machine file, the app carries the three settings over from
its per-user file, where they were kept under the same names; the Worker never
seeds the file.

**Saving had to be atomic, and that took more than a temp file and a move.** The
Worker can read the file while the app saves it. A replace by `File.Move` fails
while any handle has the file open, whatever that handle shares, and a virus
scanner opens every new file. Back-to-back saves under a reader failed 162 times
in 300 with ten 20 ms retries, still 20 with a second of retries, and 1 even when
the saves were 50 ms apart. A plain in-place write, the control, tore the reader's
view 6 to 265 times in 300. `AtomicFile.TryReplace` renames with POSIX semantics,
which replaces the name while handles that share delete access are open; the
readers share it and copy the bytes out before parsing (parsing from the open
stream held it for milliseconds and fell into step with the retries). With it, 0
saves in 300 failed in three runs, with 0 torn reads. If a save fails anyway, the
settings dialog says so and keeps the old values.

**From the code review (Opus, max), also fixed:**
- **Older than this change: a running backup never re-read its memory budget, and
  never gave freed memory back.** Both throttles in the backup engine started at
  `long.MinValue`, so `now - last` overflowed to a negative number and every
  re-read and every reclaim was throttled away, since 1.0.48. The empty-folder
  sweep's progress (`DestinationFilePurger`) never reported for the same reason.
  The live budget is now `LiveMemoryPolicy`, which also keeps the job's own budget
  until the settings file is written during the run; re-reading at every look
  would have replaced a job's explicit budget with the defaults.
- The GUI kept a copy of the machine settings from startup, so an older session's
  Save reverted settings another account had saved since; it now reads them when
  it needs them.
- One failed read made the Worker adopt the defaults until the next save; it now
  keeps what it last read and logs once. A byte-order mark no longer makes the
  file unreadable.
- A failed carry-over, followed by any save of the per-user file, would have lost
  the old values for good; `UserSettings` now keeps fields it does not know.
- Saves flush before the rename, use a temporary file of their own, run off the UI
  thread, and do not rewrite the folder's ACL when it is already widened.

**From the second review (Fable, xhigh), also fixed:**
- The live budget took the file's write time when the run started, not when the
  job read its budget, so a save made while the job was being planned was taken as
  seen. Jobs now carry that write time (`BackupJob.MemoryBudgetWrittenUtc`).
- The Worker read the settings once per pass, and a pass can run hours of
  backups; it now refreshes before each job, through a `MachineSettingsReader`,
  which the GUI's job building uses too, so the GUI no longer falls back to the
  defaults on an unreadable file either. Its three copies of the job builder are
  one.
- A failed shared save also dropped the per-user edits made in the same dialog;
  they are now saved first, and the message gives Windows' reason.
- The old backup fields stayed in the per-user file for good, to be carried over
  again if the machine file were ever deleted; the app drops them once it exists.
- Temporary files a crash left beside the machine file were never removed.

Not changed: an "access denied" from the rename is retried, not given up at once,
because a virus scanner causes it too (measured); the message now names it. The
carry-over still runs on the UI thread at startup: it can wait about a second, once,
on the first start, and moving it off would let a backup started in that second
use the defaults.

**Tested.** `tools\settings_split_test`: the carry-over, the machine file winning
once it exists, defaults with neither file, absent and unreadable files told
apart, a byte-order mark, saves under a reader (with a reader in the middle of an
in-place write as a control), two saves at once, `AtomicFile` replacing a file a
reader holds, which `File.Move` cannot (also shown), `UserSettings` keeping
unknown fields and dropping them, `LiveMemoryPolicy` (including a save made while a job was planned), `MachineSettingsReader`, the sweep of abandoned temporary files, `TrySave`'s reason, and the write time moving. The Worker reading
the machine file is not tested end to end: that needs the service account.

## FIXED: with no backup drive connected, the Worker read and wrote gigabytes, and auto-include had filled the selections with build folders (2026-10-18, 1.12.0)

Seen in use on logoplex3, running 1.8.0. Neither backup drive was connected, yet
from 01:19 to 03:09 the Worker read and wrote about 7 GB before it was stopped.
After the PC restarted, one run read 51 GB and wrote 26 GB in 13 minutes. Every
byte went to the Worker's own catalog and a SQLite temp file; nothing touched the
sources or a destination. Five faults lined up:

- **A run that could not start was retried at every pass.** Both sets wanted a
  reconciling full backup from the moment the service started (next point), and by
  morning their daily safety-net scans were due as well. With the destination
  missing, the run returned "did not run", the reconcile flag and the overdue
  schedule both stayed, and the next pass tried again, at least every 5 s
  (`MinPollInterval`), logging "Skipping backup … destination drive not connected"
  each time: 46,000 lines that morning.
- **A missing source drive was taken for one without a change journal.** D: was no
  longer in that PC. The Worker cached "no usable journal" for D:, put D:'s roots on
  the FileSystemWatcher fallback, which silently skips folders that do not exist and
  so watched nothing, and flagged a reconcile at every start because the fallback had
  (re)started. Had D: come back, it would have stayed on that fallback, watched by
  nothing, until the service restarted.
- **Push wake-ups ran passes that could do nothing.** The USN waiters wake the loop
  on any change to C: or E:, up to four times a second each. From 09:04 on, 87–92%
  of the gaps between passes in the log were shorter than the loop's own 250 ms
  floor, so push wake-ups were driving the loop. At night the volumes were quiet,
  and it ran every 6.6 s instead.
- **Every pass re-read every set, through a temp file.** `ReloadBackupSetsAsync` ran
  `SELECT * FROM BackupSets ORDER BY Name` at each pass. With no index on `Name`,
  SQLite sorts the whole rows, which held 7.1 MB and 2.0 MB of selection JSON, so
  the sort spilled to a temp file. On a copy of the catalog, one read cost 18.4 MB
  read and 9.2 MB written, in 4 KB operations: the Worker's own 2:1 ratio and
  operation size. At about four passes a second, that is the 70 MB/s of reads and
  35 MB/s of writes measured on the live process.
- **Auto-include had pinned build output by the thousand.** `MaterializeDirectory`
  pins each new folder under an auto-include parent, and the folders it creates in
  between are partial nodes, each of which then pins every folder created under it
  later. Cargo creates fresh fingerprint, incremental and deps folders on every
  build. 26,732 of the J: set's 31,289 entries (85%) and 6,631 of the I: set's 9,369
  (71%) lay inside `debug` and `release` trees that the sets' own rules
  (`**/debug/**`, `**/release/**`) exclude, so they could never affect a backup. On
  2026-09-22 the J: set had held 4,148 entries in 672 KB (see the entry on saved
  choices for missing folders below).

Fixed:
- A run that cannot start (destination not connected, no source available, a
  destination holding a backup the set does not track) blocks the set's runs until
  the next poll, and a full backup that throws blocks the set's full backups (not
  its targeted runs) for 1, 2, 4 … minutes, up to an hour. A blocked set's only
  wake-up deadline is the end of its block, and
  while every continuous set is blocked the loop ignores push wake-ups. The missing
  destination, or source, is logged when it goes and when it comes back.
- An absent volume is not a fallback volume. No "no journal" answer is cached for
  it, no reconcile is flagged, and once it is plugged in its journal is read.
- `ICatalogRepository.GetBackupSetsChangeStampAsync` (this repository's own writes
  to the sets, plus `PRAGMA data_version`) tells a poller whether the sets may have
  changed, and the Worker reads them only then. The GUI's `DestinationSpaceMonitor`,
  which parsed every set every 30 s, reads only their options
  (`GetAllBackupSetOptionsAsync`); a stamp would not help it, since the Worker's
  journal-cursor commits move `data_version` at nearly every pass.
  `GetAllBackupSetsAsync` sorts in code.
- New folders inside a tree the set's rules exclude entirely are not pinned, and
  changed files the rules exclude, and moves with both ends in such trees, are not
  queued. After each reload the Worker removes, from continuous sets, the existing
  entries there that only say "included" under a parent that already includes them
  and are not left expanded in the editor
  (`SourceSelection.RemoveRedundantEntriesInExcludedFolders`): no path's inclusion
  changes, now or if the rule is deleted later. On a copy of the
  real catalog, J:'s selection JSON goes from 7.1 MB to 0.76 MB and I:'s from 2.0 MB
  to 0.46 MB. Design: "The Worker's loop must cost nothing while it cannot act" in
  design.md.

From the code review (Opus, max), also fixed:
- A partial folder that auto-includes new ones gave no watch root, so a set whose
  only entries on a drive were pins under one would have stopped reading that
  drive once the pins went. Such a folder is now a watch root.
- A safety-net or scheduled full scan left a pending reconcile in place, so a
  second whole-tree scan began the moment the first ended: what happens when a
  drive comes back after a day. A full scan that runs now settles it.
- My first version restarted every fallback watcher, and flagged a reconcile on
  every fallback set, whenever one root came or went. Watchers are now kept per
  root (`FileSystemMonitorImpl.Watch`), and only the sets whose root just started
  reconcile.
- The failure backoff now ends early when the set's options or selection are
  edited. Partly missing sources are logged when they change, not at each attempt.
  The Worker re-reads its settings only when the file has been written.
- Two `0x08` bytes in a `GlobMatcher` doc comment, older than this batch: `...\build`
  had become a backspace followed by `uild`.

From the second review (Fable, xhigh), also fixed:
- Settling a reconcile cleared every queued change, including those the drain
  queued during the scan and left to it; now only what was queued before the scan
  began is cleared. (The reconcile step had the same loss; before the batch a
  second scan often hid it.)
- Making a partial auto-include folder a watch root also widened the
  untracked-destination probe, which used the watch roots, so a set sharing a
  destination could have been refused forever. The probe now uses what the
  selection covers (`CollectCoveredEntries`), in the Worker and in the GUI.
- Removing redundant entries no longer changes the Worker's copy of the set before
  the save succeeds, which could have looked like a user edit and ended a failure
  backoff.
- `FileSystemMonitorImpl.Watch` looks at a watched root on disk only after its
  watcher reports an error; the fallback's walk of a new folder skips wholly
  excluded subtrees and unreadable folders; the settings file's time is read
  without being able to stop the pass.

**Tested.** `tools\worker_idle_test` runs the real Worker on a temp catalog with a
destination it can switch off, the real catalog code, and the selection pruning on
4,000 random trees (and, with `--catalog`, on a copy of a real catalog). With the
destination off and a file changing every 100 ms for 18 s, the new code logged the
missing destination once, looked for it 4 times, read the sets twice and ran 4
passes. Built against the old code (`-p:OldCode=true`), the same run logged it 492
times, read the sets 246 times and pinned 32 folders inside the excluded `debug`
tree; reading the sets wrote 10.2 MB; the unplugged source drive was put on the
fallback and its absence was logged 6 times in 14 s. Of the old code's checks, A2,
C1, C2, C4 and C5 fail, and C3's "logged once" fails because it logged nothing.

**Open:**
- A journal wrap that the first drain of a safety-net scan discovers still flags
  a reconcile once that scan ends, so a set whose journal wrapped during a long
  outage can get a second full scan. The gap predates the first scan, so the
  second is redundant, but a wrap found later in the scan may not be, and the
  drain cannot tell them apart.
- When volumes are busy and some set can run, each pass still commits the USN
  cursor of every watched volume that had records: up to two SQLite commits per pass.
  The passes are cheap now, and only happen while a backup could follow.
- Saved entries for folders that no longer exist, outside excluded trees, still
  accumulate from the Worker's pins (57 and 55 of them on 2026-09-22). That is by
  design ("A saved choice for something that isn't on disk is kept" in design.md);
  the editor's "Forget them" removes them.
- A targeted continuous run that throws drops the files it was given, as before;
  the daily safety-net scan picks them up.

## FIXED: an imported set said "Never backed up" and began re-copying its whole backup (2026-10-18, 1.11.0)

Seen in use, on the first move of two sets to a new computer: both exported "with
all options", imported with their backup drives attached, and showed "Never backed
up". About a minute after the import the Worker started a full backup of one,
planned as 1,223,361 files / 1.64 TB, **all new**, writing to the drive that
already held them; the other set's continuous backup wrote over its destination
too. Four faults lined up:

- **Export carried settings only.** No catalog, no `LastBackupUtc`. The imported
  set's catalog was empty, so it had backed up nothing as far as it knew.
- **An imported set ran at once.** The Worker's clocks for a set with no
  `LastBackupUtc` start at `MinValue`, so the continuous safety-net scan (or an
  interval schedule) was overdue the moment the set appeared.
- **Nothing noticed the destination already held a backup.** Every file was
  "new", so it was copied again over its existing copy, and a file changed since
  the old computer's last backup lost its previous version (overwritten in place:
  with no record, there was nothing to move into `_prev`).
- **Version numbers restarted at 1 over existing history, and the `_prev` move
  overwrote.** Once a file changed again, its copy went to `name.v1` on top of the
  old computer's version 1, then `.v2`, and so on. **Seeding had the same flaw**:
  it skipped `{drive}_prev` and recorded every current copy as version 1. (Seeding
  an existing set also ticked whole top-level folders in its selection.)

Fixed: export includes the history (and import restores it, remapping disc ids);
imported, cleared and seeded sets hold automated backups until a backup is run in
the app; the GUI asks and the Worker refuses when a history-less set's destination
already holds its files; the engine never overwrites a `_prev` file it does not
own, and checks which file holds a record's content before renumbering (so a
history exported before the old computer's last backups is not mislabelled); the
seed imports `_prev` with its numbers and takes source paths from where files sit.
Design: "An empty catalog is not an empty destination" in design.md. Pinned by
`tools\history_transfer_test`.

Found on the way, older than all of this: **restore of a directory set failed for
every version backed up before a drive-letter change** ("Backup folder not
found"), because it located files only through each disc record's label, the
destination path at the time - and the drive-letter following never updated those.
That is the situation of every set moved to a computer where its drive has
another letter. Restore now falls back to the set's current destination.

**Fixed since (2026-10-25):**
- An imported set kept the old computer's destination volume identity. It resolved
  on the computer above (the log shows `i:` followed to `F:`), but where Windows
  gives the drive a different volume GUID, the destination read "not connected"
  until **Change Destination** re-captured it. Import now keeps an identity only if
  it resolves here, and otherwise drops it, to be captured from the path at the
  set's next save or backup (`BackupSetTransfer.LocalizeDestination`). Source
  identities are left as they were: one that does not resolve is skipped, and the
  paths are used.
- **Duplicate** with "Backup history" did not copy `DeduplicationBlocks`. The
  option is gone (two sets may not share a folder), and with it the copier.

## FIXED: a paused backup held the set's write lock, stalling the Worker; other run-boundary hazards (2026-10-11)

Found by the second code review (Opus, max) of the progress work. None was seen in
use; each is now pinned by `tools\targeted_progress_test` §15-16 and fails there
with the old code.

- **Pause held the write lock.** The copy loop waited on Pause inside its batch
  transaction, between files and mid-file in the copy helpers. A GUI backup left
  paused kept the set's cross-process write lock. The Worker's next write to that
  set then waited inside its global backup lock, which stopped its whole poll
  loop: no journal was read on any volume, and a busy journal could wrap. A pause
  now commits what is written, lets the lock go, waits, and takes the lock back
  (`WaitOutPauseAsync`; the copy helpers call it between chunks).
- **The content-hash memo outlived the lock.** File-level dedup memoised "hash ->
  a plain copy holding it" for the whole run. Between two of the run's commits
  another writer could prune that copy, and a later duplicate would become a
  `.fileref` that resolves to nothing. The memo is now emptied whenever the run
  takes the lock back.
- **Verification failed copies another writer had superseded.** Verify runs after
  the lock is released. If the Worker wrote a newer version meanwhile, the current
  path held that version's bytes, and the run reported "hash mismatch". A file
  whose last version is no longer the one this run wrote is now skipped.
- **A cancel lost the list of failed files**, mid-copy or after.
  `ExecuteAsync` now throws `BackupCanceledException` carrying the failed files,
  and whether the copy itself had finished. The GUI lists them as after any run.
  The Worker counts a full scan stopped during verification or retention as done,
  instead of repeating hours of scanning after a restart.

## FIXED: a version number could be given twice: after a mid-file pause, and after a tombstoned record (2026-10-11)

Found by the Fable review of the work above:
- **A pause mid-file let the lock go after the file's number was read.**
  Another writer could record that number meanwhile. In practice it could not
  *write* the file, since the paused copy holds `<file>.lbtmp` exclusively and
  the Worker's attempt fails with a sharing violation and is retried later. But
  any version committed in the gap would be duplicated. On resuming, the number
  is now checked again, and if it was taken the file starts over with a fresh one.
- **Numbers followed the newest live record**, so a path whose newest record had
  been tombstoned (its copy found missing by the reconcile) reused that record's
  number. They now follow the highest number any record of the path has.

Also from that review:
- Verification checks for superseded copies in batches, not one seek per file.
- The Worker's copy helpers are back on the plain `CopyToAsync` path when there
  is no Pause to honour.
- `BackupCanceledException` keeps the original cancellation as its inner exception.
- The GUI's message for a cancel after the copy names what was actually cut short.

**Open, by choice:** a Worker full scan stopped during whole-set retention is
still counted as done, so it is not repeated; the next full scan does the
retention. Repeating hours of scanning to finish a prune is worse. If every full
scan were stopped there, versions of untouched files would never age out. The
Worker logs "retention did not complete" when it happens.

## Tech debt: the duplicate scan's hashing loop exists twice

`MainViewModel` (the set's duplicate scan) and `SourceSelectionViewModel` (the
editor's dedup analysis) carry near-identical candidate-hashing loops. Every change
to one, cadence included, has to be made to both. A shared helper taking a status
callback would hold it once.

## FIXED: a version the Worker committed during a run could be numbered twice, losing the older one's `_prev` copy (2026-10-10)

**Found by** the code review of the progress work below; no incident was seen.

**Cause.** A directory backup numbered each new version from catalog lookups made
before its copy loop. A long run commits every 50 files or 30 s, and the Worker's
continuous backup of the same set can take the write lock between two of those
commits. Suppose it backs up a file the run has not reached yet, as version N+1.
When the run reaches the file it still has version N in hand, so:
- it writes another version N+1;
- moving the current copy, now the Worker's N+1, into `_prev` as `.vN` overwrites
  the real version N's copy there (`File.Move(..., overwrite: true)`). Version N's
  record then names bytes that are not version N.

The window was the whole copy loop, hours on a large run. The progress work
widened it a little further: it had the copy reuse the check's lookups instead of
re-reading them just before the loop.

The same snapshot could also disagree with the diff in a way that lost data. A
file classified as new whose first version another writer had committed in the
meantime got a version number but no `_prev` move, because the move ran only for
files the diff called changed. Its new copy then overwrote the one the earlier
record pointed at.

**Fix.** The copy loop reads each file's last version
(`ICatalogRepository.GetLastVersionAsync`: the newest live record, or the newest
deleted one when it has none) inside the transaction it writes in. That
transaction holds the set's cross-process write lock, so nothing can add a version
between the read and the write. Any earlier version makes the write a change,
whatever the diff said. The pre-loop lookups are gone, and with them
`GetOrphanedVersionInfoAsync` / `GetOrphanedVersionInfoForPathsAsync`, which
nothing else used.

**Tested.** `tools\targeted_progress_test` §14 has another writer add a version of
a file twice: between the run's check and its copy, through a proxy catalog, and
at a commit boundary, through `onCommitBoundary`. Each time the file must end with
versions 1-3, each once, every copy holding the content its record names.

## FIXED: backing up 2,671,103 added files sat on "Checking 2,671,103 file(s) against the catalog..." at 0.0% for 16 minutes (2026-10-10)

**Symptom.** The user added a folder whose subfolder holds millions of files and
said yes to backing up the additions. The row said "Checking 2,671,103 file(s)
against the catalog..." with the bar at 0.0%, and nothing on it moved. Every other
long step in the app shows its progress, at the app's update rate; this one showed
none.

**What it was doing.** Measured on the live run: the GUI logged the targeted
backup at 22:12:59, and the run's disc record, created just before the first file
is copied, is stamped 22:28:54. So **15 min 55 s** passed behind that one line.
In that time:
- `ExecuteTargetedAsync` stat'ed each of the 2,671,103 candidates and looked each
  one up in the catalog.
- `ExecuteAsync` reported nothing new before its copy loop, so the same line stayed
  up while it looked every new or changed path up **again** for its newest
  version, once more for orphaned history, and probed every distinct size (the set
  has whole-file dedup on).
- Pause did nothing until the copy started.

Timed read-only against set-11's live 5.7M-row database, 3,000 lookups at a time,
a lookup costs 15-60 µs when its part of the index is cached and 1.5-3.6 ms when
it is not. A run's candidates sit side by side in the index, so after the first
few they find their pages cached. Had they not, three passes would have taken
hours, not sixteen minutes. So the lookups were probably 2-8 minutes, and the
stats most of the rest. That split is inferred, not measured; the phases now
show it.

**Fix.**
- Each of those steps is now a phase that counts files
  (`BackupProgress.PhaseFilesDone`/`PhaseFilesTotal`, reported by `PhaseProgress`
  at the `ProgressCadence`, two updates a second). The panel shows
  "Checking files against the catalog (1,234,567 of 2,671,103)...", the phase's
  own bar, the file it has reached, files per second, time elapsed and time left.
- The check stats candidates and looks them up in batches sized to take about
  100 ms per catalog call. Pause is checked before every candidate and every batch.
- `ExecuteAsync` no longer looks every path up again before copying. It reads
  each file's last version as it writes the file, under the write lock: one
  indexed seek, and the fix for a race (next entry).
- A report that arrives after Pause no longer replaces "Paused" on the panel.
- The size probe no longer swallows a cancellation.

**The same run would have gone quiet again after the copy.** Two more problems,
fixed in the follow-up commit:
- Verification sent one unthrottled status report per file, which over millions
  of files means millions of posts to the UI thread. It is now a phase,
  "Verifying backup (X of N)...".
- A targeted run's retention read the catalog records of every file it wrote, a
  path at a time, under a static "Applying retention rules...". For 2.67M new
  files that is 2.67M queries and as many `FileRecord` objects, and none of them
  could have anything to prune: a first version leaves no previous one. It now
  reads only the files the run gave a second or later version, and both it and
  the deletions report as phases.

**Tested.** `tools\targeted_progress_test` §9-11:
- 400,005 candidates check in about 11 s, reporting 0, 5,745, 26,995, … every
  472-501 ms, each report naming the candidate reached.
- A pause part-way stops the count, and resuming finishes the run.
- A proxy catalog counts 5 live lookups for 5 files, where the old code made 10.
- Every other pre-copy phase reports.
- The panel shows a phase's count, bar, file, rate and time left, and keeps
  "Paused".

Each fix was put back to the old behaviour in a scratch tree, and the matching
checks failed.

**Not done.**
- **The check still stats every candidate, one at a time.** The GUI's walk of the
  added folders already had each file's size, and could have had its time too.
  Passing those on would skip 2.67M stats, which by the arithmetic above were
  probably half or more of the sixteen minutes. The price: a file deleted between the walk and the
  backup would surface as a failed copy instead of being skipped quietly. Measure
  the stats before deciding. Parallel stats are the other option.
- Block dedup's pre-pass reads each file whole, and its count moves per file. One
  huge file shows no movement inside it, though the panel names the file.
- Two steps of a **full** backup still show one static line over a whole-set
  query, with no count. The diff after the scan (`FileScanner.ComputeDiffAsync` ->
  `GetLatestVersionInfoAsync`, ~12.5 s on a 2.2M-row set) leaves the scan's last
  "N files scanned" on the row. Retention's whole-set read sits under
  "Applying retention rules...". Counting either needs the read itself to report
  rows against a known total.
- Observed on the same run, not investigated: the copy itself ran at about 25
  files/s (12,370 files, 730 MB in 8 min 16 s, mostly small files to a USB hard
  disk). At that rate this run needs about 30 hours.

## FIXED: a backup started in the app waited for the Worker's whole continuous run — "Checking 23,780 file(s) against the catalog..." for hours (2026-09-23)

**Symptom.** The user changed both sets' sources and said yes to backing up the
additions for each. J:'s ran at once. I:'s sat on "Checking 23,780 file(s) against
the catalog..." with no disk reads and no progress.

**Cause.** The catalog check had finished. The backup was waiting for I:'s
cross-process write lock (`set-11.db.writelock`), and it had no way to say so. The
Worker held that lock: at 02:34 it had started a continuous backup of I: with
90,415 changed files, moving about 40 files and 1.2 GB a minute, mostly large
files. It commits every 50 files, after a large file, or every 30 s. Each time it
releases the lock and takes it back within microseconds, while a waiter polls
every 25 ms, so the GUI essentially never got in before the Worker's run ended.
Restart Manager showed the Worker holding the lock file. The GUI showed 0 MB/s of
reads. The lookup the status refers to times at about 9 ms per path on I:'s
3.3M-row catalog, a few minutes at most.

**Fix.**
- A waiter leaves a marker, `set-<id>.db.writelock.wait-<pid>`, refreshed each
  second.
- The Worker (`YieldWritesToWaitingProcesses`) steps aside at its next
  acquisition while a fresh marker from another process is there. Markers older
  than 5 s are ignored, and it gives way for at most 2 minutes at a time.
- The GUI never gives way, so the backup the user is watching goes first and the
  Worker carries on after it.
- While waiting, the backup now says "Waiting for the background backup of this
  set to pause..." (`BeginTransactionAsync(..., onWaitingForOtherProcess)`).

**Found on the way: opening a set could wait on the Worker too.** `SetSchema.sql`
runs every time a process opens a set. It contained `INSERT INTO SchemaVersion ...
WHERE NOT EXISTS`, which takes SQLite's write lock even when it inserts nothing. A
probe holding a write transaction confirmed it was the only statement in the script
that needed the lock. So the first open of a set during a Worker run waited for the
run to end, or failed with "database is locked" after the 30 s busy timeout. The
row is now inserted by the constructor only when missing.

**Tested.** `tools\write_lock_fairness_test` runs a second copy of itself as the
"Worker", holding the set's lock in 150 ms batches and re-taking it at once:
- With the fix, the waiter gets in within about one batch (174–215 ms of a 12 s
  run). It is told once that it is waiting, its marker comes and goes, and the
  Worker carries on afterwards.
- A set opens mid-run in about 13 ms.
- Stale, orphaned and own-process markers are handled.
- The control, without stepping aside, is shut out for most of the run (median
  3.3–5.1 s of 5 s).

Each piece was reverted in turn and caught: without the step-aside the waiter
waited 12,076 ms; with the old schema script the open waited 8,020 ms.

The first control used `Task.Delay` batches and passed only intermittently. Both
processes' timers fire on the same Windows tick, which lined the waiter's polls up
with the releases. The stand-in's batches are now spun, ending off-tick as the real
Worker's I/O-bound batches do.

## FIXED: ticking a folder could leave parts of it out of the backup (2026-09-23)

**Symptom.** A folder ticked in the editor showed ticked but did not back up all of
itself. This is the opposite of a widening: whatever the folder had excluded before
the tick could stay excluded, silently. It was found while investigating the J:
widening, not reported.

**Cause.** A tick reached only part of the folder, three ways:

1. **Opened sub-folders.** `PropagateSelection` pushed the tick to the **direct**
   children only. Each child was set with propagation suppressed, so the push
   stopped there. For `drive` (partial) > `a` (partial, opened) > `y` unticked,
   ticking `drive` showed `a` ticked while `a\y` stayed unticked. `ToModel` then
   wrote `y` as an explicit exclusion under a ticked parent. Unticking already
   recursed (`ExcludeSubtree`).
2. **Collapsed sub-folders.** A collapsed folder restored with a saved partial
   choice is written back by `ToModel` from `_restoredModel` **verbatim**. That
   includes its saved tick state, not the one on screen. Ticking its parent changed
   the checkbox and nothing else. Expanding it afterwards re-applied any exclusions
   it had saved, turning it partial again. This is the common case, because the
   editor opens with most folders collapsed.
3. **The clicked folder itself, if collapsed.** Ticking a collapsed, partly ticked
   folder was lost the same way on save. In the real editor the push-down runs in a
   deferred settle pass. So expanding the folder before that pass re-applied its
   saved exclusions, turned it partial, and the pass then had nothing to push.

**Fix.** A tick now means the whole folder, as an untick always did:
- `PropagateSelection` calls `IncludeSubtree`, the mirror of `ExcludeSubtree`. It
  ticks every loaded descendant, "not found" rows included, however deep.
- Each of those, and the clicked folder, releases its narrower saved state
  (`ReleaseSavedSubtreeForInclusion`):
  - the deferred restore and `_restoredModel`, so a collapsed folder saves as
    ticked with nothing listed, which is all of it, and loads its children ticked
  - "only these children" (`_unlistedChildrenExcluded`)
- Orphan entries become whole-folder ticks rather than being dropped. These are
  entries on disk that the tree could not list. They must stay listed, because
  under a folder with auto-include off an unlisted entry is not covered.
- The click releases the folder's own saved state synchronously in the setter,
  before the settle pass, as an untick already did.

A derived child, one drawn ticked by auto-include, keeps its flag. The now-ticked
folder covers it through the same auto-include.

**Tested.** `tools\selection_widening_test` §E (17 checks) runs against a real
tree and the node view-model:
- an opened sub-folder two levels down
- collapsed sub-folders holding a partial choice and an exclusion under
  auto-include
- a collapsed folder ticked directly
- the same with a queued settle pass and an expand before it runs
- a "not found" row two levels down
- an orphan entry
- controls for unticking and for ticking one sibling

Each piece of the fix was reverted in turn and every revert was caught. Putting
the original one-level push back fails 11 checks, each naming what it would have
left out, e.g. `left out: a\y\2.txt, c\q\5.txt`.

## FIXED: a ticked folder with auto-include off came back with every child ticked — J:'s D:\ and E:\ widened to the whole drive (2026-09-23)

**Symptom.** "All my folders under D: and E: are ticked. I didn't have it that
way." In J:'s saved selection, D:\ had gone from 95 listed folders (catalog
snapshot of 20:38 on 09-22) to **all 309 top-level items**. The new ones included
`$RECYCLE.BIN`, `Config.Msi` and 193 folders J: had never backed up. The 00:20 J:
backup then planned **836,487 files, 836,146 of them new** (cancelled at 01:13).
E:\ had gone the same way a day earlier: from 4 entries to all 57. The 09-22 13:20
backup swept through them alphabetically. J:'s first-ever copies of
`E:\$RECYCLE.BIN` (14:53), `E:\System Volume Information` (21:17) and
`E:\pagefile.sys` / `swapfile.sys` (22:18) are all from that day.

**Cause.** Both drives were stored **ticked, with auto-include off and children
listed**. For a folder that lists children, the scanner looks only at the
auto-include flag (`IncludesUnlistedDescendants`) and treats ticked exactly like
partial. So that shape backs up the listed children and nothing else. The editor
disagreed. `CreateChildNode` gave every unlisted child of a ticked folder the tick,
without the `_isAutoIncludeDerived` flag that would have kept it out of the save,
so `ToModel` wrote each one out as a real selection. 1.6.0 still saved on every
close, so opening the editor with the folder expanded was enough.

How the shape got there: 1.3.1's tristate "repair" (09-18..09-20, see the I: entry
below) promoted both from *partial* to *ticked*, because every child they listed
was ticked. 352ba73 withdrew the code, but saved sets kept the promotion, and only
I:'s C:\ was repaired. The same shape is also what turning auto-include off on a
ticked folder deliberately produces, so it is not only a leftover.

E:\ was saved expanded, so its children loaded on every open and the first close
after the promotion widened it. That was on 09-22 before 13:20; the backup history
has no trace of the new items before then. D:\ was saved collapsed, and a collapsed
folder is written back from its saved entry verbatim. So D:\ survived until it was
expanded in the editor, in the 1.6.0 session that started at 22:37. Its saved
entry flipped to expanded in the same change.

The coverage functions shared the mistake. `CollectCoveredEntries` and
`CollectSelectedRoots` treated any ticked folder as its whole subtree. So the
widened D:\ entries looked "already covered", and no "back up what you added"
prompt warned of them. The Worker also watched all of D:.

**Fix.**
- A folder restored in that shape (`CoversListedChildrenOnly`) is flagged
  `_unlistedChildrenExcluded`. `CreateChildNode` creates its unlisted children
  unticked.
- Its children are read at open even when it is collapsed. Its checkbox is shown
  only after being recomputed from them: *partial* if anything unlisted is on disk,
  *ticked* if not, with no flip when expanded.
- A folder created while the editor is open comes up unticked too, as auto-include
  is off.
- Ticking or unticking the folder, or an ancestor whose push reaches it, is a
  whole-folder choice and clears the flag.
- `Collect*` descends into that shape the way it does a partial folder.

**Data repair (set 4, J:).** The catalog was backed up first to
`catalog_backup_20260923_014303_pre-J-selection-revert.db`, and the new selection
was written compare-and-swap against the text it was built from.
- D:\ has the 95 entries from the 20:38 snapshot.
- E:\ has the four entries J: had backed up before 09-22: `new_save`, `AI`,
  `warez` (both gone from disk, kept as the user's choices) and
  `visual studio projects`, with its sub-entries including the Worker's three
  `os-lane` pins.
- Both are stored **partial**. That is identical coverage, and the 1.6.0 editor
  draws partial correctly, so it cannot widen them again before 1.7.0 is installed.
- 1.6.0 already re-reads a set before editing or backing it up, so no restart was
  needed.
- `E:\new_save` is the one uncertain entry. J: backed it up in May and June, but
  it wasn't in the 07-12 selection. It is 8 files and was kept.
- The dropped E:\ items were all first backed up on 09-22 or never. The ones never
  backed up are empty or unreadable.
- Copies already on J: from the widened folders stay there. The next full scan
  marks them deleted, which is non-destructive; only Cleanup removes them.

**Tested.** `tools\selection_widening_test` §D runs against a real directory tree
through the node view-model:
- the incident, restored collapsed
- restored inside a collapsed parent
- every entry listed
- a folder created after opening
- the user's click
- two controls
- the coverage diff and the Worker's watch list

Every piece of the fix was reverted in turn and the suite re-run. Reverting the
inheritance reproduces the incident exactly: `save 1 writes only what it had:
FULL, 5 listed [keep, other1, other2, other3, loose.txt]`.

## FIXED: the recycle bin was backed up whenever a whole drive was selected (2026-09-23)

**Symptom.** A J: backup showed it was copying a `.py` file from `D:\$Recycle.Bin`.
The run itself was 836,487 files, 370 GB. Nearly all of that was the widening in
the entry above: J:'s D:\ had just been saved with every top-level item ticked.
`D:\$Recycle.Bin` alone held 216,208 files (21 GB) in 76 deleted folders, and
every one of them was in the plan. Only 3 of the 76 showed in the Recycle Bin
window, because the rest had lost their `$I` index files. They were invisible to
the user, but on disk and enumerable.

**Cause.** J:'s D:\ had been widened to every top-level item (see above), and
nothing marked the recycle bin as not-user-data. A drive selected in full, on
purpose, would have had the same problem. The same had already happened elsewhere:
J: held 1,028 files from `E:\$Recycle.Bin` (the earlier E:\ widening), and I:
14,756 from `C:\$Recycle.Bin` (copied during the runaway whole-of-C: run).

**Fix.** `VolumeMetadataPaths`, which already kept NTFS's `$Extend\$Deleted`
(files mid-deletion) out of every backup, now also lists Windows' own per-volume
items: `$Recycle.Bin`, `System Volume Information`, `pagefile.sys`, `hiberfil.sys`,
`swapfile.sys`. They are hard-excluded by `BuildExclusionFilter`, never walked by
a scan (`BuildDirectoryPruneFilter`), and no longer shown in the editor's tree.
Only the first component after a volume root matches, so `D:\projects\$Recycle.Bin`
or `D:\pagefile.sys.bak` is still backed up. Saved selections can name some of
these items. J: listed `D:\$RECYCLE.BIN` and `E:\hiberfil.sys` as ticked; the
widening put both there, and its repair removed them. I: has them unticked on E:.
Such entries are left as they were, invisibly. They
never become "not found" rows, never count on the missing-folders bar, and Forget
never touches them. The skip list wins either way.

**What is already backed up** stays until Cleanup, like everything else: its
excluded-files category now lists those copies and can release them.

**Tested.** `tools\targeted_progress_test` §5: seven system paths excluded (UNC
included), six look-alikes still backed up, and scan pruning. Against the old code
the eight exclusion checks fail and the six look-alikes pass.

## FIXED: the progress panel could sit on a file it had finished with, for minutes (2026-09-23)

**Symptom.** The same run kept showing the `.py` file "for a while" — longer than
any `.py` file could take.

**Cause, two parts.**
1. The panel shows at most one progress report per half second and **dropped** the
   rest. The dropped report could be the one naming the next file. A big file
   starting within half a second of a small one left the small file's name up.
2. Nothing corrected it for a long time. Both sets use whole-file duplicate
   detection, so a file whose size matches stored content is read and hashed in
   full before anything is copied. That read reported nothing. Here that meant
   nearly every file moved from E: to D:, whose content J: already held.

**Fix.** The panel holds the newest report back instead of dropping it, and shows
it when the interval is up. A report still waiting when the run completes is
discarded, so it cannot overwrite the result. The engine reports the pre-copy read,
labelled with the new `BackupProgress.CurrentFileActivity` ("Checking for
duplicates"). The panel shows that label, with the file's own progress bar, in
place of "Copying files...".

**Tested.** `tools\targeted_progress_test` §6 (the read is reported, on the right
file, to its full size, then the copy reports as a copy) and §7 (a held-back file
name appears within the interval; the activity label; completion not overwritten).
Against the old code all four of those checks fail.

## FIXED: backing up the folders you just added showed no progress at all (2026-09-23)

**Symptom.** After an edit that added folders, answering Yes to "back up the added
files" showed "Backing up 71 added file(s)…" on the row and a small window saying
"Copying 71 file(s) to i:\lithicbackup…". Neither moved until the run finished: no
percentage, no current file, no time remaining.

**Cause.** The run goes through `DirectoryBackupService.ExecuteTargetedAsync`, which
called `ExecuteAsync(..., progress: null, ...)`. The `ProgressDialog` it ran in did
supply a reporter, but the lambda ignored it, and `ExecuteTargetedAsync` had no
parameter to take it anyway. `ExecuteAsync` itself reports every file.

**Fix.** `ExecuteTargetedAsync` takes an optional progress reporter and pause event
and passes both through; the continuous-backup Worker's call is unchanged. The GUI
now runs a targeted backup in the row's inline progress panel, the same one a normal
backup uses: percentage, bytes copied of total, elapsed and remaining time, the file
being copied with its own progress, Pause and Cancel, and the failed-files list at
the end. The small dialog is gone from this path.

**Tested.** `tools\targeted_progress_test` runs the real engine on a throwaway
catalog: every file named as it is copied, the byte total on every report, a
percentage that only rises and ends at 100, Pause holding the run with nothing
copied, Cancel ending it, and the Worker's reporter-less call still working (14
checks). Against the old code the test does not compile: there was no way to pass a
reporter at all.

## FIXED: saved choices for folders that no longer exist were invisible — and a source drive that wasn't plugged in was dropped from the set on save (2026-09-22)

**Behaviour, by design.** A selection is stored by path. When a selected folder
disappears, its entry stays: the scanner skips it silently, and if a folder is
created at that path again it is backed up again. The parent's auto-include-new
setting never comes into it, because that setting only governs folders that have
no entry of their own. This protects a folder that is only temporarily gone (renamed
and back, an app reinstalling itself) from silently dropping out of the backup, and
it stays.

**What was wrong with it.**

* **Invisible.** The editor kept such entries on purpose (`_orphanedChildModels`,
  and `_restoredModel` for collapsed folders) but gave them no row, so they could
  not be seen or unticked.
* **They pile up, mostly from the Worker.** Under a parent with auto-include-new
  on, the Worker pins every newly created folder as a permanent selection
  (`MaterializeDiscoveredDirectoriesAsync`), so build tools' throwaway folders are
  pinned the moment they appear and never leave. A pinned folder also stays selected
  after auto-include is turned off, so deleting and re-creating it brings it back:
  "auto-include is off, but this new folder was picked up". Measured on 2026-09-22:

  | Set | selection JSON | entries | selected paths not on disk |
  |---|---|---|---|
  | backup to j: | 672 KB | 4,148 | 57 — moved projects (`D:\visual studio projects\os`, `os-lane-*`), deleted folders, UE crash-report and git-ref folders |
  | backup to i: | 495 KB | 2,873 | 55 — incl. 29 rustc temp folders under `E:\slateos-build\…\deps` |

* **Bug: a missing SOURCE was dropped.** A drive that wasn't plugged in, or a
  custom-path source that was absent, when the editor opened got no node at all
  (`ApplySelectionsAsync` skipped a top-level entry whose path did not exist), and
  `GetSelections` had nothing to write it back from, so the next save removed the
  whole source from the set. Up to 1.5.x merely opening and closing the editor
  did it, since every close saved.
* **Bug: a ticked folder deleted while the editor was open was dropped.**
  Re-expanding its parent re-reads the folder (`ReconcileChildrenAsync`), which
  removed rows no longer on disk, and with them the selection, on the next save.
* **Bug: a folder whose only ticked child had gone was unticked.** The invisible
  child was not among the folder's rows, so the tristate recompute saw only unticked
  children, made the folder unticked, and `ToModel` then dropped it and the hidden
  child together.

### Fix

* **"Not found" rows.** A saved entry whose path is gone becomes a real row
  (`SourceSelectionNodeViewModel.CreateMissingNode`), dimmed and italic, labelled
  "(not found)" (or "(not connected)" for a drive or share), with a tooltip saying
  what it means. The label is a separate `Run`, per design.md. The row holds the
  saved entry exactly (saving writes it back unchanged), never reads the disk, shows
  no size, and its saved sub-entries sit beneath it, all missing too. Exclusions
  are kept the same way. Before, a missing exclusion was dropped on save, which
  could let a re-created folder back in under an auto-include parent.
* **Its own state is never re-derived** (`UpdateFromChildren`,
  `RecomputeLoadedTristate`). Its children are only its saved exceptions, not
  everything that was in it: "all of it except tmp" has one child, tmp, unticked,
  and re-deriving would turn it into "none of it". It still counts towards its
  parent's state, which is what fixes the third bug above.
* **Unticking one** works like any row: under a parent that doesn't auto-include it
  leaves the selection, under one that does it becomes an exclusion. Edits to
  missing rows are counted apart from `ChangedSelectionPaths`
  (`MissingFolderEditCount`, which the editor's unsaved-changes check includes), so
  the post-save reconcile is never pointed at them. The reconcile offers to purge
  the backed-up copies of anything dropped from the selection, and for a folder
  that no longer exists those can be the only copies.
* **"Forget them"**: a bar above the tree says how many entries in the selection no
  longer exist (`MissingFolderCount`, recounted in the background from what would be
  saved: each gone subtree once, only inside connected sources). The button removes
  them all: the visible rows and the entries inside collapsed folders that were never
  expanded (`ForgetMissingAsync`, `PruneMissing`). Every path is re-checked first, so
  a folder that has come back is kept. Sources that aren't connected, and everything
  under them, are left alone: an unplugged drive has not lost anything.
* **Missing sources are kept** as top-level "(not connected)" / "(not found)" rows
  with their saved choices. Existence is checked off the UI thread, because an
  offline share can take seconds to answer.
* **Re-expanding a folder** keeps a row that vanished if it carried a saved or
  user-made choice (turning it into a "not found" row), and lets a row go if it only
  inherited its state. A "not found" folder that has come back becomes a live row
  again, with its saved choice.

### Tested — and against the old code

`tools\missing_source_test` drives the real scanner and the editor's real selection
tree on temp folders: 35 checks, covering the round trip, the rows and labels,
unticking, Forget (including a collapsed folder, and a folder that comes back
mid-session), a folder deleted while the editor is open, and an unplugged drive and
an absent custom source. Built against the pre-change view models
(`-p:OldCode=true`), the 11 checks that compile there fail 6: the round trip, the
unplugged drive dropped, the absent source dropped, the invisible missing folder, the
folder recomputed to unticked, and the folder deleted while open dropped.
`tools\editor_save_test` (86 checks) adds an unplugged drive and a deleted folder to
its set and confirms both survive the editor's Save. It also checks that Forget is
an unsaved change like any other: Cancel asks and discards it, and Save writes it
once.

### The test harness itself had a side effect

`editor_save_test` constructs the real `App` for its resources. WPF's `Application`
constructor queues `OnStartup` for the first dispatcher pump whether or not `Run()`
is called, and this `OnStartup` starts the whole application. So the earlier runs
each started a second full Lithic Backup inside the test: the single-instance lock,
the real catalog (opened; startup only reads), a main window, a tray icon,
background monitors, an update check. It only came to light when the real app was
already open: the test's copy then woke that window, bringing it to the front, and
shut the test down. `App.SkipStartupForTests` now makes `OnStartup` return at once;
the harness sets it before constructing `App`, stands in its own invisible main
window, and fails if the app shuts down mid-run.

Those runs also logged through the app's own `CrashLogger` into the user's
`C:\ProgramData\LithicBackup\logs`. That left 11 crash reports and 25 entries in
`lithic-gui-20260922.log`, 11 of them FATAL, between 22:15 and 23:52, all with
`Process : editor_save_test`. They were removed so they cannot be mistaken for
crashes of the real app. Selection was by that `Process` line only, and nothing the
app itself wrote was touched. A full run of all 14 harnesses since then leaves those
logs unchanged.

## FIXED: the backup-set editor saved changes nobody asked it to save, and its Cancel could not undo them (2026-09-22)

**Symptom.** The editor has **Save** and **Cancel** buttons, but neither decided
anything:

* every checkbox change was **auto-saved 300 ms after it was made**, so Cancel
  and "No, don't save" discarded nothing but settings;
* **every close saved**, even with no prompt and no change;
* opening **Largest Files** from the editor saved the whole set, and each
  include/exclude click in it wrote the catalog on its own;
* **Seed from Existing Backup** saved the set first, without asking;
* a **forced shutdown** (the upgrade installer, Windows ending the session) saved
  whatever was on screen, "best effort".

A stray click therefore went straight to the catalog, and the Worker acts on what
the catalog says. One click on the tick-box column's header while it is mixed
selects every drive in full (see *Open decisions* in the widening entry below).

**Also found: Largest Files exclusions made from the editor were silently lost.**
Its clicks were written to the catalog, but never to the editor's own exclusion
list. The editor's next save — which every close was — wrote that list, from
before the clicks, back over them.

### Fix — the editor saves only when told to

* **Nothing is written while the editor is open.** Changes are saved by **Save**,
  or by **Yes** at the close prompt, and by nothing else.
* **Cancel discards.** If anything changed it asks "Discard your changes?" first.
  A new set that was never saved is deleted, as before.
* **✕ with no changes writes nothing.** With changes: Save / Don't Save / Cancel.
* **A forced shutdown** neither prompts nor saves: unconfirmed edits are dropped.
* **File > Exit, Yes** saves *before* the window finishes closing
  (`SaveBeforeExit`). The old save ran asynchronously after the window was gone,
  racing the process exit. The auto-save used to hide that race; without it, the
  whole edit would have been at stake.
* **The editor edits a private copy** (`CloneBackupSet`). It used to edit the
  instance the main window holds, so a discarded edit stayed in memory for the
  next metadata write (Change Destination, say) to persist. After a save, the
  saved values are copied back into the shared instance. Change Destination and
  Remap Source Drive now re-read the set before writing it, as a GUI backup
  already did.
* **Seeding asks** "save first?" when there are unsaved changes. It has to: it
  writes file records at once, against the destination shown on screen, and
  Cancel cannot take those back.
* **Largest Files opened from the editor is part of the edit.** Each click becomes
  a line in the editor's exclusion list: shown there, counted as an unsaved
  change, kept by Save, dropped by Cancel. Its Save button is hidden, with a note
  that changes are saved with the backup set.
* **Largest Files on its own** keeps clicks until its **Save** button, which
  used to do nothing because every click had already been written. Closing with
  unsaved clicks asks, from the Close button or the window's ✕
  (`IConfirmClose`, consulted by `TaskWindow`). Its save re-reads the set and
  changes only the exclusion list, so it cannot put back settings changed
  elsewhere since the window opened.
* The post-close reconcile compares against what was actually saved (`savedState`),
  not the live copy.

**Cost:** which folders are expanded is remembered only when you save. A
no-change close used to save it as a side effect.

### Tested — against the real editor, and against the old one

`tools\editor_save_test` opens the real editor through the row's Modify command,
against a throwaway catalog wrapped in a write-counting proxy. It answers the
editor's message boxes from a watcher thread, the way a user clicks them, and
covers Cancel, ✕ (No / Cancel / Yes), Save, Largest Files in the editor and on its
own, forced shutdown, File > Exit, and new sets (discarded or kept). It also tests
the private copy, the exclusion-list edit and both Largest Files modes directly:
**76 checks, all pass.**

Built against the pre-change `MainViewModel` / `LargestFilesViewModel` (`-p:OldCode=true`),
**37 of the 60 checks that compile there fail**. Some are knock-on effects of an
earlier failure, but the direct ones each name the old behaviour:

```
✗ nothing was written 1.5 s after the tick (writes: 1; the old editor auto-saved at 300 ms)
✗ and wrote nothing (writes: 1; the old editor saved on every close)
✗ opening it wrote nothing (writes: 1; it used to save the whole set)
✗ after the editor's Save the exclusion is in the catalog (it used to be lost to the editor's own list)
✗ and saved nothing nobody confirmed (writes: 2; it used to save "best effort")
```

## FIXED: the I: set's C:\ kept widening to the whole drive — three bugs, and a correction that got overwritten within minutes (2026-09-22)

**Symptom.** The I: set's C:\ was saved as *partial — five folders picked on
purpose* (`mIRC`, `pics`, `py`, `VirtualBox VMs`, `vmware vms`). It kept coming back
as **fully selected with every top-level entry on the drive listed**. The second
time it was noticed, the new daily safety-net scan (see the continuous-backup
entry) ran over it: `Plan for "backup to i:": 1,620,293 files, 1,196,950,425,971
bytes` — 1.2 TB of C:, `Windows`, `Program Files` and the page file included,
against 1,507 files / 702 MB two days earlier. The Worker was stopped mid-copy via
its own shutdown event.

**It had been wide since July, not September.** Grouping the I: set's catalog by
top-level C: folder and first-backed-up date:

| From C: | first backed up |
|---|---|
| `mIRC`, `pics`, `py`, `VirtualBox VMs`, `vmware vms` | 2026-06-11 — the intended five |
| `Program Files`, `Windows`, `ProgramData`, `Users` (493,207 active rows) | **2026-07-12..14** |
| everything else (`cygwin64`, `emsdk`, `local`, …) | 2026-09-22 — the first full scan to reach them |

Continuous backup had been routing every changed file on C: to I: for two months;
the September full scan only reached the folders that rarely change. Commit
352ba73 (09-20) described a *second* occurrence and reverted its code — but did not
repair the saved JSON.

### Cause 1 — July: e533f05 changed what "auto-include new" means on a partial folder

Before 2026-07-12, `AutoIncludeNewSubdirectories` did nothing on a partial node.
e533f05 made `IncludesUnlistedDescendants` return it for partial nodes too, so a
partial folder with the flag on covers **every existing unticked child**, not just
new ones — and the flag **defaults to true**. A C:\ saved as "these five folders"
became "all of C:" at the next scan **without the saved JSON changing**. The 07-12
entry's reasoning assumed "partial" means "select all, then untick a few"; for
"tick a few", the unticked children are deliberate exclusions.

This is **not changed here** — see *Open decisions* below.

### Cause 2 — the editor widened the saved selection by itself (fixed)

Under a partial folder with auto-include on, `CreateChildNode` draws every
unlisted child checked and flags it `_isAutoIncludeDerived` — correct, since the
scanner does cover them. But both tristate recomputes (`RecomputeLoadedTristate`,
run on every editor open, and `UpdateFromChildren`, run on any click below) asked
only `Children.All(c => c.IsSelected == true)`, so those **inferred** checks
promoted the parent to **fully** selected. On the next open a fully-selected
parent creates its children as real selections, and `ToModel` writes every one of
them out. Closing the editor **always saved** (it no longer does — see the
editor-save entry above). Two open/close cycles with no clicks turned "these
five folders" into every entry on the drive.

**Fix:** promotion to full now requires every child to be *genuinely* selected —
`c.IsSelected == true && !c._isAutoIncludeDerived`. When the user really ticks
every child, each tick clears that child's derived flag and the parent still
becomes full, so ordinary checkbox behaviour is unchanged. A derived child keeps
its flag through the recomputes because the setter only clears it on an actual
change, and a derived child is already `true`.

### Cause 3 — stale in-memory copies written back (fixed)

The selection was corrected by hand at 20:07 and verified. At **20:19:52**, with the
Worker stopped, `catalog.db` was written again and the widened selection was back —
**byte-for-byte** (JSON length 511,104, identical). The only writer alive was a GUI
session that had read the set hours earlier, before the fix, and had since run a
GUI backup of it (19:57, *1,482,987 files, 1.02 TB*, cancelled). Two routes let a
stale copy write back:

* **The editor edited the in-memory `SelectedBackupSet`** and never re-read the
  catalog. Now `StartEditFlow` refreshes it from the catalog first — into the *same*
  instance, because the row and every other holder share that reference. The GUI
  backup flow (`RunIncrementalFlowAsync`) does the same.
* **`UpdateBackupSetAsync` rewrites every column**, selection included, from the
  object it is given — so anything holding an old copy wrote that copy's selection
  back even when all it meant was a timestamp. New
  `UpdateBackupSetMetadataAsync` writes everything *except* `SourceSelectionJson`.
  Nine callers that never mean to change the selection now use it: both Largest
  Files exclusion toggles, Change Destination, adding exclusion patterns, the GUI
  and Worker destination resolvers, and all three `LastBackupUtc` stamps —
  including Consolidate, which read the set at the *start* of a burn and wrote it
  back at the end. The nine left on the full write are exactly the ones that do
  change the selection (the editor's five save paths, Seed, Remap Source Drive,
  both source resolvers, and the Worker's `MaterializeDirectory`).

### Data repair

With both processes stopped, I:'s C:\ was set to the five original folders plus
J:'s four — `mIRC`, `pics`, `py`, `VirtualBox VMs` (J:'s partial sub-selection),
`vmware vms`, `youtube` — **partial, with auto-include-new OFF**. The flag matters:
a partial C:\ with it on is exactly Cause 1's precondition. D:\ and E:\ were
verified deep-equal before and after. Backups of the catalog were taken before
each change: `catalog_backup_20260922_200709_pre-I-selection-fix.db` and
`catalog_backup_20260922_203832_pre-I-selection-refix.db`.

The safety-net scan on next start tombstones every I: row outside that selection
(C:\Users included). That is non-destructive — files stay on I: and re-selecting a
folder resurrects its history. **Only Cleanup is irreversible.**

### Tested — and proven to fail on the old code

`tools\selection_widening_test` (15 checks):

* **A** builds a real five-folder directory, restores "partial, auto-include on,
  one folder picked" through the real node view-model, runs both recomputes and
  two full open/close cycles.
* **B** asserts the pre-edit refresh copies *every* persisted `BackupSet` property,
  by reflection — adding a property and forgetting the copy becomes a failure.
* **C** runs the exact incident against a real SQLite catalog: a stale reader, a
  correction, then the stale reader's metadata write.

To prove the suite would have caught the bugs, both fixes were **reverted and the
suite re-run**. Against the old code it reproduces the incident exactly:

```
cycle 1 saves: FULL, 1 listed [keep]
cycle 2 saves: FULL, 5 listed [keep, other1, other2, other3, other4]
stale metadata write -> corrected selection overwritten (FULL, 0 listed)
5 CHECK(S) FAILED
```

### Open decisions (not changed)

* **What auto-include-new means on a partial folder, and its default.** Cause 1 is
  still live for any partial folder with the flag on and no explicit exclusions.
  Changing the *semantics* would narrow I:'s E:\ — partial, auto-include on, 51
  exclusions — which reads as "all of E: except these" and relies on e533f05.
  Changing only the *default* for newly-created nodes to false would close the trap
  for future selections without touching existing ones, since saved JSON always
  carries the flag explicitly.
* **The column headers.** `IsAllSelected` and `IsAllAutoIncludeNew` ignore the
  clicked value (`target = !All(...)`), so a click on a mixed header selects every
  drive in full, or turns auto-include on everywhere. Since the editor-save entry
  above, such a click stays in the editor until Save and Cancel undoes it; it used
  to be auto-saved 300 ms later.

## FIXED: the destination walk enumerated every directory twice, on one thread, allocating three strings per file (2026-09-21)

**Context.** The destination scan's *catalog* half was already tuned — streaming
aggregation instead of materialising (1,751 MB → 754 MB on a 2.8M-row set),
`UInt128` keys instead of path strings, an unsorted read so progress moves from
the first batch. The **walk** had not been touched.

Three things were wrong with it, and one of them is embarrassing:

**1. Each directory was enumerated twice.**

```csharp
files   = dir.GetFiles();        // one FindFirstFile/FindNextFile sweep
subdirs = dir.GetDirectories();  // a second sweep of the same directory
```

`GetFileSystemInfos()` returns both in one sweep; entries partition on
`FileAttributes.Directory`. Across hundreds of thousands of directories on a
spinning USB disk that is one seek pass instead of two.

**2. It was single-threaded** — while design.md already recorded the measurement
for the same kind of metadata-bound work in the deleted-file check: 16 threads
gave 235 probes/s against 21 single-threaded, because ~96% of these calls never
reach the platter and NCQ reorders a deep queue into a shorter sweep. The walk is
now level-order parallel: every directory at one depth is processed together and
their children form the next level.

**3. Three strings per file, thrown away.** It built `dir + "\" + name` for every
file purely to hash it, then on a miss built two more for the `.fileref` and
`.dedup` probes. `DiscPathKey.From` already took a `ReadOnlySpan<char>` and was
allocation-free inside — the waste was entirely in the caller. A new
`From(dir, name, suffix)` overload composes the key from parts into the existing
pooled buffer, and the path string is materialised only for the few files that
actually land in a result list. A tracked file — nearly all of them — now
allocates nothing.

**Measured** (`tools\dest_walk_test`, 15,132 files across 1,261 directories):

| | time | |
|---|---|---|
| original: 2 sweeps/dir, 1 thread | 3.461s | |
| 1 sweep/dir, 1 thread | 2.578s | **1.34x** |
| 1 sweep/dir, 16 threads | 0.251s | **13.77x** |

**That benchmark understates the real gain.** It runs on a warm temp directory on
a fast disk, where the second enumeration sweep is served from cache — which is
exactly the case where halving the sweeps matters least. On a cold USB3 spinning
destination (the I: set) both the sweep halving and the parallelism should do
better; the 13.77x is the conservative end.

### Correctness is the point here, not the speed

**This walk decides which files Cleanup offers to DELETE.** A faster walk that
misclassifies one file is worse than a slow correct one, so it is tested
differentially rather than by inspection: `tools\dest_walk_test\OriginalWalk.cs`
holds the pre-optimisation algorithm **verbatim from git**, changed only enough to
compile outside the view model (renamed, and `TryReconstructSourcePath` taken as a
delegate). Six generated trees are walked by both and the result *sets* are
compared exactly — not counts, the entries themselves, including sizes and
reconstructed source paths.

The trees mix every case the walker distinguishes: tracked-and-live,
tracked-but-all-records-deleted, untracked, `.fileref`/`.dedup` manifests
materialised back to plain files (the case where getting it wrong deletes real
backup data), `.lbtmp` leftovers, and the `_blocks`/`_filestore` stores that must
be skipped whole. The composing `DiscPathKey` overload is separately proved equal
to hashing the concatenation, including paths past the 320-char stack budget where
it switches to a pooled buffer.

Do not "improve" `OriginalWalk.cs`. Its only job is to disagree when the real
walker changes meaning.

### One intentional behaviour change

A directory that cannot be read now counts **once** toward `DirectoriesSkipped`.
The original enumerated twice and so counted an entirely unreadable directory
twice. It is a diagnostic shown in the summary, and counting a skipped directory
once is what the label claims. The generated trees contain no unreadable
directories, so the differential test confirms both report 0 rather than proving
the new behaviour — worth knowing when reading that check.

### A note on the traversal change

Level-order holds one whole directory level in memory where the original's DFS
stack was bounded by branching x depth. A destination mirrors the source tree, so
the widest level is realistically tens of thousands of entries — a few MB. If a
destination ever appears with a single enormous level, this is the thing to
revisit.

## FIXED: catalog scan's classification phases were O(files x directories) (2026-09-21)

**Symptom.** "Detecting excess versions" appeared to hang. It was not hung — it
was advancing, at a rate that made the phase effectively infinite.

**Measured live, on both real sets, mid-scan:**

| Set | active rows | rate | remaining in that phase |
|---|---|---|---|
| I: | 2,854,931 | **21 files/sec** | ~36 hours |
| J: | 2,726,507 | **50 files/sec** | ~11 hours |

A 10-sample profile of the running process found exactly one busy frame; every
other thread was parked:

```
11  OrphanedDirectoriesViewModel.IsPathUnderRoot   <- the only real work
37  LowLevelLifoSemaphore.WaitForSignal              (idle)
10  IOCompletionPoller.Poll                          (idle)
```

**Cause.** Four phases filtered every catalog row against every orphaned
directory:

```csharp
_activeFiles.Where(f => {
    if (orphanedDirPaths.Any(p => IsPathUnderRoot(f.SourcePath, p))) return false;
    ...
})
```

O(files x directories), single-threaded, and `IsPathUnderRoot` allocates on
**every comparison**:

```csharp
string rootWithSep = root.EndsWith('\\') ? root : root + "\\";
```

With ~2.8M rows and a removed-directory list in the hundreds of thousands, that
is 10^11-10^12 allocating string comparisons. The work was never I/O — the
catalog was already in memory, which is why "read everything into RAM first"
would not have helped: it already does.

**Fix.** `DirectoryPrefixSet`: hash the roots, then walk the *path's own
ancestors*. Cost tracks path depth (typically under 20) instead of directory
count, and a one-entry memo on the containing directory collapses per-file cost
to per-directory — rows arrive ordered by SourcePath, so a directory's files are
consecutive.

**Measured** (tools\prefix_set_test, 200,000 paths vs 40,000 directories):

| | files/sec |
|---|---|
| `Any(IsPathUnderRoot)` | 386 |
| `DirectoryPrefixSet` | **1,435,758** |

**3,718x**, and the gap widens with directory count. The benchmark's 386/sec at
40,000 directories against the live 21/sec implies the real removed-directory
count is roughly 700,000.

**The fuzz test earned its keep immediately.** A randomised equivalence pass
(60,000 cases) caught a divergence the hand-written cases missed: for a root
stored *with* a trailing separator (`D:\X\`), the original rule reports the path
`D:\x` as **not** inside it — string equality fails on length, and `D:\x` does
not start with `D:\X\`. Normalising the separator away had silently started
answering `true`.

That is arguably a bug in the original rule — a directory written with a trailing
separator is the same directory — but **a performance rewrite is the wrong place
to change behaviour**. The quirk is preserved bit-for-bit, documented on the
field that preserves it, and pinned by an asserted test case. Roots come from
`Path.GetDirectoryName`, which only emits a trailing separator for a drive root,
so the divergence was unreachable in practice; that is luck, not a reason to
accept it.

`IsPathUnderRoot` now delegates to `DirectoryPrefixSet.IsPathUnderRoot`, so the
one-root rule and the many-root set cannot drift apart.

### Two further wastes in the excess-version phase

**It built a group for every distinct source path.** Only a `_prev` record can
ever be excess, and they are a small minority of rows, but the code grouped all
~1M distinct paths and *then* did `group.Where(IsPreviousVersionPath)
.OrderByDescending(...).ToList()` per group — allocating a list and sorting it
before bailing on `versions.Count == 0` for nearly all of them. Filtering to
prev-version records *before* the `GroupBy` is identical in result (nothing below
reads a non-prev member; only `group.Key` is used) and skips the lot.

**It re-sorted the retention tiers once per group.** `sortedTiers = tiers
.OrderBy(...).ToList()` sat inside the loop, repeating the same small sort up to
a million times. Now memoised by tier-list identity — `tierSelector` returns the
same instance for every path a tier set matches.

### The rule

**Before optimising a scan's I/O, find out whether it is doing any.** The
instinct here was to restructure around bulk reads and in-memory comparison. The
catalog was already read once into memory and directories were already enumerated
once each; the whole cost was an O(N x M) in-memory scan with a per-comparison
allocation. Profile first — a 10-sample stack dump of the live process named the
method in one shot.

**And a rate is more useful than a percentage.** "2% complete" invites waiting;
"21 files/sec against 2.8M rows" is 36 hours and settles the question
immediately.

## FIXED: cleanup failed with "disc 0 has no owning set" — and that error was the only thing preventing catalog corruption (2026-09-21)

**Symptom.** After a catalog scan, Clean Selected always failed:
`Last cleanup 13:49:50 failed: Cannot update file record: disc 0 has no owning set.`

**Cause.** `GetActiveFilesForClassificationAsync` loads **five columns** per row —
`Id, SourcePath, DiscPath, SizeBytes, BackedUpUtc` — because the classifier reads
only those and the scan holds millions of rows in memory (commit
`1f1e1c0`, 2026-09-18, "Stop loading catalog columns and rows the classifier never
reads"). Everything else on the returned `FileRecord`s is left at its default.

Those same objects become `OrphanedDirectoryItem.ExcessVersionRecords`, and the
purge's excess-version / catalog-duplicate branch did:

```csharp
record.IsDeleted = true;
_catalog.UpdateFileRecordAsync(record).GetAwaiter().GetResult();
```

`UpdateFileRecordAsync` rewrites **every column**:

```sql
UPDATE Files SET DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped,
                 IsSplit, IsDeduped, IsFileRef, Version, IsDeleted,
                 SourceLastWriteUtc, BackedUpUtc
WHERE Id = $id
```

So a column the trimmed reader did not load is a column the writer blanks. The
commit removed a column the classifier genuinely never reads — but a *later*
consumer did.

**The error was load-bearing.** `DiscId` defaults to 0, and the repository routes
a file write to a set database by looking up the disc's owner in `DiscOwners`.
Disc 0 has no owner, so it threw **before any SQL ran**. Had `DiscId` happened to
be in the projection, the update would have succeeded and written back:

| Column | Would have become | Consequence |
|---|---|---|
| `Hash` | `""` | content identity lost; dedup and `.fileref` resolution break |
| `IsZipped` / `IsSplit` / `IsDeduped` / `IsFileRef` | `false` | **restore reads the wrong bytes** — these flags are how it knows the storage form |
| `Version` | `1` | version chains collapse |
| `SourceLastWriteUtc` | `default` | change detection breaks; the file is re-copied forever or never |

`Version` is the worst of them, because `FileRecord.Version` defaults to **1**,
not 0 — a partial record does not look empty, it looks like version 1. A
version-2 row rewritten this way would have quietly become version 1 with nothing
to flag it.

Verified against the live catalogs: **zero** rows with `DiscId = 0` in either set
(0 of 4,935,862 and 0 of 3,222,624). The data was never wrong; the reader was.

**Fix.** The purge never wanted a whole-row write — it wanted "tombstone these
rows". Added `MarkFileRecordsDeletedByIdsAsync(setId, ids)`:
`UPDATE Files SET IsDeleted = 1 WHERE IsDeleted = 0 AND Id IN (…)`, chunked at 500
to stay under SQLite's bound-variable ceiling. It needs no `DiscId`, touches no
other column, and is set-based rather than one statement per record.

No Discs ownership predicate on it, deliberately: `Files.Id` is the set database's
own primary key, so "belongs to this set" is established by which database the
call routes to. Ids are per-database `AUTOINCREMENT`, so an id from another set is
not a foreign row here — it is a different, valid row, which no predicate could
distinguish. The guard is the caller passing its own set's ids.

Two supporting changes, because the next person will hit this too:

* `GetActiveFilesForClassificationAsync` now carries a warning naming the hazard
  and pointing at the id-based method.
* The routing error names the likely cause instead of only reporting disc 0:
  *"DiscId is 0, which usually means this record was not read in full …
  UpdateFileRecordAsync rewrites every column, so a partial record must never be
  passed to it."*

Audited every other `UpdateFileRecordAsync` caller (Worker, reconcile,
retention, `DirectoryBackupService` ×7): all pass records from full `f.*` reads.
Cleanup's purge was the only one.

**Tested** — `tools\purge_record_integrity_test`, which pins all three properties:

1. classifier records really are partial — `DiscId = 0`, `Hash` empty, and
   `Version` reading as the default 1 on a row whose real version is 2;
2. handing one to `UpdateFileRecordAsync` still throws, and the row is verified
   untouched afterwards (it fails before any SQL runs);
3. `MarkFileRecordsDeletedByIdsAsync` sets `IsDeleted` and leaves `DiscId`, `Hash`,
   `Version`, `SourcePath`, `DiscPath`, `SizeBytes`, the four storage flags and
   `SourceLastWriteUtc` byte-identical — plus re-marking reports 0 changed, and the
   live head stays live.

**Postscript — the conversion itself had a bug, found by asking "which methods
did this actually change?"** One of the six call sites declared its list as
`List<string>` rather than the new set. With the method named `Contains`, that
line bound happily to `List<string>.Contains` and silently became an *exact
string equality* test — a file path against a directory path, so essentially
never true, so that site stopped skipping anything. It compiled, and the check I
had run ("no `Any(p => IsPathUnderRoot` remain") confirmed the old form was gone
without confirming the new form was right.

Two fixes: the site now builds a `DirectoryPrefixSet`, and the method is called
`ContainsPathUnder` — a name no collection already has, so repeating the mistake
is a compile error rather than a silent change of meaning. **When replacing a
predicate, verify what the replacement BOUND TO, not merely that the old text is
gone.**

**The general rule this earns:** *a projection that drops columns is safe only
until one of its records reaches a writer that rewrites them.* Trimming a read is
a local optimisation with a non-local blast radius. Either return a type that
cannot be passed to the whole-row writer, or make the writer column-specific —
do not rely on a routing check to catch it, which is what happened here.

## FIXED: continuous backup stopped for the whole of a full scan, and lost changes when one failed (2026-09-20)

**Question that started it:** "can it keep backing up continuously *while* doing a
full backup?" It could not — and the measurements turned up two data-loss paths
that mattered more than the pause did.

**What was actually happening.** The Worker is one sequential poll loop
(`CheckSchedules` → `CheckContinuous` → sleep), and `await RunFullBackupAsync(...)`
parks it for the scan's entire duration. Across the 12 longest full-scan windows
in this machine's logs — up to **17.8 hours** — the number of continuous backups
that fired inside them was **zero, every time**. Averages: 62 min (I:), 110 min (J:).

**The reassuring half.** Changes made *during* a scan were never lost.
`ReadVolumeChangesAsync` persists the advanced USN cursor **before** the scan
runs, so records generated during it accumulate in the kernel journal past that
cursor and the next poll reads them from there. Latency, not loss.

**The two that were real.**

1. **`Pending.Clear()` after a full scan discarded already-consumed deltas.**
   Those entries came from journal records whose cursor had already advanced past
   them — they existed nowhere else. Justified by "a full scan supersedes queued
   per-file deltas", which holds only for files the scan can see; it compares
   **size + mtime and never hashes**.

2. **`RunFullBackupAsync` returned `true` even when files failed** — the
   `return true;` sat outside the success/failure branch, so a partial failure
   cleared `NeedsReconcile` *and* `Pending` as though everything had reconciled.
   The run on the day this was found failed **78 files on J: and 80 on I:**
   (locked venv binaries, unreadable `.travis.yml`). Those were dropped, and
   because pure-continuous sets never got a scheduled full scan, nothing would
   revisit them until they happened to change again.

**Root cause of the churn:** all three source volumes still had the Windows
default **32 MB** USN journal, retaining only a few hundred thousand records —
hours on a busy disk, not days. Hence **214 "continuity lost" events in two
months**, 2–14 a day.

**One of those was self-inflicted, and is already fixed.** The logs show **zero
Worker activity between 00:12 and 18:24** that day, resuming one second after the
stuck Cleanup GUI exited. The two-day purge transaction (see the entry above) held
`set-4.db`'s cross-process write lock, blocking every Worker catalog write; the
journal wrapped meanwhile and forced the reconcile.

---

### A. A partial scan no longer counts as a clean one

`RunFullBackupAsync` returns `ReconcileOutcome` — `DidNotRun` / `RanClean` /
`RanWithFailures` — instead of a bool. Only `RanClean` clears the queued deltas.

`NeedsReconcile` is cleared whenever the scan **ran**, failures included, and that
is deliberate: leaving it set would start another whole-tree scan on the very next
poll, and with a permanently unreadable file in the set that is an endless
full-scan loop. The failures are covered by keeping their `Pending` entries
instead — the failed files' catalog rows still hold their old size/mtime, so the
next debounce pass re-stats them, sees the difference and retries **just those**.
Failed targeted backups are dropped from `Pending` by the existing code, so this
is one cheap retry, not a loop.

### B. Continuous work now interleaves into a running full scan

`ExecuteAsync` takes an optional `CommitBoundaryHandler`, invoked at its periodic
commit — the one point in a long run where the catalog is committed and **no
transaction, per-set gate or cross-process lock is held**. The Worker's handler:

* **drains the USN journal**, so a multi-hour scan can no longer wrap the very
  journal it is running to repair (this was a self-perpetuating loop: long scan →
  wrap → continuity lost → another long scan);
* **backs up what has settled**, so changes made during the scan are protected
  while it runs rather than waiting hours for it to end.

**The exclusion set is load-bearing.** `ExecuteAsync` resolves `versionInfo` for
every file **once, before its copy loop**. Writing one of those paths from inside
the handler would leave the run assigning a version number computed from a stale
snapshot, so the handler is handed `pathsThisRunWillWrite` and must not touch
them. A different set is unaffected — its own database, its own snapshot.

Hooked on the batch/interval commit only, never the pre-large-file flush: that one
is time-bounded, so a run hitting many large files cannot call the handler in a
tight loop. Drains are throttled to 60 s and capped at 200 files apiece. Moves are
left to the poll loop — relocating a destination copy while a scan writes into the
same tree is the one thing here that could collide. Truncations and newly
discovered directories are recorded and handed to the next poll, because
scheduling a scan or rewriting the selection from inside a running backup is not
something a commit boundary should do.

This is **interleaving, not concurrency**: the scan is paused at a safe point, not
racing. Genuine concurrency was considered and rejected — two runs on one set race
on version numbering, disc allocation and dedup refcounts, and `.writelock` only
prevents SQLite corruption, not logical races.

### C. Continuous sets get a daily safety-net scan

`CheckSchedulesAsync` mapped `ScheduleMode.Continuous` to `_ => false`. It now
runs a whole-tree scan when one has not happened for 24 h, closing three gaps
nothing else closed: a **plain single-file delete** (skipped by
`ExecuteTargetedAsync`, and Cleanup only surfaces a record when the whole parent
directory is gone); a **file that failed and was dropped** after its retry; and a
**silently stuck journal**, which is indistinguishable from "nothing changed".

Timed from a new `LastFullScanUtc`, **not** `LastRunUtc` — every targeted
continuous backup bumps the latter, so a busy set would never have qualified.
Persisted by `FullScanStamp` as a file per set under the app data root (which the
engine excludes from backups) rather than a catalog column: the catalog's on-disc
format is a compatibility surface, and this is a scheduling hint whose worst-case
loss is one extra scan.

### D. The Worker enlarges undersized journals

On first opening a volume's journal the Worker grows it to **512 MB** (from the
32 MB default) via `FSCTL_CREATE_USN_JOURNAL`, which on an existing journal
*modifies* the size and leaves the journal and its `UsnJournalID` intact. It only
ever **grows** — the journal is shared with Windows Search and other tools, and
shrinking would destroy history they depend on. The journal id is logged either
side, so if that documented behaviour ever failed to hold it would be visible
rather than silent.

Needs LocalSystem, which the service has; an unprivileged process gets
`NotPermitted` and carries on with a small journal. `fsutil` can do the same
manually, but only per volume, only by hand, and not for volumes added later.

**Verified in production (2026-09-21).** After 1.5.0 shipped, all three volumes
read `Maximum Size = 512.0 MB` and — the part worth checking — their
`Usn Journal ID`s were **unchanged** (`0x01d9591d7d4561f4`, `0x01d3b71e52e99a4d`,
`0x01d6530f62abe935`), confirming that enlarging preserves the journal rather
than recreating it. No "continuity lost" has been logged since.

The log line that proved it also exposed a bug in itself: it read *"from 0 MB to
512 MB"* for journals that were plainly 32 MB. `TryOpen` used the two-argument
`TryQueryJournal` overload, which discards `maximumSize`, so the property stayed
0 until something called `TryEnsureMinimumSize` — i.e. the one number the line
exists to report was the one it could not have. `TryOpen` now uses the
four-argument overload and populates `MaximumSize` at open. A reminder that a
diagnostic is only as trustworthy as the thing it reads.

---

**Tested** — `tools\continuous_interleave_test` (30 checks, all passing):

* **B2 is the important one.** The handler opens a nested transaction at every
  boundary. If the outer transaction were still open this would **deadlock on the
  per-set gate**, so the test is time-boxed: a regression fails the run instead of
  corrupting anything quietly.
* B3 asserts the exclusion set names exactly the run's paths; B4 performs a real
  interleaved backup mid-scan and then checks every one of 130 scanned files is
  still at version 1, that the interleaved file landed at version 1, and that a
  *following* full scan re-versions nothing — which is what a version race would
  show up as.
* A is tested at its source: `ExecuteAsync` must report `Success=false` with a
  populated `FailedFiles` for a file held open exclusively. That is the signal
  `RanWithFailures` is derived from.
* C round-trips the stamp, including that it reads back as **UTC** (a local-time
  shift would move the 24 h threshold) and that a corrupt stamp reads as "unknown"
  rather than throwing.
* D's field offsets are checked against a synthetic `USN_JOURNAL_DATA_V0` carrying
  this machine's real `fsutil` values, because reading a live volume needs
  administrator rights and a wrong offset would otherwise yield a *plausible*
  wrong number inside the service. The test also asserts that unprivileged
  `TryOpen` declines, so running the suite can never resize a volume.

**Not fixed:** a content change that preserves both size and mtime is invisible to
the full scan *and* to `ExecuteTargetedAsync` — both compare size + mtime only —
so keeping the queued delta does not recover it. Only hashing would, which is the
cost the whole design exists to avoid.

## FIXED: the directory-size scheduler never stopped, and its cache could never hit (2026-09-20)

**Symptom.** Noticed while diagnosing the J: cleanup above, as the *other* busy
thread in the same process: a `SizeComputeScheduler` worker recursively
enumerating the filesystem 11-14 frames deep, continuously, for the whole 2-day
life of the process, with `sizecache.db` at 859 MB. It was not the cause of that
hang — the purge thread burned 13x its CPU — but a background job that runs for
two days is its own bug.

**Two independent causes, either of which alone is enough.**

### 1. Every filtered row was stamped with a timestamp that can never validate

`ComputeDirectorySizeFilteredCached` is the only writer on the filtered path, and
it does not compute the *direct-file* figures. So when it created a row it
stamped `DirLastWriteUtc` — the column that validates those figures — with
`DateTime.MinValue`:

```csharp
Write(path, existing is null
    ? new CacheEntry(0, 0, DateTime.MinValue, -1, -1,     // <-- here
                     filteredSize, filteredFileCount, filterSignature)
    : existing with { FilteredRecursiveSize = ..., ... });   // <-- preserves it forever
```

Validation asks `stamp >= currentLastWrite`. `MinValue` never satisfies that, and
the `with` expression on every later write preserved the MinValue, so **the row
could never be served for the life of the cache** and the directory was fully
re-enumerated on every pass, forever.

Measured on the real `sizecache.db`:

| | rows | |
|---|---|---|
| total | 2,515,306 | |
| **`DirLastWriteUtc` = `0001-01-01`** | **814,458** | **32.4%** |
| carrying a filter signature | 1,724,122 | 68.5% |

Nearly a third of the cache was inert, and it was the *filtered* pass — the one
that runs on a warm cache, because `ComputeUnknownSizesAsync` satisfies the
unfiltered sizes from cache first and only enqueues the misses.

`SetRecursive` already had this hazard right and says so in a comment — "a
recursive total with no timestamp to check it against can never be served ...
Dropping it matches the previous behaviour". `SetFilteredRecursive` wrote a
MinValue row instead.

**Fix:** a separate `FilteredDirLastWriteUtc` column, stamped with the
directory's mtime read *before* the walk, and validated inside
`TryGetFilteredRecursive` so the check lives in one place instead of being
repeated at each call site.

**Writing the real mtime into `DirLastWriteUtc` would have been the wrong fix** —
that column validates direct-file figures this pass never measured, so a row
would start claiming stale direct sizes were current. The two halves of a row are
written by different passes and need separate validity stamps.

No cache wipe is needed. The new column is NULL on every existing row, which
reads as a miss, so a directory is recomputed at most **once** more and is
correctly stamped from then on.

A one-time background backfill (`StartFilteredStampBackfill`) then copies
`DirLastWriteUtc` into the new column for rows that hold a filtered total *and*
carry a real timestamp — **909,664** of them here. That is not a new guarantee:
it reproduces exactly the validation the old code did for those rows, so they
keep working while the **814,362** genuinely-broken MinValue rows are left NULL
to recompute. Without it, nearly a million directories would each need a full
recursive walk to restore a number already sitting in the row.

It runs on a background thread on its own connection, holding no lock, because it
measures **5.85 s over 2.5M rows** — running that inside `EnsureOpen` would
reintroduce precisely the six-second first-lookup stall this class was rewritten
to remove. `ALTER TABLE ADD COLUMN` itself is schema-only and measured at
**8 ms** on the real 860 MB database.

### 2. Nothing ever stopped the scheduler

`SizeComputeScheduler` had no `CancellationToken`, no stop condition, no
`IDisposable`, and `MainViewModel`'s `dialog.Closed` handler — which already
cancels the background `PlanAsync` scan — never touched it. The worker task and
its closures root the whole node tree, so closing the backup-set editor left a
full-volume enumeration running against a window that no longer existed, holding
the tree in memory, still dispatching to `Application.Current.Dispatcher`.
Reopening the editor constructed a *second* scheduler and a *second*
`DirectorySizeCache` over the same file.

`EnsureWorkerRunning` also self-restarts when items arrive during the
empty-queue race, so the worker could resurrect itself indefinitely.

**Fix:** the scheduler owns a `CancellationTokenSource`, is `IDisposable`, and is
disposed from `dialog.Closed` via `SourceSelectionViewModel.Dispose()`. On
cancellation it drops both queues and refuses to restart. The token is threaded
**into the recursive walk itself** (`ComputeDirectorySize`,
`ComputeDirectorySizeCached`, `ComputeDirectorySizeFilteredCached`, checked at
every level) — checking only between queue items would have left a single walk of
a large volume running for hours after the close. The worker's `finally` still
flushes, so a cancelled pass keeps the sizes it had already computed.

**Not a bug: the 859 MB.** That is the designed steady state — `StartPruneIfNeeded`
fires only above 1 GiB of *used* bytes and prunes to ~715 MiB, and freed pages go
to the freelist rather than back to the OS without an explicit VACUUM (Settings ▸
Caches). 859 MB sits inside that band by construction.

**Observed but not fixed** (recorded so the next person does not re-derive them):

* `EnqueueAsync` appends with no de-duplication of queued paths; the only guard
  is a per-node-object "does this still need work" re-check at dequeue, which
  fails open if the size never lands.
* `ComputeAllUnknownSizesAsync` is fire-and-forget from three call sites with no
  re-entrancy guard, so two passes can enqueue the same nodes.
* Parent and child are enqueued independently and each performs its own full
  recursive walk, making a pass O(N x depth) rather than O(N).
* The filter signature is a value column, not part of the primary key, so only
  one filter's result is cached per directory; alternating between two sets with
  different exclusion patterns misses every time.
* `_hot` is cleared wholesale at 100,000 entries with no LRU, so a large walk
  falls through to SQLite for nearly every lookup.
* The worker's `catch { }` leaves `FilteredSize == -1`, and `FlushBatchAsync`
  refuses to assign negatives, so a directory that reliably throws is re-enqueued
  on every later pass.

## FIXED: Cleanup purge scanned the Discs table once per path (2026-09-20)

**Symptom.** A J: cleanup sat on `Updating catalog 97,059/97,187` for **two
days**. The GUI was responsive; the counter never moved. Reported as a hang.

**It was not hung.** Measured on the live process (PID 49760, up 2d 05h):

    ReadOps  14,862/s     ReadBytes  58.1 MB/s
    WriteOps    100/s     WriteBytes  0.20 MB/s
    set-4.db-wal  +0.18 MB in 40 s  (~1 page/s)
    total since start: 9.33 TB read, 30.6 GB written

A 290:1 read/write ratio, 4,096 bytes per read (= the SQLite page size), against
a J: volume that holds at most 1.35 TB — i.e. it had re-read the drive's entire
contents about seven times. `dotnet-stack` put the work in
`SqliteSetDatabase.MarkFilesDeletedBySourcePathsAsync` ← `PurgeSelected`, and a
per-thread CPU sample settled which of the two busy threads it was: the purge
thread burned **13.3 s of CPU per 30 s**, thirteen times the concurrent
`SizeComputeScheduler` thread, so the reads were the purge's own.

**A wrong explanation, killed by the database itself.** The obvious candidate was
`SourcePath = $path COLLATE NOCASE` defeating a BINARY index — the exact failure
the `IX_Files_*_NoCase` indexes were added for. `EXPLAIN QUERY PLAN` against the
live `set-4.db` refuted it: `SEARCH Files USING INDEX IX_Files_SourcePath_NoCase
(SourcePath=?)`. The path lookup was already an indexed seek.

**Actual cause.** The line below it in the plan:

    SEARCH Files USING INDEX IX_Files_SourcePath_NoCase (SourcePath=?)
    LIST SUBQUERY 1
      SCAN Discs                 <-- 66,470 rows, EVERY execution
      CREATE BLOOM FILTER

`DiscId IN (SELECT Id FROM Discs WHERE BackupSetId = $setId)` is not a cheap
filter. SQLite materialises it into a LIST SUBQUERY plus a bloom filter, and
because `Discs` in a **set** database has no index on `BackupSetId`, building it
is a full table scan — 66,470 rows, ~10 MB of 4 KB pages, **per statement
execution**. `MarkFilesDeletedBySourcePathsAsync` executes once per *source
path*, inside one transaction, for every path in the selection.

Two aggravating factors:

* `SetSchema.sql` never created `IX_Discs_BackupSetId`. The master schema
  (`001_InitialSchema.sql:73`) has always had it; it was simply not carried
  across when the catalog was split into master + per-set databases.
* `cache_size` is the default `-2000` (2 MB), far too small to hold the scanned
  table, so every scan re-read it as fresh 4 KB pages.

`MarkFilesDeletedByDirectoryAsync` was worse. The IN-form handed the planner a
`DiscId` equality to drive off, so it chose `IX_Files_Active_Disc_Path
(DiscId=?)` and walked **every disc's files** applying the `LIKE` as a filter,
instead of doing a `SourcePath` range scan.

**Fix.** Spell "rows owned by this set" as a correlated `EXISTS` instead of `IN
(SELECT …)`, at all four sites in `SqliteSetDatabase`. `Discs.Id` is `INTEGER
PRIMARY KEY` (= the rowid), so the check becomes one integer-key seek per
candidate row and the planner is left free to drive off `SourcePath`:

    SEARCH Files USING INDEX IX_Files_SourcePath_NoCase (SourcePath=?)
    CORRELATED SCALAR SUBQUERY 1
      SEARCH d USING INTEGER PRIMARY KEY (rowid=?)

This is **not** the same as deleting the predicate. Every disc in `set-N.db` does
belong to set N, so the filter is in practice a tautology — but it is still
enforced per row, so a stray foreign disc row can never widen an `UPDATE`. Given
the class of bug this code has produced before, the invariant is relied on for
*speed*, never for *correctness*.

`IX_Discs_BackupSetId` was added to `SetSchema.sql` as well, for the genuine
`WHERE BackupSetId = ?` lookups (`GetDiscsAsync`, `GetDiscCountAsync`). No
migration file is needed: `SetSchema.sql` is executed on every set-database open
and is entirely `IF NOT EXISTS`, so existing databases pick the index up on the
next launch.

**Measured** (synthetic set shaped like the real one: 66,470 discs, 300k files):

| | updates/s |
|---|---|
| `IN (SELECT …)`, no index | 25.5 |
| `IN (SELECT …)`, **with** `IX_Discs_BackupSetId` | 32.0 |
| correlated `EXISTS` | **19,698** |

**772x.** Note the middle row: the index alone buys 1.25x, because the IN-form
still materialises 66,470 ids on every execution. *The index was not the fix* —
had it been added on its own the cleanup would still have taken days, which is
the trap in reading `SCAN Discs` and stopping there.

**Second, separate defect: the counter was lying.** `PurgeSelected` counted
**work items** (directories), but the cost is per **catalog row**, and one
directory can carry hundreds of thousands of them. Item 97,059 was a single
directory whose path list took days; the display had no way to show movement
inside it. This is the second time this illusion has been reported (see the
deleted-file check, fixed in 1.3.1) and it is the same rule being broken both
times — design.md, *"Count the thing the user is waiting on."* The purge now
takes rows as its denominator and reports inside the per-path work, chunked at
`PurgePathChunkSize` (512).

**Also fixed: the purge had no working Cancel.** It passed `default` for every
`CancellationToken`, so once started the only way out was to close the
application — which is why two days of work had to be thrown away rather than
stopped. `Cancel` now appears next to `Clean Selected` while a purge runs, and
what it costs depends on the phase, deliberately:

* **Catalog phase** — `ct.ThrowIfCancellationRequested()` in the item loop, and
  per *path* inside `MarkFilesDeletedBySourcePathsAsync`, which already had the
  check and only ever received `default`. Throwing skips `tx.Complete()`, and
  `TransactionScope.Dispose()` rolls back explicitly, so **nothing changes at
  all** — no catalog row, and no destination file, since deletion is phase 2.
* **Deletion phase** — the catalog has already committed, so cancellation here
  is **cooperative, not throwing**: `DeleteFilesAndSweep` breaks out and returns
  the counts it collected, because a caller that threw would lose them. Files
  not yet reached keep their tombstoned rows and resurface as "catalog-deleted
  files" on the next destination scan — an already-supported state, and the
  summary says so instead of reporting a clean result.
* The empty-directory **sweep** is skipped entirely once cancelled; walking the
  whole destination tree is exactly the unresponsive tail the user was trying to
  escape.

The two phases must not share one cancellation style. Throwing out of phase 2
would have discarded the deletion counts for work that had genuinely happened and
could not be undone; breaking out of phase 1 would have committed a partial
purge. Rollback is available in one and not the other, and that is the whole
distinction.

## FIXED: one stale ticked file stopped every "you added a folder" prompt (2026-09-12)

**Symptom.** A 12 GB folder (`D:\mom's phone`, 1,297 files) was added to the I:
set. The post-edit scan ran for a few seconds and then **nothing happened at
all** — no review tree, no backup, no message. The folder had zero catalog rows,
so it genuinely had never been backed up.

**Two wrong explanations, both mine, both killed by the user's own evidence:**

1. *"The files were already covered by auto-include-new."* Rebutted in one line:
   if they were, the folder would have been ticked automatically and would not
   have needed adding. And `D:\` has auto-include **off** — confirmed in the
   stored tree (`IsSelected=null, AutoIncludeNewSubdirectories=false`).
2. *"The per-file filter rejected them."* Replaying the shipped
   `IsPathIncluded` against the real tree said the opposite: `inNew=True,
   inOld=False` for every sampled file — they **would** have counted.

**Actual cause.** The diff asks `CollectSelectedRoots` what each tree covers, and
that method maps a selected **file** to its **containing directory**. The
selection held one ticked file, `D:\registrybackup.reg` (which no longer exists
on disk), so the collector emitted the root `D:\` — and the minimal-root
reduction then discarded every other `D:\…` entry as already covered:

    CollectSelectedRoots   old: 299 roots   new: 299 roots   added: 0
    CollectCoveredEntries  old: 2,546       new: 2,547       added: 1  (D:\mom's phone)

299 against 2,546 — **88% of the selection absorbed by one stale file node**. With
`added` empty the flow that offers to back up what you added was never invoked,
which is why there was no message of any kind: nothing ran to produce one.

**Fix.** `CollectCoveredEntries` returns a selected file as itself, and the diff
uses it. `CollectSelectedRoots` keeps the coarsening for its one legitimate
caller, the worker's file-system watch roots, where watching a directory rather
than a file is correct — verified unchanged at 299/299 after the change.

**Why it hid for so long:** it needs a ticked *file* directly under a directory
that also holds ticked *folders*, and it fails by doing nothing rather than by
erroring. Any set with such a file has had the added-folder prompt silently
disabled for that whole subtree.

## FIXED: the destination scan held the catalog twice over (2026-09-06)

**Symptom.** After a destination scan of a 2.8M-row set, the GUI process had a
peak working set of **5,037 MB** and was still holding 2,983 MB. Nothing failed,
but an allocation failure at that size was close enough to be worth removing —
and it was noticed only because the process was still running while a different
bug was being investigated.

**Cause.** The scan materialised every catalog row and *then* built its lookup on
top, so the rows were held twice and a `List` object existed per disc path — for
a question that reduces to one bit for all but a handful of paths.

**Fix.** `ForEachDiscPathEntryAsync` streams rows to a callback, and
`DestPathState` aggregates as they arrive: an active record sets the bit and
nulls the stored source path, so the strings for the (vast majority) active paths
become garbage immediately instead of being retained.

**Measured on the real 2,810,190-row set-11 catalog:**

| | |
|---|---|
| before | 1,751 MB |
| after | **754 MB** (57% less) |
| verdicts changed | **0** of 2,803,380 paths |

Confirmed end-to-end by driving the shipped `ForEachDiscPathEntryAsync` against
the live catalog: 2,810,310 rows to 2,803,500 paths, managed heap +754.0 MB,
matching the prediction exactly.

**Follow-up the same day: the paths are now hashed, and 750 MB became 164 MB.**

The paragraph that stood here said hashing was rejected because "a collision
would mean either failing to report a file or offering a real backup for
deletion". **The second half of that was wrong**, and it was the half doing the
work. The lookup aggregates with *active wins* — any active record for a path
sets `HasActive` and nothing ever clears it — so a file whose own path has an
active record reads back as active no matter what collides with it. Every
possible collision outcome is therefore the safe direction: something that should
have been reported as untracked or catalog-deleted is skipped. **"Miss an
orphan", never "delete a real backup."** The design was already collision-safe by
construction; the objection was to a hazard that could not occur.

With that settled, the odds are a footnote rather than the argument: 128 bits
over 2.8M paths gives a birthday bound of about N²/2^129 ≈ **1.2e-26**, far below
the chance of an undetected memory error during the same scan. And there is
precedent — file-level dedup already keeps ONE copy when two files' SHA-256
match, which stakes far more on hash equality than a lookup does.

`Services/DiscPathKey` hashes with SHA-256 truncated to 128 bits, upper-casing
per character with `char.ToUpperInvariant` and mapping `/` to `\` as it goes.
That per-character step is not incidental: `OrdinalIgnoreCase` is defined as
comparing per-character invariant uppercase forms, and getting it wrong is the
one genuinely dangerous mistake available here — a path that stopped matching its
own catalog entry would be reported as untracked and offered for deletion.

**Measured against the real 2.81M-row catalog, through the shipped code:**

| | |
|---|---|
| original (rows materialised + a list per path) | 1,751 MB |
| streamed, string-keyed | 754 MB |
| streamed, 128-bit-keyed | **164 MB** (91% below the original) |
| collisions among 2,803,602 distinct paths | **0** |
| verdict disagreements vs the string-keyed lookup | **0** |

## FIXED: starting a backup silently discarded whatever task was open (2026-09-06)

**Symptom.** A Cleanup destination scan was left running on the I: set. Hours
later the app was sitting on the main screen with no scan and no error, and a J:
backup had run in the meantime.

**Ruled out first, by evidence rather than by guess:**

| Suspicion | Verdict |
|---|---|
| The app crashed and restarted | **No.** No crash log since July, and the GUI process was the *same PID*, started hours earlier |
| An unhandled exception reset the view | **No.** `App.DispatcherUnhandledException` writes a crash log, shows a modal error box, and leaves `Handled = false` so WPF terminates the process. None of the three happened |
| Out of memory during the scan | **No**, for the same reason — and the process was still alive, holding 2.9 GB with a 5.0 GB peak |
| The Cleanup view closed itself | **No.** Its `DoneRequested` is raised only by the Close button |

**Cause.** Task flows were swapped into the main window's `CurrentView`, making
"what the user is looking at" a piece of global state that any code could
overwrite. Two places did, as part of a backup's lifecycle rather than as
navigation:

```csharp
// StartBurn - when a backup STARTS
CurrentView = null;        // return to home screen
row.Progress = progressVm; // show this row's inline progress panel

// ShowNoOpCompletion - when a run finds nothing to do
CurrentView = null;        // return to the home screen
```

Neither asked what was on screen. The row's progress panel lives on the home
screen, so starting a backup navigated there — discarding the open task and any
work inside it. A Cleanup destination scan is the worst case: hours of walking
1.3M destination files, thrown away with no message.

**Fix: each task owns a non-modal top-level window** (`Views/TaskWindow`,
managed by `Services/TaskWindowManager`). A window that belongs to a task cannot
be discarded by an unrelated part of the app, so the whole class of bug goes
away rather than this one instance of it. The two lines above are gone, and so,
since, is `CurrentView`: the main window's content area holds only the set list.

Several windows may now be open at once, so `TaskKind` records what each flow
does (`WritesCatalog` / `WritesDestination` / `ReadsDestination`) and the manager
refuses a second window of the same task on one set (it focuses the existing
one), and warns before opening a task that conflicts with another window on that
set — or with a backup running for it, since a running backup is a writer too.

**Verified** against the built assembly: all 11 flow templates resolve from the
application resources, `TaskWindow` renders with no owner and its own taskbar
button, and the policy fires exactly where intended with a Cleanup window open on
set 1:

    Coverage on set 1      -> quiet     LargestFiles on set 1 -> quiet
    Verify on set 1        -> WARN      Restore on set 1      -> WARN
    Verify on set 2        -> quiet     Cleanup, backup running -> WARN

**The general rule, now in design.md:** no background event may navigate. A
backup starting or finishing must never change what the user is looking at.

## FIXED: cleaning one missing file tombstoned its whole directory subtree (2026-09-05)

**Introduced and found the same day, by the fix immediately below it.** Teaching
"Deleted from Disk" to report individual missing files made the purge's catalog
write wrong, because that write had always been by DIRECTORY:

```csharp
// SqliteSetDatabase.MarkFilesDeletedByDirectoryAsync
UPDATE Files SET IsDeleted = 1
WHERE IsDeleted = 0
  AND SourcePath LIKE $prefix ESCAPE '\'      // 'dir\%'  -- the whole subtree
```

That was correct while a `DeletedFromDisk` item could only ever mean *the entire
directory is gone* — everything beneath it was gone too, so marking the subtree
marked exactly the right rows. The new per-file detection made an item possible
for a directory that **still exists**, holding a mixture of files that are gone
and files that are not. The purge then condemned every catalogued file beneath
it. One missing file under a high-level directory took out everything below.

**Measured on the real J: set:** 79,364 genuinely-missing files became
**1,203,628** tombstoned rows. Active rows fell 1,422,824 -> 219,196.

The physical deletion was NOT affected — it uses each item's `DiscFilePaths`,
i.e. exactly the files the item listed — so only the ~182 GB it was right about
left the drive, and ~965 GiB of live backups were left in place with their
catalog rows tombstoned. That asymmetry is the whole signature of the bug: a
purge that marks far more than it deletes.

**Fix.** Every category now carries the explicit source paths it is offering
(`MatchingSourcePaths`, previously populated only for the exclusion categories),
and the purge routes on the presence of that list rather than on the category:

```csharp
else if (wi.MatchingSourcePaths is not null)
    MarkFilesDeletedBySourcePathsAsync(backupSetId, wi.MatchingSourcePaths);
else
    MarkFilesDeletedByDirectoryAsync(backupSetId, wi.DirectoryPath);  // fallback
```

`MarkFilesDeletedBySourcePathsAsync` is one indexed UPDATE per path
(`IX_Files_Active_SourcePath_NoCase` matches its `= $path COLLATE NOCASE`), so
the cost is proportional to what was actually selected. The directory version
survives only as a fallback nothing should reach, now carrying a comment saying
why it is dangerous.

**The rule this violated: a purge must write exactly what it displayed.** The UI
listed the files; the catalog write used a path prefix. Any time those two can
disagree, they eventually will.

### Recovering a catalog already damaged by it

Done once, on the real J: set, 2026-09-05. Worth keeping because the reasoning
generalises to any bulk mis-tombstoning.

**The pre-purge state is NOT recoverable from the database.** The obvious trick —
open the main `.db` without its `-wal`, on the theory that the purge is still
only in the log — does not work: the purge had already been checkpointed into the
main file, so opening it alone reported the same 219,196 active rows. Neither is
there a manifest (Cleanup writes none) nor a catalog copy on the destination.

**What makes repair possible is the bug's own asymmetry.** The purge marked
1,203,628 rows but deleted only ~182 GB of files, because the physical delete
used each item's `DiscFilePaths` — exactly what was listed — while the catalog
write used a path prefix. So the content of a wrongly-tombstoned row is still on
the destination.

**Do NOT repair by "restore every tombstoned row whose file still exists".** That
over-restores badly: 1,651,374 rows matched, against only 1,203,628 actually
flipped. Several rows can share one disc path (retention versions,
`.dedup`/`.fileref` manifests, re-seed duplicates), so file existence does not
identify a row.

**Repair by rebuilding the invariant instead: ONE active row per file on the
destination.** Before the purge the set held 1,422,824 active rows against
1,423,344 files — a 1:1 mapping, and that is what to restore:

1. Stop the worker (set `Global\LithicBackup.Worker.Shutdown`; the service cannot
   be stopped without elevation, but a process may always close itself). A
   scheduled full backup against the damaged catalog would see every tombstoned
   file as new and re-copy it — here, 965 GiB.
2. Copy `set-4.db` and `set-4.db-wal` aside before touching anything.
3. Enumerate the destination; export `Id, IsDeleted, Version, DiscPath, SourcePath`.
4. For each disc path present on disk: if a row is already active, leave it;
   otherwise activate exactly ONE — preferring a row whose `SourcePath` still
   exists, then the highest `Version`, then the highest `Id`.
5. Rows whose disc path is absent stay tombstoned: their content really is gone,
   which is the half of the purge that was correct.

**Result, with three independent checks that all landed within ~500 rows:**

| | |
|---|---|
| active rows restored | 219,196 -> **1,343,962** |
| files on the destination | 1,343,980 (difference = 18 untracked files) |
| rows restored vs rows flipped | 1,124,766 vs 1,203,628; gap 78,862 against the 79,364 genuinely-missing files |
| tombstoned after | 2,095,960 vs expected 2,017,098 + 79,364 = 2,096,462 |

`PRAGMA quick_check` returned `ok`. Spot checks confirmed the right rows moved:
a live source file went back to active, while files moved to `C:\youtube` and the
220,809 rows under `D:\AI\` (moved to `E:\AI`) correctly stayed tombstoned.

**The lesson for the next bulk catalog operation:** three different ways of
counting the same repair agreed to within 500 rows out of 3.4 million. If they
had not agreed, the repair would have been wrong — and a repair that cannot be
cross-checked against an independent measurement should not be applied.

## FIXED: a file moved out of a folder that still exists was invisible to every cleanup category (2026-09-05)

**Symptom.** Most of `D:\youtube` was moved to `C:\youtube`, leaving one
subfolder (`philosophy`) behind. The backups of the moved files stayed on the J:
destination, and neither the catalog scan nor the destination scan mentioned
them.

**Cause: "Deleted from Disk" tested the DIRECTORY, never the file.**

```csharp
bool inSources = IsDirectoryInSources(dir);
if (!inSources || Directory.Exists(dir))   // <- directory still there: skip it all
{ progress.Bump(groupCount); continue; }
```

`D:\youtube` still exists — it holds `philosophy` — so every catalogued file
that used to sit directly in it was skipped. Those rows therefore stayed
**active**, and an active row is exactly what makes the destination scan skip a
file as "properly tracked". Two scans, and the file fell between them:

| scan | sees | blind to |
|---|---|---|
| catalog scan | active rows, classified against the sources | a file whose directory survived it |
| destination scan | destination files with no active row | anything still active |

Nothing else would ever have caught it either: the full backup does compute
`diff.DeletedFiles`, but `FileScanner` says so in as many words — *"Only the
count is used downstream"* — the number is logged and no row is touched. That is
deliberate (a deleted source keeps its backup until the user asks), which means
Cleanup is the ONLY route by which a backup is released, and this gap made that
route unable to see the files at all.

**Measured on the real J: set:**

| | |
|---|---|
| active rows under `D:\youtube` outside `philosophy` | 174 |
| ...whose source file no longer exists | **174** |
| ...whose backup copy is still on J: | **174 (4.80 GB)** |
| where the files went | `C:\youtube` (1,634 files) |

**A wrong turn worth recording: my own first analysis had the identical blind
spot.** Asked whether anything was hiding on J:, I grouped active rows by parent
directory and tested `os.path.isdir` — 139,470 directories, 10 missing, "no
large orphan is hiding". That reproduced the product's bug in the verification
meant to find it, and I reported the wrong conclusion to the user, who corrected
it with a concrete counter-example. **A directory-level test does not establish a
file-level fact** — in the analysis any more than in the app.

**Fix.** Phase 3 now reads each candidate directory's file names once and tests
every catalogued file against them:

* **One enumeration per directory, not one stat per file** — the catalog holds
  ten times more files than directories.
* **Confirmed before it is offered.** A name missing from the listing is checked
  with `File.Exists` before the file is reported. The listing and the catalog
  path reach us by different routes (live directory vs, possibly, a USN journal
  record), so a difference in form — an 8.3 short name, a differently normalised
  Unicode name — would otherwise read as "missing" and put a good backup on the
  deletion list. The confirming stat costs one call per file already believed
  missing, on a directory the probe just warmed.
* **Unreachable is not deleted.** Each source root is probed once and an
  unavailable one is skipped wholesale and named in the summary. Without this an
  unplugged source volume would offer its ENTIRE contents for deletion — the
  same rule `CacheMaintenance` applies to its sweep and `CatalogReconcileService`
  to the destination, now applied to the source side too. This hazard predates
  the fix.
* **Probed 16-way concurrently**, because this is latency, not work.

**Scale of what was invisible.** Replaying the fixed algorithm over the whole J:
set (all 1,422,824 active rows, 139,470 directories), in C# so the probe really
is 16-way concurrent:

| | files | size |
|---|---|---|
| what the OLD directory-only test finds | 53 | 0.00 GB |
| what the NEW file-level test finds | **79,364** | **171.90 GB** |
| ...of which still physically on the destination | 79,364 | 171.90 GB |

Every single one was still on the drive, because an active catalog row is what
makes the destination scan skip a file. The largest stranded trees were
`D:\visual studio projects\forward raytracer` (18.26 GB), `D:\visual studio
projects\os` (7.26 GB in 55,483 files), and a long tail of individual multi-GB
ISOs under `D:\new_save` — all cases of files removed from a directory that is
still there. The probe took **379.8 s** (367 dirs/s), against an extrapolated
8,930 s if it had been serial.

These are backups of *deleted sources*, which the product keeps on purpose until
Cleanup is run — the defect was never that they existed, but that no category
would name them, so the user could not act on them either way.

**Cost, measured over 3,000 real directories of this set:**

| step | per directory | extrapolated to 139,470, serial |
|---|---|---|
| old: `Directory.Exists` | 58.6 ms | 8,177 s |
| new: `EnumerateFiles` + `HashSet` | 64.0 ms | 8,930 s |

Reading the names costs **+9%** over merely asking whether the directory exists,
which is what makes per-file detection affordable at all. The serial figures are
also why the probe is now concurrent: 16 at a time is the value
`CacheMaintenance` measured for the same kind of cold-metadata work (235
probes/s against 21 single-threaded), so the pass drops from hours to minutes.

## FIXED: Cleanup purged the catalog against a destination that wasn't plugged in (2026-09-05)

**Symptom.** Large directories were moved from one drive to another; a Cleanup
was run for the J: set **while J: was unplugged**, and it reported success
without mentioning the drive. A later destination scan didn't list the moved
directories and they appeared to still be on the destination.

**Cause: `_targetDir` is only the CONFIGURED path string, and nothing ever
checked it.**

```csharp
_targetDir = backupSet.JobOptions?.TargetDirectory;   // no existence test
```

So with the drive unplugged, `_targetDir` is non-null and everything downstream
believes the destination is present. A purge then ran in this order:

1. **Catalog half** — mark every selected row deleted, in one transaction. This
   succeeds; it only touches the local catalog.
2. **Disk half** — `DestinationFilePurger.DeleteFilesAndSweep` walks the same
   paths under `J:\…`. `File.Exists` answers **false** for every one of them, so
   the loop deletes nothing, counts **zero deletions and zero failures**, and the
   empty-directory sweep throws into a `catch {}`.
3. **Report** — "Purged N catalog records." Nothing about the drive.

That is worse than doing nothing. Every catalog-side category classifies only
**active** files, so the rows it just tombstoned can never appear in a catalog
scan again; the files themselves are then reachable only through the destination
scan's "catalog-deleted" category, which is not where anyone would look. The
same silent half-run existed in the post-edit "remove deleted sources" flow in
`MainViewModel`.

**The protection already existed — in exactly one place.** `CatalogReconcileService`
has guarded against this since it was written ("a disconnected/empty destination
must never look like mass deletion"), and the README already promised it *for
reconcile*. Nothing carried the rule across to the purge, which is the operation
that actually deletes.

**Measured.** Calling the real `DeleteFilesAndSweep` through the built assembly:

    real destination, 5 paths (3 present, 2 not) -> deleted=3 failures=0 alreadyAbsent=2
    absent destination, same 5 paths             -> deleted=0 failures=0 alreadyAbsent=5

The second line is the whole bug: a complete no-op is indistinguishable from a
completed purge, because "not there" is not an error.

**Fix.**

* `DestinationFilePurger.IsAvailable(targetDir)` — one definition of "is the
  destination actually reachable", used by both callers.
* Cleanup refuses to purge when the destination is configured but unreachable,
  and says which path it couldn't reach. It no longer touches the catalog first
  and discovers the problem afterwards.
* A warning banner names the disconnected destination; the destination scan and
  reconcile are disabled while it is unreachable, but their cards stay visible
  (`HasDestination`) instead of silently vanishing (`CanScanDestination`).
* Availability is re-tested at the start of every action, not cached from when
  the dialog opened — this is a removable drive and the dialog stays open. It is
  deliberately NOT a property getter: `CanExecute` runs on every
  `CommandManager.RequerySuggested`, so a getter would put disk I/O (and, for a
  dead network share, a multi-second stall) on the UI thread many times a second.
* `DeleteFilesAndSweep` now returns an `AlreadyAbsent` count and both callers
  report it, so "the catalog expected files the destination doesn't have" is
  visible even when the drive *is* connected.
* The post-edit removal flow declines the same way.

**What the J: destination actually contained**, checked by replaying
`WalkDestination`'s exact classification offline over all 1,423,344 files on the
drive against the real set-4 catalog:

| | |
|---|---|
| tracked (active catalog record) | 1,422,823 |
| catalog-deleted (would be reported) | 504 |
| untracked (would be reported) | 4 |
| leaf-empty directories | 14 |

Total reclaimable: **1.01 GB**. The moved trees' old copies were genuinely gone
(`D\AI` absent; `D\warez` present but containing zero files — an empty shell,
which the destination scan cannot report because it reports files, not
directories). So no large orphan was hiding; the offline purge is the real
defect, and an emptied directory tree that no scan mentions is the cosmetic one.

**Still open:** the destination scan reports files only, so a directory tree
emptied by a purge whose sweep failed stays on the drive and nothing surfaces it.
14 such directories exist on J:. Low priority — they cost directory entries, not
space — but see the tech-debt entry below.

## TECH DEBT: nothing reports destination directories that are empty but not swept

`DestinationFilePurger.DeleteFilesAndSweep` sweeps empty directories after a
purge, but the sweep is best-effort inside a bare `catch {}`, and any other route
that deletes destination files (or a purge whose sweep was interrupted) leaves
the tree behind. `WalkDestination` only classifies files, so an empty tree is
invisible to Cleanup forever.

Measured on the J: destination: 14 leaf-empty directories, 2 of which are the
protected `_blocks`/`_filestore` roots and must stay. The proper fix is for the
destination scan to collect directories that contain no files anywhere beneath
them (excluding the protected stores) and offer them as a category, with the
purge removing them bottom-up.

## FIXED: a file renamed into an excluded directory stayed backed up (2026-09-05)

**Symptom.** Cleanup ▸ "Matches Exclusion Filter" listed three files that the
set's own rules say are not backed up at all:

    D:\visual studio projects\os\build\session-tools\session-extract.py
    D:\visual studio projects\os\build\session-tools\session-repair.py
    D:\visual studio projects\os\target\dvscratch\dup-case-backup.sh

The first two match `**/build/**` in `ExcludedExtensions`; the third matches
`d:\visual studio projects\**\target*\*` in the zero-tier "None" tier set. So the
backup engine and the Cleanup scan disagreed about the same three paths.

**The reported theory was that retention overrode exclusion on the way in.** It
does not — both ends call the same `DirectoryBackupService.BuildExclusionFilter`,
and running it against the set's real saved `JobOptions` returns *excluded* for
all three paths. The disagreement was real, but it was not about precedence.

**Measured, before touching anything:**

| Question | Answer |
|---|---|
| Do the current rules exclude these paths? | Yes — all three, via the real filter |
| Were the rules different when the files were backed up? | **No.** A `catalog.db` snapshot from 2026-07-12 — three weeks before the earliest of the three — already contains `**/build/**` and `target*\*`, character for character |
| How did they get in, then? | The worker log has them written by ordinary continuous backup **at a different path**, followed hours later by `relocated 37 moved item(s) in place` |
| Is it widespread? | No — 3 files out of a 52,928-file set. Moves *into* an excluded directory are rare, which is why it took months to notice |

**Cause: the rename fast path never consulted the exclusion filter.** When the
USN journal reports a move, `BackupWorker.RunMovesAsync` classifies the two
endpoints with `PathBelongsToSet` and, if both are in the set, calls
`MoveTargetedAsync` to rename the destination copy in place and repoint the
catalog rows — a pure metadata operation. Nothing on that path applies the
exclusion rules:

* `PathBelongsToSet` answers a *different* question — is the path inside the
  **selection tree** — and knows nothing about exclusion globs or tier sets;
* `ExecuteTargetedAsync`'s per-candidate filter is never reached, because a
  relocation copies no bytes and so never goes near the copy path.

So a file that was legitimately backed up at an included path and then *moved*
into an excluded one kept its backup and its catalog row, now pointing at a path
the set excludes. Creating the same file at the same path would have been
refused; moving it there was not. The Cleanup scan, which re-applies the filter
to every catalogued path, then reported the contradiction with no clue as to how
it arose.

**Fix.** `MoveTargetedAsync` now builds the job's exclusion filter and tests
every record's *landing* path (`RemapPathPrefix`-ed for a directory move, the new
path for a file). If any is excluded it returns the new
`TargetedMoveOutcome.ExcludedAtDestination`, and the worker releases the item
exactly as for a move out of the selection: tombstone the old record, and
re-enqueue the new path so that a directory move whose files are only *partly*
excluded still copies the rest — the copy path re-applies the same filter per
file. Any single excluded landing path releases the whole move rather than
splitting one atomic catalog transaction in two.

**Verified** against the real saved config and the real move, through the built
assemblies (`RemapPathPrefix` reached by reflection):

    directory move into build\  -> lands on ...\build\session-tools\session-repair.py  excluded     -> released
    file move into target\      -> lands on ...\target\dvscratch\dup-case-backup.sh    excluded     -> released
    ordinary rename main.rs -> kernel.rs                                               not excluded -> relocated

**The three catalogued files above are pre-existing residue** — the fix stops new
ones appearing but does not retroactively remove them. Purge them with Cleanup
▸ Matches Exclusion Filter ▸ Clean Selected.

**Watch for the general shape:** any future code that makes a path tracked by
rewriting a `SourcePath` rather than copying bytes will bypass the filter the
same way, and the omission is invisible until a Cleanup scan contradicts the
backup. The invariant is written down in `design.md`.

## FIXED: expanding a drive in the source tree took ~6.6 s (2026-08-15)

**Symptom.** Expanding `D:\` in a backup set's source-selection tree took several
seconds before any row appeared, while `dir D:\` on the same directory is
instantaneous. The tree already enumerated one level only, on a background
thread, so the enumeration was not the suspect.

**Measured, in this order** — the first two hypotheses were both wrong, and both
would have led to rewriting XAML that was fine:

| What | Time |
|---|---|
| Raw filesystem cost of `D:\` (249 dirs + 39 files: enumerate + attributes + length) | ~10 ms |
| WPF layout of 249 rows in the real item template (`tools\treeview_bench`) | ~75 ms |
| `SourceSelectionNodeViewModel` expansion of `D:\`, **"show sizes" off** (`tools\expand_probe`) | 39 ms |
| Same expansion, **"show sizes" on** | **6,600 ms** |
| `new DirectorySizeCache()` + one lookup, on its own | **5,908 ms** |

**Cause: `DirectorySizeCache` read its entire SQLite table into a `Dictionary`
before it would answer a single question.** The author's `sizecache.db` had grown
to **1,493,915 rows / 538 MB**, and the load ran a `DateTime.Parse` per row. The
previous version had already moved that load off the constructor onto a
background task — but every lookup takes the same lock, so the first expansion
after a set editor opened still waited for all of it. Moving a stall off the
constructor and onto the first lookup does not remove it; the first lookup is
precisely what the user is waiting for.

`FileHashCache` had the identical shape and a worse placement: constructed
**synchronously on the UI thread** in `App.OnStartup`, its 130 MB database cost
**1.65 s** of dead time before the main window could appear.

**Fix.** Both caches now do on-demand SQLite point lookups (`Path` / `FilePath`
is the primary key, so each is an index seek) behind a bounded in-memory memo
that records misses as well as hits, with the connection opened once on a
background task and writes still batched. Nothing is read up front.

| | before | after |
|---|---|---|
| expand `D:\`, show-sizes on | 6,600 ms | **~95 ms** |
| directory sizes served from cache | 240 / 248 | 242 / 248 |
| size-cache open | 6,432 ms | ~150 ms (off the lookup path) |
| hash-cache load at startup | 1,654 ms | ~15 ms |

Two smaller defects fixed alongside: the schema migration attempted six
`ALTER TABLE ADD COLUMN`s on every open and swallowed six `SqliteException`s on
an already-migrated database (~200 ms, and noise in any debugger) — it now asks
`PRAGMA table_info` first; and the cache had **no eviction whatsoever**, so the
file grew monotonically with every directory ever scanned. It is now pruned in
background chunks by `rowid` (which `INSERT OR REPLACE` refreshes, making it a
staleness proxy) above 3M rows.

**Ruled out, for the record** — both were plausible enough that they were nearly
"fixed" before anything was measured:

* **The `TreeViewItem` template's root is a `StackPanel`** (`SourceSelectionView.xaml`),
  which measures its child with infinite height and is the standard way to defeat
  `VirtualizingStackPanel.IsVirtualizing`. It does not here: `tools\treeview_bench`
  realizes **24** containers out of 249 with the StackPanel root, the same as with
  the stock Grid root. WPF's hierarchical virtualization negotiates the viewport
  through `TreeViewItem` itself, not through the template's panel.
* **Four `SharedSizeGroup` columns per row inside one `Grid.IsSharedSizeScope`.**
  Real but negligible: it costs ~5% of a 75 ms layout, not seconds.

The trap in both cases was a cold-start measurement — the first variant the
harness ran took 1.2–11.9 s and every later one took a fraction of that, which is
JIT and font loading, not the thing under test. Warm up, repeat, take the minimum.

### Follow-up: the prune gate was itself an O(file size) read (fixed same day)

Having stopped reading the whole table on the lookup path, the only place the
538 MB still mattered was the prune check — `SELECT COUNT(*)` on every open.
SQLite answers that with a **full covering-index scan** (`EXPLAIN QUERY PLAN`
confirms `SCAN … USING COVERING INDEX sqlite_autoindex_DirectorySizeCache_1`),
measured at **580 ms**: reading most of the file, once per launch, purely to
discover there was nothing to prune. It ran on a background thread and blocked no
lookup, but it competed for disk with the expansion happening at that moment.

The gate is now **used bytes**, from `pragma_page_count` / `pragma_freelist_count`
/ `pragma_page_size` — all header fields, so the common nothing-to-do case is
free (measured at the process-startup floor, ~7 ms).

Two traps worth recording:

* **`max(rowid)` looks like a cheap row-count proxy and is not.** It is O(1) (a
  `SEARCH` — the last b-tree entry), but `INSERT OR REPLACE` assigns a *fresh*
  rowid on every rewrite, so this database reports max rowid **28,184,153**
  against **1,494,073** live rows: 19× over, i.e. useless as a bound.
* **The prune loop must measure used bytes, not file bytes.** `page_count` never
  falls after a delete (freed pages go to the freelist), so a loop waiting for
  the *file* to shrink would never terminate. Subtracting `freelist_count` is
  what makes the loop's own measure actually move.

For the record, after the fix the file's size costs essentially nothing at
runtime: a point lookup is an index seek at **~62 µs**, measured over 20,000
scattered random keys, so a 249-child expansion spends ~15 ms in the cache — and
that seek is O(log n), so shrinking the table would change the b-tree depth by
about one page.

### Remaining debt from this

* **The 538 MB `sizecache.db` will not shrink**, even after pruning: SQLite reuses
  freed pages rather than returning them, and reclaiming them needs a `VACUUM`
  that rewrites the whole file under an exclusive lock. Not worth doing behind
  the user's back; if it ever matters, offer it as an explicit maintenance action.
  This is disk-space debt only — per the measurements above, the size no longer
  costs runtime.
* **Cache keys are now compared with `Ordinal`, not `OrdinalIgnoreCase`** — the
  memo has to agree with the database's binary-collation primary key, or it would
  remember a miss under one casing and serve it under another. Every key comes
  from `DirectoryInfo`/`FileInfo.FullName`, so the filesystem supplies consistent
  casing; a stray case variant costs one recomputation, not a wrong answer.

## MOSTLY FIXED: `sizecache.db` is ~2× the size it needs to be, and a third of it caches backup *destinations* (2026-08-15)

*Two of the three findings below are fixed (see **Resolution** at the end); the
third — caching backup destinations — was left in place deliberately.*

Follow-up audit of the 538 MB / 1,494,077-row `sizecache.db` after the perf fix
above, asking whether the whole thing is earning its keep. It isn't, though not
for the reason first guessed.

**What the rows are for.** `ComputeDirectorySizeCached`
(`SourceSelectionNodeViewModel.cs:1790`) walks an entire subtree, and writes a
row for *every* directory it passes. Two distinct payoffs:
* rows carrying `RecursiveSize` let `TryGetCachedRecursiveSize` display a total
  with **no walk at all** (752,479 rows have one);
* the deep rows make a *recompute* cheap — each directory's own
  `LastWriteTimeUtc` is compared, and an unchanged one skips the file
  enumeration, which is the expensive part. The traversal still happens; only
  the per-file `Length` stats are avoided.

So 1.5M rows is not "the user browsed 1.5M directories" — asking for the size of
`D:\` **once** writes a row for every directory beneath it.

**Findings, measured:**

| | |
|---|---|
| Rows under `I:\lithicbackup` + `J:\backup4all` (backup **destinations**) | **518,642 (35%)** |
| Random sample of 3,000 paths that **no longer exist on disk** | **24.7%** |
| Rows that are strictly empty subtrees (`0/0` direct **and** `RecursiveSize=0`) | 77,985 (5%) |
| Bytes per row | ~360 |

1. **A third of the cache describes backup destinations.** Nothing needs a
   per-directory size breakdown of the *inside* of a backup target. Worth
   finding out how they get scanned (destination browsing UI? a status pass?)
   and not caching subtree sizes for them.
2. **A quarter of the rows are dead paths** — deleted projects, build dirs,
   `photoprism.old`. Nothing ever removes a row for a path that vanished, so
   they accumulate forever. The rowid-ordered prune added above is the only
   eviction and it only fires on total size.
3. **The schema stores every path twice.** `Path TEXT PRIMARY KEY` on a rowid
   table means a table b-tree keyed by rowid *plus* `sqlite_autoindex_…` keyed by
   Path — both holding the full path, which averages 106 chars (151 MB of raw
   path text). Measured on 300,000 real rows copied into both shapes:

   | schema | size | plan |
   |---|---|---|
   | `Path TEXT PRIMARY KEY` (today) | **108.0 MB** | `SEARCH … USING INDEX sqlite_autoindex_T_1` |
   | same, `WITHOUT ROWID` | **71.0 MB** | `SEARCH … USING PRIMARY KEY` |

   34% smaller, and marginally faster (2.21 s vs 2.58 s over 20,000 scattered
   lookups) since the row lives *in* the index b-tree instead of behind a second
   seek. Extrapolated to the full table: **538 MB → ~354 MB**.

**Proper fix:** rebuild the table `WITHOUT ROWID` (a migration — copy, drop,
rename, which is also a natural VACUUM), stop caching destination subtrees, and
evict rows whose directory no longer exists. Note the prune added above orders by
`rowid`, which a `WITHOUT ROWID` table does not have; it would need to order by
something else, or the prune gate could become "drop rows whose path is gone"
which is better targeted anyway.

**Resolution (same day).** Findings 2 and 3 are fixed by **Settings ▸ Caches**
(`CacheMaintenance.cs`): compaction sweeps out entries whose path no longer
exists and rebuilds the table `WITHOUT ROWID`. Measured on this same 1.5M-row
cache: **514 MB → 233 MB**, 382,939 rows dropped (25.6% — the 24.7% sample
estimate held). New databases are created in the compact shape, so this is a
one-time migration for existing ones.

Finding 1 (destinations) is **deliberately not fixed**: the user may browse
destinations, and 35% of a cache that now costs 233 MB is not worth losing the
ability to show those sizes instantly. Left as a note rather than debt.

Two traps found while building it, both now covered in `design.md`:

* **An unplugged drive answers "missing" for every path on it**, so a sweep with
  the backup drive disconnected would evict its entire cache — the most
  expensive rows in the file to rebuild. Roots are checked for availability once
  each and skipped if unreachable.
* **`VACUUM` in WAL mode does not shrink anything by itself.** It rewrites the
  database through the log, so the first full-scale run ended with a 233 MB file
  and a **269 MB `-wal`** next to it, and honestly reported having freed 23.5 MB
  of the 281 MB it had actually freed. `PRAGMA wal_checkpoint(TRUNCATE)` after
  the VACUUM is required — disposing the connection is not enough, because
  Microsoft.Data.Sqlite pools connections.

**Corrected along the way, to save the next person the same wrong turn:** 49% of
rows have `DirectFileSize=0 AND DirectFileCount=0`, which looks like "half the
cache is empty directories". It isn't — 660,611 of those have `RecursiveSize IS
NULL`, meaning *no direct files but a possibly-populated subtree* (e.g.
`D:\visual studio projects` itself). Those are legitimate structural rows. Only
the 77,985 with an explicit `RecursiveSize=0` are genuinely empty.

## FIXED: "Destination drive full" warning fired on a transient dip and then sat on screen after the drive recovered (2026-08-15)

**Symptom.** A modal appeared saying the continuous set **"test backup"** couldn't
back up because its destination drive **D:** was full. D: had ~38 GB free when the
user read it. It looked like a plain false alarm.

**It was not a false alarm — it was a stale one.** Windows' own System event log:

| Time | Event | Message |
|---|---|---|
| 19:00:48 | `Volsnap/24` | "There was insufficient disk space on volume **D:** to grow the shadow copy storage for shadow copies of D:. As a result of this failure all shadow copies of volume D: are at risk of being deleted." |
| 19:03:20 | `Volsnap/35` | "The shadow copies of volume **D:** were aborted because the shadow copy storage failed to grow." |

So D: genuinely hit zero free for ~2.5 minutes while VSS grew a diff area, and
then recovered tens of GB the moment Windows discarded the shadow copies. The
`DestinationSpaceMonitor` sweep (every 30 s, threshold 1 GB) sampled the drive
inside that window and warned, correctly. Ruled out along the way, for the record:

* **Not a disk quota.** `GetDiskFreeSpaceEx` returns `lpFreeBytesAvailable ==
  lpTotalNumberOfFreeBytes` on D: (`tools\freespace_probe.py`), so the number the
  monitor uses (`DriveInfo.AvailableFreeSpace`) is the same one Explorer shows.
* **Not a misclassified error.** `BackupErrorClassifier.Classify` maps
  `DirectoryNotFoundException` (HResult 3) to `NotFound`, never to `DiskFull`; and
  the message wording exists only in `DestinationSpaceMonitor`.
* **Not the wrong volume.** `mountvol` confirms the set's stored
  `DestinationVolumeId` is D:, and `tools\destinfo.py` replays the whole
  resolve-and-measure path per set.

**The two real defects.**

1. **No debounce.** One low sample armed a one-shot modal, so a dip that Windows
   fixes by itself is enough to interrupt the user.
2. **No re-check at display time, and no timestamp.** The alert is raised on a
   pool thread and shown via `Dispatcher.BeginInvoke`, and the box is *owner-less*
   — it can sit unnoticed behind another window (this is the same dialog blamed
   in the MSI-1611 entry below for blocking a graceful shutdown). Read an hour
   later, "is full" in the present tense is simply false.

**Fix (v1.0.54).**

* `DestinationSpaceMonitor.ConsecutiveLowSweepsBeforeAlert` (default **3**, i.e.
  ~90 s at the GUI's 30 s cadence) — a per-root streak counter, reset by the first
  reading at or above the threshold, and discarded outright if a sweep can't read
  the drive at all (so an unplug can't silently complete a streak).
* `DestinationFull` now carries a `DestinationFullAlert` record (set name, root,
  free bytes, `ObservedAt`) instead of a bare string, and its `Message` reads
  *"…which ran out of space at 7:01 PM (312 MB free)"* — past tense, timestamped.
* `DestinationSpaceMonitor.IsStillFull(root)` re-samples the drive; `App.xaml.cs`
  calls it inside the `BeginInvoke` and drops the dialog if the drive recovered.
* The per-row status (`StatusUpdated`) is deliberately left **undebounced** — it's
  a live readout, not an interruption, so it should track every sample.
* The sweep was restructured into three passes so each distinct drive root is
  queried **once** per sweep rather than once per set sharing it (previously two
  sets on one drive meant two `DriveInfo` queries, and would have double-counted
  the streak).
* Free-space querying is now injectable (`Func<string, long?>` constructor
  parameter, defaulting to `DriveInfo`), because none of the above can be tested
  against a live disk.

**What actually filled D: — for the record, since this will recur.** Nothing wrote
38 GB of files. **CrashPlan held a VSS snapshot of D: open for hours, and D: is a
high-churn volume, so the copy-on-write diff area ate the free space.**

* `Application` log, `VSS/8231`: *"Snapshot creation initiated for Snapshot Set
  {18223c46-…}. Process command line: "C:\Program Files\CrashPlan\CrashPlanService.exe""*
  at **13:16**, and no further snapshot-creation event before Volsnap aborted at
  19:03 — so that one snapshot was live for ~5h47m.
* CrashPlan's own `history.log.0` shows the run it belonged to started **16:31**
  and did not stop until **19:46** (`3h:14m:26s`, "Reason for stopping backup: The
  manifest requires validation"), with archive maintenance finishing at 19:46.

**The snapshot was *leaked*, not merely long-lived — this is a CrashPlan bug, and
it is reproducible.** CrashPlan normally cycles VSS every few minutes: `VSS open`
→ `OPEN VSS` → `CLOSE VSS`. Its `service.log.0` shows the cycle breaking:

```
12:33:42  CLOSE VSS                                        <-- last close, ever
12:34:42  VSS open TIMED OUT after 60000ms; abandoning JNA call
12:34:56  [OpenWatchdog] OPEN VSS                          <-- opened anyway
13:17:56  VSS open TIMED OUT after 60002ms; abandoning JNA call
13:18:42  [OpenWatchdog] VSS shadow created, C/D/E/F/I/J
13:18:42  [OpenWatchdog] OPEN VSS                          <-- nobody owns this
```

There is a race between CrashPlan's **60-second timeout** on the VSS open and the
`OpenWatchdog` thread that completes that open regardless. The requesting thread
gives up ("abandoning JNA call") and moves on, so nothing ever calls close — but
the shadow copy exists. It then lives until Volsnap destroys it: **13:18:42 →
19:03:20, 5h45m.** The tell is that opens exceed closes by exactly the timeout
count, in every log file:

```
service.log.0    opens=2    closes=1    timeouts=2    leaked=1
service.log.1    opens=7    closes=6    timeouts=7    leaked=1
service.log.2    opens=1    closes=1    timeouts=1    leaked=0
```

**Why the open times out:** the snapshot set spans **every mounted volume**, and
freezing/thawing that many — two of them USB (I: a 6 TB HDD, J: a 2 TB SSD) —
takes longer than 60 s.

**It is not driven by the backup selection**, which was checked and is a dead end:
I: and J: are *not* selected in CrashPlan, yet every open requests them anyway —

```
VSS open: trigger=D:\limnoria\logs\messages.log, volumes=C:\,E:\,D:\,G:\,F:\,I:\,J:\, timeoutMs=60000
```

Note `G:\` in that list: it does not exist. `Get-Volume` reports only C, D, E, F,
H, I, J, while `HKLM\SYSTEM\MountedDevices` still holds stale `\DosDevices\`
entries for G:, K: and L:. CrashPlan enumerates drive letters, not the selection —
which is why `IsVolumeSupported(G:\) failed … Volume G:\ not supported` precedes
every open. (G: is correctly dropped from the resulting set — the `VSS shadow
created` lines cover C/D/E/F/I/J only — so the phantom letter is noise, not the
hang. The hang is the six real volumes.)

CrashPlan does have self-protection —
`DISABLING VSS for drive D:\ for the remainder of this session (hangs on this
drive: 5)` — but it is per-session, and the counter resets when the service
restarts. It restarted at 13:13 on 08/15 (`CrashPlan started, version 12.0.0`) and
leaked the fatal snapshot five minutes later.
* While a snapshot is live, every block **overwritten** on the volume has its old
  contents copied into `D:\System Volume Information`.

**Careful with the units here — this is where a first pass went wrong.** Lithic's
per-set catalogs record 15.3 GB of file *versions* on D: between 13:16 and 19:03,
and it is tempting to read that as diff-area growth. It is not. Lithic re-copies a
whole file whenever its mtime moves, so a 403 MB log that gained 30 KB is recorded
as another 403 MB version — while costing a shadow copy **nothing**, because
appends land in newly allocated clusters that have no prior contents to preserve.
`catalog_writes.py --cow` separates the two by walking each file's versions in
order (grew ⇒ append; same size or smaller ⇒ in-place rewrite):

```
appended (free to a snapshot):      0.025 GB across 1,207 files
rewritten in place (costs CoW):     2.025 GB across   711 files

  1073.7 MB  D:\visual studio projects\os-lane-a\rootfs.ext4
   194.8 MB  D:\visual studio projects\qtpyrc\me\history.db
   193.6 MB  D:\youtube\...\redcup_s2\model.pth
    81.0 MB  D:\visual studio projects\qtpyrc\me\history.db-wal
    80.0 MB  D:\visual studio projects\irc bouncer\Wicket.log.1
```

So `D:\limnoria\logs\messages.log` — the apparent worst offender by raw version
bytes, at 7.66 GB — drops out of the CoW ranking **entirely**. It is append-only
(sizes grow monotonically: 403,016,517 → 403,265,514 over 14 versions), and it has
been excluded from CrashPlan since 08/13 anyway (`backup_files.log.0` covers
08/14 15:54 → 08/15 21:15 with zero hits). Neither fact had anything to do with
the outage.

**And 2.0 GB still does not explain ~40 GB, which is the real finding:** the bulk
of the diff-area growth was churn the catalog **cannot see**. Two blind spots, both
material on this volume:

1. **Delete-then-reallocate.** Clusters freed by deleting a file still belong to
   the live snapshot; when NTFS hands them to a new file, the old contents must be
   copied out first. Builds, `obj\`/`bin\`, `__pycache__`, git repacks and QEMU
   image rebuilds do this constantly, and it costs exactly as much as an in-place
   rewrite while looking like "new files" to every file-level tool.
2. **Files Lithic doesn't back up at all** — anything excluded from every set never
   appears in a catalog, so it contributes zero to the estimate above regardless of
   how much it writes.

D: runs three SlateOS worktrees (`os-lane-a/b/c`) building and booting QEMU images,
which is precisely that kind of churn. Closing the gap properly needs the **USN
journal** (`fsutil usn readjournal D:`), which is the only record that sees creates
and deletes rather than surviving files — but it requires **elevation**, and D:'s
journal is capped at 32 MB and wraps (which is also why Lithic logs recurring
"USN journal continuity lost" warnings). Nothing here was worth an elevated prompt
once the cause was identified; if this recurs, that is the measurement to take.

That is why free space "varies widely quickly" on D: and why it recovered on its
own: Volsnap deleted the shadow copies at 19:03:20 and handed the entire diff area
back at once. D: read 45.6 GB free during the investigation and **76.7 GB** an hour
later, with no deletions in between.

**Lithic did not cause this and cannot see it.** Lithic never calls VSS — grep for
"shadow" in the source hits only `BackupOrchestrator`'s disc-session *version*
shadowing, which is unrelated. Lithic is a *victim* here (its destination happened
to be on the squeezed volume) and, ironically, also a *contributor* to the churn
that the snapshot had to preserve. The durable mitigation is outside Lithic, in
priority order:

1. **Move D:'s diff area onto another volume** (elevated, one-off). A shadow copy's
   diff area does *not* have to live on the volume it protects — for any non-system
   volume it can be redirected, which makes D:'s free space structurally immune to
   snapshots of D: no matter how much churn there is:

   **`vssadmin add shadowstorage` does not exist on client Windows** — on Windows
   11 Pro vssadmin offers only `Delete Shadows`, the `List` verbs and
   `Resize ShadowStorage`, and `resize` cannot create an association that does not
   exist yet. The capability is still there, just not through vssadmin: the WMI
   method it wraps, `Win32_ShadowStorage.Create(Volume, DiffVolume, MaxSpace)`, is
   present on the client SKU. `tools\vss-limit.ps1` drives it (and falls back to
   `vssadmin resize` when an association already exists):

   ```
   .\vss-limit.ps1 -For D: -On E: -MaxSizeGB 100    # redirect and cap
   .\vss-limit.ps1 -For D: -MaxSizeGB 20            # cap in place
   .\vss-limit.ps1                                  # report only
   ```

   E: is NTFS with **600 GB free of 931 GB**, versus D:'s 82 GB — so it can absorb
   a leak that D: cannot. Both volumes must be NTFS (they are) and D: must not be
   the system volume (it isn't). Two caveats: redirecting deletes any existing
   shadow copies on D: (there are none), and copy-on-write traffic for D: now lands
   on E:, so a heavy overwrite burst on D: costs I/O on E: while a snapshot is
   live. Keep the `maxsize` — redirected *and* unbounded just moves which volume
   gets eaten.
2. **Or just cap it in place**, if the extra I/O on E: is unwelcome:
   `.\vss-limit.ps1 -For D: -MaxSizeGB 20`.
   Before the fix D: was effectively unbounded, so a leaked snapshot could take the
   whole volume. With a cap, Volsnap aborts the snapshot at the limit (the
   `Volsnap/24`/`35` pair still appears in the log) and free space never craters. It costs CrashPlan a retried backup;
   its run was already being interrupted anyway. Setting `maxsize` to the 320 MB
   minimum effectively opts D: out of being snapshotted at all, at the cost of
   CrashPlan never capturing an open file on D:.
2. **Turn off open-file backup in CrashPlan** (Device Settings → Backup → Advanced
   → "back up open files"). If VSS never opens, it cannot leak. The cost is that
   CrashPlan skips locked files — tolerable here, since D: is already covered by
   two Lithic sets. This is the only setting-level change that addresses the leak
   itself; note it could not be verified from `C:\ProgramData\CrashPlan\conf`,
   which is ACL'd against the interactive user.
3. **Reclaim immediately when a leak is detected**, rather than waiting for Volsnap
   to hit the wall: `vssadmin delete shadows /for=D: /oldest` (elevated). Pair it
   with the stale-snapshot check in `tools\lowdisk-events.ps1`.
4. **Move the churn** — but note the goal is *headroom*, not escaping snapshots.
   Every mounted volume gets snapshotted (see above), so there is nowhere
   "unsnapshotted" to put `os-lane-*`. Relocating them to E: would still work,
   because E:'s 600 GB can absorb the diff area that D:'s 82 GB cannot — but
   option 1 achieves the same thing without moving anything, so this is only worth
   it for other reasons.

**Ruled out: deselecting volumes in CrashPlan.** See above — the snapshot set is
built from enumerated drive letters, not the backup selection, so I: and J: are
snapshotted despite not being selected. Nothing in CrashPlan's file selection
shrinks the snapshot set.

**Ruled out: finding a volume that isn't snapshotted.** There isn't one, for the
same reason. Any volume that is mounted when CrashPlan opens VSS is in the set.

What does **not** work, for the record:

* **Excluding files from CrashPlan.** The diff area is a volume-level, block-level
  mechanism — once a snapshot of D: exists, every overwrite anywhere on D: is
  preserved whether or not CrashPlan reads that file. Exclusions only save upload
  bandwidth. (`messages.log` had been excluded since 08/13 and the outage happened
  anyway.)
* **Telling VSS to ignore certain files.** VSS has no concept of a file; it
  preserves blocks. `HKLM\SYSTEM\CurrentControlSet\Control\BackupRestore\FilesNotToSnapshot`
  exists but only asks *requesters* to delete listed paths from a snapshot after it
  is created — it is honored by some requesters and not others, and it does not
  reduce copy-on-write for the volume.

The in-app
mitigation is the debounce above, which is exactly the right shape for this failure
mode — the outage is real but self-healing, and lasted ~2.5 min against a ~90 s
debounce, which is close enough that a longer streak may be worth considering if it
recurs.

**Diagnostics added** (all unelevated — `fsutil usn readjournal` and `vssadmin`
both need elevation, so none of them use it):

| Tool | Answers |
|---|---|
| `tools\lowdisk-events.ps1` | did a volume run out, and *who* requested the snapshot (Volsnap 24/35 + VSS 8231 + `Win32_ShadowCopy`/`Win32_ShadowStorage`). Also flags shadow copies older than 2 h as leaked, an unbounded diff area, and CrashPlan's opens-minus-closes — run it *before* a volume fills, not after |
| `tools\catalog_writes.py` | what was rewritten on a volume in a window, per Lithic's own catalog — survives the file being deleted afterwards, which an mtime walk does not. `--cow` splits appends from in-place rewrites, which is the difference between "Lithic re-copied it" and "a shadow copy paid for it" |
| `tools\write_burst.py` | same question from the filesystem's mtimes, for volumes Lithic doesn't back up |
| `tools\freespace_probe.py` | quota-aware vs total free bytes, straight from `GetDiskFreeSpaceExW` |
| `tools\destinfo.py` | replays the per-set resolve-and-measure path (GUID → mount point → root → free) |
| `tools\vss-limit.ps1` | reports diff-area associations, and (elevated) caps or relocates one via `Win32_ShadowStorage.Create` — the client-Windows substitute for `vssadmin add shadowstorage` |

**Methodology warning, learned the hard way: `Win32_ShadowCopy` and
`Win32_ShadowStorage` throw `Initialization failure` for a non-admin — they do not
return an empty set.** Both scripts originally queried them with
`-ErrorAction SilentlyContinue`, which rendered "you are not allowed to look" as a
confident `(none)`. That is the exact inversion of the truth, and it is worse than
no output at all in a script whose purpose is to report whether a diff area is
capped. Two claims made during this investigation rested on it and were withdrawn:
that no shadow copies existed after the abort, and that no volume had an allocated
diff area. (The first conclusion survives anyway — but on the `Volsnap/35` event
*"the shadow copies of volume D: were aborted"*, which is real evidence, not on the
empty readout.) Both scripts now distinguish `CANNOT READ` from genuinely empty.
Anything reading these classes must be run **elevated** to be believed.

Note `lowdisk-events.ps1`'s provider filter is anchored and spells out
`Microsoft-Windows-Backup` rather than matching a bare `Backup` — the Worker logs
under provider `LithicBackup.Worker`, and an unanchored match buries the two
Volsnap lines that matter under hundreds of our own entries.

**Regression guard:** `tools\dest_space_test` — 22 assertions driving the monitor
with a scripted free-space sequence: transient dip stays silent, sustained outage
alerts exactly once, the message is timestamped, `IsStillFull` flips on recovery,
the alert re-arms after a genuine recovery, interactive sets never raise the modal
(but their row status still shows full), and an unreadable sweep restarts the
streak. `dotnet run --project tools/dest_space_test/dest_space_test.csproj`.

**Left open (a separate gap, not this bug): a continuous set whose destination
*folder* has been deleted is not reported.** Set 12 "test backup" points at
`D:\visual studio projects\backup\test_out`, which **does not exist** (deleted
around 2026-06-13; only `test_out_new` remains). `DestinationResolver.Resolve`
reports `IsConnected: true` because the *volume* is mounted, so the set shows an
ordinary healthy destination while nothing ever backs up. That is exactly the
silent-failure class this monitor exists to catch, so the monitor should grow a
distinct "destination folder missing" status alongside "full" — checking
`Directory.Exists(resolution.LivePath)`, but *not* treating it as an error for a
set that has never run, where the backup would create the folder itself.

## FIXED: Error 1611 — the shutdown custom action never executed a single line, because SfxCA could not load it (2026-08-16)

**Symptom.** Installing 1.0.55 over 1.0.53 failed with the same "setup was unable
to automatically close all requested applications" dialog, even though 1.0.53
contains both the GUI listener *and* the Worker listener that were supposed to have
finished this off. The user's instinct was right: *"I think it might be referring to
the open LithicBackup window; I may not have this problem when there's no window
open."*

**Root cause: the managed custom action was never loaded, so it never ran.** From
the verbose MSI log of the failing install:

```
SFXCA: Binding to CLR version v2.0.50727
Calling custom action LithicBackup.CustomActions!...CustomActions.SignalLithicShutdown
Error: could not load custom action class ... from assembly: LithicBackup.CustomActions
System.BadImageFormatException: Could not load file or assembly
  'LithicBackup.CustomActions' or one of its dependencies. This assembly is built
  by a runtime newer than the currently loaded runtime and cannot be loaded.
CustomAction SignalLithicShutdown returned actual error code 1603 but will be
  translated to success due to continue marking
```

`SfxCA.dll` — the native stub `MakeSfxCA` wraps around a DTF action — must choose a
CLR version *before* it can load any managed code, and it cannot infer it from the
assembly. Its only input is a file named exactly **`CustomAction.config`** unpacked
beside the assembly. This project never had one, so SfxCA fell back to its legacy
default, **CLR v2.0.50727**, and loading the `net472` assembly threw
`BadImageFormatException` every single time.

`SignalLithicShutdown` therefore **never executed a single line** — not in 1.0.55,
not in 1.0.53, not since the mechanism was introduced in 1.0.11. The whole
machinery was dead on arrival. And it was *invisible*, because the action is
authored `Return="ignore"`: Windows Installer dutifully logged "returned actual
error code 1603 but will be translated to success due to continue marking" and
carried straight on to `InstallValidate`, which raised the very 1611 the action
existed to prevent. Every previous occurrence got misattributed to the "bootstrap
caveat" (the running build predates the listener), which is why it survived so many
rounds of fixing.

**The fix is one file:** `installer\CustomActions\CustomAction.config`, packed via a
`<Content>` item in the `.csproj`, containing
`<supportedRuntime version="v4.0" />` plus
`useLegacyV2RuntimeActivationPolicy="true"` (SfxCA activates the runtime through the
legacy `CorBindToRuntimeEx` path, which refuses a v4 request without that flag).
Verified by the `.CA.rsp` listing the config, and by the action actually logging on
the next install.

**Secondary issue, fixed as well: the app was running elevated when it had no
business being.** `LithicBackup.exe`'s manifest is `asInvoker` and the Start-menu
shortcut does not request elevation, yet the running GUI measured **High integrity
(S-1-16-12288)**. It inherited that from the installer: the in-app updater launched
`msiexec` with `Verb = "runas"`, making the *client* process elevated, and the
wizard's "Launch Lithic Backup" exit checkbox (ticked by default) starts the GUI
from that same elevated client, which then stays elevated for its whole lifetime.
That matters because Restart Manager — the fallback when the handshake misses — is
driven from an unelevated client and is blocked by **UIPI** from closing a
High-integrity window. So the two faults composed: with the action dead, RM was the
only remaining mechanism, and elevation disabled RM too. `Verb = "runas"` is gone
(`MainViewModel.DownloadUpdateAsync`); Windows Installer still elevates itself at
`InstallInitialize`, so the user sees the same single UAC prompt.

### A wrong diagnosis that got as far as being committed — worth recording

Before the log was read carefully, the failure was attributed to **kernel-object
session namespaces**: the theory was that `SignalLithicShutdown`, living in the
`InstallExecuteSequence`, runs in the `msiexec /V` *server* process as LocalSystem
in **session 0**, and so could never see the GUI's session-local
`LithicBackup.Shutdown` in `\Sessions\1\BaseNamedObjects\`. It is a tidy story, it
explains the symptom perfectly, and it is **false**. Once the action could actually
run, the first thing it logged was:

```
SignalLithicShutdown: running as 'LOGOPLEX3\inhah' in process rundll32 (pid 72736), session 1.
```

It runs **impersonated as the invoking user, in the user's own session** — a
*remote* custom action hosted in `rundll32`, exactly as the original comments in
this repo had always claimed. Those comments were rewritten to assert the opposite,
and had to be rewritten back. Two lessons:

- **A theory that explains the symptom is not evidence.** The session-0 story was
  built from `Win32_Process` session IDs of the *msiexec* processes, which say
  nothing about where a remote CA is hosted. The one measurement that would have
  settled it — having the action log its own account and session — was added as an
  afterthought and immediately refuted the theory it was added to support.
- **When a mechanism is best-effort and swallows its own errors, make it say what
  it did.** `Return="ignore"` plus a caught `WaitHandleCannotBeOpenedException`
  made *total failure to load* indistinguishable from *nothing was running*. That
  ambiguity is what hid a dead custom action for 45 releases.

### What was kept from the wrong turn

The multi-name lookup added while chasing the session theory is retained, because
it is genuinely useful even though the premise was wrong. `SignalGui` now tries, in
order: `Global\LithicBackup.Shutdown` → `Session\<n>\LithicBackup.Shutdown` for the
session of each running GUI process → the bare session-local name.

- The `Session\<n>\` form is what **actually fired** on the verified 1.0.53 → 1.0.56
  upgrade, because a 1.0.53 GUI does not publish the `Global\` name. It resolves
  against another session's object directory whatever session the caller is in, so
  it also covers a genuine system-context deployment (SCCM and friends), where the
  action *would* run as SYSTEM in session 0.
- It means the fix is **retroactive**: it works against GUIs that predate it, rather
  than only from the upgrade after the one that delivers it.

**Also measured, and contrary to what was briefly documented:** an ordinary
*unelevated* interactive process **can** create `Global\` names on Windows 11 —
verified directly (`whoami /priv` shows no `SeCreateGlobalPrivilege` in the filtered
token, yet `Global\LithicProbeTest` was created successfully, and an unelevated
1.0.56 GUI publishes all three names). Any claim that the `Global\` name is
available only to elevated instances is wrong.

**Verified end to end:**

- Isolated handshake test, no installer and nobody touching the window: GUI launched,
  `Session\1\LithicBackup.Shutdown` set at 01:44:39, **GUI exited by itself at
  01:44:42** with exit code 0.
- Real upgrade 1.0.53 → 1.0.56 over a running GUI: action signalled the GUI, logged
  `GUI is not running; its files are free to replace`, and the install finished with
  `Installation success or error status: 0`.

## FIXED: the Worker's shutdown listener was never registered while the service was running (2026-08-16)

**Found because the custom action could finally report.** On the first upgrade where
`SignalLithicShutdown` actually ran (see the entry above), it logged:

```
SignalLithicShutdown: no listener on 'Global\LithicBackup.Worker.Shutdown'.
SignalLithicShutdown: Worker still running after wait; deferring to Installer file-in-use handling.
```

…even though the Worker was running and `ShutdownSignalListener` was registered as a
hosted service. So the Worker half of the handshake was dead too, for an unrelated
reason, and had been hidden behind the dead custom action.

**Root cause: a hosted service that does not hand control back starves every hosted
service after it.** `BackupWorker` is a `BackgroundService`.
`BackgroundService.StartAsync` does not *await* `ExecuteAsync` — but it does have to
*call* it, and if the body runs synchronously (this one is dominated by synchronous
file I/O and awaits that complete synchronously) the call does not return until the
first genuinely-incomplete await. `Host.StartAsync` starts hosted services
**sequentially**, so `ShutdownSignalListener.StartAsync` was never reached and the
`Global\` event was never created.

The worker log shows the signature unmistakably — startup completing at the instant
of shutdown, thirteen minutes after the process began:

```
01:23:37.846  LithicBackup Worker started.          <- ExecuteAsync entered
   ... a full backup runs, on the startup path ...
01:36:42.718  Application is shutting down...
01:36:42.755  LithicBackup Worker stopped.
01:36:42.771  Installer shutdown listener registered on "Global\...".   <- only now
01:36:42.782  Application started.                                      <- only now
```

**Fix (v1.0.56), two independent parts, both wanted:**

1. `await Task.Yield();` as the first statement of `BackupWorker.ExecuteAsync`, which
   forces an asynchronous continuation so the method returns to the host immediately
   and the loop resumes on a thread-pool thread. This is the actual bug fix.
2. `ShutdownSignalListener` is now registered **before** `BackupWorker` in
   `Program.cs`. Cheap, must-always-exist services belong ahead of heavy ones, so the
   handshake cannot be starved again if some future hosted service reintroduces a
   stall. (Stop order reverses, so the listener now stops last — which is preferable
   anyway, and its `StopAsync` is a no-op.)

**Watch for the recurrence:** any verbose MSI log line reading `no listener on
'Global\LithicBackup.Worker.Shutdown'` while the service is running means startup is
being blocked again. Check hosted-service order and the startup path, not
`ShutdownSignalListener`.

## FIXED: "Unable to automatically close all requested applications" (error 1611) — the *Worker service* was never closed before the file-in-use check (2026-08-15)

**Symptom.** Installing 1.0.52 over 1.0.51 failed with:

> The setup was unable to automatically close all requested applications. Please
> ensure that the applications holding files in use are closed before continuing
> with the installation.

The GUI was not the problem — that had been solved in 1.0.4x by the
`SignalLithicGuiShutdown` custom action. The **Worker service** was.

**Root cause: sequencing.** Dumped straight out of the built MSI
(`installer\dump-seq.ps1`, added with this fix):

| Seq | Action | |
|---:|---|---|
| 1399 | `SignalLithicGuiShutdown` | closed the **GUI** only |
| **1400** | **`InstallValidate`** | **file-in-use check — 1611 originates here** |
| 1500 | `InstallInitialize` | UAC elevation happens here |
| 1900 | `StopServices` | `<ServiceControl Stop="both">` ran here — **500 steps too late** |

At 1400 the service is still up, still holding `LithicBackup.Worker.exe` and
every self-contained DLL it loaded out of `C:\Program Files\Lithic Backup\`.
Restart Manager sees them, tries to close them, and fails.

`Package.wxs` carried a comment asserting the opposite — *"the elevated installer
stops the service itself (via SCM) before touching files, so its exe is never
locked"* — and `CustomAction.cs` matched it: *"the Worker service is handled
separately via ServiceControl/StopServices."* Both were wrong, and had been since
the `ServiceControl` element was written. Both are corrected.

**Why it couldn't just stop the service there.** Everything before
`InstallInitialize` runs in the *unelevated* client process at the invoking user's
Medium integrity for a double-clicked per-machine MSI. From there, SCM-stopping a
LocalSystem service is Access Denied — the same integrity wall that made
*terminating* an elevated GUI impossible, which is what the signal design was
invented for in the first place.

**Fix — three layers, because each covers a case the others can't.**

1. **Worker listens for a shutdown request** —
   `src\LithicBackup.Worker\ShutdownSignalListener.cs`, an `IHostedService` that
   creates `Global\LithicBackup.Worker.Shutdown` via `EventWaitHandleAcl.Create`
   with an Authenticated Users → `Modify | Synchronize` ACE, and on signal calls
   `IHostApplicationLifetime.StopApplication()`. `Global\` because the service is
   in session 0 while the custom action is in the interactive session; the DACL
   because the signaller is Medium integrity. A process can always shut *itself*
   down whatever its integrity level, so no elevation is needed. Backed by a
   20-second watchdog thread (`Environment.Exit(0)`) so a backup in flight cannot
   leave the installer waiting — aborting mid-run is safe by design (orphan
   destination writes are removed by the reconcile pass, uncommitted catalog
   transactions are rolled back by the WAL).
2. **Custom action signals both** — `SignalLithicGuiShutdown` is renamed
   `SignalLithicShutdown` and now also (a) tries `ServiceController.Stop()`, which
   succeeds whenever the MSI was launched already-elevated, (b) signals the
   Worker's event as the no-privilege fallback, and (c) waits for the GUI and the
   Worker **concurrently** (25 s total, not per-process).
3. **In-app updater launches the MSI elevated** —
   `MainViewModel.DownloadUpdateAsync` now starts `msiexec /i "<path>"` with
   `Verb = "runas"` instead of ShellExecute-ing the package. That makes the client
   process elevated, so layer (2)'s SCM stop simply succeeds — which is what makes
   the *in-app* upgrade path safe even against an old Worker with no listener. It
   must be `msiexec.exe`, not the `.msi`: Windows registers no `runas` verb for the
   `.msi` file type.

`<ServiceControl Stop="both">` is kept — it still holds the service down for the
duration of the file transfer and unregisters it on uninstall. It just isn't what
passes the check, and the comment now says so.

**Bootstrap caveat (same shape as the GUI's, in 1.0.4x).** An upgrade can only
signal a listener the **already-installed** build contains. 1.0.51/1.0.52 have no
Worker listener, so upgrading *from* them by double-clicking the MSI still hits
1611 unless the service is stopped first. Ways through, once only:

- upgrade from inside the app (Help → Check for Updates) — layer 3 elevates, so
  layer 2's SCM stop works regardless of the old build; or
- run the MSI from an elevated prompt: `msiexec /i LithicBackup-1.0.53-x64.msi`; or
- `sc stop "Lithic Backup"` from an admin prompt, then double-click.

From 1.0.53 onward the plain double-click works unaided.

**Regression guard.** `installer\dump-seq.ps1` dumps `InstallExecuteSequence` and
`CustomAction` from a built MSI. Run it after touching `Package.wxs` and confirm
`SignalLithicShutdown` still sits immediately before `InstallValidate` — that
ordering *is* the fix, and nothing in the build fails if it silently regresses.

---

## FIXED: Worker service pegged a CPU core, part 3 — the two remaining whole-set scans (2026-08-15)

**Measured, after installing the part-2 fix (v1.0.51).** The user reinstalled and
the Worker was still at **96.7% of a core** — 167.0 MB/s reads, 42,616 read ops/s,
0.83 MB/s writes, 2,128 MB working set. Part 2 *did* help (from 444.6 MB/s /
108,549 ops/s / 6,149 MB), but it did not stop the pegging.

**How the remaining cost was found.** The Worker log makes it obvious once you
read the timestamps rather than the messages:

```
02:28:53.179  j:  1 changed file(s).
02:29:13.625  j:  10561536 bytes written.     <- 20.4 s
02:26:06.548  j:  2 changed file(s).
02:26:25.328  j:  15176 bytes written.        <- 18.8 s, for 15 KB
```

Every pass that backs up *anything* costs **19–22 s regardless of how many bytes
it writes** — a fixed cost, two sets back to back, so the Worker never idles.
(Passes where nothing needed backing up now return in <100 ms — that part of the
part-2 fix works.)

**The two culprits, both in `DirectoryBackupService.ExecuteAsync`, timed on a
consistent snapshot of the real 2.35M-row / 2.3 GB `set-11.db`:**

| Call | What it did | Cost |
|---|---|---|
| `GetActivePlainContentSizesAsync` (step 5c size pre-check) | `SELECT DISTINCT SizeBytes` over every active plain row — full index scan + temp B-tree, returning **252,289 sizes** | **6.58 s** |
| `VersionRetentionService.ComputeRetentionAsync` → `GetAllFilesForBackupSetAsync` | `SELECT f.*` for the **entire set**, ordered, then materialised into 2.35M `FileRecord` objects | **10.36 s** (SQL alone) |

Both ran on every pass, per set. Both were answering a question about the 1–3
files actually being backed up. Confirmed active on the user's real sets:
`EnableFileDeduplication=true` + block dedup off makes the size pre-check live,
and non-empty `RetentionTiers` makes the retention pass live.

**Fix.**

1. **Size pre-check** — new `GetActivePlainSizesPresentAsync(setId, sizes)` probes
   only the candidate sizes, backed by a new partial index
   `IX_Files_ActivePlain_Size ON Files(SizeBytes, DiscId)` whose `WHERE` is exactly
   the "active plain content" predicate, so a probe seeks straight to matching rows.
   The whole-set form is kept for `DedupSizeEstimator`, which genuinely wants the
   whole distribution.
2. **Retention** — new `ComputeRetentionAsync(..., IReadOnlyCollection<string>? pathScope, ...)`
   overload. Retention is computed per source path from that path's own version rows
   and the clock, with no cross-path state, so evaluating a subset is exact for that
   subset. Targeted/continuous backups pass the paths they just wrote
   (`ExecuteAsync(..., scopeRetentionToBackedUpFiles: true)`); full backups pass null
   and still sweep everything.

**Deliberate trade in (2).** Retention is partly age-driven, so an untouched path
can drift into a stricter tier purely by the passage of time. Scoped retention
won't notice that until the next *full* backup. What must not be deferred — a path
over quota *because this run just added a version to it* — is always in scope, by
construction.

**Verification** (no test project exists; done by differential test against the
live-snapshot ground truth):

| Query plan | Result |
|---|---|
| size probe | `SEARCH f USING INDEX IX_Files_ActivePlain_Size (SizeBytes=?)` |
| per-path fetch | `SEARCH f USING INDEX IX_Files_SourcePath_NoCase (SourcePath=?)` |

| Differential test | Probes | Mismatches |
|---|---|---|
| size probe vs whole-set `DISTINCT` (3,000 present + 1,003 absent) | 4,003 | **0** |
| per-path fetch vs whole-set grouping (8,000 as-stored + 1,000 ASCII-uppercased) | 9,000 | **0** |

| Per-pass catalog cost, 1 changed file | Before | After |
|---|---|---|
| size pre-check | 6.58 s | ~25 µs |
| retention load | 10.36 s | ~69 µs |
| **total** | **~17 s** | **~0.1 ms** |

New index costs **+23 MB** on the 2.3 GB database and **2.6 s** to build once
(auto-applied — `SetSchema.sql` is all `CREATE ... IF NOT EXISTS` and runs on
every set-DB open).

> **Method note, again.** Parts 1 and 2 were each declared plausible on the
> strength of the one query being looked at, and each time the Worker was still
> pegged afterwards. The only thing that actually located the cost this time was
> reading the *elapsed time between log lines* in the running Worker and then
> timing every whole-set query on a snapshot. Do that first, next time.

## TECH DEBT: `COLLATE NOCASE` (ASCII-only) vs `StringComparer.OrdinalIgnoreCase` (Unicode-aware)

Noticed while differential-testing the retention scoping above. SQLite's `NOCASE`
collation folds **only ASCII A–Z**; .NET's `StringComparer.OrdinalIgnoreCase`
folds the full Unicode range. On the real `set-11.db`, **42,131** distinct source
paths contain non-ASCII characters (e.g.
`d:\manuals\hoover uh74110_files\Ảnh chụp màn hình ….png`), and **197** of them
differ between the two foldings.

Consequence: a path whose casing changed *in a non-ASCII character* between
backups would be treated as the same path by the in-memory grouping but as a
different path by every indexed lookup (`GetLatestVersionInfoForPathsAsync`,
`GetFileRecordByPathAndVersionAsync`, `GetFileRecordsByPathAsync`, and now the
scoped retention fetch) — it would be re-backed-up as a new file rather than a new
version. This is **pre-existing** (it arrived with `IX_Files_SourcePath_NoCase` in
v1.0.49) and is not introduced by the retention scoping; NTFS also does not
normally change the case of an existing name, so it has likely never fired.

Proper fix: store a normalised (e.g. `ToLowerInvariant`) `SourcePathKey` column,
index that with BINARY collation, and match on it — removing the dependence on
SQLite's collation semantics entirely. Until then, do not assume the two agree.

## FIXED: Backing up `$Extend` — files that were being DELETED, at paths no one can see (2026-08-15)

**Symptom (as reported).** "`C:\$Extend` isn't showing up in my view of `C:\` in
Lithic to exclude it, so Lithic must have detected it back when C: was on
auto-include-new, but can't detect it for the backup set modify treeview."

**What it actually was.** Much worse than an invisible tree node. `\$Extend\$Deleted`
is NTFS's holding area for files deleted with POSIX semantics or deleted while a
handle is still open — a file is moved there **because it is being deleted**.
LithicBackup was backing that area up. Measured in the live catalogs:

| Set | Paths under `$Extend` | Stored versions | Size |
|---|---|---|---|
| set-4 | 140 | 145 | **1.12 GB** |
| set-11 | 548 | 805 | **3.09 GB** |

~4.2 GB of data the user had explicitly thrown away, stored under opaque
file-ID names, and re-stored on every recurrence: Windows Defender's 140.5 MB
`mpasbase.vdm` appeared **8 separate times** in set-11 (it is deleted and
replaced on every signature update). Confirmed no *live* path was hijacked — e.g.
`D:\visual studio projects\keynote\Output\Dcu\kn_Main.dcu` still has its own
active v13/v14 records alongside the junk `$Extend` copies.

**Cause — two discovery mechanisms that see different filesystems.**

- **Directory enumeration** (source-selection treeview + full scan) uses
  `DirectoryInfo.EnumerateDirectories`. NTFS **never** reports its metadata
  entries there. `C:\$Extend` isn't hidden or access-denied, it is *absent*.
  (The treeview does show hidden/system entries, which is why the usual
  suspects weren't the answer.)
- **The USN change journal**, which continuous backup reads, reports records for
  those entries **by name**, yielding a real, openable path like
  `C:\$Extend\$Deleted\001400000008DD22385A431F\mpasbase.vdm`.

So continuous backup could reach paths the GUI could never display, select, or
exclude. Auto-include-new was a red herring — no enumeration ever "found"
`$Extend`; the USN journal handed it over directly.

**Full inventory of invisible-but-included paths** (what the user asked for —
every catalog path whose top-level component is not enumerable on disk):

| Set | Path | Active files | Verdict |
|---|---|---|---|
| set-4 | `C:\$Extend` | 5 | NTFS metadata — **fixed** |
| set-11 | `C:\$Extend` | 316 | NTFS metadata — **fixed** |
| set-11 | `D:\$Extend` | 232 | NTFS metadata — **fixed** |
| set-4 | `D:\pic`, `D:\animals.jpg`, `D:\piics.jpg`, `D:\SyncTERM-1.7-setup.exe`, `D:\install_SBBS_v3.20d.exe`, `D:\dearer-to-mind.mp3` | 1 each | not this bug — ordinary files deleted from disk, catalog rows not yet reconciled |
| set-11 | `D:\books_test` | 292 | same — deleted directory, awaiting reconcile |

Only the `$Extend` rows are genuinely unreachable; the rest are normal
deleted-source history and are handled by the existing reconcile / Orphaned
Directories flow.

**Fix (v1.0.51).** New `LithicBackup.Core.VolumeMetadataPaths` defines the set of
NTFS volume-root metadata names (`$Extend`, `$MFT`, `$MFTMirr`, `$LogFile`,
`$Volume`, `$AttrDef`, `$Bitmap`, `$Boot`, `$BadClus`, `$Secure`, `$UpCase`) and
`IsVolumeMetadata(path)`. It matches only the **first component below the volume
root**, so an ordinary user directory that merely shares the name
(`D:\projects\$Extend\notes.txt`) is untouched, and it fast-rejects on a single
`'$'` character test so the continuous hot path pays nothing. Handles drive
paths, `\\?\` extended-length, and UNC.

Applied at both gates, which is the point — **the invariant is "anything the
treeview cannot display must not be backed up"**, and it now has one definition:

- `DirectoryBackupService.BuildExclusionFilter` — covers the full scan *and*
  `ExecuteTargetedAsync` (the USN path), next to the existing hard exclusion for
  the app's own data directory.
- `BackupWorker.PathBelongsToSet` — keeps such paths out of set membership and
  out of auto-include-new's folder discovery, so an auto-include-new parent like
  all of `C:\` can't sweep them in.

Verified with 22 cases (real catalog paths, case/separator variants,
`\\?\`/UNC forms, and near-miss negatives like `C:\$Extendo` and
`D:\$money\report.xls`) — all pass.

**Related duplication removed.** `OrphanedDirectoriesViewModel.DetectExcludedFiles`
contained a hand-written copy of `BuildExclusionFilter` that had already drifted:
it applied only the user's patterns, never the app's hard exclusions. That is
exactly backwards for this dialog — a hard-excluded path can't be seen in the
source treeview *either*, so this dialog is the user's only route to its leftover
destination copies. `BuildExclusionFilter` gained an overload taking
`(excludedExtensions, tierSets)` so `JobOptions` holders call the real thing, and
the copy is gone. The existing Orphaned Directories cleanup is therefore how the
already-stored `$Extend` data can be found and removed — it is deliberately
**not** auto-purged, since deleting backup data is the user's call.

**Purged on request, 2026-08-15** (`tools\purge_extend.py`, `--dry-run` first,
then `--commit`; swept and verified by `tools\purge_extend_verify.py`):

| | set-4 (J:) | set-11 (I:) |
|---|---|---|
| catalog rows removed | 145 | 805 |
| files deleted from destination | 5 | 757 |
| rows whose bytes were already gone | 140 | 48 |
| bytes reclaimed | 0.002 GB | 0.985 GB |

950 rows / 762 files / **0.987 GB** total, 0 failures. Afterwards: 0 `$Extend`
rows in either set, 0 leftover bytes, 62 empty directories removed, 0 orphan
`FileChunks`, `PRAGMA quick_check = ok` on both databases, and the Worker kept
running throughout with no errors.

Two checks made it safe to hard-`DELETE` the rows rather than tombstone them —
worth repeating before any similar purge:

- **No shared-storage bookkeeping to unwind.** All 950 rows had
  `IsDeduped = IsSplit = IsZipped = 0` and zero `FileChunks`, so there was no
  `DeduplicationBlocks.ReferenceCount` to decrement and no orphan chunk rows.
- **`.fileref` manifests orphan nothing.** A fileref's `ContentPath` names an
  already-backed-up *real* file elsewhere in the destination, not a refcounted
  `_filestore` blob, so deleting the manifest leaves the content owned by its
  real record. (Had they pointed into `_filestore`, deleting manifests without
  decrementing would have leaked blobs permanently.)

The script deletes the physical file **first** and drops the row only on
confirmed removal — the same ordering `a072e58` enforces for retention — so an
interrupted run can only ever leave a live row whose bytes are gone, never the
inverse. It also decrements `Discs.BytesUsed` per disc so capacity planning
isn't skewed, and snapshots every row to
`C:\ProgramData\LithicBackup\sets\purged-extend-set-<id>-<ts>.json` first, so the
catalog side is reversible even though the bytes are not.

A useful side finding: the 188 rows with no bytes on disk were *exactly* the
`IsDeleted = 1` set, and every `IsDeleted = 0` row still had its file. That is
independent confirmation that retention hardening never leaves bytes behind.

`SourceSelectionViewModel.GetExcludeFilter` is intentionally NOT unified: it
serves the treeview's filtered-size columns, and its null-when-no-user-exclusions
return is what lets the treeview skip that computation entirely. Its comment now
says so instead of claiming to mirror the backup filter.

## FIXED: Worker service pegged a CPU core, part 2 — whole-set catalog maps rebuilt on every continuous-backup wake-up (2026-08-15)

**Symptom.** After v1.0.49 (the index fix below), the Worker was **still** taking
~8% CPU continuously. Re-measured after a clean rebuild + MSI reinstall:
**110.1% of one core, 109 MB/s of reads, 27,945 read ops/sec, ZERO writes,
5,953 MB working set.** The v1.0.49 index was verified present in both live set
databases, so that fix had applied — it was just not the dominant cost.

**Cause.** Three catalog queries build a map for the **entire backup set**, and
the continuous-backup path ran them constantly:

| Call site | Query | Cost on the real 2.35 M-row / 1.9 GB set DB |
|---|---|---|
| `DirectoryBackupService.ExecuteTargetedAsync` | `GetLatestVersionInfoAsync` | **8.7–12.7 s**, 2,218,513 rows |
| `DirectoryBackupService.ExecuteAsync` | `GetLatestVersionInfoAsync` | same |
| `DirectoryBackupService.ExecuteAsync` | `GetOrphanedVersionInfoAsync` | **7.2 s** full scan |
| `DirectoryBackupService.ExecuteAsync` | `GetActivePlainContentPathsAsync` | **31.7 s**, 1,619,051 rows |

`GetLatestVersionInfo`/`GetOrphanedVersionInfo` use
`ROW_NUMBER() OVER (PARTITION BY SourcePath COLLATE NOCASE ...)` + `WHERE rn = 1`,
which *must* scan every row and sort it. `GetActivePlainContentPaths` GROUP BYs
every active plain row in the set.

The killer was `ExecuteTargetedAsync`: it is invoked on **every** continuous
wake-up with the 1–30 paths the USN journal just reported, and it materialised
the whole 2.2 M-entry manifest purely to do a handful of `TryGetValue` calls —
*including* on the overwhelmingly common wake-up where the USN record was a
metadata-only touch and **nothing was backed up at all**. Two continuous sets ×
back-to-back cycles = a core pinned forever, ~4 KB-per-op page reads (the
signature of SQLite scanning, not of file hashing), and a multi-GB working set
holding the dictionaries.

**Fix (v1.0.50).** Added path-scoped / hash-scoped variants and used them
wherever the interesting keys are known up front:

- `ICatalogRepository.GetLatestVersionInfoForPathsAsync(setId, paths, ct)`
- `ICatalogRepository.GetOrphanedVersionInfoForPathsAsync(setId, paths, ct)`
- `ICatalogRepository.GetActivePlainContentPathByHashAsync(setId, hash, ct)`

Each resolves one key with an indexed seek —
`WHERE SourcePath = $path COLLATE NOCASE ORDER BY Version DESC, Id DESC LIMIT 1`
picks exactly the row the `rn = 1` window formulation picks, but through
`IX_Files_SourcePath_NoCase` (added in v1.0.49 — that index is what makes this
fix possible) instead of a scan-and-sort.

Call sites changed:

- `ExecuteTargetedAsync` — now stats the candidates **first**, then asks the
  catalog about exactly those canonical `FileInfo.FullName` paths. (Statting
  first matters: the map is keyed by the canonical path the comparison uses, not
  the raw USN string.)
- `ExecuteAsync` — `versionInfo` / `orphanedVersionInfo` scoped to
  `filesToBackup`; both maps were only ever read or written for files in that
  list, so this is exactly equivalent.
- `ExecuteAsync` — `knownContentPaths` replaced by a lazy, memoised
  hash→plain-copy resolver (`ContentPathForHashAsync` / `SetContentPath`).
  Hashes written during the run are stamped into the cache exactly as they were
  stamped into the preloaded map, so intra-run dedup is unchanged.

`FileScanner`, `BackupOrchestrator`, `DedupSizeEstimator`, the GUI view models
and the seed-from-destination import still use the whole-set forms — they
genuinely need every row.

**Measured (same snapshot, before → after):**

| Query | Whole-set | Per-key |
|---|---|---|
| latest version info | 8.72 s | **26 µs**/path |
| orphaned version info | 7.2 s | **21 µs**/path |
| active plain content path | 31.73 s | **36 µs**/hash |

A 30-path wake-up now costs **~2 ms** of catalog work instead of **~48 s**.

**Verification.** No test project exists in this solution, so the new queries
were differentially verified against the old whole-set queries on a consistent
snapshot of the real `set-11.db`: **14,001 lookups** — 4,000 random live paths,
500 uppercased case-variants, 500 absent paths, 4,000 random hashes plus a
nonexistent one, checked against all three whole-set maps — **0 mismatches**.
Query plans confirmed as `SEARCH ... USING INDEX` (not `SCAN`).

**Lesson for future work here.** v1.0.49 was declared fixed on the strength of a
real, measured 9,600× improvement to the *per-file* lookups — but the per-file
lookups were never the dominant term, and that was never checked end-to-end. Any
future CPU/IO fix in this area must be confirmed by **re-measuring the running
Worker's CPU and read throughput after install**, not by the improvement to the
one query that was being looked at.

## FIXED: Worker service pegged a CPU core — missing NOCASE path index caused a full table scan per file (2026-08-15)

> Real but **insufficient** on its own — this fixed the per-file lookups while
> the dominant cost was the whole-set maps; see the part-2 entry above. The index
> added here is nevertheless what lets the part-2 fix do indexed seeks.

**Symptom.** `LithicBackup.Worker` was one of the top CPU consumers on the
machine, more or less permanently. Measured: **one thread pinned at ~90–97% of a
core**, **31,355 read ops/sec**, **~128 MB/s of reads**, and **zero writes** —
i.e. it was reading enormous amounts and producing nothing. Continuous-backup
cycles in the log took **60–100 seconds to handle as few as 2 changed files**.

**Cause.** A missing index, not a loop bug. Three catalog lookups on the
continuous-backup hot path match a path case-insensitively **without** an
`IsDeleted = 0` predicate (they must be able to see tombstoned rows):

- `GetFileRecordByPathAndVersionAsync` — revive a tombstoned record; fetch the
  previous version (called at `DirectoryBackupService` lines ~750, ~780, ~945,
  all inside the per-file loop)
- `GetFileRecordsByPathAsync` — full version history
- `GetFileRecordsUnderDirectoryAsync` — the rename/relocate path

The only NOCASE index, `IX_Files_Active_SourcePath_NoCase`, is **partial**
(`WHERE IsDeleted = 0`), so SQLite can't use it for queries lacking that
predicate; and `IX_Files_SourcePath` is **BINARY** collation, so it can't satisfy
a `COLLATE NOCASE` comparison. Both fall back to a full table scan.

The set databases had grown to **2.35 M rows / ~2 GB**, so each scan read the
whole table. With up to three lookups **per changed file, per set**, and two
continuous sets, the worker did gigabytes of scanning for every trivial change —
hence sustained reads with no writes.

**Measured on the real 2.35 M-row set database** (`EXPLAIN QUERY PLAN` + timings
on a consistent snapshot):

| Lookup | Before | After |
|---|---|---|
| `GetFileRecordByPathAndVersionAsync` | 1086 ms (`SCAN f`) | 0.2 ms (index seek) |
| `GetFileRecordsByPathAsync` | 1282 ms (`SCAN f`) | 0.1 ms (index seek) |
| `GetFileRecordsUnderDirectoryAsync` | 727 ms (full index scan) | 0.1 ms (multi-index OR) |
| **total per file** | **~3,094 ms** | **~0.3 ms** (~9,600×) |

**Fix (v1.0.49).** Added a **non-partial** case-insensitive path index to
`SetSchema.sql`:

```sql
CREATE INDEX IF NOT EXISTS IX_Files_SourcePath_NoCase
    ON Files(SourcePath COLLATE NOCASE);
```

`SetSchema.sql` is executed on every set-database open and every statement is
`IF NOT EXISTS`, so existing set databases pick the index up automatically on the
next service start — no migration step. Cost: ~275 MB on a 2 GB set database and
a **one-time ~11 s build** on first open after upgrade (service start may pause
briefly once per set).

Adding `IsDeleted = 0` to the queries instead would have been wrong — those call
sites specifically need tombstoned rows (reviving a deleted record, full version
history).

**Possible follow-up (not done).** `IX_Files_Active_SourcePath_NoCase` is now
largely — but not entirely — redundant: the partial index is still smaller and
lets the restore browser's range scans skip tombstones for free. Dropping it
would save ~200 MB per set database at some cost to the browser. Not changed
without measuring the browser path.

## FIXED: Lowering the memory budget mid-backup didn't release any memory (2026-07-20)

**Symptom.** "I changed the configuration to only take 1 GB, and it didn't
release any memory." A backup already running kept its large working set even
after the user tightened the memory policy in Settings.

**Cause.** Two things:

1. **The policy was a snapshot.** `DirectoryBackupService` captured
   `job.MemoryBudget` once when the backup started, so a change written to
   `settings.json` by the GUI mid-run was never seen by the in-flight job. Even
   the v1.0.47 live `CanBuffer` check was being handed the frozen start-of-run
   options.
2. **Freed buffers stayed resident.** Even where buffers *were* dropped, the
   large `byte[]` file buffers live on the .NET Large Object Heap, which a plain
   GC does not compact — so the pages stay in the process working set and the
   footprint the user watches in Task Manager doesn't fall.

Additionally, the v1.0.47 `CanBuffer` **Fixed-mode** branch checked the incoming
file against the cap **per file only** (not cumulatively), so Fixed mode failed
to bound the total buffer at all.

**Fix (v1.0.48).**
- **Live policy.** The policy is now re-read from `UserSettings.Load()` (the same
  JSON the GUI writes) at most ~once per second from inside the backup loop, via a
  `CurrentPolicy()` local that seeds/falls back to `job.MemoryBudget`. A mid-run
  budget change now takes effect on a long-running job.
- **Cumulative Fixed cap.** `MemoryBudget.CanBuffer` now enforces **both** modes
  against the live process working set (`ProcessCap`): Fixed → `FixedGb`, Auto →
  `PercentOfTotal` of physical RAM (Auto also keeps the `ReserveGb` free-RAM
  check). This makes the cap cumulative for both modes and fixes the per-file
  Fixed bug.
- **Active reclaim.** New `MemoryBudget.IsOverBudget(options)` and
  `MemoryBudget.ReclaimNow()` (`GCLargeObjectHeapCompactionMode.CompactOnce` +
  a blocking compacting `GC.Collect`) hand freed memory back to the OS. The
  pre-pass drops its accumulated `bufferedContent` when it's over budget, and the
  main loop reclaims as buffers drain — both via a throttled `MaybeReclaim()`
  (≤ once / 3 s, only while `IsOverBudget`) so the blocking compaction can't grind
  the backup if a Fixed cap is set below the process's irreducible baseline.

**Caveat.** A Fixed budget can't push the process below its baseline footprint
(the app/service itself plus in-flight I/O); asking for e.g. 1 GB when the
baseline already exceeds that just means "buffer nothing and reclaim," not a
literally-1-GB process.

## FIXED: Backup ran the machine out of RAM despite the "50% / leave N GB free" memory policy (2026-07-20)

**Symptom.** During a directory backup the process climbed to ~40 GB working set
on a 64-GB machine and drove the system to ~97% memory used — even with the
memory policy set to **Auto, 50% of RAM, leave 2 GB free**. Both limits were
being ignored in practice.

**Cause.** `MemoryBudget.Resolve` was called **once** at the top of
`DirectoryBackupService.BackupDirectoryAsync` and produced a single byte budget
that governed **only** the in-memory file-content buffer, using
`available − reserve` measured **at that instant**. Two failures followed:

1. **The reserve was a stale snapshot.** The block-dedup pre-pass reads files
   into `bufferedContent` and holds them until the main loop consumes them, so
   the buffer can accumulate up to the whole percentage cap (50% of 64 GB =
   32 GB) at once. As it filled, live available RAM fell far below the 2 GB
   reserve, but nothing re-checked — the "leave 2 GB free" promise only ever
   reflected the moment the backup started.
2. **The percentage capped the buffer, not the process.** The cap was compared
   against the buffer's tracked bytes only, ignoring .NET heap / large-object-
   heap overhead from allocating many multi-GB `byte[]`s. So a "32 GB buffer"
   showed up as a ~40 GB working set — past the 50% the user had asked for.

**Fix (v1.0.47).** Replaced the once-per-run budget with a live per-file
admission check, `MemoryBudget.CanBuffer(options, incomingBytes)`, called at both
buffering sites (the block-dedup pre-pass and the file-level-dedup single-file
read). On every call it re-queries memory and refuses to buffer when either:
(1) the **live process working set** (`Environment.WorkingSet`, i.e. the figure
Task Manager shows — buffer + heap + LOH) plus the incoming file would exceed
`PercentOfTotal` of physical RAM, or (2) reading the file would push
**currently-available** system RAM below `ReserveGb`. A refused file simply
streams (read-twice) as before — always correct, just without the single-read
speed-up. Both guarantees now hold continuously as RAM fills, and the system-wide
`available` check also throttles the backup when *other* programs are the ones
consuming memory. The old `bufferBudgetBytes`/`bufferedBytes` snapshot bookkeeping
was removed.

## FIXED: Restore views could hide the only exit ("Done") button + Save enabled during tree restore (2026-07-20)

**Symptom.** "I clicked on restore, and there's no way out of it." Both restore
screens (**Restore Files** and **Restore Without Catalog**) *do* have a "Done"
button that returns home (`DoneCommand` → `DoneRequested` → `MainViewModel.GoHome`),
but it lived in the **last row of a plain `Grid`** with a `*` (star) middle row
and no scroll fallback. WPF gives every `Auto` row its full desired height first
and lets only the star row shrink; once the fixed rows (header + per-drive
destination inputs + progress/result + the button bar) summed to more than the
available height — a short window, or a backup set spanning several source drives
— the star tree row collapsed to zero and the **remaining `Auto` rows, including
the button bar, were clipped off the bottom of the card with no scrollbar**. The
exit existed but was unreachable, so the view looked like a dead end.

**Fix (v1.0.46).** Rebuilt both views' outer container as a `DockPanel` (the same
pattern `FindFileView` already uses): the button bar is `DockPanel.Dock="Bottom"`
so it is laid out first and can **never** be clipped, and only the internally
scrolling content (the restore file tree / the status-result area, now wrapped in
its own `ScrollViewer`) yields space. The exit button was also pulled out to the
far right of the bar, above a separator border, and given a tooltip, so it reads
unmistakably as "leave this view" rather than being crammed after the primary
action and the file-count label.

Bundled in the same release: the Modify editor's **Save** button is now disabled
while the selection tree is still being restored (`SaveCommand` CanExecute gained
`&& !IsApplyingSelections`, and the `IsApplyingSelections` setter now calls
`CommandManager.InvalidateRequerySuggested()` so the button re-queries when the
restore finishes), and the **Largest Files and Directories** dialog's **Save**
button is gated on `!IsLoading` the same way (its `IsLoading` setter now
invalidates command state too). This applies the "don't let the user trigger an
action button until the data it depends on has finished loading" rule uniformly.

## FIXED: Modify "Save" appeared to do nothing, then the window closed by itself (2026-07-20)

**Symptom.** In the Modify editor, clicking **Save** did nothing — several clicks,
no visible effect. Then expanding a drive in the tree caused the window to close
about a second later, seemingly on its own.

**Cause.** `SourceSelectionViewModel.OnSave` awaited a *Background*-priority
selection-settle pass (via the old `WaitForSelectionSettledAsync` → a
`TaskCompletionSource` completed only inside the dispatcher callback). The
post-show catalog/size/plan work (`PostShowInitAsync`) pumps a steady stream of
higher-priority dispatcher activity that **starves** anything at Background
priority, so the settle pass — and thus the awaited task — didn't run for
seconds. Each Save click queued *another* `OnSave` blocked on the same task. When
expanding a drive finally yielded the dispatcher (or the post-show work finished),
the pass ran, every queued `OnSave` resumed at once, and — because Save now closes
the editor (v1.0.43) — the first one shut the window. Pre-v1.0.43 the same stall
existed but was invisible (Save just persisted silently and kept the window open).

**Fix (v1.0.45).** `OnSave` now (1) drains the settle pass **synchronously**
(`SettlePendingSelections()`) instead of awaiting the starvable Background pass,
so Save acts immediately regardless of dispatcher load; (2) guards against
re-entrant clicks with a `_saving` flag (also folded into `SaveCommand`'s
`CanExecute`) so a burst of clicks can't queue multiple saves/closes; and (3)
keeps a busy cursor over the whole operation for clear feedback. The genuinely
async auto-include load-then-pin work is still awaited (it completes on its own,
needing no user action). Removed the now-dead `WaitForSelectionSettledAsync` and
`_selectionSettleTcs`.

## FIXED: Spurious "unsaved changes" prompt on closing Modify — close prompt now snapshot-diffs instead of trusting the racy dirty flag (2026-07-19)

**Symptom.** Opening a backup set via **Modify**, changing nothing, and closing
still popped "You have unsaved changes. Save before closing?" Repeatedly patched
across v1.0.31–v1.0.34 and it kept recurring.

**Cause.** The editor's dirty tracking is **event-based**: catch-all
`PropertyChanged` + `SelectionChanged` handlers set `_needsSave = true` unless a
`_dirtyTrackingArmed` gate is off. Init suspends the gate, then `MarkClean()` +
`ResumeDirtyTracking()` fire once at `ContextIdle` priority (after the first-render
Mode=TwoWay write-backs). This is fundamentally racy — any programmatic write-back
that lands *after* that single clean-mark re-dirties the set: lazily-realized
settings tabs (General/Options/Retention/Schedule) pushing binding write-backs on
first render, combo `SelectedValue` resolution, tree virtualization revealing
checkbox columns, async catalog/size stamping, etc. Each prior fix chased one
straggler; the next UI-churn source re-opened the hole.

**Fix (v1.0.38).** Stop *inferring* dirtiness from event noise for the close
prompt and instead check two **precise, cheap** signals — crucially, without
re-walking the whole selection tree (which would be slow to do synchronously on
the close path for a large set):

- **Selection changes** reuse the existing
  `SourceSelectionViewModel.ChangedSelectionPaths` wiring. That set is populated
  *only* by genuine user checkbox / auto-include toggles — programmatic restore
  (`ApplySelectionAsync`) writes the backing fields directly and bypasses the
  setters, and same-value binding write-backs are dropped by the setters'
  equality guards. We record a `cleanSelectionMark` (its count) at the last clean
  point and treat the set as selection-dirty only when the count has grown past
  the mark.
- **Setting changes** use `MainViewModel.SnapshotEditorSettings`: a snapshot
  string of just the set name + `JobOptions` (target, disc/dir options,
  exclusions, tier sets, schedule) — **no `GetSelections()` tree walk**. Built by
  the new shared `ApplyVmSettingsToJobOptions` helper (extracted from
  `SyncSettingsToJobOptions` so the save path and the snapshot can't drift) against
  a throwaway clone of `JobOptions`, so the live set isn't mutated.

The `dialog.Closing` handler prompts only when the cheap `_needsSave` flag is set
(it never *misses* a real change, so a clean flag skips everything) **and** at
least one of the two precise signals fired. Both the settings baseline and the
clean selection mark are refreshed inside `SaveAllAsync` after every save, so a
save-then-stray-event close doesn't re-prompt for changes already on disk. New
(unsaved) sets keep the old always-prompt behavior — they have a real temp record
to persist, so their baseline stays null. `_needsSave` is still used as-is for the
Save button's CanExecute (over-enabling the button is harmless). This makes the
close prompt immune to spurious `PropertyChanged`/selection events rather than
playing whack-a-mole with each new source of them.

**Follow-up (v1.0.40) — the baseline was captured too late.** The first cut of
the above captured the baseline in the Phase-3 `ContextIdle` pass, *after* the
multi-second selection restore. The GUI log proved a user who opened a set and
closed it within ~1.6s hit the close handler while `settingsBaseline` was still
**null** and `_needsSave` was still at its `true` init-default — so it fell
straight through to the prompt (the baseline only landed while the MessageBox was
already up). Fix: capture the baseline **synchronously in Phase 1**, right after
`RestoreSourceSettings`, before the dialog is ever shown. At that point every
settings field is restored and the selection tree is untouched (restore writes
node backing fields directly, never adding to `ChangedSelectionPaths`), so it's
the true saved state and a fast close can no longer beat it. The `ContextIdle`
pass still *refreshes* the baseline once first-render write-backs settle, but only
`MarkClean`s when the current state still matches the Phase-1 baseline — otherwise
a genuine edit made during the multi-second load window (e.g. ticking "Create
subdirectory" right after open) would be silently wiped, disabling Save ~half a
second later (fixed v1.0.41). The temporary `[dirty-debug]` logging was removed in
v1.0.42 once both fixes were confirmed.

## FIXED: Upgrade "unable to close all requested applications" — forced shutdown now has a hard-exit watchdog (2026-07-19)

**Symptom.** Running the MSI to upgrade failed again with "The setup was unable to
automatically close all requested applications" — reported upgrading **from
1.0.34** (which already has the shutdown listener *and* the v1.0.32 editor-modal
suppression), with **no dialog the user could find** open.

**Cause.** The upgrade closes the GUI by signalling `LithicBackup.Shutdown`, whose
listener calls `App.ShutdownForRestartManager` → `Application.Shutdown()`. That
graceful shutdown fires each window's `Closing` and runs `OnExit`, so it can be
**blocked by any open modal** — not just the backup-set editor's unsaved-changes
prompt that v1.0.32 already suppresses. The remaining culprits are **owner-less
`MessageBox.Show` dialogs the user may never see**: the "Destination Drive Full"
warning (`App.StartupCoreAsync` `DestinationFull` handler) and the
`DispatcherUnhandledException` crash box can both be sitting behind other windows
or on a second monitor. A modal runs its own message loop, so `Shutdown()` never
returns, `LithicBackup.exe` stays locked, the installer's ~15s wait expires, and
the file-in-use dialog appears. The v1.0.32 fix only closed the *editor* instance
of this class; the underlying flaw is that a forced shutdown must never be
*blockable* at all.

**Fix (v1.0.37).** Added a forced-shutdown **watchdog** (`App.ArmForcedShutdownWatchdog`).
The moment the installer's shutdown signal arrives — on the thread-pool wait
callback, so it runs even if the UI dispatcher is wedged — the GUI arms a one-shot
background thread and *then* requests the graceful shutdown. If the process is
still alive after a 5s grace window (i.e. the graceful path is blocked by a modal
or a busy dispatcher), the watchdog calls `Environment.Exit(0)` to release the
`.exe`. A process can always terminate **itself** regardless of integrity level,
so this needs no elevation, no taskkill, and no bundle — same principle as the
signal-and-self-close design. It is armed **only** for forced shutdowns (installer
signal, `OnSessionEnding`, and the `WM_ENDSESSION` path via
`ShutdownForRestartManager`), never for a user File > Exit, so a normal quit and
its unsaved-changes prompt are untouched. 5s sits comfortably under the installer
custom action's 15s wait, and a normal graceful shutdown (sub-second) beats the
timer so the watchdog is a no-op in the common case. It logs one INFO line to the
crash log if it ever has to fire. **Bootstrap caveat:** as always, this only helps
once the *running* build already contains it — the upgrade that first delivers
1.0.37 onto a 1.0.36-or-earlier GUI still depends on that older build's own
close-handling; every subsequent upgrade is bulletproof.

**If it recurs anyway:** capture a verbose MSI log to see exactly which process/
file RestartManager found in use — `msiexec /i LithicBackup-<ver>-x64.msi /l*v
%TEMP%\lithic-upgrade.log` — and check the `RMFilesInUse`/`FilesInUse` entries. A
non-GUI locker (e.g. the `Lithic Backup` Worker service holding a shared DLL if
its `ServiceControl` stop somehow lands after `InstallValidate`) would need a
different fix than the GUI watchdog.

## FIXED: Restore froze the UI (no cursor, no progress) while loading a large set (2026-07-19)

**Symptom.** Clicking **Restore** on a backup set froze the whole window for
several seconds (longer on big sets) with no busy cursor and no progress — it
looked hung.

**Cause.** `RestoreViewModel` loaded the *entire* catalog file list up front and
built the whole checkbox tree on the **UI thread**. Two costs stacked there:
(1) `RestoreService.GetRestorableFilesAsync` reads every file record, and the
underlying `SqliteSetDatabase` read only truly runs off-thread when its async
lock actually suspends — when the set DB is uncontended (the normal restore case,
no backup running) `SemaphoreSlim.WaitAsync` completes synchronously, so
`ConfigureAwait(false)` never yields and the whole `ExecuteReader` loop ran on the
caller's (UI) thread; and (2) `BuildTree` then created one `RestoreNodeViewModel`
per directory/file — O(all files) CPU — also on the UI thread. Both blocked the
dispatcher, so nothing repainted and no cursor changed.

**Fix (v1.0.35).** Run the whole load — catalog read *and* tree build — on a
background thread via `Task.Run`, and hand only the finished, not-yet-bound root
nodes back to the UI thread to attach to the bound `Roots` collection. `BuildTree`
was made a pure static that returns the roots (it no longer touches any bound
collection), so it is safe to run off-thread. The loading overlay now shows an
indeterminate progress bar plus a live phase/count line ("Loading catalog
records… N" → "Building file tree…") via UI-marshalling `Progress<>` reporters
(`GetRestorableFilesAsync` gained an optional `IProgress<int> rowProgress`). The
UI stays fully responsive throughout.

**Follow-up (v1.0.36): true lazy loading.** The off-thread build above removed the
freeze but still read the *whole* catalog to open the dialog. v1.0.36 makes the
restore tree genuinely lazy, like Modify — but backed by the catalog rather than
the filesystem:

- A new case-insensitive partial index `IX_Files_Active_SourcePath_NoCase`
  (`SetSchema.sql`) lets the per-set DB list a directory's *direct* children with
  a **loose-index skip-scan** (`SqliteSetDatabase.GetRestoreChildrenAsync`): seek
  to the first active path under the prefix, emit the child it belongs to, then
  jump the cursor past that child's whole subtree and repeat — O(direct children)
  index seeks, never an O(subtree) scan. Expanding a node reads only that node's
  children.
- `RestoreNodeViewModel` is now a load-on-expand tristate node (`RestoreTreeChild`
  rows, a "Loading..." placeholder, `_isLoaded`). The selection semantics exploit
  the invariant that an *unexpanded* directory is always fully checked or fully
  unchecked (it only becomes indeterminate once its children load), so a definite
  directory state uniformly covers its whole subtree and descendants inherit it on
  load.
- At restore time `RestoreService.MaterializeSelectionAsync` reads only the
  selected subset: a fully-checked directory expands to
  `GetActiveLatestRecordsUnderPrefixAsync(prefix)` (one prefix query for the whole
  subtree), an indeterminate directory recurses into its loaded children, and a
  checked file resolves via `GetActiveLatestRecordByPathAsync`. The whole catalog
  is never loaded — to browse it or to restore from it.
- The selected-file count shown in the footer is computed on demand via
  `GetActiveSubtreeStatsAsync` (bounded to the selection, cached per prefix), and
  directory rows show a blank Size column (aggregate sizes aren't computed up front
  in lazy mode).

## FIXED: Bogus "unsaved changes" prompt when opening Modify and clicking Cancel quickly (2026-07-19)

**Symptom.** Open a set's Modify editor and click **Cancel** within a few seconds,
without touching anything, and the "You have unsaved changes — save before
closing?" prompt appears. Waiting longer before cancelling avoids it.

**Cause (confirmed by instrumentation).** `SourceSelectionViewModel._needsSave`
defaults to `true`. For an existing set the editor clears it via `MarkClean()`,
scheduled at `DispatcherPriority.ContextIdle` right after the selection restore
(MainViewModel, the `InvokeAsync(..., ContextIdle)` block in the Modify open flow).
The clean-mark is deliberately at ContextIdle so it runs *after* the tree's
first-render checkbox write-backs settle. But the code kicked off
`PostShowInitAsync()` (catalog dictionary load + `ComputeAllUnknownSizesAsync` +
the plan-check scan) immediately afterwards, and that work pumps a continuous
stream of higher-than-ContextIdle dispatcher activity — **starving the ContextIdle
queue for ~5 seconds** (measured: OPEN at 07:48:09 → MARKCLEAN at 07:48:14, with
*zero* dirty transitions logged in between). During that whole window `_needsSave`
sat at its `true` init-default, so a quick Cancel saw a "dirty" set. The set was
never actually re-dirtied; the flag was simply never cleared in time.

**Fix (v1.0.34).** `await` the ContextIdle clean-mark/resume pass *before* starting
`PostShowInitAsync()`. With the dispatcher kept quiet until the clean-mark runs, it
now fires within milliseconds of the dialog appearing (right after the first-render
write-backs settle) instead of being starved for seconds. The multi-second catalog/
size/plan work then starts afterwards as fire-and-forget. No behavior change for new
sets (they legitimately stay dirty). Root-caused with a temporary
`%TEMP%\lithic-dirty.log` stack-trace tracer that was removed once confirmed.

## FIXED: Upgrade "unable to close all requested applications" when the backup-set editor is open (2026-07-19)

**Symptom.** Running the MSI to upgrade fails with "The setup was unable to
automatically close all requested applications" — a regression; upgrades
previously closed the GUI cleanly.

**Cause.** The backup-set editor window's `Closing` handler (MainViewModel, the
`dialog.Closing += …` for `BackupSetEditorWindow`) pops a modal Yes/No/Cancel
`MessageBox` whenever the set `HasUnsavedChanges`. The upgrade path asks the GUI
to close itself via the Restart-Manager IPC signal → `App.ShutdownForRestartManager`
→ `Application.Shutdown()`, which fires that `Closing` handler. The modal message
box **blocks the dispatcher**, so `LithicBackup.exe` never exits; the installer
custom action (`SignalLithicGuiShutdown`) waits only ~15s, then the file-in-use
check finds the .exe still locked and shows the dialog. The v1.0.30 top-tab
restructure made this much more likely by falsely marking a set dirty after merely
viewing a settings tab (fixed separately in v1.0.31), but the underlying flaw is
that a forced shutdown must never be blockable by a modal prompt.

**Fix (v1.0.32).** Added `App.IsForcedShutdown`, set true in
`ShutdownForRestartManager` and `OnSessionEnding` (installer signal / Windows
session end) but NOT for a user-initiated File > Exit / tray Exit. The editor's
`Closing` handler returns early — no prompt — when `IsForcedShutdown` is set, so
the window closes and releases the .exe promptly. The `Closed` handler still runs
the pending best-effort save for existing sets; a user File > Exit still prompts
about unsaved work. **Bootstrap caveat:** like the shutdown listener itself, this
only takes effect once the *running* build already contains it — for the upgrade
that first delivers v1.0.32 the user may still need to close an open editor
manually (or the in-app updater closes the old GUI); subsequent upgrades are clean.

## FIXED: Bogus "unsaved changes" prompt after viewing a settings tab in the backup-set editor (2026-07-19)

**Symptom.** Open a backup set in the modify dialog, click one of the settings
tabs (General/Options/Retention/Schedule) to look at it, change nothing, then
press Cancel — a spurious "you have unsaved changes" confirmation appears.

**Cause.** A regression from moving the editor's `TabControl` to the top level
with the sources hierarchy as the first tab (v1.0.30). The VM's dirty tracking
(`SourceSelectionViewModel`, `_needsSave`/`_dirtyTrackingArmed`) assumes **all**
first-render `Mode=TwoWay` binding write-backs happen inside a short init window
that ends at `ContextIdle` after load (MainViewModel post-restore MarkClean +
ResumeDirtyTracking). Previously the General settings tab was always visible in
the bottom card, so its write-backs fired at load and were absorbed. After the
restructure the settings tabs are **lazily realized** by the top-level TabControl
— their content isn't instantiated until first selected, so their first-render
write-backs (radios, combos, tier-set pattern boxes) fire *after* the init window
and mark the set dirty even though the user changed nothing.

**Fix.** `SourceSelectionView.EditorTabs_SelectionChanged` mirrors the initial-load
absorption per tab switch: `SuspendDirtyTracking()` on the switch, then
`ResumeDirtyTracking()` one dispatcher cycle later (`ContextIdle`, below the
Render-priority binding updates). It deliberately does **not** `MarkClean`, so a
genuine unsaved edit made earlier on another tab still survives the switch. The
handler is gated on `e.OriginalSource is TabControl` (ignore bubbled ComboBox
SelectionChanged) and `IsLoaded` (skip the initial selection during construction,
which the MainViewModel init window already owns).

## LIMITATION: Continuous mode cannot safely back up always-on databases (needs VSS / app-consistent snapshot) (2026-07-19)

**What.** Continuous-mode backup (the USN/watcher-driven path in
`BackupWorker.CheckContinuousAsync` → `DirectoryBackupService.ExecuteTargetedAsync`)
captures changed files by **direct file copy**. That is fine for append-only files
(`.log`, `.jsonl`) whose mid-write state is a valid prefix, but it is fundamentally
unsafe for a **live database** (`.db`/`.sqlite`/`.sqlite3`, `.mdf`/`.ldf`, `.accdb`,
LevelDB, etc.):

- A DB is written **in place at random offsets**, so a copy taken mid-write is
  **torn / transactionally inconsistent** and may not even open. Unlike a log, a
  partial is worthless, not a valid prefix.
- A live DB never goes quiet, so the debounce path never fires; the only trigger
  would be **max-wait**, and every max-wait capture would be one of these torn copies.
- In practice the DB is usually held **exclusively locked** while hot, so the copy
  attempt fails with a sharing violation, lands in the failed-files list (which the
  continuous path does **not** re-enqueue), and nothing is backed up anyway.

**Current mitigation (by design, not a fix).** Database extensions are deliberately
**left off** the default finite-max-wait include list (see the debounce/max-wait tier
feature), so DBs get **infinite max-wait** → they are backed up **only when they go
quiet** (app closes / connection released / DB detached), which is the only moment a
file copy of a database is consistent. So an *idle* DB is captured fine; an
*always-on* DB is effectively skipped rather than backed up as garbage.

**Proper fix (future feature, orthogonal to the tier work).** To back up a live
database consistently, use an **application-consistent snapshot** instead of a raw
copy:
- **VSS (Volume Shadow Copy Service)** — take a shadow copy of the source volume and
  copy the DB file from the snapshot. Generic (works for any engine), the worker
  already runs as LocalSystem so it has the privilege, and it also fixes torn copies
  for *any* locked/continuously-written file, not just databases.
- or the **engine's own backup API** for the common cases — SQLite Online Backup /
  `VACUUM INTO`, SQL Server `BACKUP DATABASE` — which produce a guaranteed-consistent
  copy without a volume snapshot, but require per-engine handling.

VSS is the higher-leverage general answer; the engine APIs are a nicety for
first-class engines. Either way this is a separate mechanism from the file-copy
pipeline and is not addressed by the debounce/max-wait tiers.

## FIXED: Source-tree selection bugs — "All Drives" auto-include reverting + stale full-check on restore (2026-07-18)

**Symptoms (both reported together).**
1. Turning **"auto-include new" off** on the **"All Drives"** row (and, by
   propagation, its drives) never stuck — it was back **on** every time the editor
   reopened.
2. On reopen a directory could show a **full check** while a sibling with the same
   "only some children selected" situation showed a **partial** check (e.g. `C:\`
   full while `D:\` and "All Drives" were partial), even though all three had only
   some descendants selected.

**Root causes (confirmed by inspecting the persisted `SourceSelectionJson` and the
restore path).**
- **Auto-include revert.** `SourceSelectionViewModel.GetSelections()` **unwraps** the
  virtual `Path=""` "All Drives" root and serialises only its drive children
  (downstream consumers — scanner, DB — can't handle an empty path). The root's own
  `AutoIncludeNewSubdirectories` is therefore **never persisted**, so on reload it
  fell back to the `SourceSelection` constructor default (`true`). (Its drive children
  *do* persist their flag, so this was specific to the aggregate root row.)
- **Stale tristate.** `SourceSelectionNodeViewModel.ApplySelectionAsync` applies each
  node's saved `IsSelected` **verbatim** and never recomputes a parent from its
  materialised children. A directory saved as fully-checked that actually has some
  children excluded kept showing a full check. Live editing preserves this invariant
  via `UpdateFromChildren`; restore (and lazy deferred-expand) did not.

**Fixes.**
- Added `SourceSelectionNodeViewModel.RecomputeLoadedTristate()` — a depth-first,
  bottom-up pass (never ripples to `Parent`, assignments suppressed so it neither
  pushes state down nor marks the set dirty) run once on the root at the end of
  `ApplySelectionsAsync`, so every loaded directory's check state matches the
  aggregate of its children after a restore.
- Added `UpdateFromChildren()` after the **deferred** child restore in
  `LoadChildrenAsync`, so a collapsed-at-save node that only materialises its excluded
  children when the user first expands it also reconciles its parent tristate.
- Added `SourceSelectionNodeViewModel.UpdateAutoIncludeFromChildren()`, called on the
  root in `ApplySelectionsAsync`, to **re-derive** the virtual root's auto-include
  flag from its drives (the aggregate the row represents) instead of leaving it at the
  constructor default. Since toggling the root propagates the flag to all drives — and
  those *do* persist — the round-trip now sticks.

**Note.** The virtual "All Drives" root is a UI aggregate with no persisted state of
its own; its `IsSelected` was already re-derived from children on reload (so it always
showed the correct partial state), and now its auto-include flag is too.

## EXPLAINED: Duplicate "Lithic Backup 1.0.10" in Add/Remove Programs (orphaned Burn-bundle row) (2026-07-18)

**Symptom.** Add/Remove Programs shows **two** Lithic Backup entries: the real MSI
`1.0.20` and a stale `1.0.10`. `msiexec /x {C891C255-948E-4315-AC45-153A77ED9EB3}`
returns "*this action is only valid for products that are currently installed*".

**Root cause (confirmed by inspection).** The `1.0.10` row is **not an MSI product** —
it's an orphaned **WiX Burn bundle** registration left over from the packaging
transition:
- The Windows Installer product database lists exactly one Lithic product:
  `{7C29CC18-…}` = MSI `1.0.20`. The `1.0.10` GUID is a *bundle* ARP row
  (`WindowsInstaller=` empty), whose `UninstallString` is
  `"C:\ProgramData\Package Cache\{C891C255-…}\LithicBackup-1.0.10-x64.exe" /uninstall`
  — the classic Burn package-cache/`/uninstall` shape. That's why `msiexec /x`
  rejects it: there's no MSI ProductCode behind it.
- **History:** v1.0.9 / v1.0.10 shipped as self-elevating **`.exe` Burn bundles**
  (still present in `installer\`); v1.0.11+ ship a **bare `.msi`**. A Burn bundle
  registers its *own* ARP entry (keyed on the bundle's Burn UpgradeCode) separate from
  the MSI it wraps. When the bare 1.0.11+ MSI later installed, its `MajorUpgrade`
  (keyed on the *MSI* `UpgradeCode` `7BC4E6C1-…`) removed the bundle's **inner** MSI
  but had no knowledge of the **outer** bundle registration — Burn ARP rows can only
  be removed by Burn. So the bundle's shell survived as a harmless orphan pointing at
  a 1.2 MB cached bootstrapper.

**Impact.** Cosmetic/confusing only. The inner MSI is long gone; nothing is installed
under the orphan. It cannot recur for MSI→MSI upgrades — it's a one-time
bundle→bare-MSI transition artifact affecting only machines that once ran the old
`.exe` bundle.

**Removal (for affected machines).** Either run the cached bootstrapper's uninstall —
`"C:\ProgramData\Package Cache\{C891C255-948E-4315-AC45-153A77ED9EB3}\LithicBackup-1.0.10-x64.exe" /uninstall`
(Burn finds its inner MSI already gone and just clears its own registration) — or, if
that exe is missing, delete the orphan key
`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{C891C255-948E-4315-AC45-153A77ED9EB3}`
(elevated). Both are safe; the real install is untouched.

**Related tech-debt fixed (2026-07-18).** `UpdateService` still **preferred** the
retired `.exe` bundle over the `.msi` and its docs referenced the deleted
`installer\Bundle.wxs`, claiming a bare MSI "cannot close an elevated GUI." That's
obsolete: the bare MSI closes the GUI via the `SignalLithicGuiShutdown` custom action,
and the in-app updater (`MainViewModel.DownloadUpdateAsync`) shuts the GUI down itself
right after launching the installer. Flipped the asset preference to `.msi` (with the
`.exe` kept only as a defensive fallback), fixed the default-filename fallback
(`.exe`→`.msi`), and corrected the stale doc comments. `installer\Bundle.wxs` no longer
exists — the Burn bundle is fully retired.

## FIXED: Installer's long one-time "Computing space requirements" pause (2026-07-18)

**Symptom.** Running the MSI paused for an "inordinately long time" on *Computing space
requirements*.

**Diagnosis (measured, not guessed).** A verbose-logged admin extract
(`msiexec /a … /l*v`) timed each standard action: **`CostInitialize` took ~85 s on the
first run and ~4 s on the second.** The 85 s was a single silent gap right at the start
of `CostInitialize`, *before any files were written*. Per-drive `GetDiskFreeSpaceEx` /
`GetVolumeInformation` timings were all <35 ms (so it was **not** the optical/removable
drive volume-enumeration stall first suspected). The cold-vs-warm gap (85 s → 4 s) is
the signature of **on-access antivirus (Windows Defender) scanning the large 62 MB
self-contained, unsigned MSI on first touch** during costing. It's a one-time,
per-download cost, not a package-logic bug and unrelated to recent code changes.

**Fix (reduce what AV has to scan).** Set `<SatelliteResourceLanguages>en</SatelliteResourceLanguages>`
in `src/Directory.Build.props` (inherited by every project). Lithic Backup has no
localized UI, but a self-contained publish otherwise drags in ~13 framework satellite
resource folders (~221 `.resources.dll` files). Dropping them cut the payload from
**504 → 283 files (505 → 284 components)** and the MSI from **62.2 → 55.6 MB**, with
zero user-visible change.

**Not done (deliberately).** Single-file publish would cut file count further but
duplicates the shared WPF/runtime assemblies into *both* the GUI and Worker exes,
growing the total payload (and the MSI that AV scans) — a net loss for the
scan-the-big-MSI cost, plus WPF single-file needs interactive testing. Framework-
dependent publish would shrink it most but reintroduces a .NET runtime prerequisite,
which the self-contained design intentionally avoids. Code signing the MSI would also
reduce SmartScreen/AV scrutiny but is out of scope here.

## FIXED: Hidden/System directories were invisible in the source-selection tree (2026-07-18)

**Symptom.** The user could not find `C:\ProgramData` anywhere in the source-selection
tree ("I can't see it in the selection tree at all"), yet the backup engine was still
copying its contents. This is the *display* half of the ProgramData confusion: the
folder was being backed up but the user had no way to see it or deselect it.

**Root cause.** The editor tree deliberately **skipped** Hidden and System directories
when enumerating children (`SourceSelectionNodeViewModel.EnumerateChildEntriesAsync`,
plus the three recursive size-computation methods). `C:\ProgramData` is a Hidden
directory, so it never appeared as a tree node. The backup engine (`FileScanner` /
continuous backup) applies **no** such Hidden/System filter, so those directories were
copied regardless — a "backed up but invisible" mismatch. The user couldn't uncheck
something that was never drawn.

**Fix (user chose visibility over silent exclusion).** Hidden/System directories and
files are now **shown** in the tree so they can be seen and deselected, and rendered
in a distinct violet (`HiddenSystemBrush`) with a "Hidden or system item" tooltip so
it's clear they're special.
- `SourceSelectionNodeViewModel`: added an `IsHiddenOrSystem` property and a matching
  field on the private `ChildEntry` record. `EnumerateChildEntriesAsync` now records the
  Hidden/System attribute as a flag instead of `continue`-skipping the entry (computed
  for both directories and files); `CreateChildNode` copies the flag onto the node.
- The three recursive size methods (`ComputeDirectorySizeFiltered`,
  `ComputeDirectorySizeFilteredCached`, `ComputeDirectorySizeCached`) dropped their
  Hidden/System skips so displayed sizes match what the engine actually copies.
- `SourceSelectionView.xaml`: the tree `ItemTemplate` gained a `DataTrigger` on
  `IsHiddenOrSystem` that paints the name violet; `Colors.xaml` defines
  `HiddenSystemColor`/`HiddenSystemBrush` (`#8B5CF6`).

**Files.** `SourceSelectionNodeViewModel.cs`, `SourceSelectionView.xaml`, `Colors.xaml`.

## FIXED: App backed up its own data directory (C:\ProgramData\LithicBackup) (2026-07-18)

**Symptom.** The user found `C:\ProgramData` being backed up by set 4 even though
they "keep having to manually exclude and then delete" it, and it "didn't show up
in the modify function" as selected. The Worker was also seen trying to back up its
own live catalog files (`set-4.db-shm` → "File region is locked").

**Root cause (two layers).**
1. **The app never excluded its own data directory.** Set 4's C:\ root is *fully
   selected* (`IsSelected=true`) with `AutoIncludeNewSubdirectories=true` — i.e.
   "back up all of C:, minus the explicitly-excluded folders, and auto-include new
   ones." `C:\ProgramData` was **not** among the excluded children (it sat at
   `IsSelected=null`, partial), so via C:'s auto-include-new rule its unlisted
   descendants — including `C:\ProgramData\LithicBackup` — were swept into the
   backup. The Worker thus tried to copy its own open catalog/WAL/SHM files.
2. **Why ProgramData looked un-selected in the editor.** `C:\ProgramData` is a
   *Hidden* directory, and the editor tree skipped Hidden/System directories
   entirely, so it never appeared as a node at all — the user couldn't see it,
   let alone tell it was partial+auto-include (and therefore backing up unlisted
   content). See the separate "Hidden/System directories were invisible" fix,
   which now shows them (coloured violet) so they can be deselected.

**Fix.** Added `CatalogLocation.IsInsideAppDataDirectory(path)` and enforced it as a
**hard, unconditional exclusion** of the app's own data root
(`C:\ProgramData\LithicBackup` and everything under it), independent of the
selection tree and glob patterns:
- `DirectoryBackupService.BuildExclusionFilter` now always returns a filter (even
  with no user exclusions) that drops any path inside the app data dir. Covers both
  the full-scan (`FileScanner`) and continuous (`ExecuteTargetedAsync`) paths, and
  because the filter is checked *before* `FileInfo`, the open DB files are never
  even touched (no more "File region is locked").
- `BackupWorker.PathBelongsToSet` returns false for app-dir paths, so the Worker
  neither queues its own DB writes for backup nor materializes
  `C:\ProgramData\LithicBackup` into any set's selection tree.

**Files.** `CatalogLocation.cs` (`RootDirectory` + `IsInsideAppDataDirectory`),
`DirectoryBackupService.cs` (`BuildExclusionFilter`), `BackupWorker.cs`
(`PathBelongsToSet`).

**Not covered by this fix (user's choice).** The *rest* of `C:\ProgramData` is still
included because C: is configured as "back up everything except excluded folders,
auto-include new". Only the app's own subfolder is force-excluded. If the user wants
all of `C:\ProgramData` gone from the set, they exclude it in the editor (exclusions
now stick — see the "exclusions stick" fix). Possible future enhancement: surface
partial+auto-include directories more clearly in the tree so "silently backing up
new content" isn't mistaken for "not selected".

## FIXED: "cleanup failed: sqlite error 5: 'database is locked'" (GUI vs Worker write collision) (2026-07-18)

**Symptom.** A GUI operation (Cleanup, in this report) failed outright with
`SQLite Error 5: 'database is locked'`. The user was emphatic: "this should never
happen. we have to make sure this never happens."

**Root cause.** The interactive GUI and the LocalSystem Worker service are separate
processes that both open the *same* per-set database file
(`C:\ProgramData\LithicBackup\sets\set-{id}.db`). WAL mode lets their **readers**
run concurrently, but only one **writer** can hold SQLite's write lock at a time.
The Worker runs *continuous* backups and, in `DirectoryBackupService`, holds a
single write transaction for up to `CommitIntervalSeconds = 30`s per commit batch.
The GUI's `PRAGMA busy_timeout` was only 15s — shorter than a Worker batch — so a
GUI write that landed mid-batch waited out its timeout and threw
`SQLITE_BUSY`/"database is locked". Bumping the timeout alone can never *guarantee*
success: any timeout, however large, can still be exceeded under contention.

**Fix — cross-process write serialization via a per-set lock file.** In
`SqliteSetDatabase`, every **write** now takes a machine-wide exclusive lock before
touching SQLite: it opens a marker file `set-{id}.db.writelock` with
`FileShare.None`, so only one process can hold it. The wait
(`AcquireCrossProcessWriteAsync`) polls (25 ms) and is **cancellable but unbounded**
— there is no timeout that could re-manufacture the failure — and the OS releases
the handle automatically if the holder crashes. Because writers on a given set now
serialize across processes, SQLite's own write lock is never actually contended,
so the busy-timeout race can't occur.

- New `WriteLockAsync` (acquire file lock → then the in-process gate) wraps every
  standalone write: `InsertDiscAsync`, `UpdateDiscAsync`, `MarkDiscAsBadAsync`,
  `CreateFileRecordAsync`, `UpdateFileRecordAsync`, `MarkFilesDeletedByDirectoryAsync`,
  `MarkFilesDeletedBySourcePathsAsync`, `RemapSourcePathPrefixAsync`,
  `CreateFileChunkAsync`.
- `BeginTransactionAsync` takes the file lock for the whole transaction (covering
  `ClearCatalogAsync`, `ImportLegacyRecordsAsync`, and every batch commit), released
  in `TransactionScope.Dispose` after the gate.
- Reads deliberately **don't** take the file lock (WAL keeps them concurrent).
- The `_inTransaction` reentrancy short-circuit is honored so inside-transaction
  writes don't re-acquire either lock.
- `busy_timeout` raised 15s → 30s purely as a backstop for brief WAL-checkpoint
  edge cases.
- `RemoveSetDatabaseFile` now also deletes `.writelock` so it isn't orphaned when a
  set is deleted.

**Files.** `SqliteSetDatabase.cs` (file-lock machinery + write methods),
`SqliteCatalogRepository.cs` (`.writelock` cleanup).

**Related, not yet fixed.** The Worker's set 4 sources include `C:\ProgramData`, so
it backs up its own live catalog DB files (`set-4.db-shm` "File region is locked").
`C:\ProgramData\LithicBackup` should be excluded from backups. See separate note.

## FIXED: Spurious "scanning newly added folders" on save after only browsing the tree (2026-07-18)

**Symptom.** The user edited a set, browsed around in the source treeview
(expanding folders to look, but *not* toggling any checkbox), then saved/closed —
and the app announced "Scanning newly added folders…" and began scanning hundreds
of thousands of files. Nothing had actually been added.

**Root cause.** `MainViewModel.ReconcileDestinationAfterEditAsync` had one
fast-path skip: `SelectionsEquivalent(originalSelections, newSelections)`. But
`ToModel` persists **display-only** `IsExpanded` state, and `SelectionsEquivalent`
compares the full serialized JSON *including* `IsExpanded`. So merely expanding a
folder makes the two trees differ, defeating the fast-path, and the reconcile
proceeds to its added-roots scan — which (unlike the removed-files query) was
**not** scoped to the set of folders the user actually toggled. Result: a huge
filesystem walk fired purely because the user opened some folders to look.

**Fix (two parts).**
1. **Gate on real changes.** After the `SelectionsEquivalent` check, added a
   second fast-path: `if (changedPaths.Count == 0) return;`. `changedPaths`
   (`SourceSelectionViewModel.ChangedSelectionPaths`) is populated *only* when a
   checkbox is genuinely toggled (`RequestSelectionSettle`) or auto-include-new is
   flipped (`ApplyAutoIncludeNew → _recordChangedPath`); expanding/collapsing
   never records anything. So if nothing was recorded, the edit changed no
   coverage and the whole scan is skipped. This directly implements the agreed
   design of "track which directories the user actually clicks on to know what to
   scan."
2. **Make the reconcile itself optional, defaulting to "ask".** Added a
   `ReconcileMode` user setting (`ReconcileAfterEditMode` enum: `Ask` (default) /
   `Always` / `Never`) exposed as three radio buttons in the Settings dialog.
   After a real change, `ReconcileDestinationAfterEditAsync` consults the mode:
   `Never` skips the scan (folders sync on the next full backup), `Always`
   reconciles silently, and `Ask` shows a Yes/No prompt ("You changed which
   folders … Scan now?") so a large edit never kicks off a long scan without
   consent. The decision lives inside the method after the two fast-path returns,
   so it's only reached when a checkbox was genuinely toggled.

**Files.** `MainViewModel.cs` (second fast-path + `ReconcileMode` switch),
`UserSettings.cs` (`ReconcileMode`), `ReconcileAfterEditMode.cs` (new enum),
`SettingsDialog.xaml`/`.xaml.cs` (radio buttons).

## FIXED: Cleanup wrongly purged in-scope backups ("it forgot my C: drive is backed up") (2026-07-18)

**Symptom.** After a user removed `C:\Users` from the J: set's sources and ran
Cleanup (catalog scan → purge, then destination-filesystem scan → purge), the
app "somehow forgot that anything in my C drive is backed up." Live inspection of
`set-4.db` confirmed the damage: of the C: catalog rows, only **2,867 were still
active** and all of them were the junk the user *wanted gone*
(`C:\Users` 1,395 + `C:\ProgramData` 1,472), while **612,663 C: rows were marked
deleted — including 16,760 `C:\mIRC` files (Version 1, no active replacement)**
even though `C:\mIRC` is explicitly selected (`IsSelected = true`) in the set's
saved selection tree. The wrongly-purged rows also had their destination copies
deleted from J:, so those backups are physically gone until re-run.

**Root cause.** `MainViewModel.StartOrphanedDirsFlow` handed the cleanup view
model the **live in-memory `SelectedBackupSet`** object. Cleanup decides what to
purge by asking, for every catalogued file, whether it is still covered by the
set's selection tree (`OrphanedDirectoriesViewModel.IsDirectoryInSources` →
`SelectionCoversPath`). If the in-memory `SourceSelections` is ever stale (the
worker persists auto-include materialisations to the catalog *out-of-process*, so
the GUI's copy can drift) or partial/mid-edit, entire branches of the tree are
missing — and every catalogued file under a missing branch classifies as
`RemovedFromSources` and gets purged. That is how in-scope C: content
(`C:\mIRC`, selected VirtualBox VMs, etc.) was mass-deleted while the current,
correctly-saved tree still selects it. The classification logic itself
(`SelectionCoversPath`, `SourceSelection.*`) is correct; the bug was feeding it a
non-authoritative tree.

**Fix.** `StartOrphanedDirsFlow` now reloads the set **fresh from the catalog**
(`await _catalog.GetBackupSetAsync(setId)`) before constructing the cleanup view
model, so classification always runs against the fully-persisted, authoritative
selection tree — never a stale or mid-edit in-memory copy. This mirrors the
worker's own `MaterializeDiscoveredDirectoriesAsync`, which already re-reads fresh
"rather than persisting the worker's in-memory copy [which] can be stale."
Note: a naive "refuse to purge if too many files are flagged" guard was rejected
as the fix — a legitimate large exclusion (e.g. removing `C:\Users`, 581K files)
would false-positive. Classifying against the true tree is the correct guard.

**Recovery.** Source files are intact; the wrongly-purged J: backups are gone from
disk but will be re-created on the next backup of the J: set (the sources still
select them).

## FIXED: Excluding a directory with materialised descendants never stuck (2026-07-18)

**Symptom.** The user excluded `C:\ProgramData` from the J: set **several times**,
including the last edit, yet the saved selection tree kept coming back as
`IsSelected = null` (partial), auto-include on, with the worker-materialised
system-junk leaves under it intact (e.g.
`C:\ProgramData\Microsoft\Diagnosis\Temp`, `…\IDrive\…\Enum`) — so it kept being
backed up and re-accumulating. `C:\Users`, excluded the same way, tombstoned fine.
The one difference: `C:\ProgramData` had explicit `IsSelected = true` descendant
leaves (pinned earlier by the worker's auto-include materialisation);
`C:\Users` had none.

**Root cause.** A collapsed directory restores its saved child selections lazily:
`ApplySelectionAsync` stashes the saved subtree in `_restoredModel` and sets
`_pendingDeferredRestore = true` instead of loading children. When the user then
excluded the node, `IsSelected` was set to `false` — but the deferred restore was
**not** invalidated. On the next expand or settle, `LoadChildrenAsync` re-applied
`_restoredModel.Children` (restoring the `true` junk leaves), and
`UpdateFromChildren` — which derives a node's tristate purely from its direct
children — then re-derived the excluded parent from those restored children back
to `null` (partial), silently undoing the exclusion before the save. On save,
`ToModel` took its `_restoredModel`-verbatim fallback (reached only when
`IsSelected != false`), persisting the original partial subtree, junk and all.
`C:\Users` had no saved children to re-apply, so nothing dragged it back.

**Fix.** In `SourceSelectionNodeViewModel`, a user-initiated exclusion now
discards the node's deferred/saved subtree state so it can never be resurrected:
- The `IsSelected` setter calls `DiscardSavedSubtreeSelections()` synchronously on
  a `false` user edit (clears `_pendingDeferredRestore`, `_restoredModel`,
  `_orphanedChildModels`) — synchronously, to beat a lazy expand racing the
  coalesced settle pass.
- `PropagateSelection` hard-excludes the whole subtree on `false`: it discards
  this node's saved state and recurses into every loaded descendant via
  `ExcludeSubtree()`, forcing each to excluded and clearing its deferred state
  too. Nothing a later expand or `UpdateFromChildren` ripple can do will re-derive
  the node to partial.

Safe because `ToModel` serialises an excluded node as a bare tombstone (returns at
its `IsSelected == false` branch before it would consult `_restoredModel`).

**Recovery.** With the fix, re-excluding `C:\ProgramData` once persists a clean
`{ Path: C:\ProgramData, IsSelected: false }` tombstone; the worker won't
re-materialise under a `false` node (`MaterializeInNode` early-returns on
`IsSelected == false`), so it stays excluded for good.

## FIXED: Turning off "auto-include new subdirectories" left removed content undeleted (2026-07-16)

**Symptom.** A user had 100+ GB of `C:\Users` data in the destination that they
no longer wanted. They removed `C:\Users` from the set's sources, confirmed the
post-edit "remove these from the destination?" dialog — yet the files stayed in
the destination, and a subsequent "Scan Destination Filesystem" + purge also
left them. Live inspection of `set-11.db` showed **664,314 `C:\Users\` records
still marked active** (`IsDeleted = 0`), with only 16,942 ever marked deleted.

**Root cause.** Two compounding issues:

1. *The reconcile never saw the removal.* The set's `C:\` root is *partial*
   (`IsSelected = null`) with `AutoIncludeNewSubdirectories = false` and only a
   few explicit children (none of them `Users`). `C:\Users` had been covered
   *only* by the drive root's auto-include-new rule. When the user turned that
   rule **off**, every unlisted descendant (all of `C:\Users`) dropped out of the
   selection — but the post-edit destination reconcile
   (`MainViewModel.ComputeRemovedFilesTargeted`) scopes its catalog scan to the
   paths in `SourceSelectionViewModel._changedSelectionPaths`, and **only the
   `IsSelected` checkbox recorded into that set** (via `_requestSelectionSettle`).
   `AutoIncludeNew`'s setter recorded nothing, so `changedPaths` was empty, the
   method hit its `changedPaths.Count == 0` early-return, and reported zero
   removed files. The old comment there wrongly assumed auto-include only governs
   *future* entries — true only if every existing descendant is materialised as
   an explicit selection node, which an unexpanded drive root's deep descendants
   are not.

2. *The destination scan can't catch active records.* `WalkDestination` skips any
   on-disk file that still has an active catalog record, so once the rows stayed
   active nothing downstream could remove them either.

**Fix.** Added an `Action<string>? _recordChangedPath` delegate to
`SourceSelectionNodeViewModel`, wired from `SourceSelectionViewModel` to
`_changedSelectionPaths.Add`. `ApplyAutoIncludeNew` now records the toggled
directory's path (on any user-initiated toggle) so the post-edit reconcile
rescans that subtree. Turning auto-include **off** on `C:\` therefore now scans
all `C:\` catalog files and the "included before AND excluded now" filter flags
the dropped descendants for the removal-confirmation dialog + purge. Recording on
turn-*on* is harmless (the filter yields no removals when coverage only grew).
Updated the stale `changedPaths.Count == 0` comment.

**Cleaning up the existing orphans (already-affected sets):** the fix only
prevents recurrence. To purge the 664k rows that were already orphaned, run
**Cleanup → Scan Catalog** (NOT "Scan Destination Filesystem"): the catalog scan's
`RemovedFromSources` phase uses `IsDirectoryInSources`, which correctly returns
false for `C:\Users\…` under the current selection, so those rows are flagged and
**Clean Selected** marks them deleted and deletes their destination copies. No
data was lost — the rows were still active, so nothing had been deleted; they
simply were never cleaned.

**Possible follow-up (not done):** make "Scan Destination Filesystem" also flag
on-disk files whose active catalog record's `SourcePath` is no longer covered by
the current selection, so the user's instinct ("scan the destination and purge
everything that shouldn't be here") works without needing the catalog scan.
`DestPathRecord` already carries `SourcePath`, so the selection check could be
threaded into `WalkDestination`.

## FIXED: Unobserved-task crash — empty path passed to DirectoryInfo during child reconcile (2026-07-16)

**Symptom.** `crash-gui-*.log` showed
`System.ArgumentException: The path is empty. (Parameter 'path')` at
`Path.GetFullPath` → `DirectoryInfo..ctor` in
`SourceSelectionNodeViewModel.EnumerateChildEntriesAsync`, surfaced via
`TaskScheduler.UnobservedTaskException`.

**Root cause.** The virtual "All Drives" root node has `Path == ""` (its children
are the drive roots, populated by `SourceSelectionViewModel`, not enumerated from
disk). `EnumerateChildEntriesAsync` built `new DirectoryInfo(Path)` *before* its
`try`, so an empty path threw `ArgumentException`. When a re-expand triggered
`ReconcileChildrenAsync` on the root, the faulted Task's result was discarded and
the exception became an unobserved-task crash.

**Fix.** `EnumerateChildEntriesAsync` now returns `(empty, ReadFailed: true)`
immediately when `Path` is empty, before constructing `DirectoryInfo`. Callers
already treat `readFailed && entries.Count == 0` as "couldn't read — leave the
existing children intact", so the root's drive nodes are preserved and nothing
throws.

## FIXED: "Scan Destination Filesystem" stalled for many minutes before the walk started (2026-07-15)

**Symptom.** After the UI-thread fix below, the app stayed responsive but the
destination scan sat for 20+ minutes showing no progress before it suddenly
"began scanning" (the catalog load, not the walk, was the bottleneck).

**Root cause.** The scan loaded its catalog snapshot via the general-purpose
`GetAllFilesForBackupSetAsync`, which (a) hydrates all 14 columns of every row
into a `FileRecord` — 14 `GetOrdinal` string lookups + 2 `DateTime.Parse` per row
— and (b) ends with `ORDER BY f.SourcePath, f.Version DESC`. The ORDER BY forces
SQLite to materialise and sort the *entire* result set before returning the first
row, so `rowProgress` never advanced (no rows yet) and the whole set had to be
read + sorted up front. On a large set that's minutes of apparent hang, then the
walk starts the instant the sort completes — exactly the reported symptom.

**Fix.** Added a dedicated lightweight query
`ICatalogRepository.GetDiscPathEntriesForBackupSetAsync` that selects only the
three columns the walk uses — `DiscPath`, `IsDeleted`, `SourcePath` — read
positionally (no `GetOrdinal`, no `DateTime.Parse`) and **without any ORDER BY**.
Unsorted, SQLite streams rows straight off the disc/file indexes, so
`rowProgress` advances from the first 5000-row batch and there's no giant
materialise-and-sort. `WalkDestination` now consumes a
`Dictionary<string, List<DestPathRecord>>` (a `readonly record struct` of just
`IsDeleted` + `SourcePath`) instead of full `FileRecord`s. The heavy
`GetAllFilesForBackupSetAsync` is unchanged and still used by the catalog scan,
which needs full records and the ordering.

## FIXED: "Scan Destination Filesystem" froze the UI thread on large catalogs (2026-07-15)

**Symptom.** Clicking **Scan Destination Filesystem** in the Cleanup / Orphaned
Directories view left the whole page greyed out with a busy cursor and the app
genuinely unresponsive for minutes — a hard UI-thread freeze, not just a
no-feedback cursor.

**Root cause.** `OrphanedDirectoriesViewModel.ScanDestinationAsync` offloaded
only the destination *walk* to `Task.Run`. The catalog load
(`GetAllFilesForBackupSetAsync`) and the disc-path → records dictionary build
ran on the UI thread *before* the `Task.Run`. `GetAllFilesForBackupSetAsync` is a
synchronous SQLite `ExecuteReader` + row loop guarded by
`await LockAsync(ct).ConfigureAwait(false)`; when the lock is uncontended the
await completes synchronously, so `ConfigureAwait(false)` never hops threads and
the entire read + dictionary build execute on (and freeze) the UI thread. For a
large catalog that's a multi-minute freeze — matching the report exactly.

**Fix.** Moved the catalog load *and* the dictionary build inside the existing
`Task.Run` (now an `async` lambda), mirroring the working `LoadAsync` "Scan
Catalog" path. A `Progress<int>` reports "Loading catalog: N records…" during the
read. Dropped the now-unneeded `Mouse.OverrideCursor = Cursors.Wait`/`null`
(the greyed Scan button via `IsScanningDestination` is the feedback). Only the
final `Items.Add` marshals back to the UI thread.

## FIXED: Post-edit destination reconcile showed a busy cursor with no feedback, no cancel, and could "stick" (2026-07-15)

**Symptom.** After deselecting folders in a set and closing the editor, the app
sat on a busy (Wait) cursor for a while, then popped the "remove them from the
destination?" review dialog; confirming the removal left the app showing the
busy cursor indefinitely even though it was responsive and no status indicated
any work.

**Root cause.** The whole post-edit reconcile flow
(`MainViewModel.ReconcileDestinationAfterEditAsync` → `PromptAndPurgeRemovedAsync`
/ `PromptAndBackupAddedAsync`) signalled progress only via a global
`Mouse.OverrideCursor = Cursors.Wait` cleared in a `finally`. That gave no
on-screen feedback and no way to cancel, and a long catalog reconcile running on
with no status looked exactly like a "stuck" app; any gap in the set/clear
pairing (a global override) could also leave the cursor visually stuck.

**Fix.** Replaced the busy cursor in that flow with a reusable modal progress
dialog (`Views/ProgressDialog` + `ViewModels/ProgressDialogViewModel`), driven by
`ProgressDialog.RunAsync<T>(owner, title, message, cancellable, work)`:
- The removed-files **scan** and the added-files **scan** run in a *cancellable*
  dialog that states what it's doing and reports a live count ("Checked N files,
  M to remove…"); closing it (X or Cancel) cancels the token, aborts the scan,
  and deletes nothing.
- The **purge + catalog reconcile** runs in a non-cancellable progress dialog
  (the user already confirmed the deletion; aborting mid-purge would desync the
  catalog and destination), so it always shows live status and the window
  deterministically closes when the work finishes.
- `ComputeRemovedFilesTargeted` / `ComputeRemovedFilesFull` now take an
  `IProgress<string>` + `CancellationToken` and check the token / report counts
  throttled at `ProgressUpdateIntervalMs`.

Because the dialog's lifetime is tied to the work (closed in the work's
completion continuation) and no global cursor override is used in this path, the
stuck-cursor class of bug can't recur here. (Other paired `Mouse.OverrideCursor`
sites — editor open, Cleanup/Orphaned purge, SourceSelection save — were left
as-is.)

## FIXED: Files open in their editor (e.g. KeyNote `.knt`) were silently skipped, so no version history accumulated (2026-07-15)

**Symptom.** A KeyNote NF note (`philosophy.knt`) kept in memory/open in KeyNote
never showed up with version history under `_prev` (`D_prev`), even though the
version-chain / `_prev` mechanism itself works for closed files.

**Root cause.** The continuous backup path read every source file with
`FileShare.Read`. That share mode *denies writers* — so a file another process
holds open **for writing** (KeyNote keeps its `.knt` open with a lock that permits
only `FileShare.ReadWrite`) cannot be opened, throwing a sharing violation. The
file was then counted as a failed file and hidden inside the truncated
"…N more failed files" summary, so it silently never got backed up or versioned.

Proven with a lock test: `philosophy.knt` (held open by KeyNote) could **not** be
opened with `FileShare.Read`/`None`, but **could** with `FileShare.ReadWrite`.

**Fix.** Every source-side read in the continuous backup path now opens with
`FileShare.ReadWrite` (the standard share mode for backing up live/open files):
- `DirectoryBackupService.CopyFileAsync` / `CopyFileWithHashAsync` (source stream),
- `DirectoryBackupService.ComputePrefixHashAsync`,
- `DirectoryBackupService.WriteNewBlocksAsync`,
- `DirectoryBackupService.ComputeFileHashAndSizeAsync` (safe for dest callers too —
  they never write concurrently),
- new `DirectoryBackupService.ReadAllBytesSharedAsync` helper replacing
  `File.ReadAllBytesAsync` (which forces `FileShare.Read` internally),
- `BlockDeduplicationEngine.ProcessFile` (source stream).

Deliberately left as `FileShare.Read`: `BackupOrchestrator` (intentional read-lock
for disc-burn consistency) and the restore/verify/analysis paths (not the
continuous write path).

**Separate, dominant environment issue (NOT a code bug).** set-4 ("backup to j:")
targets **J:, which is 100% full — 0 GB free of 1749 GB** — so it physically
cannot write new versions regardless of this fix. The code fix's effect is visible
on set-11 ("backup to i:", has free space) once the open `.knt` is re-saved after
deploy. The backup scope is also very broad (C:\Windows\Temp, browser caches,
$RECYCLE.BIN, Unreal DDC → thousands of churned files per cycle), which is what
fills J:.

## FIXED (definitively, v1.0.11): MSI upgrade couldn't close the GUI — installer *asks* the GUI to exit itself over IPC (2026-07-15)

> **Update (v1.0.11) — the actual root cause and the simple, definitive fix.** The
> v1.0.9 `KillLithicGui` taskkill CA (below) was *necessary but not sufficient*, and
> the user hit "the same error" again on a real upgrade. The reason: this user runs
> the GUI **elevated (High integrity)**, but a double-clicked per-machine `.msi` runs
> its pre-`InstallValidate` immediate custom actions in the **client process at the
> invoking user's Medium integrity**. Under Windows UIPI a Medium process **cannot**
> terminate a High-integrity one — `taskkill` returns Access Denied, which
> `Return="ignore"` silently swallowed, the `.exe` stayed locked, and
> `InstallValidate` raised the files-in-use dialog exactly as before. Confirmed by a
> P/Invoke integrity-level probe (GUI = High, CA = Medium).
>
> **A brief detour (v1.0.10, since removed): a self-elevating WiX Burn bundle.** Wrapping
> the MSI in a bundle that elevated up front *did* work (the elevated engine's kill
> could terminate the High GUI), but it was the wrong tool: it needed a second UAC
> prompt, shipped a 60 MB `.exe` wrapper, and — in `/passive`/`/quiet` automation —
> could force a machine **reboot** when a package returned 3010. Both the elevation
> and the reboot risk exist *only* because we were trying to KILL the GUI from outside.
>
> **The definitive fix (v1.0.11): don't kill it — ask it to exit.** A process can
> always shut *itself* down regardless of integrity level, so no elevation is needed.
> The GUI now runs a tiny listener (`App.xaml.cs`: a `ThreadPool.RegisterWaitForSingleObject`
> on a session-local named `EventWaitHandle` `"LithicBackup.Shutdown"`, DACL granting
> Authenticated Users `Modify|Synchronize` so a Medium signaller can Set it even against
> a High GUI — an unlabeled event is Medium integrity, so no-write-up doesn't block it).
> When signalled it performs the same graceful shutdown as a Restart-Manager close
> (`ShutdownForRestartManager`), releasing `LithicBackup.exe`. The installer signals it
> via a managed **DTF custom action** `SignalLithicGuiShutdown`
> (`installer\CustomActions\CustomAction.cs`, built to `LithicBackup.CustomActions.CA.dll`
> and embedded as a `<Binary>`), scheduled `Before InstallValidate`, `Impersonate="yes"`:
> it opens + Sets the event, then waits (bounded ~15 s) for `LithicBackup.exe` to exit.
> By the file-in-use check the `.exe` is already free. **No taskkill, no elevation, no
> Burn bundle, no forced reboot** — and we ship a plain `.msi` again.
>
> **Bootstrap caveat (unavoidable, minor).** IPC only helps once the *running* build
> already contains the listener, so the upgrade that first delivers it (onto a
> pre-listener build) can't be signalled. Two things cover this: (1) the in-app updater
> already closes the old GUI itself around launching the installer, and the custom
> action's *wait* removes the race even for a listener-less build; (2) a manual
> double-click over a still-running pre-listener GUI needs the user to close it once.
> From any listener build forward, every upgrade is seamless.
>
> Why the event is session-local (not `Global\`): the installer's pre-InstallValidate
> action runs in the user's own msiexec client process — same session as the GUI — and
> a non-admin GUI lacks `SeCreateGlobalPrivilege` to create a `Global\` object anyway.
>
> **Update (v1.0.9) — superseded by the above.** The cooperative WndProc / `EndSessionMessage` approach
> described below was shipped (v1.0.5/1.0.6) but **did not work in practice** — the
> user still hit "The setup was unable to automatically close all requested
> applications" on a real upgrade. Two reasons: (1) the main window is hidden in
> the tray, so the Restart Manager frequently can't message it at all, and (2)
> `util:CloseApplication`'s terminate fallback runs via `WixCloseApplications`,
> which is scheduled **after `InstallInitialize`** — i.e. **after `InstallValidate`**,
> the standard action that performs the file-in-use check and raises the dialog.
> The terminate therefore always ran too late to prevent it.
>
> **The definitive fix** (`installer\Package.wxs`) stops relying on the app
> cooperating at all. `util:CloseApplication` is removed and replaced with a Type 34
> immediate custom action `KillLithicGui` that runs
> `taskkill /F /IM LithicBackup.exe`, scheduled **`Before InstallValidate`** in
> `InstallExecuteSequence`. By the time MSI checks for open files the process is
> already gone, so the file-in-use dialog can never appear. The GUI runs unelevated
> (`asInvoker` — no app.manifest / `<ApplicationManifest>`), so the impersonated
> immediate CA (`Impersonate="yes"`) kills it with no special rights;
> `Return="ignore"` makes taskkill's exit-128 "not running" case a harmless no-op
> (first-time installs, already-closed GUI). This also fixes the bootstrap case:
> the kill CA lives in the *new* MSI, so it runs even on the very upgrade that first
> delivers it. The WndProc/`OnSessionEnding` handlers in `MainWindow`/`App` are now
> only relevant for genuine OS logoff/shutdown; they are no longer load-bearing for
> the installer.

**Symptom.** During an MSI upgrade the installer's Restart Manager tries to close
the running GUI. Instead of exiting, LithicBackup showed its "Minimized to tray"
balloon and kept running, so `LithicBackup.exe` stayed locked and the installer
popped **"The setup was unable to automatically close all requested applications."**
Cancelling from there rolled the upgrade back but could still route through a
wizard page offering to *launch* the (old) app.

**Root cause.** Two things compounded:
1. `App.xaml` sets `ShutdownMode="OnExplicitShutdown"`, so closing a window never
   ends the process — only an explicit `Application.Shutdown()` does.
2. The installer (`installer\Package.wxs`, `util:CloseApplication`
   `EndSessionMessage="yes"`) posts `WM_QUERYENDSESSION` / `WM_ENDSESSION`
   **directly to the visible main window's HWND**. WPF only raises
   `Application.SessionEnding` for session messages that hit its own hidden
   management window, so `App.OnSessionEnding` never fired. The message fell
   through to `MainWindow.OnClosing`, which saw `IsExiting = false` and minimized
   to tray. The earlier `OnSessionEnding` override was therefore dead code for
   this path.

**Fix.** `MainWindow` now hooks its own window procedure
(`SourceInitialized` → `HwndSource.AddHook(WndProc)`) and handles the session
messages where they actually arrive: `WM_QUERYENDSESSION` → `App.MarkRestartManagerExit()`
(sets `IsExiting`, approves the close); `WM_ENDSESSION` with `wParam != 0` →
`App.ShutdownForRestartManager()` (sets `IsExiting` **and calls `Shutdown()`**, the
real exit that `OnExplicitShutdown` requires); `WM_ENDSESSION` with `wParam == 0`
(session vetoed) → `App.AbortRestartManagerExit()` (keeps running in tray).
`OnSessionEnding` also now calls `Shutdown()` for the genuine logoff/shutdown path.
Because the GUI now releases its `.exe` promptly, the installer never hits the
files-in-use dialog, so the cancel→"launch old app" path is no longer reachable.

**Bootstrap caveat.** The fix only prevents the hang once the *running* GUI
already contains it. The upgrade that first delivers it must still close the old
(unfixed) GUI — done by exiting it before the upgrade (or the installer's
`TerminateProcess="1"` force-close fallback). No automated test: reproducing it
needs a real elevated MSI run against a live interactive GUI.

## FIXED (both parts): Atomically-saved files (e.g. KeyNote .knt) never accumulate versions (2026-07-15)

**Symptom.** A file edited by an application that saves *atomically* — writing a
temp file then replacing/renaming the original (KeyNote NF `.knt`, and many text
editors) — is re-copied on every save but **never accumulates versions in `_prev`**,
and its version number stays stuck at 1. Diagnosed on the user's live catalogs:
`D:\youtube\philosophy\philosophy.knt` had two catalog rows, **both Version 1, both
`IsDeleted = 1`**, different DiscIds, **different hashes** (content genuinely changed
2026-07-12 → 2026-07-15). No `_prev` row was ever cut. Meanwhile files KeyNote writes
in place (its `_BAK@Dn`/`_BAK@Wn` rotation copies) *did* version correctly
(`philosophy_BAK@D5.knt` reached v4 with `.v3`/`.v2` in `D_prev`).

**Root cause.** An atomic save briefly removes the original file. Continuous backup
sees the disappearance and soft-deletes the catalog record (`IsDeleted = 1`), then
sees the replacement as a brand-new file. `SqliteSetDatabase.GetLatestVersionInfoAsync`
filters `WHERE IsDeleted = 0`, so the next backup finds **no prior version** →
`hasExistingInfo = false` → the `if (isChanged && keepVersions && hasExistingInfo)`
block in `DirectoryBackupService` that moves the old copy into `_prev` never runs, and
the version resets to 1. History is discarded on every save.

**Fix (this commit) — version-chain resurrection.** New
`ICatalogRepository.GetOrphanedVersionInfoAsync` returns the "orphaned history" set:
paths whose *entire* history is tombstoned (latest row `IsDeleted = 1`), so they're
absent from `GetLatestVersionInfoAsync`. `DirectoryBackupService.ExecuteAsync` now
loads this alongside `versionInfo` and, when the live lookup misses, falls back to it
(`resurrecting = true`): it continues the chain (`version = MaxVersion + 1`), the
`_prev` move picks up the old copy still at its live on-disk path and **un-deletes**
that record as a retained version, and the content-identity short-circuit revives an
identical reappeared file in place (un-delete + refresh) instead of leaving it a ghost.
Source-agnostic: any deleted-then-reappeared path now keeps its history.

**Fix part 2 — atomic-save-aware change detection (stops the churn at the source).**
Resurrection *repairs* the chain, but the churn root was that every atomic save
tombstoned the record and cut a fresh `v1` row (the two `philosophy.knt` rows) and
duplicated DiscPaths. The tombstone came from the Worker's move path: an atomic save
renames the original out to a temp/backup name (a move whose *new* name is outside the
set), which `RunMovesAsync` treats as "moved OUT of the set" and hands to
`MarkMovedOutAsync` to soft-delete — even though the app immediately re-creates a file
at the original path. `BackupWorker.MarkMovedOutAsync` now **guards on on-disk
presence**: before tombstoning a "vacated" path it checks `File.Exists`/`Directory.Exists`,
and if something still occupies the path (an in-place replace, not a real removal) it
skips the tombstone, returns `false`, and the caller enqueues the path for a normal
backup so it versions in place. This applies to both the `FellBack` (within-set move
that couldn't relocate) and `oldIn`-only (moved-out) branches. The two fixes compose:
if a poll happens to land inside the save's brief file-absent window and does tombstone,
part 1 (resurrection) still recovers the chain on the next backup. Net result: an
atomically-saved file now versions on the normal in-place path (v→v+1, old copy into
`_prev`) with no tombstone churn.

*Not covered by an automated test:* the guard lives deep in the Worker's USN
move-application path (`RunMovesAsync`), which needs a live NTFS USN journal and the
full worker dependency graph to exercise end-to-end; a proportionate harness doesn't
exist yet. The guard itself is a simple on-disk-presence check, and part 1's
resurrection (covered by `tools/resurrection_test`) is the safety net for the residual
race. Worth adding a worker-level move-classification harness later.

---

## FIXED: Case-only path changes corrupt version history + orphan _prev files (2026-07-15)

**Fixed 2026-07-15** — the new-backup half of this bug is resolved. Every
`SourcePath` comparison/partition in `SqliteSetDatabase` is now `COLLATE NOCASE`
(`GetLatestVersionInfoAsync` `PARTITION BY`, `GetFileCountForBackupSetAsync`
`COUNT(DISTINCT …)`, `GetFileRecordByPathAndVersionAsync`, `GetFileRecordsByPathAsync`,
`GetFileRecordsUnderDirectoryAsync` exact match, `MarkFilesDeletedByDirectoryAsync`
exact match, `MarkFilesDeletedBySourcePathsAsync`). A case-only rename now advances the
single version chain and repoints the old row into `_prev` instead of forking the chain
and orphaning the file. Covered by `tools/case_rename_test` (end-to-end: two real
directory backups against a real per-set catalog with a case-only dir rename in
between; the test fails with the `COLLATE NOCASE` clauses removed). `tools/dir_dedup_test`
still passes (no dedup regression).

**Still open — data repair.** This fix only stops NEW corruption. Existing catalogs
that already forked (e.g. set-11's `forward raytracer\ROADMAP.md` with parallel
`ROADMAP.md`/`roadmap.md` chains and four v4 rows) still need a one-time reconcile:
fold case-variant `SourcePath`s into one chain, renumber versions, drop redundant
"current" rows. The 708 already-orphaned `_prev` files remain cleanable via the
"Untracked Files (destination scan)" cleanup. Sketch below under **Proper fix**.

---

**Symptom:** the destination "Untracked Files" scan lists many `_prev` version
files that have no catalog row. In set-11 (I:\lithicbackup) a direct disk-vs-catalog
diff found **708 orphaned `_prev` files** under `D_prev` (392 `.fileref`, 316 plain)
that no catalog `DiscPath` references. Most (706/708) are legacy from a June catalog
rollback, but **2 are live (July 14–15)** and pinpoint an ongoing bug.

**Root cause — inconsistent case sensitivity in catalog path handling.** Windows
paths are case-insensitive, but the catalog treats `SourcePath` case-*sensitively* in
some places and case-*insensitively* in others:
- `SqliteSetDatabase.GetLatestVersionInfoAsync` partitions with
  `ROW_NUMBER() OVER (PARTITION BY f.SourcePath ...)` under SQLite's default BINARY
  (case-sensitive) collation, so `D:\...\ROADMAP.md` and `D:\...\roadmap.md` become
  **two** partitions, each returning its own "latest" row. The caller then loads
  these into a `Dictionary<string,FileVersionInfo>(OrdinalIgnoreCase)` which
  **collapses them nondeterministically** (last row inserted wins; the outer query
  has no ORDER BY).
- `GetFileRecordByPathAndVersionAsync` matches `f.SourcePath = $path` (case-sensitive).
- The versioning move in `DirectoryBackupService.ExecuteAsync` (~line 786) uses
  `File.Exists` (case-insensitive on Windows) to decide the `_prev` move, but repoints
  the old catalog row via the case-sensitive `GetFileRecordByPathAndVersionAsync`.

When a file's path casing changes between backups (e.g. an editor rewrites
`ROADMAP.md` as `roadmap.md`), `version = existingInfo.MaxVersion + 1` is computed
from whichever casing survived the dict collapse, the physical file **is** moved to
`_prev`, but the repoint lookup uses the current-scan casing and returns null → the
`_prev` file is orphaned, and the catalog accumulates duplicate/parallel version
chains. Confirmed in set-11: `forward raytracer\ROADMAP.md` has simultaneously-active
rows for `ROADMAP.md` v1, `roadmap.md` v2/v3, and **four** `ROADMAP.md` v4 rows, all
pointing at the same physical (case-insensitive) file, plus orphaned
`roadmap.md.v1` and `ROADMAP.md.v3` under `_prev`.
`COUNT(DISTINCT SourcePath COLLATE NOCASE)` = 1 where `COUNT(DISTINCT SourcePath)` = 2
for this file — proof the catalog is double-counting one file.

**Proper fix:** make `SourcePath` handling consistently case-insensitive across the
catalog on Windows. Apply `COLLATE NOCASE` to every `SourcePath` comparison and to the
`PARTITION BY` in `GetLatestVersionInfoAsync` (and the grouping in
`GetFileRecordsByPathAsync`, retention grouping, dedup lookups, etc.), OR canonicalize
`SourcePath` casing at write time so the catalog never stores two casings for one file.
NOCASE partition + NOCASE lookup fixes version numbering and the repoint together so
new backups stop orphaning and stop forking version chains. **Also needs a repair
story for existing data:** the 708 orphaned `_prev` files are cleanable via the
"Untracked Files (destination scan)" cleanup today; the duplicated/forked catalog
version rows need a reconcile (fold case-variant `SourcePath`s into one chain,
renumber versions, drop the redundant "current" rows).

**Not a retention or a save-versioning failure:** current backups DO catalog `_prev`
versions correctly (channels.conf v1–v7 are tracked under `_prev`), and retention
works per the configured "Custom 1" tier (`*.conf` etc. keep all versions ≤10 days).
The orphans are (a) legacy from a June catalog rollback and (b) fresh casualties of
this case-sensitivity bug — not a failure to write version rows.

## ADDED: Dedup-aware "actual backup size" estimate (2026-07-15)

**Problem (roadmap item 6):** the pre-backup coverage scan
(`BackupCoverageViewModel`) summed **raw** file sizes and bucketed files against the
catalog *by path* — it never hashed content, so two identical files at different
paths both counted in full. For a set with dedup enabled this over-stated the space
the backup would actually consume, sometimes badly.

**What shipped:** `DedupSizeEstimator` (`src/LithicBackup.Services/DedupSizeEstimator.cs`),
an opt-in estimator that mirrors `DirectoryBackupService` dedup accounting so its
reported `StoredBytes` matches what a real backup would write:
- **File-level dedup:** size gate first (a size colliding with nothing already
  stored is definitely new → counted full, no read), then item-5 progressive
  prefix-hash escalation for size-colliders (settled after 64 KiB unless a real
  prefix collision forces a full hash). Dedups against both already-stored plain
  content and files seen earlier in the same scan.
- **Block-level dedup:** reads and hashes every block of every file via
  `IDeduplicationEngine`, counting only blocks not already in the store and not
  already seen this run (`seenNewBlocks`) — partial hashing buys nothing here, so the
  pass is exact but expensive and gated behind an explicit user action with a "this
  reads all your data" warning (`RequiresFullRead`).
- Reuses the shared dedup primitives (`GetActivePlainContentSizesAsync`,
  `GetActivePlainContentPathsAsync`, whole-file hash, block store, and the
  path+size+mtime `_hashCache`) so the estimate can't drift from the real result.

Surfaced in `BackupCoverageView` as a "Compute actual size" button (visible only when
a dedup mode is enabled and a target is known); the fast raw-size scan stays the
default. Directory-backup only — disc backups don't dedup.

**Coverage:** `tools/dedup_estimate_test` runs BOTH the real `DirectoryBackupService`
and the estimator over identical inputs and asserts `StoredBytes` equals the bytes
physically written (plain copies + `_blocks/*.blk`, ignoring tiny `.fileref`/`.dedup`
manifests) across no-dedup (stored == raw), file-level (dup + unique + same-size-
different), block-level (files sharing a block, incl. partial last blocks), and an
all-redundant incremental re-run (0 new bytes). All checks pass.

## FIXED: Double-read on large size-colliding files during file dedup (2026-07-15)

**Problem (roadmap item 5):** in directory-backup file-level dedup, a file whose size
collided with other content was hashed in full up front and then, if it turned out
*not* to be a duplicate, read a second time to copy its bytes. The redundant read only
hit files larger than the in-memory buffer budget (small files are buffered on the
first read and copied from memory), but on multi-GB size-colliders it doubled the I/O.

**What shipped:** a progressive prefix pre-check in `DirectoryBackupService`. An
intra-run index `intraRunPlainPrefixes` (size → set of 64 KiB SHA-256 prefixes of
already-stored plain copies) plus `RuledOutByPrefixAsync`: for a large, non-buffered
file whose size collides *only* with other files in this run and **not** with any
already-stored plain content (`IsIntraRunOnlyCollision` = candidate size count ≥ 2 and
size not in `existingPlainSizes`), a cheap prefix hash proves it shares no prefix with
any same-size plain copy stored so far. When ruled out, the full up-front hash is
skipped and `deferHashToCopy` reads the file exactly once (hashing while copying via
`CopyFileWithHashAsync`). When the prefix collides, it escalates to the full hash to
confirm and, if identical, writes a `.fileref`. **Every** plain copy of a colliding
size registers its prefix after landing (`ComputePrefixHashOfBuffer` for buffered
writes, `ComputePrefixHashAsync` for streamed) — required for correctness, or a later
identical file could be stored as a second plain copy (a missed dedup). Existing-content
size collisions deliberately keep the full up-front hash: no schema change, no
destination reads. Test-stub plain writes are excluded from registration (`!stubbedPlain`).

**Coverage:** directory-backup dedup previously had **zero** automated tests. Added
`tools/dir_dedup_test`, which drives the real `DirectoryBackupService` and asserts:
identical files → 1 plain + 1 `.fileref`; different same-size files → 2 plain, 0 ref;
a mixed X / Y(diff, same size) / X sequence → 2 plain + 1 ref resolving to X. Each
scenario runs under both `MemoryBudget = Fixed 0 GiB` (forces the streaming/prefix
path) and the default Auto budget (buffered path) — 24/24 checks pass. The disc harness
still passes 25/25.

## RESOLVED 2026-10-25 (removed with `BackupJobViewModel`): `StartBurnForSavedSet` / `PlanCompleted` had zero callers (2026-07-15)

Discovered while wiring roadmap item 4. `MainViewModel.StartBurnForSavedSet` and
`BackupJobViewModel.PlanCompleted` (raised at ~line 559) have **no remaining callers**
in `src\` — they were reached only through `ShowJobConfig`, which the item-2 cleanup
deleted. The item-2 FIXED note kept `StartBurnForSavedSet` believing it was live, but a
`grep` for both symbols now returns only their own definitions. Proper fix: delete
`StartBurnForSavedSet`, the `PlanCompleted` event, and its `Invoke` (and re-check
`BackupJobViewModel` for other now-dead members freed up by that). Left for a focused
follow-up rather than folded into the item-4 UX change.

## ADDED: Plan-time disc-format compatibility warning (suggest UDF) (2026-07-15)

**Feature (roadmap item 4):** the disc `FilesystemType` (ISO 9660 / Joliet / UDF) was
chosen in Settings and only *acted on* at burn time — `ZipMode.IncompatibleOnly` (the
default) silently auto-zips any file whose disc path violates the format's
name/path/depth limits. A set full of long Unicode paths burned as ISO 9660 got quietly
zipped wholesale with no chance to reconsider the format.

**What shipped:** `DiscCompatibilitySummary` (Core.Models) +
`IBackupOrchestrator.SummarizeCompatibility(plan, filesystemType)` tally how many
planned files (and bytes) would be zipped for a given format, using the **same**
per-file predicate the burn applies — both now route through a shared
`BackupOrchestrator.IsCompatibleForDisc`, which checks the **disc-relative** path
(`GetRelativeStagingPath`) rather than the raw source path, so the summary can't
disagree with what the burn zips. (The burn's own zip check at the ZipMode branch was
switched from `file.FullPath` to that helper — the correct input, since the disc
filesystem only ever sees the disc-relative path.) In the GUI,
`MainViewModel.WarnAndMaybeSwitchToUdf` runs the summary in the disc-burn path (after
planning, before the burn); when a significant fraction would be zipped
(≥5% of files, ≥5% of bytes, or ≥20 files) and the format isn't already UDF, it shows a
Yes/No/Cancel warning offering to switch this run to UDF. Switching just flips
`job.FilesystemType` (no re-scan — bin-packing is capacity-based and
format-independent). `ZipMode.IncompatibleOnly` remains the fallback for the handful of
files still incompatible under the chosen format. Directory backups are unaffected
(no filesystem-format limits). Harness test
`plan-time-compat-summary-counts-incompatible` verifies the counts; 25/25 pass.

## FIXED: Graceful re-plan when a disc over-reports its capacity (2026-07-15)

**Problem (fail-safe, not graceful):** when media physically holds less than
`GetMediaInfoAsync` reported, the planner bin-packs to the reported size and the burn
only discovers the shortfall mid-write. The burner threw a plain `IOException` once
committed bytes exceeded true capacity, so the whole backup **aborted** — correct
(no silent truncation) but needlessly destructive when the remaining files could
simply spill onto more discs.

**Fix:** introduced a typed `DiscCapacityExceededException` (in `IDiscBurner.cs`)
carrying `ObservedCapacityBytes` (the largest byte count known to fit).
`SimulatedDiscBurner` now throws it when `committedBytes + fileSize` exceeds its
`ActualCapacityBytes` knob, and clears the disc-shelf directory at burn start so a
failed attempt leaves no stale content for the retry. `BackupOrchestrator.ExecuteAsync`
catches it — guarded by `when (!hadIncomingCarry)` so a split spanning in from a prior
*recorded* disc still aborts safely (restarting would double-write committed chunks) —
caps every remaining disc to the observed capacity (`capacityCap`), re-packs all
not-yet-burned files (staged sources + carry + overflow + re-queued + later
allocations, deduped by path), splices the fresh allocations into the current slot,
resets carry/overflow/re-queued, and `continue`s without advancing `discIndex` (the
`finally` releases in-place locks and cleans staging). `ExecuteAsync` now works from a
mutable local `allocations` list rather than the immutable `plan.DiscAllocations`. The
`disc-over-reports-capacity` harness test was rewritten to assert graceful recovery
(succeeds across ≥2 discs, no disc exceeds the observed 100 KB, restore matches);
24/24 harness tests pass.

## FIXED: Removed dead schedule-wipe code path (`ShowJobConfig` cluster) (2026-07-15)

**Problem (dead code + latent footgun):** `MainViewModel.ShowJobConfig` had **zero
callers** but dragged along a null-returning schedule builder. Its `PlanCompleted`
handler called `SaveBackupSetAsync(..., jobConfig.BuildSchedule())`, and
`BackupJobViewModel.BuildSchedule()` returns `null` when `ScheduleEnabled` is false —
so if this path were ever re-wired it would wipe a stored schedule to null (reverting a
set to Off/Interval on reload) whenever the config checkbox happened to be off,
inconsistent with the live save path `SyncSettingsToJobOptions`, which preserves the
existing schedule object.

**Fix:** deleted the entire dead cluster reachable only from `ShowJobConfig` —
`ShowJobConfig`, `SaveBackupSetAsync`, `RestoreJobOptions`, `ApplySourceSettings`
(all in `MainViewModel`), and `BackupJobViewModel.BuildSchedule`. Verified no other
callers anywhere in `src\` before removing; `_pendingSettingsSave`, `StartEditFlow`,
`StartNewBackupFlow`, and `StartBurnForSavedSet` are used by live paths and were kept.
GUI builds clean, 0 warnings.

## FIXED: Disc-burn staging inherited source read-only → temp leak + burn-abort landmine (2026-07-15)

**Symptom (two failures from one cause):** `BackupOrchestrator` staged files into
`%TEMP%\LithicBackup\disc-*` via `File.Copy`, which **preserves the source's
read-only attribute**. A large fraction of backed-up content is read-only (git
object/pack files, anything copied from read-only media), so the staged copies were
read-only too. Consequences: (1) the post-burn cleanup `Directory.Delete(stagingDir,
true)` — wrapped in `catch {}` — silently failed on those files and leaked the staging
folder forever; (2) worse, the **unguarded** pre-clean `Directory.Delete` at the top
of the per-disc loop threw `UnauthorizedAccessException` on a leftover read-only file
from a prior run and **aborted the next disc burn** before it started.

**Fix:** added `BackupOrchestrator.ForceDeleteDirectory(path)`, which clears the
read-only attribute on every file (recursive enumerate, best-effort per file) before
`Directory.Delete(path, true)` — mirroring the existing `ForceDeleteFile`/`ClearReadOnly`
in `DirectoryBackupService`. Routed **all seven** staging-cleanup sites through it: the
main per-disc pre-clean and post-burn `finally`, the split-file spill cleanup, and the
consolidate and reburn staging paths (each had its own pre-clean + `finally`). This is
the disc-backup analog of the already-fixed directory-backup read-only deletion bug.

Scope: only `DiscStagingMode.TemporaryCopy` copies plain files to temp, but zipped/split
files and the split spill stage to temp even in `InPlace` mode, so the helper is needed
regardless of mode.

## FIXED: Source tree showed auto-included new folders as unchecked (display/coverage mismatch) (2026-07-14)

**Symptom:** With a *partially-selected* root (e.g. `D:\` selected with some
exclusions) whose `AutoIncludeNewSubdirectories` is ON, a newly-created
subdirectory showed **unchecked** in the Sources tree even though it *was* in
backup scope. The file scanner and the continuous-backup predicate both include
it via `SourceSelection.IncludesUnlistedDescendants` (returns true for a partial
parent with auto-include on), so any files placed in it while the flag is on get
backed up — but the checkbox never reflected that.

**Root cause:** `SourceSelectionNodeViewModel.CreateChildNode` gave a freshly
enumerated child `_isSelected = parent._isSelected ?? false`, so under a partial
(`null`) parent a new folder rendered unchecked regardless of the auto-include
flag.

**Fix (display/serialisation decoupling + pin-on-toggle-off):** `CreateChildNode`
now derives the unlisted-descendant checkbox from the rule the scanner uses —
`_isSelected = parent._isSelected switch { false => false, true => true, null => parent._autoIncludeNew }`
— so a new folder under a partial auto-include parent renders **checked**. Such a
node is flagged `_isAutoIncludeDerived`, and while auto-include stays ON `ToModel()`
**skips** it: the saved selection stays byte-for-byte identical (no bloat, no
reconcile churn — `MainViewModel.SelectionsEquivalent` sees no diff), and the
folder is re-derived from the parent's auto-include on reload. The flag clears the
instant the node gets a real state — a user click, a descendant edit rippling up
through `IsSelected`/`UpdateFromChildren`, or a saved-model restore in
`ApplySelectionAsync`.

**Semantics of turning auto-include OFF:** "Auto-include *new*" governs *future*
folders only — turning it off must NOT retroactively evict a folder it already
adopted. So the `AutoIncludeNew` setter, on a true→false transition, **pins** every
currently-covered derived descendant (clears its `_isAutoIncludeDerived` flag so
`ToModel` serialises it) as it propagates the flag down. A pinned directory that
has loaded children keeps them explicit, so `IncludesUnlistedDescendants` returns
the now-off flag and genuinely new folders stay excluded; a pinned directory with
no loaded children serialises as a fully-selected subtree, preserving its current
content. Net effect: display agrees with coverage, already-adopted folders survive
an auto-include-off toggle, and only future additions are excluded.

**Proper fix (worker-side materialisation — the durable half):** the editor-side
pinning above only reaches folders that are *materialised* in the tree (loaded/
expanded); an auto-include-covered folder the user never expanded would still drop
from scope if auto-include was turned off before it became an explicit entry. There
is a real difference between a folder's files being backed up via the *live rule*
and the folder being a *persisted checked entry* — only the latter survives the
rule changing. The continuous-backup worker now closes that gap: when it discovers
a **newly-created** directory (USN `USN_REASON_FILE_CREATE`, or a FileSystemWatcher
`Created`/`Renamed`) that a set covers *only* through a parent's auto-include rule,
it writes that folder into the set's `SourceSelections` as an explicit
`IsSelected = true` entry — exactly as if the user had ticked it — via
`SourceSelection.MaterializeDirectory` (creates the intermediate directory chain as
partial nodes, the target as selected, inheriting the governing ancestor's
auto-include flag). It re-reads the set fresh from the catalog before mutating so a
poll-interval-stale in-memory copy can't clobber a GUI edit; the reverse race (GUI
overwriting a just-made pin) is benign — while auto-include stays on the folder is
re-pinned on its next change. `MaterializeDirectory` no-ops when the folder is
already explicit or already covered by a fully-selected ancestor. Net effect: a new
folder created under an auto-include parent becomes permanent membership a few
seconds after it appears, so turning auto-include off later never silently drops it.
Detection is scoped to directory **creates** (not arbitrary metadata changes), so
pre-existing rule-covered folders are left as live-rule coverage until they actually
change. *Follow-up not yet done:* a directory that *enters* the covered area via an
intra-volume move (handled by `RunMovesAsync`, not the create path) is backed up but
not yet materialised — low priority; it re-pins on its next in-place change.


## FIXED: Changed file re-burned to the same multisession disc collided/shadowed (2026-07-12)

**Symptom (hardware edge case, follow-on from the multisession fix below):** once
multisession append works, a file that *changed* between two runs to the same set
is re-staged as a new version (v2). If that append lands on the **same physical
disc** as the earlier version, both versions map to the *same* on-disc path (the
disc path was just the drive-relative source path). After `ImportFileSystem()`
imports the earlier session, IMAPI's `AddFile` **rejects the duplicate path**
(burn fails); and even where it didn't, the newer entry would **shadow** the older
one so the earlier version could no longer be read back. This affects only the
`ExecuteAsync` disc pipeline — splits (unique chunk names), repair/re-burn discs
(fresh discs), and consolidation (latest-only) don't collide.

**Fix — version-unique disc paths.** The file's version is now resolved at *staging*
time (`fileVersion = versionInfo[path].MaxVersion + 1`, computable because
`versionInfo` is only mutated at record time) and carried on `StagedFileInfo.Version`.
A new helper `VersionedDiscPath(relativePath, version)` leaves v1 at its natural
path and inserts a `.v{N}` tag before the extension for later versions
(`docs\report.txt` → `docs\report.v2.txt`). Both the `BurnItem` written to disc and
the recorded `FileRecord.DiscPath` use this versioned path, so every version of a
source file occupies a **distinct** disc path — eliminating both the `AddFile`
collision and the restore shadowing. Restore is unaffected by design: it reads bytes
from `DiscPath` on the platter and writes to the destination derived from
`SourcePath`, so a `.v2`-tagged file still restores to the original location.

**Test:** `tools/disc_test_harness` case `changed-file-reburn-gets-distinct-disc-path`
backs up a file, changes it in place, backs up again to the same set, and asserts two
records (versions 1 and 2) with **distinct** disc paths (v2 carrying a `.v2` tag),
then restores the latest content byte-for-byte. Full matrix 24/24. (The simulator
models each session as its own disc surface, so it can't exhibit the single-volume
`AddFile` collision directly; the distinct-DiscPath invariant is what makes the
real-hardware union safe, and that invariant is what the test pins down.)

## FIXED: Multisession append lost earlier sessions' files on real hardware (2026-07-12)

**Symptom (hardware):** An incremental (multisession) backup that *appended* a new
session to a disc that already had data would, on real IMAPI2 hardware, mount
showing **only the newest session's files**. Files written in earlier sessions
became invisible on the volume and therefore unrestorable — a silent data-loss
bug for anyone relying on incremental disc backups. The decision logic
(`DiscSessionStrategy`) and the `SimulatedDiscBurner` handled multisession fine;
the gap was entirely in the real burner and in cross-run disc labelling.

**Two root causes, both fixed:**

1. **No file-system import in the IMAPI2 burn.** `Imapi2DiscBurner.BurnAsync` built
   a *fresh* standalone `MsftFileSystemImage` on every burn — it never set
   `fsi.MultisessionInterfaces` or called `fsi.ImportFileSystem()`, so an appended
   session's directory tree did not carry forward the earlier sessions' entries.
   **Fix:** `format2Data` is now created up front so its `MultisessionInterfaces`
   can be read before the image is built; when `options.Multisession` and the media
   is non-blank, the burner sets `fsi.MultisessionInterfaces` and calls
   `fsi.ImportFileSystem()` (the standard IMAPI2 append pattern) so the new session
   is the union of all prior sessions. **Hardware-untested** — validated by code
   review only, like the rest of the IMAPI2 path. The simulator can't exercise the
   IMAPI union directly (it models each session as its own disc surface), so the
   real-hardware `ImportFileSystem` call remains the one unverified link.

2. **Disc labels/sequence numbers reset every run → collisions.**
   `BackupOrchestrator.ExecuteAsync` computed `discSequence = discIndex + 1`, so
   *every* run's first disc was `Disc-001`. A second run to the same set produced a
   second `Disc-001` record; restore maps a disc *label* to a physical volume, so
   the collision made the second session's files unresolvable even in simulation.
   **Fix:** the run now seeds `sequenceBase` from the set's existing max
   `SequenceNumber` and numbers this run's discs from there, so labels are unique
   across runs (`Disc-001`, then `Disc-002`, …). This also fixes restore for any
   multi-run backup, not just multisession.

**Test:** `tools/disc_test_harness` case `multisession-append-restores-both-sessions`
runs two backups to the same set/burner, asserts the append produces a second disc
record with a unique label, and restores files from **both** sessions byte-for-byte.
Full matrix 24/24.

**Remaining nuance (not a bug, logged for awareness):** with unique labels, the two
sessions of one *physical* multisession disc are recorded as two logical disc
records (`Disc-001`, `Disc-002`). On real hardware both live on the same platter, so
restore may prompt "insert Disc-002" when the disc is already in the drive; the
files are still present (the imported union) so restore succeeds. A future
improvement could give restore a physical-disc identity so it doesn't re-prompt for
a disc that's already loaded.

## FEATURE: Burn-in-place disc staging mode (no full temp copy) (2026-07-12)

**What:** Disc backups can now burn plain files directly from their original
location instead of copying every file to a temp staging directory first. This
removes the biggest temp-space cost — previously a full disc's worth of data (up
to ~100 GB for a Blu-ray) had to be duplicated on the temp volume before the
burn. Selectable in **Settings → Disc staging**; default remains *copy to temp*
(`DiscStagingMode.TemporaryCopy`) so behaviour is unchanged unless the user opts
into *burn in place* (`DiscStagingMode.InPlace`).

**How it works:** The burn contract changed from "burn everything under this one
staging directory" to an explicit item list — `IDiscBurner.BurnAsync` now takes
`IReadOnlyList<BurnItem>` where each `BurnItem(DiscRelativePath, SourceAbsolutePath)`
maps a disc path to the bytes to read. In `TemporaryCopy` mode every item's source
is a temp copy (unchanged behaviour). In `InPlace` mode plain files' items point at
the *original* source path, and `BackupOrchestrator.ExecuteAsync` holds a
`FileShare.Read` lock (`StagedFileInfo.HeldLock`) on each such file from the moment
its size is validated until after the burn and catalog recording complete (released
in the per-disc `finally`). `FileShare.Read` blocks writers, so the file cannot grow,
change, or be deleted mid-burn, while still letting the burner read it concurrently.
Zipped and split files always stage to temp because their on-disc bytes differ from
the source; the software payload and exported catalog also live under temp.

- **Growth safety preserved:** the in-place path re-checks the file's length under
  the held lock (same as the copy path) and re-queues/bumps a grown file to a later
  disc rather than overflowing. Covered by harness test `burn-in-place-growth-safe`.
- **IMAPI path (hardware-untested):** `Imapi2DiscBurner.BurnAsync` was rewritten from
  `root.AddTree(stagingDir)` to per-item `root.AddFile(discRelativePath, stream)`,
  where `stream` is an `IStream` opened over the source via `SHCreateStreamOnFileEx`
  (read + deny-write). This mirrors the tested simulated path but, like all IMAPI2
  code here, has not been run against real hardware.
- **Config placement:** stored on global `UserSettings.DiscStagingMode` (machine-wide,
  like `MemoryBudget`) and stamped onto `BackupJob.StagingMode` when the job is built
  (MainViewModel + BackupWorker). Not persisted per backup set.
- **Tests:** `burn-in-place-basic` (multi-disc, byte-exact restore, no overflow) and
  `burn-in-place-growth-safe`. Full matrix 23/23.

The split-file spill snapshot (below) still copies each *oversized* file to temp even
in `InPlace` mode — that transient cost is unchanged and remains logged as tech debt.

## FIXED: Bin-packer crammed every file onto disc 1 (multi-disc spanning broken) (2026-07-12)

**Status:** Fixed 2026-07-12 in `BinPacker`.

**Symptom:** A disc backup whose data exceeds a single disc's capacity did not span
multiple discs — the planner allocated *every* file that individually fit onto the
first disc. On simulated media this went unnoticed (the `SimulatedDiscBurner` writes
to a shelf and doesn't enforce capacity), but a real IMAPI burn would overflow /
fail on disc 1. Found by the new headless disc-test harness
(`tools/disc_test_harness`): 5×80 KB files with a 200 KB disc produced 1 allocation
(400 KB) instead of 3.

**Root cause:** `DiscAllocation.FreeBytes` is `init`-only. `BinPacker`'s first-fit
loop checked `alloc.FreeBytes >= file.SizeBytes` but never decremented `FreeBytes`
as it added files (it couldn't — the property is immutable), so every existing bin
always reported its *full* capacity as free. Result: the first bin "fit" everything.

**Fix:** `BinPacker` now packs into a mutable private `Bin` working type that tracks
running `Used`/`Free`, and builds the immutable `DiscAllocation` list at the end.
First-fit-decreasing now sees each bin's true remaining space and opens new discs
when needed. Verified by the harness `happy-multi-disc-span` case (now 3 discs).

## FIXED: Oversized file split into chunks does not span physical discs (2026-07-12)

**Status:** Fixed 2026-07-12 in `BackupOrchestrator.ExecuteAsync` +
`RestoreService`. Verified by `tools/disc_test_harness` (`happy-file-splitting`,
which now asserts chunks land on ≥2 distinct discs with zero disc overflow and a
byte-exact restore).

**Symptom (before fix):** A single file larger than one disc's capacity was split
into disc-sized chunks, but *all* the chunks were staged to the **same** disc and
burned together — so the file never spanned multiple physical discs. In the harness a
300 KB file with a 150 KB disc produced two 150 KB `.discburn-split` chunks both on
`disc-1` (300 KB on a 150 KB disc). Restore still reassembled correctly in
simulation because both chunks were co-located, but on real media disc 1 would
overflow.

**Root cause:** the per-disc staging loop called
`_fileSplitter.SplitAsync(file, stagingDir, chunkSize, ct)`, writing *every* chunk
into that one disc's staging directory. Nothing distributed the chunks across the
plan's discs, and each chunk was recorded against a single disc.

**Fix:** `ExecuteAsync`'s staging loop was rewritten around a `SplitCarry`/overflow
model. When a file can't fit the remaining space on the current disc (and splitting
is allowed, or the file exceeds a whole disc), `BeginSplitAsync` snapshots it to a
spill file and `PlaceSplitChunksAsync` writes as many disc-sized chunks as fit onto
the current disc, carrying the remainder to subsequent discs across loop iterations
(the loop now continues while a carry or overflow list is non-empty, opening fresh
discs as needed). One shared `FileRecord` is created for the split file and each
`FileChunk` records its own `DiscId`/`Offset`/`Length`. Files that simply don't fit
the remaining space (but fit a whole disc) now go to an `overflowFiles` list for the
next disc instead of overflowing the current one — a latent overflow bug fixed in the
same pass. Spill directories are cleaned up in a `finally`.
`RestoreService.RestoreSplitFilesAsync` reassembles across discs: it pre-sizes each
destination, groups chunks by `DiscId`, mounts each disc once via
`DiscInsertCallback`, and writes each chunk at its `chunk.Offset`. The catalog layer
already returned all chunks for a file record regardless of disc
(`GetChunksForFileAsync`), so no schema change was needed. The old
`FileSplitter`/`IFileSplitter` (which chunked a whole file into one directory) was
now fully unused and was deleted along with the orchestrator's dead `_fileSplitter`
dependency.

**Tech debt (transient disk cost):** `BeginSplitAsync` snapshots the entire oversized
file to a spill file (`%TEMP%\LithicBackup\spill-*/data`) before carving chunks, so
the split is taken from a stable, self-consistent byte source and the SHA-256 is
computed once. The cost is up to one extra full copy of the file on the temp volume
for the duration of the burn (cleaned up in `finally`). For a genuinely huge file
(e.g. 100 GB across several BluRays) that transient doubling could be significant.
Proper fix if it ever bites: chunk directly from the source with offset seeks and a
one-shot streamed hash, guarded against mid-burn source mutation (size/mtime recheck),
avoiding the snapshot — the snapshot is currently the simplest way to guarantee
consistency across a multi-disc, possibly multi-hour burn.

## FIXED: File that grows between plan and burn could overflow a disc (2026-07-12)

**Status:** Fixed 2026-07-12 in `BackupOrchestrator.ExecuteAsync`. Verified by
`tools/disc_test_harness` (`file-grows-between-plan-and-burn`).

**Symptom:** The plan bin-packs to each file's scanned size, but staging happens
later. If a file grew between planning and staging, the plain-copy path recorded the
staged item at the *planned* size (`StagedSizeBytes = file.SizeBytes`) while copying
the file's larger current content. The per-disc capacity accounting then undercounted,
so a grown file could push a disc over its real capacity. Split files had a related
metadata inconsistency: the `FileRecord.SizeBytes` used the planned scan size while
the chunks were carved from a fresh snapshot of the (possibly larger) live file.

**Root cause (two parts):**
1. `StagedSizeBytes = file.SizeBytes` used the planned size, not the bytes actually
   copied. There was also a TOCTOU gap between the pre-copy metadata check and the
   copy: the file could grow in between and be copied larger than checked.
2. A latent bug in the same loop: `TryFillGapFromPending` appends a replacement file
   to `filesToProcess`, but the loop was a `foreach` over that same list — modifying a
   `List<T>` mid-`foreach` throws `InvalidOperationException`. This never fired only
   because no test previously triggered a mid-staging skip/re-queue during a normal
   plan+execute.

**Fix:**
- The plain-copy path now opens the source with `FileShare.Read` (a read lock that
  blocks writers) **first**, then re-checks the size *under the lock*. Once locked the
  file cannot grow, so the staged bytes and the capacity accounting are guaranteed
  consistent. If the locked size differs from the plan or no longer fits the space left
  on the disc, the file is re-queued at its true size for a later disc (and the gap it
  leaves is filled from the pending queue). `StagedSizeBytes` is set to the locked size.
- Split files carry the snapshot's actual byte length (`SplitContext.Size`, captured
  under the read lock in `BeginSplitAsync`) and the split `FileRecord.SizeBytes` uses
  it, so the record matches the sum of its chunk lengths.
- The staging loop is now an index-based `for` loop so gap-fill appends are both
  tolerated and processed.

## OPEN (minor): disc that over-reports capacity fails the burn instead of re-planning (2026-07-12)

**Status:** Behaves safely (fails loud, no corruption) but not gracefully. Covered by
`tools/disc_test_harness` (`disc-over-reports-capacity`).

**Symptom:** When media physically holds less than `GetMediaInfoAsync` reported (a
disc that over-states its size), the plan bin-packs to the reported capacity and the
burn only discovers the shortfall mid-write. `SimulatedDiscBurner` (with the
`ActualCapacityBytes` test knob) and a real burner both throw `IOException` once the
committed bytes exceed the true capacity — the backup aborts with an error rather than
silently truncating. That is the correct fail-safe.

**Not-yet-done (graceful path):** ideally the executor would catch the
capacity-exceeded failure, re-plan the remainder of that disc's files (plus anything
already staged for it) onto a fresh disc at the observed smaller capacity, and
continue — instead of aborting the whole run. This needs a re-plan/resume hook in
`ExecuteAsync` and a way to feed the observed actual capacity back into the packer.
Deferred; the safe-abort behavior is acceptable in the meantime.

## FIXED: Auto-include-new ignored on partially-selected directories (2026-07-12)

**Status:** Fixed 2026-07-12 in `SourceSelection`, `FileScanner`, and
`OrphanedDirectoriesViewModel`.

**Symptom:** With `D:\` set as a source (auto-include-new on) but *partially*
selected — i.e. a few subfolders deselected, which flips the node's tristate
`IsSelected` from `true` to `null` — new top-level entries under `D:\` were never
backed up. Reported via a continuous-mode rename: `D:\warez` → `D:\test_warez` was
not renamed at the destination. The USN journal produced the move, but the
continuous path judged `D:\test_warez` (a new, unlisted child of the partial `D:\`
node) as *not in the set*, so it classified the rename as "moved out": it
soft-deleted `warez`'s catalog records and ignored `test_warez` entirely.

**Root cause:** three separate copies of the inclusion rule
(`FileScanner.ScanNode`, `SourceSelection.IsPathIncluded`/`EvaluateNode`, and
`OrphanedDirectoriesViewModel.SelectionCoversPath`) all gated auto-include-new
behind `IsSelected == true`, so a partially-selected (`null`) directory never
picked up unlisted descendants even with `AutoIncludeNewSubdirectories = true`.
This was a silent data-loss risk on full scans too, not just continuous renames.

**Fix:** extracted one shared predicate,
`SourceSelection.IncludesUnlistedDescendants(node)`, used by all three sites. A
not-excluded directory covers unlisted descendants when it's either fully selected
with no child overrides (whole subtree) *or* has auto-include-new enabled —
regardless of whether it is fully or partially selected. The per-directory
auto-include toggle is now the sole control, as intended.

**Recovery for the already-broken state:** the earlier rename already soft-deleted
`warez` and skipped `test_warez`; the fix does not retroactively repair that. A full
/reconciling backup will now pick up `test_warez` as fresh files (the stale `warez`
destination copy lingers until the next cleanup/retention purge). Future renames
under a partial+auto-include directory will relocate in place correctly.

## ADDED: Continuous-mode fallback for non-NTFS source volumes (2026-07-12)

**Status:** Implemented 2026-07-12 in `BackupWorker`, `FileSystemMonitorImpl`, and
`IFileSystemMonitor`.

**What changed:** Continuous mode previously only worked on NTFS (it is driven by the
USN change journal; `UsnJournalReader.TryOpen` returns null for non-NTFS/inaccessible
volumes, which used to silently disable continuous detection for that volume). Non-NTFS
source volumes (exFAT, FAT32, network shares) now fall back to a `FileSystemWatcher`.

**Design:**
- `BackupWorker` owns a single `FileSystemMonitorImpl _fsMonitor` watching every non-NTFS
  watch root across all continuous sets (`MaintainFallbackWatchers`). Watcher events arrive
  on thread-pool threads and are buffered into `ConcurrentQueue`s, then drained on the poll
  thread (`DrainFallbackChanges`) into the same per-set `Pending` debounce map the USN path
  feeds — so `Pending` mutation stays single-threaded and the downstream targeted-backup
  pipeline is shared.
- **Restart reconciliation:** a watcher only sees live changes, so any (re)start of the
  watcher — including the first poll after a process restart (roots go empty→populated) —
  flags the affected sets `NeedsReconcile`, triggering a full timestamp/size scan
  (`RunFullBackupAsync` → `FileScanner.ComputeDiffAsync`, which compares size + LastWrite,
  no hashing) to catch anything changed while the watcher wasn't running.
- **Buffer overflow:** `FileSystemMonitorImpl` now sets `InternalBufferSize = 64 KB` (max)
  and raises a new `IFileSystemMonitor.Overflow` event on any watcher `Error`
  (InternalBufferOverflowException = too many changes at once, some dropped). The worker
  maps the overflowed root to affected sets and flags `NeedsReconcile` — a whole-tree
  rescan rather than trusting the now-incomplete per-file event list.
- Directory Created/Renamed events are expanded to their files (a bulk move-in may not fire
  per-file events); a plain directory Changed is ignored (the child's own event covers it).

**Known limitations of the fallback (inherent, acceptable):**
- Non-NTFS deletions are only reconciled on the next full scan (restart/overflow/schedule),
  same as the pre-existing NTFS "plain single-file deletes aren't reconciled in
  pure-continuous mode" open item further down — `ExecuteTargetedAsync` skips missing paths.
- A watcher restart (triggered when the set of non-NTFS watch roots changes, e.g. a set is
  edited) drops whatever was buffered; that is covered by the reconcile-on-(re)start flag,
  at the cost of an extra full timestamp/size scan on those sets.

## FIXED: Service panel could get stuck on "starting…/stopping…" with all buttons greyed (2026-07-12)

**Status:** Fixed 2026-07-12 in `MainViewModel.RefreshServiceStatus` /
`PollWhileServicePendingAsync`.

**Symptom (user report):** After uninstalling the Worker service, running the MSI
installer, and reopening the GUI, the Worker-service panel showed "Worker service
stopping…" indefinitely with Install/Start/Stop/Uninstall all disabled. The service was
actually fine (`sc query` showed RUNNING); the GUI just never left the stale reading.

**Root cause:** `START_PENDING`/`STOP_PENDING` satisfy none of the `CanInstall/
CanUninstall/CanStart/CanStop` gates, so all four buttons disable while pending. The SCM
is only re-queried on demand — at startup, on a button action (via
`WaitForServiceReadyAsync`, 5 s), or when navigating home — so a status read that landed
on a pending transition (a reinstall in progress, or a snapshot inherited by a long-lived
GUI instance) stuck there with no path back: pending disables the buttons, and disabled
buttons can't trigger the refresh that would clear pending.

**Fix:** `RefreshServiceStatus` now spawns a background watchdog
(`PollWhileServicePendingAsync`) whenever it observes a pending state and no poll is
already running; the watchdog re-queries every second (up to 60 s) until the state
settles, then lets the normal `Can*` notifications re-enable the buttons.
`WaitForServiceReadyAsync` shares the same `_servicePollActive` guard so an action's poll
and the watchdog never stack, and hands off to the watchdog if it times out while still
pending.

## FIXED: Modify dialog close stalled the UI with a ~10s wait cursor (2026-07-12)

**Status:** Fixed 2026-07-12 in `MainViewModel.ReconcileDestinationAfterEditAsync`.

**Symptom (user report):** After closing the Modify (backup-set editor) dialog, the
main window showed the busy/wait cursor for ~10 seconds, even when nothing was
changed in the dialog.

**Root cause:** Closing the dialog always auto-saves (`_pendingSettingsSave` →
`SaveAllAsync`), which sets `savedThisSession = true`, so the post-close
`ReconcileDestinationAfterEditAsync` ran on *every* close. That method
unconditionally called `GetAllFilesForBackupSetAsync`, loading the set's entire file
table (≈1M rows for large sets) on a background thread with `Mouse.OverrideCursor =
Wait`, just to diff which source folders were dropped/added — work that is pointless
when the selection didn't change.

**Fix (part 1 — unchanged selection):** Added a conservative fast-path at the top of
the reconcile: if the source selection is unchanged from when the dialog opened
(`SelectionsEquivalent`, comparing the same `JsonSerializer.Serialize` form the catalog
persists with), return immediately without loading any file records. Any genuine
selection change serializes differently and still runs the reconcile below, so
purge/backup prompts for dropped/added folders are unaffected. Gating on the JSON diff
(rather than `HasUnsavedChanges`) is correct for both the auto-save-on-close and
explicit-Save-then-close paths, since `HasUnsavedChanges` resets after an explicit save.

**Fix (part 2 — changed selection, targeted reconcile):** Even when the selection *did*
change, the reconcile no longer loads the whole file table. `SourceSelectionViewModel`
now records the path of every node the user toggles this session (in
`RequestSelectionSettle`, which fires only for user-clicked nodes — propagation to
children/ancestors is suppressed before it reaches the settle call) and exposes them as
`ChangedSelectionPaths`. `ComputeRemovedFilesTargeted` queries only those subtrees via
`GetFileRecordsUnderDirectoryAsync` (which matches a path and all its descendants,
working for both file and directory nodes), keeping records that were included before
the edit and excluded after. This is correct because a file's inclusion can only change
if the user toggled that file or one of its ancestor directories — so every removed
file sits at or under a recorded path. Two fallbacks preserve correctness: a recorded
empty path (the virtual "All Drives" root, e.g. "deselect all") reverts to the full
`GetAllFilesForBackupSetAsync` scan since a whole-tree change can't be localised; and an
empty recorded set (only cosmetic/expansion or auto-include-new edits, which never drop
an already-backed-up file) skips catalog reads entirely.

**Related concern (now fixed 2026-07-12):** auto-save on close calls
`sourceSelection.GetSelections()`. Selection restore is deferred to a post-show async
pass (Phase 3 in `StartEditFlow`), during which `GetSelections()` returns a
partial/empty tree — so closing the dialog (or clicking Save/Seed/Largest-Files) before
restore completed could save a truncated selection over the real saved sources.
**Fix:** `StartEditFlow` now holds a `TaskCompletionSource selectionRestored`, completed
in Phase 3's `finally` (so it also releases for new sets and error paths). Every path
that persists the selection — `SaveAllAsync` (used by both the Save button and the
auto-save-on-close), the Seed handler, and both Largest-Files save points — `await`s it
before reading `GetSelections()`, so a fast close simply waits for the (unchanged)
restore to finish and then writes the correct tree. The debounced `SelectionChanged`
auto-save was already gated on `IsApplyingSelections`, which flips in lockstep with the
new signal.

## FIXED: Cleanup "cleaned but reappears" — read-only files silently fail deletion (2026-07-12)

**Status:** Fixed 2026-07-12 in `OrphanedDirectoriesViewModel.PurgeSelected`
(cleanup UI) and `DirectoryBackupService` (retention + fileref materialisation).

**Symptom (user report):** In the Cleanup view, "Scan Destination Filesystem"
listed "untracked files" and "catalog-deleted (still on disk)" entries; the user
selected all and cleaned them, re-scanned, and the exact same entries came back —
"the same bug it already had that you thought you fixed."

**Root cause (forensically confirmed on the LIVE catalog + destination):**
`FileInfo.Delete()` / `File.Delete()` throw `UnauthorizedAccessException` on a
**read-only** file. A large fraction of backed-up content is read-only: git
object/pack files are always read-only, and anything copied with `File.Copy`
inherits the source's read-only attribute. The cleanup purge's physical-delete
loop caught the exception, counted it as a soft failure, and moved on — so the
file survived on disk and the next scan re-reported it, forever. On the live
destination, **920 of 940** "catalog-deleted (still on disk)" files were
read-only. That is the actual "cleaned but keeps coming back" bug.

**Where the read-only files came from:** `DirectoryBackupService`'s primary
content write streams into a fresh temp file (never read-only), but
`TryPromoteFileRefToPlainAsync` used `File.Copy(sourceBytesPath, plainAbsPath,
overwrite:true)`, which **preserves** the source read-only flag — planting
read-only plain files on the destination. Retention's `File.Delete(prevPath)` and
the fileref-manifest `File.Delete(refAbsPath)` then threw on those files and (for
retention) left them behind on every pass.

**Fix (both symptom and source):**
- `OrphanedDirectoriesViewModel` purge phase-2: clear `fi.IsReadOnly` before
  `fi.Delete()`.
- `DirectoryBackupService`: added `ForceDeleteFile` (clears read-only then
  deletes) used at the retention delete and fileref-manifest delete; added
  `ClearReadOnly` called right after the `File.Copy` in
  `TryPromoteFileRefToPlainAsync` so newly-materialised plain files are writable.

**Correction to an earlier (2026-07-12) diagnosis in this file:** an initial pass
claimed "298,688 of 834,035 untracked hits" and a "stale catalog out of sync"
condition. Those numbers came from the **abandoned legacy** catalog at
`C:\Users\<user>\AppData\Local\LithicBackup\catalog.db` (dated 2026-06-09), not the
live catalog. The live catalog is the per-set DB at
`C:\ProgramData\LithicBackup\sets\set-4.db` (current, consistent with the
destination): 833,981 of 834,035 files are correctly tracked. The catalog is NOT
stale — the timestamp confusion was reading the wrong file (see
`CatalogLocation.cs`, LocalApplicationData → CommonApplicationData migration).

## FIXED (defensive): Cleanup could mislabel materialised `.fileref`/`.dedup` content as "Untracked" (2026-07-12)

**Status:** Fixed 2026-07-12 in `OrphanedDirectoriesViewModel.WalkDestination`
(commit dd6584a). Correct and worth keeping, but low-impact on live data (it
reclassifies **1** file on the live set, not the hundreds of thousands the
original write-up implied).

**Root cause:** A deduplicated file's catalog `DiscPath` carries a manifest suffix
(`…lama-cleaner-main.zip.fileref`), but the manifest can be **materialised** back
into a plain, suffix-less file whose bytes *are* the referenced content.
`WalkDestination` keyed `discPathLookup` only by the raw catalog `DiscPath`, so a
plain on-disk file wouldn't match its `.fileref`/`.dedup` record and could be
reported as untracked — risking "cleanup" of live backup content.

**Fix:** In `WalkDestination`, when a disk file's exact relative path isn't in the
catalog, also try `<path>.fileref` and `<path>.dedup` before declaring it
untracked. Exact match still wins; the fallbacks only fire for plain suffix-less
files, so genuine untracked files are unaffected.

**Actual data repair (2026-07-12):** the stale rows themselves are now repairable
via the **Reconcile Catalog with Destination** tool in the Cleanup view
(`CatalogReconcileService`). It flips `IsFileRef=1` rows whose stripped path holds
a hash-matching plain file back to plain (`IsFileRef=0`, stripped `DiscPath`) and
prunes active rows whose content is missing. It is dry-run first (Analyze → Apply)
and never prunes when the destination is absent/empty. This is the "separate
reconcile pass" the earlier write-up said would be needed.

## OPEN (related): disc-burn staging copies inherit source read-only

`BackupOrchestrator` File.Copy sites (lines ~883, ~1018, ~1139) copy source files
into the disc-burn staging dir and, like the fileref path, preserve the source's
read-only attribute. This is the disc-backup path (not the directory-backup path
the user hit), so it wasn't fixed in the 2026-07-12 pass. If staging cleanup or
retention there ever fails on read-only files, apply the same `ClearReadOnly` /
`ForceDeleteFile` treatment.

## FIXED: Cleanup "Clean Selected" never persisted for RemovedFromSources / DeletedFromDisk (2026-07-11)

**Status:** Fixed 2026-07-11 in `SqliteSetDatabase.cs`. Root cause was a SQL
`LIKE ... ESCAPE '\'` bug; two methods were affected.

**Symptom (user report):** After running "Clean Selected" in the Cleanup view and
re-scanning, all the same entries reappeared in the "deleted from disk"
(`DeletedFromDisk`) and "not in source selection" (`RemovedFromSources`) sections.
The cleanup appeared to do nothing that stuck.

**Root cause:** Those two categories route through the purge's `else` branch →
`ICatalogRepository.MarkFilesDeletedByDirectoryAsync(setId, DirectoryPath)`, whose
SQL is `... AND (SourcePath LIKE $prefix ESCAPE '\' OR SourcePath = $exact)`.
The prefix is a Windows source path (e.g. `D:\some\dir\%`). Because `\` is declared
as the LIKE escape character and the code escaped `[`, `%`, `_` **but not the
backslash itself**, every path-separator `\` in the pattern was treated as an escape
char and swallowed the next character. The pattern matched **zero** rows, so
`UPDATE Files SET IsDeleted = 1` affected nothing. The transaction committed cleanly
(no error), the in-memory `_activeFiles` list was trimmed, and disk files were
deleted — but the catalog rows stayed `IsDeleted = 0`. On the next scan, `_activeFiles`
reloaded from the catalog and the still-active rows re-surfaced. Verified empirically:
`'D:\some\dir\file.txt' LIKE 'D:\some\dir\%' ESCAPE '\'` → **0**; doubling the
backslashes → **1**.

**Second method with the identical bug:** `GetFileRecordsUnderDirectoryAsync` used the
same broken escape chain. Its only caller is `DirectoryBackupService.MoveTargetedAsync`
for **directory** moves — so a renamed/moved watched folder always got back 0 records,
always returned `FellBack`, and re-copied the entire subtree as fresh files (leaving the
old copy to be pruned later) instead of taking the fast `Directory.Move` relocate path.
Fixed as part of the same change.

**Fix:** Prepend `.Replace("\\", "\\\\")` (escape the escape char first, before adding
the `\[` `\%` `\_` escapes) in both `MarkFilesDeletedByDirectoryAsync` and
`GetFileRecordsUnderDirectoryAsync`, mirroring the already-correct `SearchAsync`. The
`SourcePath = $exact` fallback only ever matched the directory row itself, never the
files under it, which is why it didn't mask the bug.

**Note on existing data:** Catalog rows for previously-"cleaned" RemovedFromSources /
DeletedFromDisk entries whose disk files were already deleted are now
"catalog-deleted (still... actually gone)" — i.e. `IsDeleted = 0` rows whose bytes are
gone. Re-running Clean Selected on them now correctly flips `IsDeleted` (the disk-delete
pass simply finds nothing to delete). No separate reconcile needed.

## "Catalog-deleted (still on disk)" `_prev .v1` records + retention hardening (2026-07-11)

**Status:** Code hardened 2026-07-11 (retention now confirms physical removal
before flipping `IsDeleted`). Existing residue in old catalogs remains until a
cleanup/reconcile pass runs. A separate user-config finding (below) is NOT a bug.

**Symptom (user report):** The Cleanup view listed many "catalog-deleted (still on
disk)" entries, most of them `*.v1` files under `c_prev` / `d_prev`. The concern:
(1) Lithic marks files deleted in the catalog without physically deleting them, and
(2) previous-version files were being deleted despite a "keep versions" intent.

**Forensic findings (reference catalog `%LocalAppData%\LithicBackup\catalog.db`,
set 4 — note this copy is stale, dated 2026-06-09):**
- 609,474 `IsDeleted=1` rows total; only **2,792 are under `_prev`** (2,783
  `D_prev`, 9 `C_prev`), and **every one is Version 1** — a lone prev version per
  path, timestamps clustered on 2026-05-19.
- Current retention **cannot** produce a lone-prev-v1 deletion:
  `VersionRetentionService.ComputeRetentionAsync` only considers `_prev`-path
  versions, protects `newestId`, and trims only when a tier's prev-version count
  exceeds `MaxVersions`. With a single prev version, nothing is ever selected.
- Therefore these 2,792 are **residue from the May 19 re-seed bloat event** (old
  code, before the seed idempotency guard — see the catalog-bloat entry below),
  not from current retention.

**Root-cause bug that was hardened (the "thinks it deleted but didn't" invariant):**
`DirectoryBackupService.ExecuteAsync` retention section previously (a) reconstructed
the version file path via `GetPrevPath(SourcePath, Version, flags)` instead of using
the record's authoritative stored `DiscPath`, and (b) set `fileRecord.IsDeleted =
true` **unconditionally** after a `File.Exists`-guarded delete. If the reconstructed
path diverged from the real `DiscPath` (legacy/migrated rows) or the delete threw,
the bytes survived while the record was still marked deleted → exactly the
"catalog-deleted (still on disk)" state. **Fix:** locate the file via
`Path.Combine(targetDirectory, fileRecord.DiscPath)`, wrap the delete in a
try/catch that `continue`s (leaving record + file consistent) on IO/ACL failure,
and flip `IsDeleted` only when `!File.Exists(prevPath)` confirms the bytes are gone.
Also added a warning doc-comment to the dead `VersionRetentionService.ApplyRetentionAsync`
(no callers) noting it marks `IsDeleted` without any physical delete and must not be
wired into the backup path as-is.

**NOT a bug — user tier-config finding (worth surfacing to the user):** Set 4's
`JobOptions.TierSets` were: **Default = `{MaxAge:null, MaxVersions:1}` (keep only 1
version, all ages)**; "None" = no versioning for build/output dirs; "Custom 1" =
`{<10d: all, <365d: 10, older: 3}` matched to code/doc extensions + `d:\visual
studio projects\*`. So the "keep for a long time" policy applies **only** to Custom
1's files; everything else (e.g. `D:\mp3\...`, most of `C:\`) falls through to
Default and keeps just 1 version. The user believed their policy kept all prev
versions for 365 days — it does not. (Even Custom 1 keeps 10 versions in the
10–365d band, not "all".) If the intent is to keep more history broadly, the
**Default tier set** must be changed.

**Residue cleanup (existing catalogs):** the hardened code prevents recurrence but
does not retroactively repair the 2,792 rows. On the live J: destination most of
those physical `.v1` files are already gone (the records are then correctly
deleted). Where a `.v1` file genuinely still exists and the user wants to keep it,
the record should be un-deleted (`IsDeleted=0`) rather than physically purged — do
NOT run the Cleanup "catalog-deleted (still on disk)" purge on prev versions the
user intends to retain, as that physically removes them.

## Catalog bloat: duplicate `Files` rows from repeated seed/import runs

**Status:** Data residue in existing catalogs. Root cause in old code; current code
(with the seed idempotency guard in `DirectoryBackupService` import path) no longer
creates these. Latent query bug fixed (see below). Existing duplicate rows remain
until a cleanup pass is run.

**Symptom:** The `Files` table accumulates many byte-identical non-deleted rows for
the same `(SourcePath, Version)`. In the reference catalog (`%LocalAppData%\LithicBackup\catalog.db`,
backup set 4) there were ~1.63M non-deleted rows for ~1.02M distinct paths — i.e.
~611k duplicate rows. A single VHDX had 5 identical v1 rows across discs 13–17.

**How it happened:** Discs 13–18 (2026-05-19) and disc 19 (2026-05-27) were full
seed/import runs executed on a build *before* the idempotency guard existed. Each run
re-inserted every path as a fresh `Version = 1` record (discs 13–18 are 100% v1).
Disc 20 (2026-06-08) is healthy (15 new + 17 changed), confirming current code does
not reproduce the bloat.

**Impact:** Bloat only. Verified that **0** duplicate groups differ in size or hash —
all tied rows are byte-identical — so change-detection and restore return correct
results. No data loss. Costs: larger DB, slower queries, and the latent
non-determinism described next.

**Fixed (code):** `SqliteCatalogRepository.GetLatestVersionInfoAsync` previously used
`MAX(Version)` with bare columns, relying on SQLite's non-standard single-aggregate
rule. With duplicate max-version rows it returned an *arbitrary* tied row's
size/mtime — harmless only because the dups are identical. Rewritten to use
`ROW_NUMBER() OVER (PARTITION BY SourcePath ORDER BY Version DESC, Id DESC)` for a
deterministic newest-row pick.

**Cleanup performed (2026-06-09):** Ran on the reference catalog with the service
stopped. Backed up `catalog.db`/`-wal`/`-shm` to `catalog_backup_20260609_115129`,
checkpointed the WAL, deleted 608,803 duplicate rows (non-deleted: 1,631,141 →
1,022,338; distinct paths unchanged at 1,019,448; 0 duplicate groups remaining),
then `VACUUM` (1.11 GB → 770 MB). Integrity `ok` before and after. Phantom
empty-hash/size-0 rows were intentionally left in place. The procedure below is
retained for future catalogs.

**Cleanup procedure (destructive, needs the service stopped + a DB backup first):**
1. Stop the LithicBackup Worker service (releases the DB / WAL).
2. Back up `catalog.db` (+ `-wal`, `-shm`).
3. De-duplicate, keeping the lowest `Id` per `(SourcePath, Version)` among non-deleted rows:
   ```sql
   DELETE FROM Files
   WHERE IsDeleted = 0
     AND Id NOT IN (
       SELECT MIN(Id) FROM Files WHERE IsDeleted = 0
       GROUP BY SourcePath, Version
     );
   ```
   (Scope to the set via the `Discs` join if multiple sets ever exist.)
4. `VACUUM;` to reclaim space.
5. Restart the service.

Note: also consider whether the ~6,014 non-deleted empty-hash/size-0 "phantom" rows
are legitimate (genuinely empty files in the mirror at seed time) before deleting —
in the reference data `forum.py`'s size-0 v1 appears to reflect a real 0-byte mirror
copy later superseded by real content (v2), i.e. valid history, not corruption.

## Obsolete per-node version-retention fields removed (2026-06-11)

**Status:** Done — recorded for history. Previously a doc/code inconsistency: the
README's Source Selection section described per-node/per-directory retention
mechanisms whose backing model fields were `[Obsolete]` and no longer consumed.
Resolved by deleting the fields and the stale README bullets (option (b)).

**What was removed:** From `SourceSelection.cs`, the four obsolete fields —
`VersionTierSetName`, `KeepVersionHistory`, `VersionExcludedPatterns`,
`VersionIncludedPatterns`. They were referenced only within that file; versioning
is governed entirely by `VersionTierSet.FilePatterns` / `FileExemptPatterns` (the
global pattern-based tier resolver in `VersionTierSet.BuildTierResolver`), and
exclusion by `JobOptions.ExcludedExtensions`. The two README bullets
("Per-directory version retention filters" and "Per-node retention tier set
assignment") were dropped; the Version Retention section now documents the
FilePatterns-based assignment. Old serialized `SourceSelections` JSON still
deserializes fine (System.Text.Json ignores unknown members).

## Per-set dedup block index over a destination-shared block store (2026-06-11)

**Status:** RESOLVED (2026-06-11). Fixed by eliminating the catalog block index
entirely rather than relocating it — see "Resolution" below.

**Resolution:** Investigation showed the `DeduplicationBlocks` catalog table was
**not load-bearing**: nothing read `BlockReference.BlockId` or `ReferenceCount`,
restore reassembles from `_blocks/{hash}.blk` by hash (`RestoreService.cs`), and
`WriteNewBlocksAsync` already guards every physical write with `File.Exists`. So
the destination's content-addressed `_blocks/` store was always the real index.
`BlockDeduplicationEngine` now decides block presence directly with
`File.Exists(<<blockStoreDir>>/{hash}.blk)` (plus an in-recipe `HashSet` for
repeats within one file) — exactly how whole-file dedup already works against
`_filestore/{hash}.dat`. The engine takes the resolved live `_blocks` directory
(`DeduplicateAsync(blockStoreDir, …)`) instead of a `backupSetId`, so dedup is
shared by every set on the destination (true cross-set dedup) and follows the
drive across letter changes via the destination resolver. The three catalog block
methods (`FindBlockByHashAsync`/`CreateBlockAsync`/`IncrementBlockReferenceAsync`)
were removed from `ICatalogRepository`, `SqliteCatalogRepository`, and
`SqliteSetDatabase`; `BlockDeduplicationEngine` no longer depends on the catalog.
This also dissolves the unsafe-GC concern (no per-set index to diverge) and makes
a "reseed block info from destination" operation unnecessary — there is no index
to rebuild because the store is authoritative. The per-set `DeduplicationBlocks`
table definition + one-time legacy import remain but are now inert (never read).

**Bonus finding (fixed):** `BackupOrchestrator` (optical/disc backups) called the
dedup engine and **discarded the recipe** apart from a progress message — it never
stored blocks (optical media has no persistent `_blocks` store). That dead call was
removed; block dedup is now explicitly a directory-backup-only feature. Disc-level
block dedup was therefore never actually functional and is not a regression.

---

**Original context (for history):** The per-set catalog split (migration 005) moved the
`DeduplicationBlocks` table into each set's database (`sets/set-{id}.db`). But the
*physical* block store `_blocks/{hash}.blk` lives under `JobOptions.TargetDirectory`
and is **shared by every set that targets the same destination path**
(`DirectoryBackupService.cs:143`). So the dedup *index* is per-set while the store
it indexes is per-destination.

**Consequences:**
1. **No cross-set block dedup.** Two sets pointing at the same destination don't
   see each other's blocks in the catalog, so each independently re-hashes and
   re-writes byte-identical `.blk` files. Harmless (content-addressed, idempotent)
   but wasteful.
2. **Ref-count-based GC would be unsafe.** `DeduplicationBlock.ReferenceCount` is
   currently only ever *incremented* — there is **no** block GC / `.blk` deletion
   anywhere in the code today, so this is latent. But if block pruning is ever
   added, a per-set index cannot see another set's references to a shared `.blk`
   and could delete a block another set still needs.

**Original plan (superseded):** The first plan was to relocate the block index to a
per-destination DB (`<<destination>>/_dedup.db`) next to `_blocks/`. The actual fix
went further and removed the index altogether (see "Resolution"), since the
content-addressed store already provides everything a `_dedup.db` would have — and
with no second source of truth to keep in sync.

## Per-folder exclusion patterns removed (2026-06-11)

**Status:** Done — recorded for history. The per-directory file *exclusion* /
re-include pattern feature was fully dead (no live callers) and has been removed:
`SourceSelection.ExcludedPatterns`/`IncludedPatterns`, `GlobMatcher.CreateCombinedFilter`/
`CreateTreeFilter`/`CollectTreePatterns`, and the orphaned `ExclusionEditorDialog` +
`ExclusionEditorViewModel`. Old serialized `SourceSelections` JSON containing these
properties still deserializes fine (System.Text.Json ignores unknown members). Kept:
`GlobMatcher.CreateFilter` (used by tier-set patterns + global excluded extensions).

## Block-dedup pre-pass holds all recipes in memory (2026-06-12)

**Status:** Tech debt — acceptable for typical directory backups, may matter for very
large ones. Not currently a bug.

**Context:** `DirectoryBackupService.ExecuteAsync` now runs a block-dedup pre-pass
(only when block-level dedup is enabled) so it can decide, before writing anything,
which files actually have duplicate blocks — a file becomes `.dedup` only if it shares
a block with another file in the run, with an earlier version in the store, or with
itself; otherwise it is stored as a plain, normally-named file. Cross-file sharing
within one run can't be detected file-by-file, hence the up-front pass. It builds
`preRecipes` (path → full `DeduplicationRecipe`, i.e. the ordered list of block hashes
per file), `wholeFileCount`, and `blockOccur`, and keeps `preRecipes` for the whole
run so the main loop can reuse each file's hash + recipe without re-reading it.

**Impact:** Peak memory for `preRecipes` is O(total blocks across all new/changed
files) ≈ one 64-char hash string + object overhead per 64 KB of data (~0.1–0.2 % of
the data size). For a few-GB backup this is negligible; for a 100 GB+ run with
millions of small blocks it could be hundreds of MB.

**Separate, bounded buffer (2026-06-12, single-read optimization):** The pre-pass now
also reads each file's *bytes* into an in-memory cache (`bufferedContent`) so the main
loop writes that file's blocks / plain copy straight from memory — every file is read
from disk exactly once for both analysis and writing (previously `.dedup` files were
read twice: once to analyse, once by `WriteNewBlocksAsync`). This byte cache is capped
by a configurable memory budget — `MemoryBudget.Resolve(job.MemoryBudget)`, a
machine-global `UserSettings` policy (File → Settings), defaulting to Auto =
`min(50% of total RAM, available − 2 GB)` — and released per file as the main loop
consumes it, so a backup larger than the budget still works (over-budget files fall
back to the old streaming re-read; a budget of 0 disables buffering entirely and is
still correct). The `preRecipes`/`wholeFileCount`/`blockOccur` hash maps above are
NOT subject to that cap — they are the residual unbounded structure.

**Scope:** this is a **directory-backup-only** concern. Block-level dedup is
deliberately never applied to optical/disc backups (write-once media has no
persistent shared `_blocks` store to dedup against — see the note at
`BackupOrchestrator.cs` ~366), so the pre-pass and `preRecipes` only ever run when
the destination is a folder/drive.

**Proper fix if the hash maps ever bite (spill, don't recompute):** the recipes are
already computed once in the pre-pass, so the cheap fix is to **persist them** —
spill `preRecipes` to a temp on-disk structure (temp SQLite table, or a simple
per-file temp file keyed by path hash) during the pass and stream them back in the
main loop, keeping only `wholeFileCount` + `blockOccur` (both O(unique hashes)) in
RAM. Reading a stored recipe back is a few KB of I/O per file. The alternative —
dropping the recipes and *recomputing* each `.dedup` file's recipe in the main loop —
is worse: it re-reads the file's entire content (potentially GB) and re-hashes it,
trading a large amount of disk I/O + CPU to save a small amount of temp disk. Prefer
the spill.

## Leftover `_filestore` blobs after old→new format conversion (2026-06-13)

**Status:** Minor data residue on the i: backup. Content is safe; no catalog rows
reference these blobs. Low priority — they can be reclaimed with a re-run.

**Symptom:** After converting the i: backup (catalog set 11) to the new format with
`tools/lithic_convert_to_new_format.py`, 4 stray `.dat` blobs (≈568 bytes total)
remained under `i:\lithicbackup\_filestore` even though the orphan-deletion pass ran
(it reported deleting 2,825 orphans / 1.4 GB). Zero catalog rows point at these 4
blobs, so they are pure residue, not referenced content.

**Likely cause:** The orphan scan in `convert()` (the `--delete-orphans` path) computes
the orphan set from the catalog snapshot at scan time; a small number of blobs whose
referencing rows had already been flipped to plain / rewritten as filerefs earlier in
the same run can fall outside that snapshot and be missed. The `_filestore` directory
is intentionally retained (not `rmdir`'d) when any blob remains, which is why the
directory survives.

**Fix / cleanup:** Re-run the converter against set 11 with `--delete-orphans` (it is
idempotent — anchors are already placed, so it will only re-scan and remove the 4
stray blobs, then `rmdir` the now-empty `_filestore`). Proper code fix: recompute the
orphan set from the *post-flip* catalog state (after `finish()` commits) rather than
the pre-flip snapshot, so late-flipped rows' blobs are included in the orphan sweep.

## Dangling `.fileref` files for deleted history on i: (2026-06-14)

**Status:** Confirmed cruft, **no active data loss**. The set-11 reconcile dry-run
flagged 124 "MISSING CONTENT" groups; a full read-only disk+catalog diagnostic
classified all 124. Low priority — optional space-reclaim cleanup.

**What it is:** 124 duplicate `.fileref` files remain on disk under `i:\lithicbackup`
pointing at content hashes for which no backing bytes exist anywhere (no `_filestore`
blob, no plain anchor copy). The diagnostic confirmed **every one of the 124 is
referenced only by soft-deleted catalog rows** (`IsDeleted=1`): "LOST with >=1 active
(non-deleted) catalog row: **0**; LOST with only deleted/historical rows: **124**".
So no current/restorable file is missing its content — the live backup is intact.

**Three benign buckets:** (1) test-harness cruft swept into the backup
(`test_out_new\…\test_source\…`, `tools\_newfmt_harness\…`, `_newfmt_catalog\…`
including `catalog.db-wal/-shm` and `set-1.db-shm`); (2) stale git loose objects
under `…\os\.git\objects\…` that git later repacked (source deleted them, retention
deleted the rows; the live data is in the backed-up packfiles); (3) aged-out
historical versions `D_prev\…*.vNN` that retention evicted.

**Mechanism:** During conversion the orphan sweep correctly reclaimed the backing
blobs (nothing active referenced them), but left the *duplicate* `.fileref` files on
disk, so they now dangle. They never surface in the GUI Verify Integrity (it only
walks non-deleted records) and the reconciler leaves them "untouched". They only
waste a little space.

**Cleanup (optional):** delete the dangling `.fileref` files (every `.fileref` whose
hash has zero non-deleted catalog rows and no resolvable plain copy). A proper code
fix is to make retention/eviction remove the duplicate `.fileref` files from disk when
it deletes the catalog row + reclaims the anchor, so duplicates don't outlive their
content. The separate test-artifact directories should also be excluded from the i:
source set so they stop being backed up at all.

## Test Disc feature: re-burn repairs untested on real optical hardware (2026-07-12)

**Status:** Implemented but only exercised against the simulated burner / directory
paths. The read-back test (`RestoreService.VerifyDiscAsync`) works over any mounted
volume, but the two re-burn repairs go through `Imapi2DiscBurner.BurnAsync` and need
validation with a real burner + media.

**What shipped:** A new per-set right-click action **Test Disc** (optical sets only —
gated on `JobOptions.TargetDirectory` being null/empty) integrity-tests one burned
disc against the catalog and, on failure, offers two repairs:
- `TestDiscViewModel` → `IRestoreService.VerifyDiscAsync(discId, discRoot,
  verifyContents)` reads every non-deleted catalog record on the disc, confirms
  presence + size, and (opt-in) re-hashes SHA-256; understands plain/zipped/split/
  `.dedup`/`.fileref` forms (mirrors the restore reader). `.fileref` whose backing
  plain copy is on another disc is reported as `UnresolvedReference`, not a failure.
- **Re-burn whole disc** → `IBackupOrchestrator.ReplaceDiscAsync(discId, recorderId,
  progress)` — re-stages every file the disc held from the live source and burns a
  fresh replacement disc.
- **Re-burn affected files** → `IBackupOrchestrator.ReplaceDiscFilesAsync(discId,
  failedFileRecordIds, recorderId, progress)` — re-burns only the failed files onto a
  new supplementary disc (Version+1 records, old records marked `IsDeleted` so restore
  resolves to the fresh copies).

**Caveats to validate on hardware:**
1. **Recorder ↔ drive mapping is best-effort.** The VM auto-detects the *reading*
   drive by volume label (`DriveInfo`), but the *burning* recorder is taken as
   `IDiscBurner.GetRecorderIds()[0]`. On a multi-burner machine the fresh disc could
   be burned in a different drive than the one tested. Proper fix: map the selected
   `DriveInfo` root to its IMAPI2 recorder id (e.g. via `MediaInfo.RecorderName` /
   device path) and pass the matching recorder.
2. **Both repairs read from the live source files.** A source file that no longer
   exists on disk is silently skipped (whole-disc) or reported as "0 re-burned"
   (affected-files) — recovery from another good disc is not automated. This is by
   design but should be surfaced more clearly once tested.
3. Post-burn read-back reuses the same IMAPI2 remount path flagged in the entry
   below, so its hardware caveats apply here too.

## Post-burn verification disc reload is best-effort / hardware-dependent (2026-06-13)

**Status:** Implemented but untested on real hardware (no burner with media available
in this environment). The simulated burner path is fully exercised; the IMAPI2 path's
reload logic is best-effort.

**Context:** The "Verify after burn" option is now functional — previously the
checkbox flowed all the way to `BurnOptions.VerifyAfterBurn` but `Imapi2DiscBurner`
never read it (dead control). Both burners now run a real read-back via
`BurnVerifier.VerifyAsync`, which re-hashes every staged source file against its copy
on the disc (SHA-256) and throws `BurnException` on any missing/size/content mismatch.

**Caveat (IMAPI2 path):** To read the freshly written filesystem back, the disc must
be remounted. `Imapi2DiscBurner.VerifyBurnedDisc` calls `recorder.EjectMedia()` +
`recorder.CloseTray()` then polls `recorder.VolumePathNames` (up to 60 s) for a
readable mount. This is inherently drive-dependent: slot loaders, drives that can't
programmatically close the tray, and multisession discs left open (not finalized) may
not remount automatically. In those cases verification throws a `BurnException`
telling the user the burn completed but the disc couldn't be read back, and to re-run
Verify Integrity manually — it does **not** falsely report a burn failure of the write
itself. **Needs validation on real optical hardware** before relying on it; consider a
more robust remount (volume-arrival notification instead of fixed polling) and special
handling for open multisession discs (which may only be readable after the session is
closed).

## Fixed: schedule editor silently reverted On/Continuous to Off/Interval

**Status:** Fixed 2026-07-11 in `MainViewModel.RestoreSourceSettings` and
`MainViewModel.RestoreJobOptions`.

**Symptom:** A backup set configured with schedule Enabled=On + Mode=Continuous
would later show up as Off + Interval, silently disabling continuous backup (the
Worker only watches sets whose schedule is Enabled AND Mode==Continuous).

**Root cause:** Both restore methods guarded schedule loading on
`opts.Schedule is { Enabled: true }` and then hardcoded `vm.ScheduleEnabled = true`.
When a set was stored as `{Enabled:false, Mode:Continuous}` (which the active save
path `SyncSettingsToJobOptions` produces whenever the enable checkbox is off — it
sets `opts.Schedule.Enabled = false` in place but preserves Mode on disk), the next
editor open skipped the restore entirely and fell back to the ViewModel field
defaults (`_scheduleEnabled=false`, `_scheduleMode=Interval`). The stored Continuous
Mode was hidden, and a subsequent enable+save wrote the default Interval over it —
permanent Mode loss.

**Fix:** Restore now matches `opts.Schedule is { } sched` (any non-null schedule)
and sets `vm.ScheduleEnabled = sched.Enabled`, always loading Mode/interval/debounce
so the editor reflects the true stored config regardless of Enabled.

**Not the cause (ruled out during investigation):**
- DB/JSON round-trip is fine — `JsonSerializer.Serialize` with no options writes all
  properties (System.Text.Json does NOT omit defaults unless `DefaultIgnoreCondition`
  is set), so `Enabled`/`Mode` persist correctly in `sets`/master DB JobOptions JSON.

## Continuous backup misses changes when the USN journal wraps during downtime (2026-07-11)

**Status:** FIXED 2026-07-11. Continuous mode now detects a lost-continuity journal
(wrap or recreation during downtime) and self-heals by running a full reconciling
backup, then re-seeding the cursor to the journal's current end. See "Fix" below.

**Fix:** `UsnJournalReader.ReadChanges` now reports an `out bool journalTruncated`,
set when `FSCTL_READ_USN_JOURNAL` fails with `ERROR_JOURNAL_ENTRY_DELETED` (1181) —
i.e. the saved start USN was purged. A new `UsnJournalReader.TryRefreshPosition`
re-queries the live `NextUsn`. In `BackupWorker.ReadVolumeChangesAsync`, the old
combined "cursor null OR JournalId mismatch → reset to now, return no changes" branch
was split: a truly first-seen volume (`cursor is null`) still just seeds forward
quietly, but a **JournalId mismatch on an existing cursor** (journal recreated) and a
**truncation during read** (journal wrapped) both re-seed the cursor to the current
end AND return a `Truncated` signal. `CheckContinuousAsync` collects the truncated
drives, flags every continuous set watching them (`SetState.NeedsReconcile`), and runs
a full `RunFullBackupAsync` reconcile (which now returns `bool` so the flag is cleared
only when the scan actually runs — it retries on later polls if the backup lock is
busy or the destination is offline). The debounce pass skips reconcile-pending sets.
Net: no more silently-stuck cursor and no more missed downtime changes.

**Scenario:** A set is on `ScheduleMode.Continuous`. The Worker (or whole machine) is
off for a while, or the source volume sees heavy churn while off. On restart, a
brand-new directory / new files added during the gap should be backed up.

**Normal path (works):** Continuous mode is driven by the NTFS USN change journal,
which NTFS keeps writing to whether or not Lithic runs. `BackupWorker.ReadVolumeChangesAsync`
(BackupWorker.cs:326) loads the per-volume cursor from the `UsnCursors` catalog table,
and as long as the `JournalId` still matches (line 349) it reads **every** record since
that cursor via `UsnJournalReader.ReadChanges` (UsnJournalReader.cs:121) — full catch-up.
New files under the new directory get enqueued (the directory-creation record itself is
skipped at BackupWorker.cs:279 `if (change.IsDirectory) continue;`, but the file
create/write records inside it are picked up), matched by `PathBelongsToSet` (honoring
`AutoIncludeNewSubdirectories`, default true), debounced, and backed up through the same
`DirectoryBackupService.ExecuteTargetedAsync` incremental machinery. So the new directory
**is** backed up in the typical case.

**The bug (journal wrap):** The USN journal has a fixed max size; NTFS purges the oldest
records once it fills. After a long gap or heavy churn, the saved cursor USN can already
be purged. Then `FSCTL_READ_USN_JOURNAL` fails and `ReadChanges` just `break`s
(UsnJournalReader.cs:147-150), returning **empty** with `nextUsn == startUsn`, so
`ReadVolumeChangesAsync` does **not** advance/save the cursor (line 375). A wrap does
**not** change the `JournalId`, so the "reset to current end" branch (line 349) never
fires either. Net effect: the cursor stays stuck on the purged USN and every future poll
silently reads nothing — continuous detection for that volume is **permanently stuck**
until the journal is deleted+recreated (new JournalId), which then resets to "now" and
skips the gap anyway. The gap's changes (including the new directory) are lost to
continuous mode. It's also **silent** — the failing `DeviceIoControl` doesn't throw, so
`ReadVolumeChangesAsync`'s catch/log path (line 367) isn't even hit.

**No fallback:** Continuous sets get no periodic full rescan — `CheckSchedulesAsync`
maps `ScheduleMode.Continuous` to `_ => false` (BackupWorker.cs:218). So nothing walks
the source tree to close the gap. The only recovery today is a **manual backup** (full
`PlanAsync` scan) from the GUI, which would pick up the new directory.

**Proper fix:** (1) Detect the purged-cursor case — check the read failure for
`ERROR_JOURNAL_ENTRY_DELETED` (and/or compare the saved cursor against the journal's
`FirstUsn`/lowest valid USN from `FSCTL_QUERY_USN_JOURNAL`). When the cursor is behind
the journal's start, treat it like a journal reset. (2) On that reset, don't silently
skip — trigger a one-off **full incremental backup** (`RunFullBackupAsync`) to
reconcile the source against the catalog, then re-seed the cursor to the current
`NextUsn`. That makes continuous mode self-healing across any downtime/wrap. Optionally
also run a periodic safety-net full scan for continuous sets (e.g. daily) so a stuck
journal can't hide indefinitely.

## Tech debt: dead schedule-wipe landmine in SaveBackupSetAsync

**Status:** Dead code (no callers), low priority. Landmine if re-wired.

`MainViewModel.ShowJobConfig` has zero callers, so its `PlanCompleted` handler and
`SaveBackupSetAsync` (which rebuilds `JobOptions` from scratch and sets
`Schedule = jobConfig.BuildSchedule()`) are unreachable. `BuildSchedule()` returns
**null** when `ScheduleEnabled` is false, so if this path were ever reconnected it
would wipe a stored schedule to null (→ reverts to Off/Interval on reload) whenever
the job-config checkbox happened to be off. This is inconsistent with the active save
path `SyncSettingsToJobOptions`, which preserves the existing schedule object.

**Proper fix if revived:** either delete `ShowJobConfig`/`SaveBackupSetAsync`/
`BuildSchedule` if truly unused, or make the save path preserve/merge the existing
`Schedule` instead of overwriting it with a possibly-null rebuild.

## Move/rename relocation — Phase 2 shipped: special formats, history & per-file granularity (2026-07-11)

**Status:** Phase 2 IMPLEMENTED 2026-07-11. `MoveTargetedAsync` now relocates
`.dedup`/`.fileref` manifests and the full `{drive}_prev` version history in place,
per-file within a directory, inside a single catalog transaction — closing the
Phase 1 fallbacks below. Only genuinely un-relocatable formats (split/zipped, which
directory backups never produce) still fall back. One residual caveat remains for
**catalog-free** restore only (see "Residual caveat").

**What Phase 1 did (history):** `UsnJournalReader.ReadChanges` captures each record's own
File Reference Number (offset 8) and pairs `RENAME_OLD_NAME`/`RENAME_NEW_NAME` records
sharing that FRN into `UsnMove(OldPath, NewPath, IsDirectory)` intents. A same-volume
directory move emits a single pair on the directory's own FRN (children are **not**
re-journaled), so one move relocates a whole subtree. `BackupWorker.CheckContinuousAsync`
routes moves to every set either endpoint touches (`SetState.PendingMoves`) and applies
them each poll via `RunMovesAsync` (under the backup lock, requeued while the destination
is offline). Phase 1 only relocated a single plain current version; any `.dedup`,
`.fileref`, split, zipped, or `{drive}_prev` history forced a whole-folder `FellBack`
re-copy.

**What Phase 2 does:** `MoveTargetedAsync` fetches all versions
(`GetFileRecordsByPathAsync` / `GetFileRecordsUnderDirectoryAsync` — both current and
every `_prev` version, including `.dedup`/`.fileref` manifests and `IsDeleted`
tombstones), bails to `FellBack` only if any record is `IsSplit`/`IsZipped` (never true
for directory backups), then delegates to:
- `RelocateDirectoryAsync`: `Directory.Move`s **both** the current subtree
  (`{drive}\rel`) and the parallel history subtree (`{drive}_prev\rel`) — same source
  volume, so the `{drive}` prefix is unchanged — then, in one `BeginTransactionAsync`,
  repoints every record's `SourcePath` (via `RemapPathPrefix`) and `DiscPath` (via
  `RemapDiscPath`, which preserves current-vs-`_prev` and the `.dedup`/`.fileref` suffix).
- `RelocateFileAsync`: `File.Move`s each on-disk version (current + every `_prev`, any
  format) and repoints all records in one transaction.
- `RemapDiscPath` / `IsPrevDiscPath`: recompute a record's disc path for its new source,
  detecting `_prev` by testing whether the first path segment ends in `_prev`.

`.dedup`/`.fileref` manifests are just small files in the current/history trees — moving
the manifest and updating its `DiscPath` is sufficient; the shared content-addressed
`_blocks/`/`_filestore/` bytes never move and restore resolves them by **Hash**, so a
path change can't break block/file-dedup content resolution. **Atomicity:** all physical
moves happen *before* the catalog commits; if the transaction throws, the physical moves
are reversed (`TryMoveDirectoryBack` / `File.Move` undo list) and the transaction rolls
back. An interrupted run therefore fails safe toward a harmless re-copy, never a
half-applied relocation. Renames are covered identically (a rename and a move are the
same USN old→new FRN pair — no separate code path).

**Residual caveat (catalog-free restore only):** a `.fileref` manifest carries internal
self-describing `SourcePath` and `ContentPath` fields (the latter a *hint* to where the
anchor bytes live). These are **not** rewritten during a move. The primary restore/verify
path resolves filerefs by **Hash** through the catalog, so it is unaffected. Only the
catalog-free restore/inspection tools (which read `ContentPath` directly) can see a stale
pointer after a move relocates either the fileref or its plain anchor. Proper fix if this
ever matters: rewrite the moved `.fileref` manifests' internal `SourcePath`/`ContentPath`
JSON during relocation, and reuse the existing `UpdateFileRefContentPathsAsync` reverse
lookup to repoint any fileref whose anchor moved out from under it. Deferred as a separate
catalog-free-restore fidelity concern, not part of the move feature's primary correctness.

**Out-of-scope moves — now reconciled promptly (2026-07-12):** an item moved **out**
of a set's scope (to the Recycle Bin or any location outside the selection) is now
treated identically to a deletion, at once. `RunMovesAsync`'s `oldIn && !newIn`
branch (and the within-set recopy fallback that vacates the old path) calls
`MarkMovedOutAsync`, which soft-deletes the old path's catalog record(s)
(`MarkFilesDeletedByDirectoryAsync` for a directory, `MarkFilesDeletedBySourcePathsAsync`
for a file). This is safe to do immediately because a move is unambiguous in the USN
journal (an explicit old→new FRN pair), unlike a bare delete which can be atomic-save
churn. The moved item is **not** relocated on the destination — its destination copy
and version history are retained until the user's next Cleanup purges them, exactly
like a deleted file. Design decision (user, 2026-07-12): "moved-out files should be
treated identically with deleted files … they shouldn't be retained in the catalog
after the user does the next cleanup."

**Still open — plain single-file deletes aren't reconciled in pure-continuous mode:**
A bare source *delete* (not a move) in continuous mode is still deferred: `ExecuteTargetedAsync`
skips missing paths (`continue`), relying on a full scan that never runs in pure-continuous
mode. Cleanup's `DeletedFromDisk` only surfaces a record when its whole parent directory is
gone, so an individual deleted file whose parent survives lingers as an active row until a
scheduled/manual full run. This is intentionally NOT acted on promptly (a bare delete can be
transient atomic-save churn, unlike an explicit move). Proper fix if it ever bites: debounce
delete records and reconcile them after a quiet window, or add the periodic safety-net full
scan for continuous sets noted in the journal-wrap entry above.
