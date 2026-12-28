namespace LithicBackup.Core.Models;

/// <summary>
/// A single backup operation to execute: what to back up, where, and how.
/// </summary>
public class BackupJob
{
    /// <summary>The backup set this job belongs to (null for a new set).</summary>
    public int? BackupSetId { get; set; }

    /// <summary>Source file/directory selections.</summary>
    public List<SourceSelection> Sources { get; set; } = [];

    /// <summary>Whether to include the backup catalog database on a disc.</summary>
    public bool IncludeCatalogOnDisc { get; set; } = true;

    /// <summary>Whether to include the backup software on a disc.</summary>
    public bool IncludeSoftwareOnDisc { get; set; }

    /// <summary>Whether each fresh disc carries the restore script (see JobOptions.IncludeRestoreScriptOnDisc).</summary>
    public bool IncludeRestoreScriptOnDisc { get; set; } = true;

    /// <summary>Whether to zip all files, or only those with incompatible paths.</summary>
    public ZipMode ZipMode { get; set; } = ZipMode.IncompatibleOnly;

    /// <summary>
    /// Whether to enable file-level deduplication. Whole-file matching by SHA-256 hash.
    /// Cheaper than block-level dedup and effective when many files are exact copies.
    /// Unique content is stored as a plain, normally-named file; a byte-identical
    /// duplicate is written as a .fileref manifest that resolves to that plain copy
    /// by hash via the catalog. Checked before block-level dedup when both are enabled.
    /// </summary>
    public bool EnableFileDeduplication { get; set; }

    /// <summary>Whether to enable block-level deduplication.</summary>
    public bool EnableDeduplication { get; set; }

    /// <summary>
    /// Block size in bytes for deduplication (when enabled).
    /// NOTE: Changing the block size between backup runs is safe — each .dedup
    /// manifest records the block size it was written with, so old manifests always
    /// restore correctly. However, dedup efficiency drops across block size changes
    /// because different chunk boundaries produce different hashes; blocks from
    /// earlier runs will not match blocks from new runs.
    /// </summary>
    public int DeduplicationBlockSize { get; set; } = 64 * 1024; // 64 KB default

    /// <summary>
    /// How much RAM a directory backup may use to buffer file contents in memory
    /// (so each file is read from disk only once for both analysis and writing).
    /// Null means use the built-in default policy. This is a machine/runtime
    /// concern stamped onto the job from the machine settings, not persisted
    /// per-set.
    /// </summary>
    public MemoryBudgetOptions? MemoryBudget { get; set; }

    /// <summary>
    /// When the machine settings file <see cref="MemoryBudget"/> was taken from
    /// had last been written, or null when the budget is the job's own. A running
    /// backup follows the file once it has been written later than this, so a save
    /// made while the job was being planned is not missed.
    /// </summary>
    public DateTime? MemoryBudgetWrittenUtc { get; set; }

    /// <summary>Whether to allow splitting large files across discs.</summary>
    public bool AllowFileSplitting { get; set; } = true;

    /// <summary>
    /// Whether to split smaller files across discs to maximize space usage
    /// (not just files too large for a single disc).
    /// </summary>
    public bool AggressiveSplitting { get; set; }

    /// <summary>Whether to verify data after burning.</summary>
    public bool VerifyAfterBurn { get; set; } = true;

    /// <summary>
    /// How plain files are supplied to the burner. This is a machine/runtime
    /// preference stamped onto the job from global user settings (like
    /// <see cref="MemoryBudget"/>), not persisted per-set. Defaults to
    /// <see cref="DiscStagingMode.TemporaryCopy"/>.
    /// </summary>
    public DiscStagingMode StagingMode { get; set; } = DiscStagingMode.TemporaryCopy;

    /// <summary>Whether to verify files after a directory backup completes.</summary>
    public bool VerifyAfterBackup { get; set; }

    /// <summary>
    /// Version retention tiers for directory-mode backups. When empty, the default
    /// tiers from <see cref="Services.VersionRetentionService.DefaultTiers"/> are used.
    /// This is the global fallback used when no per-node tier set overrides it.
    /// </summary>
    public List<VersionRetentionTier> RetentionTiers { get; set; } = [];

    /// <summary>
    /// Named version tier sets for per-node retention policies.
    /// Includes user-defined sets and any modifications to the "Default" set.
    /// </summary>
    public List<VersionTierSet> TierSets { get; set; } = [];

    /// <summary>
    /// When non-null, back up to this directory instead of optical media: the
    /// set's backup folder (<see cref="JobOptions.BackupRoot"/>), which with
    /// "Create subdirectory" is already the subfolder.
    /// </summary>
    public string? TargetDirectory { get; set; }

    /// <summary>
    /// Glob patterns to exclude from the backup (e.g. "*.log", "temp_*", "debug*.txt").
    /// Also accepts legacy extension forms (".log", "log") which are treated as "*.log".
    /// Matched case-insensitively against the file name via <see cref="GlobMatcher"/>.
    /// Path patterns containing / or \ match against the full path (e.g. "*/.vs/*").
    /// </summary>
    public List<string> ExcludedExtensions { get; set; } = [];

    /// <summary>
    /// Whether the run leaves out what the set as saved does, by saves made while it
    /// runs too: what its exclusion rules match (its patterns, and the tier sets that
    /// exclude), rather than by <see cref="ExcludedExtensions"/> and
    /// <see cref="TierSets"/> as they are here, and what of <see cref="Sources"/> is
    /// no longer ticked. (What is newly ticked is the next run's.) How many versions
    /// it keeps goes by the set as saved as well. For a backup of the set; not for a
    /// job of its own, such as a size check of edits not saved yet.
    /// </summary>
    public bool FollowSavedExclusions { get; set; }

    /// <summary>Filesystem type to use when burning discs.</summary>
    public FilesystemType FilesystemType { get; set; } = FilesystemType.UDF;

    /// <summary>
    /// Optional capacity override in bytes. When set, this value is used instead
    /// of the disc's reported capacity (e.g. for M-Disc media).
    /// Null means use the disc's reported capacity.
    /// </summary>
    public long? CapacityOverrideBytes { get; set; }
}

public enum ZipMode
{
    /// <summary>Store files with their original names. No zipping.</summary>
    None,

    /// <summary>Only zip files whose names/paths are incompatible with the disc filesystem.</summary>
    IncompatibleOnly,

    /// <summary>Zip all files.</summary>
    All,
}
