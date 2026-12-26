using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// The exclusion rules a run goes by, followed as they are saved. A run can last
/// days, and a rule is often added because of what it is seen to be copying: from
/// within a second of the save, the run leaves out every file the rule matches,
/// the one being read or copied included.
/// </summary>
/// <remarks>
/// Only for a job that says so (<see cref="BackupJob.FollowSavedExclusions"/>); any
/// other job's own rules stand for its whole run. A look costs one PRAGMA while no
/// set has been written, by this process or another. Rules that cannot be read
/// leave the last ones in force and are looked for again a second later.
/// </remarks>
internal sealed class LiveExclusions : IAsyncDisposable
{
    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private readonly ICatalogRepository _catalog;
    private readonly int? _setId;
    private readonly CancellationTokenSource _stop = new();
    private Task _following = Task.CompletedTask;
    private long? _seenStamp;   // null before the first look, which always reads

    /// <summary>Guards the rules and the reading together, so that a reading begun as the rules change is stopped by one or the other.</summary>
    private readonly object _gate = new();
    private volatile ExclusionRules _rules;
    private volatile bool _changed;
    private Reading? _reading;

    private LiveExclusions(ICatalogRepository catalog, BackupJob job)
    {
        _catalog = catalog;
        _rules = ExclusionRules.Of(job.ExcludedExtensions, job.TierSets);
        if (job.FollowSavedExclusions)
            _setId = job.BackupSetId;
    }

    /// <summary>
    /// The set's rules as saved, followed until disposed; or the job's own, for one
    /// that does not follow them.
    /// </summary>
    public static async Task<LiveExclusions> StartAsync(ICatalogRepository catalog, BackupJob job, CancellationToken ct)
    {
        var exclusions = new LiveExclusions(catalog, job);
        if (exclusions._setId is null)
            return exclusions;
        await exclusions.LookAsync(ct);
        exclusions._following = Task.Run(exclusions.FollowAsync, CancellationToken.None);
        return exclusions;
    }

    /// <summary>Whether the file at <paramref name="path"/> is left out, by the rules as they are now.</summary>
    public bool Excludes(string path) => _rules.Excludes(path);

    /// <summary>
    /// The files of <paramref name="sources"/> that the rules leave in, as they are
    /// when the scan ends.
    /// </summary>
    public async Task<IReadOnlyList<ScannedFile>> ScanAsync(
        IFileScanner scanner, IReadOnlyList<SourceSelection> sources,
        IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var scanned = await scanner.ScanAsync(
            sources, progress, ct, Excludes, directory => _rules.PrunesDirectory(directory));
        // Found before a rule saved during the scan excluded it.
        return _changed ? [.. scanned.Where(f => !Excludes(f.FullPath))] : scanned;
    }

    /// <summary>
    /// Whether a rule saved since the job was made leaves out a file its plan
    /// already lists. A plan was made by the job's own rules, so while they stand
    /// this asks nothing.
    /// </summary>
    public bool ExcludesPlanned(string path) => _changed && _rules.Excludes(path);

    /// <summary>
    /// Begin reading or copying the file at <paramref name="path"/>:
    /// <see cref="Reading.Token"/> is cancelled when a rule saved meanwhile
    /// excludes it, as when <paramref name="ct"/>, the run's own token, is. One at
    /// a time; dispose it when the file is done with.
    /// </summary>
    public Reading Read(string path, CancellationToken ct)
    {
        var reading = new Reading(this, path, ct);
        lock (_gate)
        {
            if (_reading is not null)
                throw new InvalidOperationException(
                    $"\"{path}\" is read while \"{_reading.Path}\" still is; only one is watched for a new rule.");
            _reading = reading;
            if (ExcludesPlanned(path))
                reading.Stop();
        }
        return reading;
    }

    /// <summary>A file being read or copied; see <see cref="Read"/>.</summary>
    public sealed class Reading : IDisposable
    {
        private readonly LiveExclusions _owner;
        private readonly CancellationTokenSource _cts;
        private Task? _cancelling;

        internal Reading(LiveExclusions owner, string path, CancellationToken ct)
        {
            _owner = owner;
            Path = path;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Token = _cts.Token;
        }

        internal string Path { get; }

        /// <summary>What the file's reads and writes are to stop for.</summary>
        public CancellationToken Token { get; }

        /// <summary>Whether <see cref="Token"/> was cancelled because the file is excluded now.</summary>
        public bool Excluded { get; private set; }

        /// <summary>
        /// Called under the owner's gate. Not a plain Cancel, which would run what
        /// waits on the token here - the rest of the run, it may be - on the
        /// follower's thread and inside the gate.
        /// </summary>
        internal void Stop()
        {
            if (Excluded)
                return;
            Excluded = true;
            _cancelling = _cts.CancelAsync();
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (ReferenceEquals(_owner._reading, this))
                    _owner._reading = null;
            }
            if (_cancelling is null)
                _cts.Dispose();
            else
                _cancelling.ContinueWith(_ => _cts.Dispose(), TaskScheduler.Default);
        }
    }

    private async Task FollowAsync()
    {
        using var timer = new PeriodicTimer(LookInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                await LookAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The run is over.
        }
    }

    /// <summary>Read the set's rules again if a set has been written since the last look.</summary>
    private async Task LookAsync(CancellationToken ct)
    {
        try
        {
            // The stamp first: a save that lands between the two reads leaves it
            // different, and is read at the next look.
            long stamp = await _catalog.GetBackupSetsChangeStampAsync(ct).ConfigureAwait(false);
            if (stamp == _seenStamp)
                return;
            // Null: the set is gone, and what stops its run is not a rule.
            if (await _catalog.GetBackupSetOptionsAsync(_setId!.Value, ct).ConfigureAwait(false) is { } saved
                && !_rules.AreFrom(saved.JobOptions))
            {
                var rules = ExclusionRules.Of(saved.JobOptions);
                lock (_gate)
                {
                    _rules = rules;
                    _changed = true;
                    if (_reading is { } reading && rules.Excludes(reading.Path))
                        reading.Stop();
                }
            }
            _seenStamp = stamp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The rules last read stand; the next look tries again.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _following.ConfigureAwait(false);
        _stop.Dispose();
    }
}
