using LithicBackup.Core.Models;

namespace LithicBackup.Core.Interfaces;

/// <summary>
/// Where a burned disc's records are written: the catalog
/// (<see cref="ICatalogRepository"/>), or a history snapshot burned on the disc
/// itself (<see cref="IHistorySnapshot"/>), which must know the disc it is on.
/// </summary>
public interface IDiscRecordSink
{
    /// <summary>Record <paramref name="disc"/>, giving it its id. Returns it.</summary>
    Task<DiscRecord> CreateDiscAsync(DiscRecord disc, CancellationToken ct = default);

    /// <summary>Record <paramref name="file"/>, giving it its id. Returns it.</summary>
    Task<FileRecord> CreateFileRecordAsync(FileRecord file, CancellationToken ct = default);

    /// <summary>Rewrite every column of the record <paramref name="file"/>'s id names: pass a record read in full.</summary>
    Task UpdateFileRecordAsync(FileRecord file, CancellationToken ct = default);

    Task CreateFileChunkAsync(FileChunk chunk, CancellationToken ct = default);
}

/// <summary>
/// A history snapshot (<see cref="ICatalogRepository.ExportSetHistoryAsync"/>)
/// opened to record in it what is about to be burned beside it. Disposing it
/// leaves the snapshot whole in its one file, readable from read-only media.
/// </summary>
public interface IHistorySnapshot : IDiscRecordSink, IDisposable
{
    /// <summary>
    /// Begin the transaction to write the records in, committed on
    /// <see cref="ICatalogTransaction.Complete"/> and dispose: one commit for the
    /// disc, not one a record.
    /// </summary>
    Task<ICatalogTransaction> BeginTransactionAsync(CancellationToken ct = default);
}
