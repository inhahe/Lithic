using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// What a run leaves out, and how many versions it keeps, followed as the set is
/// saved. It leaves out what the set's exclusion rules match, and what of the run's
/// selection is no longer ticked. A run can last days, and a folder is often
/// excluded or unticked because of what the run is seen to be copying: from within
/// a second of the save, the run leaves out every such file, the one being read or
/// copied included.
/// </summary>
/// <remarks>
/// Only for a job that says so (<see cref="BackupJob.FollowSavedExclusions"/>); any
/// other job's own rules and selection stand for its whole run. A look costs one
/// PRAGMA while no set has been written, by this process or another. A set that
/// cannot be read leaves what was last read in force, and is looked for again a
/// second later.
/// </remarks>
internal sealed class LiveExclusions : IAsyncDisposable
{
    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private readonly ICatalogRepository _catalog;
    private readonly int? _setId;
    private readonly CancellationTokenSource _stop = new();
    private Task _following = Task.CompletedTask;
    private long? _seenStamp;   // null before the first look, which always reads
    private readonly SemaphoreSlim _looking = new(1, 1);

    /// <summary>
    /// Guards what is left out and the reading together, so that a reading begun as
    /// that changes is stopped by one or the other.
    /// </summary>
    private readonly object _gate = new();
    private volatile ExclusionRules _rules;
    private volatile bool _rulesChanged;

    /// <summary>The selection the run was planned from.</summary>
    private readonly IReadOnlyList<SourceSelection> _planned;

    /// <summary>The set's selection as saved, once it is another than the planned one; null while it is not.</summary>
    private volatile IReadOnlyList<SourceSelection>? _saved;

    private Reading? _reading;

    private LiveExclusions(ICatalogRepository catalog, BackupJob job)
    {
        _catalog = catalog;
        _rules = ExclusionRules.Of(job.ExcludedExtensions, job.TierSets);
        _planned = job.Sources;
        if (job.FollowSavedExclusions)
            _setId = job.BackupSetId;
    }

    /// <summary>
    /// What the set as saved leaves out, followed until disposed; or what the job
    /// does, for one that does not follow the set.
    /// </summary>
    public static async Task<LiveExclusions> StartAsync(ICatalogRepository catalog, BackupJob job, CancellationToken ct)
    {
        var exclusions = new LiveExclusions(catalog, job);
        if (exclusions._setId is null)
            return exclusions;
        await exclusions.RefreshAsync(ct);
        exclusions._following = Task.Run(exclusions.FollowAsync, CancellationToken.None);
        return exclusions;
    }

    /// <summary>
    /// What decides how many versions are kept, as of now: which tier set each file
    /// goes by, and a key that changes when that does, so that what was decided by
    /// other settings is not acted on (<see cref="ExclusionRules.RetentionKey"/>).
    /// </summary>
    public (Func<string, VersionTierSet>? TierSetOf, string Key) Retention
        => _rules is var rules ? (rules.TierSetOf, rules.RetentionKey) : default;

    /// <summary>
    /// Look now, not at the next second: before something that cannot be undone.
    /// </summary>
    /// <returns>
    /// Whether what is known is the set as saved now; true for a job that does not
    /// follow it. When not, leave undone what cannot be undone.
    /// </returns>
    public Task<bool> RefreshAsync(CancellationToken ct) => _setId is null ? Task.FromResult(true) : LookAsync(ct);

    /// <summary>Whether the file at <paramref name="path"/> is left out, as of now.</summary>
    public bool Excludes(string path) => _rules.Excludes(path) || IsUnticked(path);

    /// <summary>
    /// Whether the file was in the selection the run was planned from and is not in
    /// the saved one. Both are asked, so that only an edit takes a file out, never
    /// that the run was given a file outside its selection.
    /// </summary>
    private bool IsUnticked(string path)
        => _saved is { } saved
           && !SourceSelection.IsPathIncluded(saved, path)
           && SourceSelection.IsPathIncluded(_planned, path);

    /// <summary>
    /// The files of the job's selection that are not left out, as of when the scan
    /// ends.
    /// </summary>
    public async Task<IReadOnlyList<ScannedFile>> ScanAsync(
        IFileScanner scanner, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var scanned = await scanner.ScanAsync(_planned, progress, ct, Excludes,
            directory => _rules.PrunesDirectory(directory)
                         || (_saved is { } saved && SourceSelection.LeavesOutDirectory(saved, directory)));
        // Found before a save made during the scan left it out.
        return _rulesChanged || _saved is not null
            ? [.. scanned.Where(f => !ExcludesPlanned(f.FullPath))]
            : scanned;
    }

    /// <summary>
    /// Whether a save made since the job was leaves out a file its plan already
    /// lists. A plan was made by the job's own rules and selection, so while they
    /// stand this asks nothing.
    /// </summary>
    public bool ExcludesPlanned(string path) => (_rulesChanged && _rules.Excludes(path)) || IsUnticked(path);

    /// <summary>
    /// Begin reading or copying the file at <paramref name="path"/>:
    /// <see cref="Reading.Token"/> is cancelled when a save made meanwhile leaves it
    /// out, as when <paramref name="ct"/>, the run's own token, is. One at a time;
    /// dispose it when the file is done with.
    /// </summary>
    public Reading Read(string path, CancellationToken ct)
    {
        var reading = new Reading(this, path, ct);
        lock (_gate)
        {
            if (_reading is not null)
                throw new InvalidOperationException(
                    $"\"{path}\" is read while \"{_reading.Path}\" still is; only one is watched.");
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

        /// <summary>Whether <see cref="Token"/> was cancelled because the file is left out now.</summary>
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

    /// <summary>Read the set again if a set has been written since the last look.</summary>
    /// <returns>False when it could not be read.</returns>
    private async Task<bool> LookAsync(CancellationToken ct)
    {
        // One look at a time, or an older one could be adopted after a newer.
        await _looking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The stamp first: a save that lands between the two reads leaves it
            // different, and is read at the next look.
            long stamp = await _catalog.GetBackupSetsChangeStampAsync(ct).ConfigureAwait(false);
            if (stamp == _seenStamp)
                return true;
            // Null: the set is gone, and what stops its run is not this.
            if (await _catalog.GetBackupSetAsync(_setId!.Value, ct).ConfigureAwait(false) is { } set)
                Adopt(set);
            _seenStamp = stamp;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // What was last read stands; the next look tries again.
            return false;
        }
        finally
        {
            _looking.Release();
        }
    }

    private void Adopt(BackupSet set)
    {
        var rules = _rules.AreFrom(set.JobOptions) ? _rules : ExclusionRules.Of(set.JobOptions);
        // A set saved before selections were kept as trees has roots and no tree to
        // compare. An empty tree without roots is a choice: everything unticked.
        var saved = set.SourceSelections is { } selection
                    && (selection.Count > 0 || set.SourceRoots.Count == 0)
                    && !SourceSelection.SameChoices(selection, _planned) ? selection : null;
        lock (_gate)
        {
            _rulesChanged |= !ReferenceEquals(rules, _rules);
            _rules = rules;
            _saved = saved;
            if (_reading is { } reading && ExcludesPlanned(reading.Path))
                reading.Stop();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _following.ConfigureAwait(false);
        _stop.Dispose();
    }
}
