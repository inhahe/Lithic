#!/usr/bin/env python3
"""
lithic_restore.py - Standalone disaster-recovery restore for LithicBackup.

Rebuilds your files from a LithicBackup backup without LithicBackup itself:
a *directory* backup, without its catalog, or a *disc set*, through the
catalog its discs carry. It needs nothing but the Python standard library, so
you can drop this one file on any machine with Python 3.8+ and recover your
data. (A disc set burned with "Include the restore script" carries this file
on each disc, as lithic_restore.py, or LBRESTOR.PY on an ISO 9660-only disc.)

DISC SETS
  Give the discs' folders: where each is mounted, or a folder its files were
  copied to. The newest catalog among them (LithicBackup-Catalog-*.db, on each
  backup's last disc) says what to restore: each file's latest version, from
  the disc its record names (a disc's LithicBackup-Disc.id says which disc it
  is), or another copy of that version (a consolidation's, a replacement's).
  A disc not given is asked for by its label (put it in, give its folder),
  unless --no-prompt. Discs of more than one set: it asks which to restore.

      python lithic_restore.py E:\\ --map C=D:\\restored
      python lithic_restore.py F:\\disc1 F:\\disc2 F:\\disc3 --map C=D:\\restored

  Every file restored is checked against its recorded SHA-256.

It works because a LithicBackup destination tree is fully self-describing:

    {backup}/{drive}/relative                          plain file (real bytes)
    {backup}/{drive}/relative.dedup                     block-deduplicated file
    {backup}/{drive}/relative.fileref                   file-level duplicate
    {backup}/{drive}_prev/relative.v{N}[.dedup|.fileref]  previous versions
    {backup}/_blocks/{hash}.blk                         shared block store

  * A plain file holds its own bytes.
  * A .dedup manifest lists the SHA-256 block hashes that reassemble the file
    from the _blocks store.
  * A .fileref manifest stores no bytes; it carries a SHA-256 Hash plus a
    ContentPath hint pointing at the plain copy that holds the content. The
    hint is verified against the hash, and if it is missing or stale we fall
    back to a content-hash scan of the whole tree.

Drive prefixes: a source path like C:\\Users\\me\\file.txt is stored under a
top-level directory named "C". Paths without a drive letter use "_".

USAGE
  python lithic_restore.py <backup_dir> [options]

  Interactive (recommended): just give the backup folder. The tool lists the
  drives it found and asks where to restore each one (blank = skip):

      python lithic_restore.py D:\\MyBackup

  Non-interactive mapping:

      python lithic_restore.py D:\\MyBackup --map C=E:\\restored --map D=F:\\

  Restore only some files/dirs (wildcards ok, case-insensitive), matched
  against the ORIGINAL source path:

      python lithic_restore.py D:\\MyBackup --map C=E:\\out ^
          --include "C:\\Users\\me\\projects\\*" --include "C:\\*.docx" ^
          --exclude "*\\node_modules\\*"

  See what would happen without writing anything:

      python lithic_restore.py D:\\MyBackup --map C=E:\\out --dry-run

OPTIONS
  --map DRIVE=PATH    Restore the given backup drive into PATH. Repeatable.
                      Drives not mapped are skipped. Suppresses prompting.
  --include PATTERN   Only restore files whose source path matches. Repeatable.
                      A bare directory path matches everything beneath it.
  --exclude PATTERN   Skip files whose source path matches. Repeatable.

  Wildcards in --include / --exclude (case-insensitive, matched against the
  original source path):
      *   matches any run of characters, INCLUDING directory separators, so a
          single '*' spans arbitrarily many directories deep. For example
          'C:\\Users\\*\\notes.txt' matches 'C:\\Users\\me\\a\\b\\notes.txt',
          and '*.docx' matches every .docx anywhere in the backup.
      **  is accepted as a synonym for '*' (it also spans directories), so
          patterns copied from other tools keep working.
      ?   matches any single character.
  --prev              Also restore previous versions (kept with their .v{N}
                      suffix so they don't overwrite current files).
  --verify            Re-hash reassembled .dedup files against their recorded
                      hash and report mismatches.
  --list              List the drives and file counts found, then exit.
  --catalog PATH      (Disc sets) Restore through this catalog, not the newest
                      found on the discs.
  --no-prompt         (Disc sets) Report a file on a disc not given, rather
                      than asking for that disc.
  --dry-run           Show what would be restored without writing files.
  --overwrite         Overwrite existing files at the destination (default:
                      skip files that already exist).
  -v, --verbose       Print every file as it is restored.
  -h, --help          Show this help.
"""

import argparse
import calendar
import errno
import fnmatch
import glob
import hashlib
import json
import ntpath
import os
import pathlib
import re
import stat
import sys
import zipfile

try:
    import sqlite3
except ImportError:  # a Python built without it still restores a directory backup
    sqlite3 = None

BLOCK_STORE_DIR = "_blocks"
PREV_SUFFIX = "_prev"
READ_CHUNK = 1024 * 1024  # 1 MiB streaming buffer
_VERSION_RE = re.compile(r"\.v\d+$", re.IGNORECASE)


# --------------------------------------------------------------------------
# Small utilities
# --------------------------------------------------------------------------

def sha256_file(path):
    """Lowercase hex SHA-256 of a file's contents."""
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(READ_CHUNK), b""):
            h.update(chunk)
    return h.hexdigest()


def load_json_ci(path):
    """Load JSON and return a case-insensitive dict view (PascalCase tolerant)."""
    with open(path, "r", encoding="utf-8-sig") as f:
        data = json.load(f)
    return {k.lower(): v for k, v in data.items()} if isinstance(data, dict) else data


def human_bytes(n):
    units = ["B", "KB", "MB", "GB", "TB", "PB"]
    size = float(n)
    i = 0
    while size >= 1024 and i < len(units) - 1:
        size /= 1024.0
        i += 1
    return f"{n:,} B" if i == 0 else f"{size:,.1f} {units[i]}"


def strip_format_suffix(name):
    """Remove a trailing .dedup/.fileref suffix; return (base, kind)."""
    low = name.lower()
    if low.endswith(".fileref"):
        return name[: -len(".fileref")], "fileref"
    if low.endswith(".dedup"):
        return name[: -len(".dedup")], "dedup"
    return name, "plain"


# --------------------------------------------------------------------------
# Pattern matching against original source paths
# --------------------------------------------------------------------------

def _norm(p):
    # Lowercase and unify separators so matching is case-insensitive and
    # platform-independent (recovery may well run on a Linux box). Collapse
    # runs of '*' so that '**' behaves exactly like '*'.
    s = p.replace("/", "\\").lower()
    return re.sub(r"\*\*+", "*", s)


def path_matches(source_path, pattern):
    """
    Case-insensitive glob match of an original source path against a pattern.

    Wildcards (matching LithicBackup's own glob convention):
      *   matches any run of characters INCLUDING directory separators, so a
          single '*' already spans arbitrarily many directories deep
          (e.g. 'C:\\Users\\*\\notes.txt' matches
                 'C:\\Users\\me\\a\\b\\notes.txt').
      **  is accepted as a synonym for '*' (also spans directories).
      ?   matches any single character.
    A bare directory pattern matches everything beneath it.

    We use fnmatchcase on already-lowercased strings (rather than fnmatch,
    which would re-apply os.path.normcase) so the result is identical on every
    platform.
    """
    sp = _norm(source_path)
    pat = _norm(pattern)
    if fnmatch.fnmatchcase(sp, pat):
        return True
    # Directory pattern: match everything underneath it.
    if pat.endswith("\\"):
        return fnmatch.fnmatchcase(sp, pat + "*")
    return fnmatch.fnmatchcase(sp, pat + "\\*")


def should_restore(source_path, includes, excludes):
    if includes and not any(path_matches(source_path, p) for p in includes):
        return False
    if excludes and any(path_matches(source_path, p) for p in excludes):
        return False
    return True


# --------------------------------------------------------------------------
# Backup tree discovery
# --------------------------------------------------------------------------

def discover_drives(backup_dir):
    """
    Return {base_drive: {'current': path|None, 'prev': path|None}} for every
    drive directory in the backup tree. base_drive is the drive prefix with any
    trailing _prev removed (e.g. 'C' from both 'C' and 'C_prev').
    """
    drives = {}
    for name in sorted(os.listdir(backup_dir)):
        full = os.path.join(backup_dir, name)
        if not os.path.isdir(full):
            continue
        if name.lower() == BLOCK_STORE_DIR:
            continue
        is_prev = name.lower().endswith(PREV_SUFFIX)
        base = name[: -len(PREV_SUFFIX)] if is_prev else name
        if not base:
            continue  # malformed dir name like bare "_prev"
        entry = drives.setdefault(base, {"current": None, "prev": None})
        entry["prev" if is_prev else "current"] = full
    return drives


def source_path_for(base, rel):
    """Reconstruct the original source path from a drive prefix + relative path."""
    rel = rel.replace("/", "\\")
    if len(base) == 1 and base.isalpha():
        return f"{base}:\\{rel}"
    if base == "_":
        return f"\\\\{rel}"  # a share: _\server\share\... is \\server\share\...
    return f"{base}\\{rel}"  # an unusual prefix


def iter_drive_files(drive_dir, base, is_prev):
    """
    Yield restorable file records under one drive directory.

    Each record: dict(kind, abs_path, out_rel, source_path)
      - kind:        'plain' | 'dedup' | 'fileref'
      - abs_path:    absolute path of the stored file/manifest
      - out_rel:     destination-relative output path (format suffix stripped;
                     for _prev files the .v{N} version tag is preserved)
      - source_path: reconstructed original source path (for include/exclude)
    """
    for root, _dirs, files in os.walk(drive_dir):
        for fname in files:
            low = fname.lower()
            if low.endswith(".lbtmp"):
                continue  # interrupted-copy temp file
            abs_path = os.path.join(root, fname)
            rel = os.path.relpath(abs_path, drive_dir)
            base_name, kind = strip_format_suffix(rel)
            # base_name still has OS separators; logical (version-stripped) path
            # is used only for include/exclude matching.
            logical = _VERSION_RE.sub("", base_name) if is_prev else base_name
            yield {
                "kind": kind,
                "abs_path": abs_path,
                "out_rel": base_name,
                "source_path": source_path_for(base, logical),
            }


# --------------------------------------------------------------------------
# Content resolution / reconstruction
# --------------------------------------------------------------------------

class HashIndex:
    """Lazily-built content-hash -> plain-file-path index over the whole tree."""

    def __init__(self, backup_dir, drives):
        self._backup_dir = backup_dir
        self._drives = drives
        self._index = None

    def find(self, content_hash):
        if self._index is None:
            self._build()
        return self._index.get(content_hash.lower())

    def _build(self):
        print("  (building content-hash index for stale/missing references"
              " - this can take a while...)", flush=True)
        self._index = {}
        for entry in self._drives.values():
            for d in (entry["current"], entry["prev"]):
                if not d:
                    continue
                for root, _dirs, files in os.walk(d):
                    for fname in files:
                        low = fname.lower()
                        if low.endswith((".dedup", ".fileref", ".lbtmp")):
                            continue
                        p = os.path.join(root, fname)
                        try:
                            self._index.setdefault(sha256_file(p), p)
                        except OSError:
                            pass


def reassemble_dedup(manifest_path, block_store_dir, dest_path, verify):
    m = load_json_ci(manifest_path)
    block_hashes = m.get("blockhashes") or []
    h = hashlib.sha256() if verify else None
    with open(dest_path, "wb") as out:
        for bh in block_hashes:
            blk = os.path.join(block_store_dir, bh + ".blk")
            if not os.path.isfile(blk):
                raise FileNotFoundError(f"missing block {bh}.blk in {block_store_dir}")
            with open(blk, "rb") as bf:
                for chunk in iter(lambda: bf.read(READ_CHUNK), b""):
                    out.write(chunk)
                    if h:
                        h.update(chunk)
    if verify:
        want = (m.get("originalhash") or "").lower()
        if want and h.hexdigest() != want:
            raise ValueError(f"hash mismatch after reassembly (expected {want})")


EMPTY_SHA256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"


def resolve_fileref(manifest_path, backup_dir, hash_index):
    """Return the absolute path of the plain copy holding a fileref's content,
    or None when the content is empty: an empty file needs no copy."""
    m = load_json_ci(manifest_path)
    content_hash = (m.get("hash") or "").lower()
    hint = m.get("contentpath") or ""
    if content_hash == EMPTY_SHA256:
        return None

    # 1) Trust-but-verify the ContentPath hint.
    if hint:
        cand = os.path.join(backup_dir, hint.replace("/", os.sep).replace("\\", os.sep))
        if os.path.isfile(cand):
            if not content_hash or sha256_file(cand) == content_hash:
                return cand

    # 2) Fall back to a content-hash scan of the tree.
    if content_hash:
        found = hash_index.find(content_hash)
        if found:
            return found

    raise FileNotFoundError(
        f"could not resolve referenced content {content_hash or '(no hash)'} "
        f"(hint '{hint}' missing or stale)")


def copy_file(src, dest):
    """Copy src to dest, dated as src is (restored where it was, it is the file backed up, to the next backup)."""
    with open(src, "rb") as s, open(dest, "wb") as d:
        for chunk in iter(lambda: s.read(READ_CHUNK), b""):
            d.write(chunk)
    st = os.stat(src)
    os.utime(dest, ns=(st.st_atime_ns, st.st_mtime_ns))


PART_SUFFIX = ".lithic-part"
DAMAGED_SUFFIX = ".lithic-damaged"


def beside(dest_path, suffix):
    """
    dest_path with suffix, where a name and a path can take it (a name of at
    most 255 characters, and a path of fewer than 260 unless it is longer
    already, long paths then working); else None.
    """
    name_fits = len(os.path.basename(dest_path)) + len(suffix) <= 255
    path_fits = len(dest_path) + len(suffix) < 260 or len(dest_path) >= 260
    return dest_path + suffix if name_fits and path_fits else None


def restore_to(dest_path, write):
    """
    Run write(path), which writes a file's content to path, into a temporary
    file beside dest_path, and move it into place once write returns None (it
    wrote it all, and it is right; otherwise it returns why not). A restore
    that fails, or raises, leaves nothing at dest_path: a rerun, which skips the
    files already there, would take a part-written one for restored. The
    temporary file is name.lithic-part, which says whose it is (one a killed
    run left is written over), or, for a name too long to take that, a short
    name of the process's own. Returns write's result.
    """
    tmp = beside(dest_path, PART_SUFFIX) or os.path.join(
        os.path.dirname(dest_path), f"{PART_SUFFIX}-{os.getpid():x}")
    try:
        remove_file(tmp)
        why = write(tmp)
        if why is None:
            os.replace(tmp, dest_path)
        return why
    finally:
        remove_file(tmp)


def remove_file(path):
    """
    Remove the file at path, if there, read-only or not (a restore's file the
    app left: a copy off a disc is read-only, and Windows removes no read-only
    file).
    """
    if os.path.lexists(path):
        os.chmod(path, stat.S_IREAD | stat.S_IWRITE)
        os.remove(path)


# --------------------------------------------------------------------------
# Mapping (drive -> output root)
# --------------------------------------------------------------------------

def parse_map_args(map_args):
    """--map's DRIVE=PATH pairs as {DRIVE: PATH}, each drive upper-cased (a drive letter's case means nothing)."""
    mapping = {}
    for item in map_args or []:
        if "=" not in item:
            sys.exit(f"error: --map expects DRIVE=PATH, got '{item}'")
        drive, path = item.split("=", 1)
        drive = drive.strip().rstrip("\\/").rstrip(":").upper()
        path = path.strip().strip('"')
        if not drive or not path:
            sys.exit(f"error: --map expects DRIVE=PATH, got '{item}'")
        mapping[drive] = path
    return mapping


def report_unmapped(drives, mapping, files_of=None):
    """
    Say which of the backup's drives --map leaves out, and which drives it
    names that the backup lacks: a drive mistyped there restores nothing
    without a word otherwise. files_of(drive), when given, counts a drive's files.
    """
    for d in sorted(drives):
        if d not in mapping:
            count = f": {files_of(d):,} file(s)" if files_of else ""
            print(f"note: drive '{d}' is not in --map, so it is not restored{count}.")
    for d in sorted(mapping):
        if d not in drives:
            print(f"warning: drive '{d}' is not in this backup; ignoring.")


def prompt_for_mapping(drives):
    print("\nDrives found in this backup:")
    for base in sorted(drives):
        e = drives[base]
        bits = []
        if e["current"]:
            bits.append("current")
        if e["prev"]:
            bits.append("history")
        print(f"  {base}:  ({', '.join(bits)})")
    print("\nFor each drive, enter a destination folder to restore into,")
    print("or press Enter to SKIP that drive.\n")

    mapping = {}
    for base in sorted(drives):
        try:
            ans = input(f"  Restore drive '{base}' to (blank = skip): ").strip().strip('"')
        except EOFError:
            ans = ""
        if ans:
            mapping[base] = ans
        else:
            print(f"    -> skipping '{base}'")
    return mapping


# --------------------------------------------------------------------------
# Disc sets: restore through the catalog burned on the discs
# --------------------------------------------------------------------------
#
# A disc set is not self-describing as a directory backup is: a version past
# the first sits beside the current one as name.v{N}.ext, a file the disc's
# filesystem could not take is zipped ({hash}.zip), and a file too big for one
# disc is cut into chunks ({hash}.{seq}.discburn-split) on several. The
# catalog each backup burns on its last disc (LithicBackup-Catalog-*.db, an
# SQLite database) says what each is; this restores through the newest one
# found, reading each file from whichever disc given holds it.

# The catalog as each backup names it: by disc and time; 8.3 on an ISO 9660-only
# disc (LBC00007.DB); and as burned before discs were named apart.
CATALOG_GLOBS = ("LithicBackup-Catalog-*.db", "LBC*.DB", "lbc*.db", "LithicBackup-Catalog.db")


def find_catalogs(roots):
    """
    Every catalog burned on the given discs (their roots), each once (the
    patterns overlap where names' case does not count), as the disc names it:
    a case-sensitive folder has no file by the name in another case.
    """
    found = {}
    for root in roots:
        for pattern in CATALOG_GLOBS:
            for path in glob.glob(os.path.join(glob.escape(root), pattern)):
                found.setdefault(os.path.normcase(path), path)
    return sorted(found.values())


# The file at each disc's root naming the set and the disc: its name, and its
# 8.3 name on an ISO 9660-only disc.
IDENTITY_NAMES = ("LithicBackup-Disc.id", "LBDISC.ID")
IDENTITY_HEADER = "LithicBackup disc"


def resolve_ci(root, rel, listings=None):
    """
    The file root/rel (rel separated by \\ or /), each name matched in the
    case the disc shows it in, which a case-sensitive mount can change (an ISO
    9660 name read in lower case); None when there is no such file. listings,
    a dict, keeps the folders listed, for the caller to forget when a folder's
    contents may have changed (another disc put in).
    """
    exact = os.path.join(root, *[p for p in re.split(r"[\\/]", rel) if p])
    if os.path.isfile(exact):
        return exact
    path = root
    for part in [p for p in re.split(r"[\\/]", rel) if p]:
        names = None if listings is None else listings.get(path)
        if names is None:
            try:
                names = os.listdir(path)
            except OSError:
                return None
            if listings is not None:
                listings[path] = names
        match = part if part in names else next((n for n in names if n.lower() == part.lower()), None)
        if match is None:
            return None
        path = os.path.join(path, match)
    return path if os.path.isfile(path) else None


def disc_identity(root, listings=None):
    """The disc id the identity file at root names (it is a disc of a set), or None."""
    for name in IDENTITY_NAMES:
        path = resolve_ci(root, name, listings)
        if path is None:
            continue
        try:
            with open(path, encoding="utf-8", errors="replace") as f:
                lines = [line.strip() for line in f.read().split("\n") if line.strip()]
        except OSError:
            return None
        if lines and lines[0] == IDENTITY_HEADER:
            return next((line[5:].lower() for line in lines[1:] if line.startswith("disc ")), None)
        return None
    return None


def open_catalog(path):
    """A catalog opened read-only and immutable: a disc is read-only media."""
    return sqlite3.connect(pathlib.Path(os.path.abspath(path)).as_uri() + "?mode=ro&immutable=1", uri=True)


def catalog_freshness(path):
    """How recent a catalog is: its latest disc's creation time, then its file count."""
    con = open_catalog(path)
    try:
        latest = con.execute("SELECT MAX(CreatedUtc) FROM Discs").fetchone()[0] or ""
        files = con.execute("SELECT COUNT(*) FROM Files").fetchone()[0]
        return (latest, files)
    finally:
        con.close()


def fold_ascii(s):
    """A source path's case folded as the catalog (SQLite NOCASE) folds it: ASCII only."""
    return "".join(chr(ord(c) + 32) if "A" <= c <= "Z" else c for c in s)


def read_disc_catalog(path, include_prev):
    """
    The records to restore from the catalog at path: for each source path its
    latest active version (the newest copy of the highest version), or with
    include_prev every active version. Returns (records, chunks_by_record,
    discs_by_id, by_hash), records as dicts, each with "Copies": every active
    copy of its version, the newest first (a consolidation's, a replacement
    disc's, the original), itself among them; by_hash lists the plain copies of
    each content, the newest first.
    """
    con = open_catalog(path)
    con.row_factory = sqlite3.Row
    try:
        disc_cols = {r[1] for r in con.execute("PRAGMA table_info(Discs)")}
        physical = "PhysicalDiscId" if "PhysicalDiscId" in disc_cols else "NULL AS PhysicalDiscId"
        discs = {r["Id"]: dict(r) for r in con.execute(
            f"SELECT Id, Label, SequenceNumber, {physical} FROM Discs")}
        rows = [dict(r) for r in con.execute(
            "SELECT Id, DiscId, SourcePath, DiscPath, SizeBytes, Hash, IsZipped, IsSplit, "
            "IsFileRef, Version, SourceLastWriteUtc FROM Files WHERE IsDeleted = 0 "
            "ORDER BY Version DESC, Id DESC")]
        chunks = {}
        for r in con.execute(
                "SELECT FileRecordId, DiscId, Sequence, Offset, Length, DiscFilename FROM FileChunks "
                "ORDER BY FileRecordId, Sequence"):
            chunks.setdefault(r["FileRecordId"], []).append(dict(r))
    finally:
        con.close()

    by_hash = {}
    for r in rows:
        if not r["IsFileRef"]:
            by_hash.setdefault((r["Hash"] or "").lower(), []).append(r)

    # Highest version first, its newest copy first: the first row of a path is
    # its latest version; with include_prev, the first of each older version too.
    chosen, paths_seen, versions = [], set(), {}
    for r in rows:
        key = fold_ascii(r["SourcePath"])
        if (key, r["Version"]) in versions:
            versions[(key, r["Version"])]["Copies"].append(r)
            continue
        if key in paths_seen and not include_prev:
            continue
        r["Latest"] = key not in paths_seen
        r["Copies"] = [r]
        versions[(key, r["Version"])] = r
        paths_seen.add(key)
        chosen.append(r)
    return chosen, chunks, discs, by_hash


def split_source_path(source_path):
    """(drive key, path below it) of a source path: 'C' for C:\\..., '_' for a share."""
    p = source_path.replace("/", "\\")
    if len(p) >= 2 and p[1] == ":":
        return p[0].upper(), p[3:] if p[2:3] == "\\" else p[2:]
    if p.startswith("\\\\"):
        return "_", p[2:]
    return "_", p.lstrip("\\")


def versioned_name(rel, version):
    """
    The name an earlier version of rel (a Windows path below its drive)
    restores under, beside the latest, which keeps rel: name.v{N}.ext.
    """
    head, tail = ntpath.split(rel)
    stem, ext = ntpath.splitext(tail)
    return ntpath.join(head, f"{stem}.v{version}{ext}")


class DiscFinder:
    """
    Finds a file a record names among the disc roots given, asking (unless
    told not to) for a disc that holds none of them, by its label.

    A path names a file on one disc: the same path on another disc of the set
    (a later backup, a consolidation's copy) can hold other content. So a root
    whose identity file names the record's disc is searched first, then those
    with none (an unidentified disc, a copied folder); one naming another disc
    is passed over.
    """

    def __init__(self, roots, discs, interactive):
        self.roots = list(roots)
        self.discs = discs
        self.interactive = interactive
        self.declined = set()
        self._listings = {}
        self._identities = {}

    def _identity(self, root):
        if root not in self._identities:
            self._identities[root] = disc_identity(root, self._listings)
        return self._identities[root]

    def _forget(self):
        """What was read of the roots: a disc may have been changed in a drive since."""
        self._listings.clear()
        self._identities.clear()

    def _carried(self, disc_id):
        """
        The physical disc the record disc_id is a session of: its key (its
        identity; a record without one is its own), and the label written on
        it, its first session's, by which it is asked for and declined once
        for all its sessions.
        """
        disc = self.discs.get(disc_id, {})
        want = (disc.get("PhysicalDiscId") or "").lower()
        if not want:
            return f"record {disc_id}", disc.get("Label") or f"disc {disc_id}"
        sessions = [d for d in self.discs.values() if (d.get("PhysicalDiscId") or "").lower() == want]
        first = min(sessions, key=lambda d: (d.get("SequenceNumber") or 0, d["Id"]))
        return want, first.get("Label") or f"disc {disc_id}"

    def _find(self, root, disc_path, want):
        found = self._identity(root)
        if want and found and found != want:
            return None
        return resolve_ci(root, disc_path, self._listings)

    def locate_all(self, disc_path, disc_id):
        """
        Each root given that holds disc_path of the disc disc_id names (the
        disc, a copy of it), the likeliest first, found as asked for.
        """
        want = (self.discs.get(disc_id, {}).get("PhysicalDiscId") or "").lower() or None
        for root in sorted(self.roots, key=lambda r: 0 if want and self._identity(r) == want else 1):
            found = self._find(root, disc_path, want)
            if found:
                yield found

    def locate(self, disc_path, disc_id, ask=True):
        """
        The file disc_path on the disc disc_id names: among the roots given, the
        likeliest that holds it; or, with ask (and unless told not to ask), on a
        disc asked for; None if not found.
        """
        found = next(self.locate_all(disc_path, disc_id), None)
        if found:
            return found
        want = (self.discs.get(disc_id, {}).get("PhysicalDiscId") or "").lower() or None
        key, label = self._carried(disc_id)
        if not ask or not self.interactive or key in self.declined:
            return None
        while True:
            try:
                ans = input(f"  {disc_path} is on {label}: put it in and give its folder "
                            f"(blank to skip that disc): ").strip().strip('"')
            except EOFError:
                ans = ""
            if not ans:
                self.declined.add(key)
                return None
            ans = os.path.abspath(ans)
            self._forget()
            found = self._find(ans, disc_path, want)
            if found:
                if ans not in self.roots:
                    self.roots.append(ans)
                return found
            if want and self._identity(ans) not in (None, want):
                print(f"    that is another disc of the set, not {label}")
            else:
                print(f"    not found there: {os.path.join(ans, disc_path)}")


class NotGiven(str):
    """Why a copy could not be restored: its disc, or a chunk's, is not among those given."""


def restore_version(rec, chunks, finder, by_hash, dest_path):
    """
    Restore rec's version to dest_path from the first of its copies (for a file
    reference, of its content's) that is found, can be read, and holds its
    recorded content: every copy on the discs given (on each disc given that
    holds it), then, asking, each copy whose disc was not given, the newest
    first. A copy that cannot be read, or whose content is not its version's, is
    passed over; when none is right, the last wrong one read is kept beside the
    name as name.lithic-damaged, for what can be saved of it, a name the
    restore's own: a later restore of the file replaces it, or, restoring it,
    removes it. An error of the destination's is raised, no other copy tried.
    Returns None, or why it could not.
    """
    want = (rec["Hash"] or "").lower()
    copies = by_hash.get(want, []) if rec["IsFileRef"] else rec["Copies"]
    if not copies:
        return "no copy of its content is recorded"
    damaged = beside(dest_path, DAMAGED_SUFFIX)
    unusable, not_found, missing = None, None, []

    written_at = utc_timestamp(rec.get("SourceLastWriteUtc"))

    def attempt(copy, sources, ask):
        label = finder.discs.get(copy["DiscId"], {}).get("Label") or f"disc {copy['DiscId']}"

        def write(tmp):
            out = Destination(tmp)
            try:
                reason = restore_disc_record(copy, chunks, finder, out, ask, sources)
            finally:
                out.close()
            if reason is None and want and (out.digest() or sha256_file(tmp)) != want:
                note = ""
                if damaged:
                    try:
                        remove_file(damaged)
                        os.replace(tmp, damaged)
                        note = f"; kept as {os.path.basename(damaged)}"
                    except OSError:
                        pass
                return f"its copy on {label} is not the content backed up (its hash differs){note}"
            if reason is None and written_at is not None:
                # Dated as its source was: restored where it was, it is the file
                # backed up, not one changed since, to the next backup.
                os.utime(tmp, (written_at, written_at))
            return reason

        try:
            return restore_to(dest_path, write)
        except DestinationError:
            raise
        except Exception as ex:  # noqa: BLE001 - a copy that cannot be read: try the next
            if destination_error(ex, dest_path):
                raise
            return f"its copy on {label} cannot be read ({ex})"

    def tried(copy, why):
        nonlocal unusable, not_found
        if isinstance(why, NotGiven):
            not_found = not_found or why
            if copy not in missing:
                missing.append(copy)
        else:
            unusable = why

    def attempts():
        """
        Each copy, with the paths of its file (its every chunk, for a split one)
        on each root given that holds them, found once, as the copy is reached:
        the k-th try takes each from the k-th root holding it.
        """
        for copy in copies:
            paths = [(p["DiscFilename"], p["DiscId"]) for p in chunks.get(copy["Id"], [])] if copy["IsSplit"] \
                else [(copy["DiscPath"], copy["DiscId"])]
            if not paths:  # a split copy without its chunks recorded: it says so
                yield copy, None
                continue
            holders = [list(finder.locate_all(*p)) for p in paths]
            if not all(holders):
                what = "a chunk of it" if copy["IsSplit"] else copy["DiscPath"]
                tried(copy, NotGiven(f"{what} is on a disc not given"))
                continue
            for k in range(max(len(h) for h in holders)):
                yield copy, [h[min(k, len(h) - 1)] for h in holders]

    why = "not restored"
    for copy, sources in attempts():
        why = attempt(copy, sources, ask=False)
        if why is None:
            break
        tried(copy, why)
    else:
        for copy in missing if finder.interactive else []:
            why = attempt(copy, None, ask=True)
            if why is None:
                break
            tried(copy, why)
    if why is None:
        # Restored: a damaged copy kept before (this run's or an earlier one's,
        # the name saying whose) has no more use; the file is restored whether
        # or not it can go now.
        if damaged:
            try:
                remove_file(damaged)
            except OSError:
                pass
        return None
    # A copy found but unusable says more than one not found.
    return unusable or not_found or why


def destination_error(ex, dest_path):
    """
    Whether ex, raised restoring dest_path, is the destination's (full, or the
    file or its folder refused) rather than the copy's: it is reported as it
    is, and no other copy tried, the next being bound to fail the same way.
    """
    if not isinstance(ex, OSError):
        return False
    if ex.errno in (errno.ENOSPC, getattr(errno, "EDQUOT", errno.ENOSPC)):
        return True
    folder = os.path.normcase(os.path.dirname(os.path.abspath(dest_path)))
    return any(name and os.path.normcase(os.path.dirname(os.path.abspath(name))) == folder
               for name in (ex.filename, getattr(ex, "filename2", None)))


class DestinationError(Exception):
    """Writing a restored file failed: the destination's doing (full, gone, refused), not the copy's."""


class Destination:
    """
    A restored file being written, hashed as it goes while what is written
    comes in order (a split file's chunks, offset by offset); a failure to
    write raises DestinationError, whatever the error says of its file.
    """

    def __init__(self, path):
        try:
            self._file = open(path, "wb")
        except OSError as ex:
            raise DestinationError(str(ex)) from ex
        self._hash = hashlib.sha256()
        self._at = 0
        self._in_order = True

    def seek(self, offset):
        self._in_order = self._in_order and offset == self._at
        self._file.seek(offset)
        self._at = offset

    def write(self, block):
        try:
            self._file.write(block)
        except OSError as ex:
            raise DestinationError(str(ex)) from ex
        if self._in_order:
            self._hash.update(block)
        self._at += len(block)

    def close(self):
        try:
            self._file.close()
        except OSError as ex:
            raise DestinationError(str(ex)) from ex

    def digest(self):
        """The hash of what was written, or None if it came out of order (to be read back)."""
        return self._hash.hexdigest() if self._in_order else None


def restore_disc_record(rec, chunks, finder, out, ask, sources=None):
    """
    Write the content of rec, a plain, zipped or split copy, to out (a
    Destination), its file, or each chunk, from sources (the paths found for
    them, in order) or, with none, as found; returns None, or why it could not
    (a NotGiven when its disc is not given). With ask, a disc not given is
    asked for.
    """
    if rec["IsSplit"]:
        parts = chunks.get(rec["Id"], [])
        if not parts:
            return "its chunks are not recorded"
        # Asking, each chunk is found as it is read: one drive may take each
        # disc in turn.
        for n, part in enumerate(parts):
            src = sources[n] if sources else finder.locate(part["DiscFilename"], part["DiscId"], ask)
            if src is None:
                return NotGiven(f"chunk {part['Sequence']} ({part['DiscFilename']}) is on a disc not given")
            out.seek(part["Offset"])
            with open(src, "rb") as f:
                remaining = part["Length"]
                while remaining > 0:
                    block = f.read(min(READ_CHUNK, remaining))
                    if not block:
                        return f"chunk {part['Sequence']} is shorter than recorded"
                    out.write(block)
                    remaining -= len(block)
        return None
    src = sources[0] if sources else finder.locate(rec["DiscPath"], rec["DiscId"], ask)
    if src is None:
        return NotGiven(f"{rec['DiscPath']} is on a disc not given")
    with (zipfile.ZipFile(src) if rec["IsZipped"] else open(src, "rb")) as opened:
        if rec["IsZipped"]:
            names = opened.namelist()
            if len(names) != 1:
                return f"{rec['DiscPath']} holds {len(names)} entries, not one"
            reader = opened.open(names[0])
        else:
            reader = opened
        with reader:
            for block in iter(lambda: reader.read(READ_CHUNK), b""):
                out.write(block)
    return None


def utc_timestamp(text):
    """The POSIX time of a catalog's UTC time (2026-11-23T18:10:48.6620000Z), or None."""
    m = re.match(r"(\d{4})-(\d\d)-(\d\d)[T ](\d\d):(\d\d):(\d\d)(?:\.(\d+))?", text or "")
    if not m:
        return None
    whole = calendar.timegm(tuple(int(g) for g in m.groups()[:6]) + (0, 0, 0))
    return whole + (int(m.group(7)) / 10 ** len(m.group(7)) if m.group(7) else 0)


def catalog_set(path):
    """The set a catalog is of (the identity its discs name), or None for one from before sets had one."""
    con = open_catalog(path)
    try:
        if not con.execute("SELECT 1 FROM sqlite_master WHERE name = 'SetIdentity'").fetchone():
            return None
        row = con.execute("SELECT Id FROM SetIdentity LIMIT 1").fetchone()
        return row[0].lower() if row and row[0] else None
    finally:
        con.close()


def one_sets_catalogs(fresh, interactive):
    """
    Of fresh, (freshness, set, path) for each catalog read, those of one set:
    the newest catalog of another set among the discs given would restore that
    set instead. Catalogs of more than one set are listed, and one asked for, or
    with interactive false the restore stops. Catalogs of no set (from before
    sets had one) go with the set when there is only one, unless newer than its
    newest: once a set has an identity, its catalogs carry it, so a newer one
    without is another set's.
    """
    identified = {s for _, s, _ in fresh if s is not None}
    newest_of = {s: max(f for f, s2, _ in fresh if s2 == s) for s in identified}

    def group(freshness, s):
        if s is not None:
            return s
        if len(identified) == 1 and freshness <= next(iter(newest_of.values())):
            return next(iter(identified))
        return ""  # a set from before sets had one

    groups = {}
    for f, s, p in fresh:
        groups.setdefault(group(f, s), []).append((f, s, p))
    if len(groups) <= 1:
        return fresh
    newest = sorted(((max(f for f, _, _ in cats), g) for g, cats in groups.items()), reverse=True)
    print("The discs given hold the catalogs of more than one backup set:")
    for n, ((latest, files), g) in enumerate(newest, 1):
        name = f"set {g[:8]}" if g else "a set from before sets were named"
        print(f"  {n}. {name}: latest backup {latest[:19]}, {files:,} file record(s)")
    if not interactive:
        sys.exit("error: give the discs of one set only, or its catalog with --catalog PATH.")
    while True:
        try:
            ans = input(f"Restore which set (1-{len(newest)}, blank to stop)? ").strip()
        except EOFError:
            ans = ""
        if not ans:
            sys.exit("Nothing restored.")
        if ans.isdigit() and 1 <= int(ans) <= len(newest):
            return groups[newest[int(ans) - 1][1]]


def choose_catalog(catalogs, include_prev, interactive):
    """
    The newest of catalogs that can be read, of one set, read: (path,
    read_disc_catalog's result). One that cannot be read (a damaged disc) is
    passed over, saying so: an older backup's catalog restores the files as
    they were then.
    """
    fresh = []
    for path in catalogs:
        try:
            fresh.append((catalog_freshness(path), catalog_set(path), path))
        except (sqlite3.Error, OSError) as ex:
            print(f"warning: catalog {path} cannot be read ({ex}); passed over.", file=sys.stderr)
    fresh = one_sets_catalogs(fresh, interactive)
    for n, (_, _, path) in enumerate(sorted(fresh, reverse=True)):
        try:
            content = read_disc_catalog(path, include_prev)
        except (sqlite3.Error, OSError) as ex:
            print(f"warning: catalog {path} cannot be read ({ex}); passed over.", file=sys.stderr)
            continue
        if n > 0:
            print(f"warning: restoring through an older catalog, {path}: files backed up after it "
                  "are restored as it records them, or not at all.", file=sys.stderr)
        return path, content
    sys.exit("error: none of the LithicBackup catalogs found can be read.")


def run_disc_restore(roots, args):
    if sqlite3 is None:
        sys.exit("error: this Python has no sqlite3 module, which a disc set's catalog needs to be read. "
                 "Use a Python that has it (python.org's builds all do).")
    catalogs = [args.catalog] if args.catalog else find_catalogs(roots)
    if not catalogs:
        sys.exit("error: no LithicBackup catalog found on the discs given (LithicBackup-Catalog-*.db). "
                 "Each backup burns one on its last disc: give that disc of the latest backup too, "
                 "or --catalog.")
    catalog, (records, chunks, discs, by_hash) = choose_catalog(catalogs, args.prev, not args.no_prompt)
    print(f"Catalog: {catalog}  ({len(records):,} file(s) to restore)")

    files_of_drive = {}
    for r in records:
        d = split_source_path(r["SourcePath"])[0]
        files_of_drive[d] = files_of_drive.get(d, 0) + 1
    drives = sorted(files_of_drive)
    if args.list:
        for d in drives:
            print(f"  Drive {d}:  {files_of_drive[d]:,} file(s)")
        return 0
    if args.map:
        mapping = parse_map_args(args.map)
        report_unmapped(drives, mapping, files_of_drive.get)
    else:
        mapping = prompt_for_mapping({d: {"current": True, "prev": None} for d in drives})
    if not mapping:
        print("No drives selected for restore. Nothing to do.")
        return 0

    finder = DiscFinder(roots, discs, interactive=not args.no_prompt and not args.dry_run)
    restored, total_bytes, skipped, errors = 0, 0, 0, []
    for rec in records:
        drive, rel = split_source_path(rec["SourcePath"])
        if drive not in mapping or not should_restore(rec["SourcePath"], args.include, args.exclude):
            continue
        out_rel = rel if rec["Latest"] else versioned_name(rel, rec["Version"])
        dest_path = os.path.join(mapping[drive], out_rel.replace("\\", os.sep))
        if os.path.exists(dest_path) and not args.overwrite and not args.dry_run:
            skipped += 1
            continue
        if args.dry_run:
            print(f"  would restore {rec['SourcePath']} -> {dest_path}")
            restored += 1
            continue
        try:
            os.makedirs(os.path.dirname(dest_path) or ".", exist_ok=True)
            why = restore_version(rec, chunks, finder, by_hash, dest_path)
        except Exception as ex:  # noqa: BLE001 - report and continue
            why = str(ex)
        if why is not None:
            errors.append(f"{rec['SourcePath']}: {why}")
            print(f"  ERROR {rec['SourcePath']}: {why}", file=sys.stderr)
            continue
        restored += 1
        total_bytes += os.path.getsize(dest_path)
        if args.verbose:
            print(f"  restored {rec['SourcePath']} -> {dest_path}")

    print("\n" + "=" * 60)
    verb = "Would restore" if args.dry_run else "Restored"
    print(f"{verb}: {restored:,} file(s)" + ("" if args.dry_run else f", {human_bytes(total_bytes)}"))
    if skipped:
        print(f"Skipped (already existed): {skipped:,}  (use --overwrite to replace)")
    if errors:
        print(f"Not restored: {len(errors):,}")
        for e in errors[:20]:
            print(f"  - {e}")
        if len(errors) > 20:
            print(f"  ... and {len(errors) - 20:,} more")
    print("=" * 60)
    return 1 if errors else 0


# --------------------------------------------------------------------------
# Main restore driver
# --------------------------------------------------------------------------

def run_restore(backup_dir, drives, mapping, args):
    block_store_dir = os.path.join(backup_dir, BLOCK_STORE_DIR)
    hash_index = HashIndex(backup_dir, drives)

    total_files = 0
    total_bytes = 0
    skipped_existing = 0
    errors = []

    for base in sorted(mapping):
        if base not in drives:
            continue  # report_unmapped has said so
        out_root = mapping[base]
        entry = drives[base]

        dirs_to_walk = [(entry["current"], False)]
        if args.prev and entry["prev"]:
            dirs_to_walk.append((entry["prev"], True))

        for drive_dir, is_prev in dirs_to_walk:
            if not drive_dir:
                continue
            for rec in iter_drive_files(drive_dir, base, is_prev):
                if not should_restore(rec["source_path"], args.include, args.exclude):
                    continue

                dest_path = os.path.join(out_root, rec["out_rel"])

                if os.path.exists(dest_path) and not args.overwrite and not args.dry_run:
                    skipped_existing += 1
                    if args.verbose:
                        print(f"  skip (exists): {dest_path}")
                    continue

                tag = {"plain": "", "dedup": "[dedup] ", "fileref": "[ref] "}[rec["kind"]]
                if args.dry_run:
                    print(f"  would restore {tag}{rec['source_path']} -> {dest_path}")
                    total_files += 1
                    continue

                def write(tmp, rec=rec):
                    if rec["kind"] == "plain":
                        copy_file(rec["abs_path"], tmp)
                    elif rec["kind"] == "dedup":
                        reassemble_dedup(rec["abs_path"], block_store_dir, tmp, args.verify)
                    else:  # fileref
                        content = resolve_fileref(rec["abs_path"], backup_dir, hash_index)
                        if content is None:
                            open(tmp, "wb").close()
                        else:
                            copy_file(content, tmp)

                try:
                    os.makedirs(os.path.dirname(dest_path) or ".", exist_ok=True)
                    restore_to(dest_path, write)
                    sz = os.path.getsize(dest_path)
                    total_files += 1
                    total_bytes += sz
                    if args.verbose:
                        print(f"  restored {tag}{rec['source_path']} -> {dest_path}"
                              f" ({human_bytes(sz)})")
                except Exception as ex:  # noqa: BLE001 - report and continue
                    msg = f"{rec['source_path']}: {ex}"
                    errors.append(msg)
                    print(f"  ERROR {msg}", file=sys.stderr)

    print("\n" + "=" * 60)
    verb = "Would restore" if args.dry_run else "Restored"
    print(f"{verb}: {total_files:,} file(s)" +
          ("" if args.dry_run else f", {human_bytes(total_bytes)}"))
    if skipped_existing:
        print(f"Skipped (already existed): {skipped_existing:,}  "
              f"(use --overwrite to replace)")
    if errors:
        print(f"Errors: {len(errors):,}")
        for e in errors[:20]:
            print(f"  - {e}")
        if len(errors) > 20:
            print(f"  ... and {len(errors) - 20:,} more")
    print("=" * 60)
    return 1 if errors else 0


def main(argv=None):
    parser = argparse.ArgumentParser(
        prog="lithic_restore.py",
        description="Standalone restore for LithicBackup directory backups and disc sets.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="Run with just a backup folder for an interactive walkthrough.")
    parser.add_argument("paths", nargs="+", metavar="FOLDER",
                        help="The directory backup's destination folder, or the disc set's discs.")
    parser.add_argument("--map", action="append", metavar="DRIVE=PATH",
                        help="Restore backup drive DRIVE into PATH. Repeatable.")
    parser.add_argument("--include", action="append", default=[], metavar="PATTERN",
                        help="Only restore source paths matching PATTERN. Repeatable.")
    parser.add_argument("--exclude", action="append", default=[], metavar="PATTERN",
                        help="Skip source paths matching PATTERN. Repeatable.")
    parser.add_argument("--prev", action="store_true",
                        help="Also restore previous versions (kept with .v{N} tag).")
    parser.add_argument("--verify", action="store_true",
                        help="Re-hash reassembled .dedup files against their recorded hash.")
    parser.add_argument("--list", action="store_true",
                        help="List drives and file counts, then exit.")
    parser.add_argument("--dry-run", action="store_true",
                        help="Show what would be restored without writing files.")
    parser.add_argument("--overwrite", action="store_true",
                        help="Overwrite existing destination files (default: skip).")
    parser.add_argument("-v", "--verbose", action="store_true",
                        help="Print every file as it is restored.")
    parser.add_argument("--catalog", metavar="PATH",
                        help="(Disc sets) Restore through this catalog, not the newest on the discs.")
    parser.add_argument("--no-prompt", action="store_true",
                        help="(Disc sets) Report a file on a disc not given, rather than ask for the disc.")
    args = parser.parse_args(argv)

    roots = [os.path.abspath(p) for p in args.paths]
    for root in roots:
        if not os.path.isdir(root):
            sys.exit(f"error: folder not found: {root}")
    # A disc set: several discs, a catalog given, one found on them, or a disc
    # (by its identity file) without one, which the disc set's restore asks for.
    if (args.catalog or len(roots) > 1 or find_catalogs(roots)
            or any(disc_identity(r) for r in roots)):
        return run_disc_restore(roots, args)

    backup_dir = roots[0]
    if not os.path.isdir(backup_dir):
        sys.exit(f"error: backup folder not found: {backup_dir}")

    drives = discover_drives(backup_dir)
    if not drives:
        sys.exit("error: no drive folders found - is this a LithicBackup "
                 "directory backup? (expected top-level folders like 'C', 'D')")

    if args.list:
        print(f"Backup: {backup_dir}\n")
        for base in sorted(drives):
            entry = drives[base]
            cur = sum(len(f) for _, _, f in os.walk(entry["current"])) if entry["current"] else 0
            prv = sum(len(f) for _, _, f in os.walk(entry["prev"])) if entry["prev"] else 0
            print(f"  Drive {base}:  {cur:,} current file(s), {prv:,} history file(s)")
        return 0

    if args.map:
        # --map's drives are upper-cased; the backup's folders keep the case
        # their source paths gave them.
        folder_of = {base.upper(): base for base in drives}
        mapping = {folder_of.get(d, d): path for d, path in parse_map_args(args.map).items()}
        report_unmapped(drives, mapping)
    else:
        mapping = prompt_for_mapping(drives)

    if not mapping:
        print("No drives selected for restore. Nothing to do.")
        return 0

    # Guard: refuse to restore a drive into the backup folder itself.
    for base, out in mapping.items():
        if os.path.abspath(out).rstrip("\\/").lower() == backup_dir.rstrip("\\/").lower():
            sys.exit(f"error: output for drive '{base}' is the backup folder itself.")

    print(f"\nBackup:  {backup_dir}")
    for base in sorted(mapping):
        print(f"  drive {base}  ->  {os.path.abspath(mapping[base])}")
    if args.dry_run:
        print("(dry run - no files will be written)")
    print()

    return run_restore(backup_dir, drives, mapping, args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        print("\nInterrupted.", file=sys.stderr)
        sys.exit(130)
