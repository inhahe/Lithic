using System.Diagnostics;
using LithicBackup.Core.Interfaces;
using LithicBackup.Infrastructure.FileSystem;
using LithicBackup.Services;

namespace LithicBackup.Worker;

/// <summary>
/// What the Worker is doing with each set now, for the app to show on the sets'
/// rows (<see cref="BackgroundRunPipe"/>). Written by the runs, at every file, and
/// read at the display's pace, from any thread.
/// </summary>
public sealed class BackgroundRunBoard
{
    /// <summary>
    /// How long a run stays up after it ends. Most continuous backups copy a file
    /// or two in well under a second, which nobody could read.
    /// </summary>
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a step that names no file ("Finalizing...") has to last before it
    /// takes the place of the last file: every short run ends in several of them.
    /// </summary>
    private static readonly TimeSpan StepShownAfter = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();

    /// <summary>The runs that are up, by set: at most one each, the latest.</summary>
    private readonly Dictionary<int, Run> _up = [];
    private TaskCompletionSource? _waiting;

    /// <summary>What is running now, or has only just ended.</summary>
    public IReadOnlyList<BackgroundRun> Running()
    {
        lock (_gate)
        {
            foreach (var (setId, run) in _up.ToList())
            {
                if (run.IsOver)
                    _up.Remove(setId);
            }
            return [.. _up.Select(r => new BackgroundRun(r.Key, r.Value.Text))];
        }
    }

    /// <summary>Completes once a run is up, or at once if one is.</summary>
    public Task WaitForRunAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_up.Count > 0)
                return Task.CompletedTask;
            _waiting ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _waiting.Task.WaitAsync(ct);
        }
    }

    /// <summary>
    /// A run of a set begins. It goes up at its first report, so one that turns
    /// out not to be able to start (its destination unplugged, at every poll) shows
    /// nothing.
    /// </summary>
    public Run Start(int setId) => new(this, setId);

    /// <summary>
    /// A run, given to the backup as its progress: the board shows the last thing
    /// it reported. Dispose it when it ends.
    /// </summary>
    public sealed class Run : IProgress<BackupProgress>, IProgress<ScanProgress>, IDisposable
    {
        private readonly BackgroundRunBoard _board;
        private readonly int _setId;

        // All under the board's gate.
        private string? _onFile;     // the last report that named a file or folder
        private string? _step;       // the step under way since, when it names none
        private long _stepSince;
        private long? _ended;

        internal Run(BackgroundRunBoard board, int setId)
        {
            _board = board;
            _setId = setId;
        }

        /// <summary>
        /// Whether it is to come down: ended a while ago, or at once if it named no
        /// file, having done nothing worth reading.
        /// </summary>
        internal bool IsOver => _ended is { } ended
            && (_onFile is null || Stopwatch.GetElapsedTime(ended) >= Linger);

        internal string Text
        {
            get
            {
                bool showStep = _onFile is null
                    || (_ended is null && _step is not null && Stopwatch.GetElapsedTime(_stepSince) >= StepShownAfter);
                return (showStep ? _step : _onFile) ?? "";
            }
        }

        /// <summary>A step that names no file; see <see cref="StepShownAfter"/>.</summary>
        public void OnStep(string step)
        {
            lock (_board._gate)
            {
                if (_step is null)
                    _stepSince = Stopwatch.GetTimestamp();
                _step = step;
                PutUp();
            }
        }

        /// <summary>At work on the file or folder <paramref name="path"/>.</summary>
        /// <param name="doing">What is being done, before the path: "Backing up".</param>
        public void OnFile(string doing, string path)
        {
            string text = $"{doing}: {path}";
            lock (_board._gate)
            {
                _onFile = text;
                _step = null;
                PutUp();
            }
        }

        private void PutUp()
        {
            _board._up[_setId] = this;
            _board._waiting?.TrySetResult();
            _board._waiting = null;
        }

        public void Report(ScanProgress scan)
            => OnFile($"Scanning ({scan.FilesFound:N0} files found)", scan.CurrentDirectory);

        public void Report(BackupProgress progress)
        {
            // An advisory is logged (DirectoryBackupService.Advisory), and says
            // nothing about what the run is at.
            if (!string.IsNullOrEmpty(progress.Advisory))
                return;

            string doing;
            if (progress.StatusMessage == DirectoryBackupService.WaitingForOtherWriterMessage)
                doing = "Waiting for the app to finish with this set";   // here, the other process
            else if (progress.StatusMessage is { Length: > 0 } step)
                doing = progress.PhaseFilesTotal > 0
                    ? $"{step} ({progress.PhaseFilesDone:N0} of {progress.PhaseFilesTotal:N0})"
                    : step;
            else
                doing = progress.CurrentFileActivity is { Length: > 0 } activity ? activity : "Backing up";

            // Of the whole run, once there is anything to say; rounded down, so that
            // it does not say 100% with gigabytes to go.
            if (progress.BytesTotalAll > 0 && progress.OverallPercentage is >= 1 and < 100)
                doing += $" ({Math.Floor(progress.OverallPercentage):F0}%)";

            if (string.IsNullOrEmpty(progress.CurrentFile))
                OnStep(doing);
            else
                OnFile(doing, progress.CurrentFile);
        }

        public void Dispose()
        {
            lock (_board._gate)
                _ended ??= Stopwatch.GetTimestamp();
        }
    }
}
