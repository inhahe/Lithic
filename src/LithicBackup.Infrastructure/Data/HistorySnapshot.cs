using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Infrastructure.Data;

/// <summary>
/// A history snapshot opened to record in it the disc it is about to be burned
/// on (<see cref="SqliteCatalogRepository.OpenHistorySnapshot"/>): the set's own
/// database code, on the snapshot's file. A disc is given the next id the
/// snapshot has free (an import gives every disc a new one anyway).
/// </summary>
internal sealed class HistorySnapshot(SqliteSetDatabase db) : IHistorySnapshot
{
    /// <summary>
    /// Begin the one transaction the snapshot's records are written in (one
    /// commit, not one a record). Not async: the database marks the calling flow
    /// as the transaction's owner, which an async method would keep to itself.
    /// </summary>
    public Task<ICatalogTransaction> BeginTransactionAsync(CancellationToken ct = default) =>
        db.BeginTransactionAsync(ct);

    public async Task<DiscRecord> CreateDiscAsync(DiscRecord disc, CancellationToken ct = default)
    {
        disc.Id = (await db.GetDiscsForBackupSetAsync(disc.BackupSetId, ct).ConfigureAwait(false))
            .Select(d => d.Id).DefaultIfEmpty(0).Max() + 1;
        await db.InsertDiscAsync(disc, ct).ConfigureAwait(false);
        return disc;
    }

    public Task<FileRecord> CreateFileRecordAsync(FileRecord file, CancellationToken ct = default) =>
        db.CreateFileRecordAsync(file, ct);

    public Task UpdateFileRecordAsync(FileRecord file, CancellationToken ct = default) =>
        db.UpdateFileRecordAsync(file, ct);

    public Task CreateFileChunkAsync(FileChunk chunk, CancellationToken ct = default) =>
        db.CreateFileChunkAsync(chunk, ct);

    public void Dispose()
    {
        try
        {
            db.LeaveInOneFile();
        }
        finally
        {
            db.Dispose();
        }
    }
}
