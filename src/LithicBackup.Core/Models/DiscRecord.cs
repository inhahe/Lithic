namespace LithicBackup.Core.Models;

/// <summary>
/// Represents one physical disc in the backup catalog.
/// </summary>
public class DiscRecord
{
    public int Id { get; set; }

    /// <summary>ID of the <see cref="BackupSet"/> this disc belongs to.</summary>
    public int BackupSetId { get; set; }

    /// <summary>Human-readable label (e.g. "Backup-003") printed on the disc or its case.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Sequence number within the backup set (1-based).</summary>
    public int SequenceNumber { get; set; }

    public MediaType MediaType { get; set; }
    public FilesystemType FilesystemType { get; set; }

    /// <summary>Usable capacity in bytes (may be overridden by user).</summary>
    public long Capacity { get; set; }

    /// <summary>Bytes used so far.</summary>
    public long BytesUsed { get; set; }

    /// <summary>Whether this is a multisession disc with room for more sessions.</summary>
    public bool IsMultisession { get; set; }

    /// <summary>Whether this disc has been marked as bad (unreadable or damaged).</summary>
    public bool IsBad { get; set; }

    public BurnSessionStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastWrittenUtc { get; set; }

    /// <summary>
    /// The physical disc this record is a session of, as written on the disc
    /// (LithicBackup-Disc.id): the same for every session appended to it. Null
    /// for a disc burned before discs carried one.
    /// </summary>
    public string? PhysicalDiscId { get; set; }

    /// <summary>
    /// The physical disc as the set's discs in use are counted: its identity, or
    /// for a record without one the record itself. (GetIncrementalDiscCountAsync
    /// keeps the same rule in SQL.)
    /// </summary>
    public string PhysicalDiscKey => PhysicalDiscId ?? $"record {Id}";

    /// <summary>
    /// The first session, by sequence then record, among
    /// <paramref name="setDiscs"/> (a set's disc records) of the physical disc
    /// <paramref name="physicalDiscId"/> names: the one whose label is written on
    /// the disc, and burned as its volume name. Null for no identity, or none
    /// among them.
    /// </summary>
    public static DiscRecord? FirstSessionOf(string? physicalDiscId, IEnumerable<DiscRecord> setDiscs) =>
        physicalDiscId is { Length: > 0 }
            ? setDiscs.Where(d => string.Equals(d.PhysicalDiscId, physicalDiscId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.SequenceNumber).ThenBy(d => d.Id).FirstOrDefault()
            : null;

    /// <summary>
    /// The first session of this record's physical disc among
    /// <paramref name="setDiscs"/> (<see cref="FirstSessionOf"/>); this record
    /// when it has no identity, or is the first.
    /// </summary>
    public DiscRecord FirstSessionAmong(IEnumerable<DiscRecord> setDiscs) =>
        FirstSessionOf(PhysicalDiscId, setDiscs) ?? this;

    /// <summary>
    /// Whether the disc counts among its set's discs in use: written, and neither
    /// bad nor retired. (The catalog's count of them, GetIncrementalDiscCountAsync,
    /// keeps the same rule in SQL.)
    /// </summary>
    public bool IsInUse => !IsBad
        && Status is BurnSessionStatus.Completed or BurnSessionStatus.PartiallyCompleted;
}
