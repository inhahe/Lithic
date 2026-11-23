namespace LithicBackup.Worker;

/// <summary>
/// The files of one continuous set that a run failed because another program
/// held them (a sharing or lock violation, or let go to its program at every
/// read), and when each is tried again. Nothing else would try them: a program
/// that keeps a file it has just saved to itself, and then closes it unchanged,
/// leaves no journal record.
/// </summary>
/// <remarks>
/// <para>
/// A file failing at every try since it last changed is given up until it
/// changes again, or a run gets through it. A change always starts its tries
/// over: a document saved while its program holds it must be tried until that
/// program lets go. The price is paid by a file some program always holds and
/// often writes (a registry hive, a mailbox, a virtual disk): a failing try or
/// two at each change. Such a file, once given up, is <see cref="Scheduled.Chronic"/>,
/// so that its tries can be logged quietly.
/// </para>
/// <para>The schedule is not persisted; the whole-tree scan is the net.</para>
/// </remarks>
public sealed class HeldFileRetries
{
    /// <summary>
    /// How long after its first failure a file is tried again, after its second,
    /// and so on. A failure after the last gives it up.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> Delays =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1),
    ];

    private readonly Dictionary<string, (int Failures, DateTime DueUtc)> _scheduled =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _givenUp = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _chronic = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A try scheduled: of <paramref name="Path"/>, after <paramref name="Delay"/>,
    /// because another program held it (<paramref name="Held"/>) or because it
    /// failed otherwise with a try already due; <paramref name="Chronic"/> when it
    /// has been given up before.
    /// </summary>
    public sealed record Scheduled(string Path, TimeSpan Delay, bool Held, bool Chronic);

    /// <summary>What a run's outcome did: the tries it scheduled, and the files it gave up (each with whether it was given up before).</summary>
    public sealed record Outcome(IReadOnlyList<Scheduled> Tries, IReadOnlyList<(string Path, bool Chronic)> GivenUp);

    /// <summary>
    /// A run got through <paramref name="tried"/>, backing each up or failing it;
    /// <paramref name="failed"/> maps the files it failed to whether another
    /// program held them. A file it got through and did not fail ends its tries.
    /// One it failed is tried again after its next delay, or given up, if another
    /// program held it, or if it had a try scheduled already (whatever failed it
    /// now: a destination unplugged, say, which the next try may find back). A
    /// failure before its try falls due (a scan's, another run's) leaves that try
    /// as it is: only the tries count, so runs that overlap (a full scan and the
    /// reconciling scan straight after it) cannot spend a file's tries in seconds.
    /// <paramref name="stoppedEarly"/>: the run stopped before it got through all
    /// of them (the destination full), so no file's tries end.
    /// <paramref name="now"/>: when it is recorded, from which the next tries are
    /// timed. <paramref name="startedUtc"/>: when the run began (by default, now),
    /// by which a failure is judged before its try fell due: a long scan reads a
    /// file well before it ends. One judged so whose try fell due while the run
    /// went on has the try put off by its delay, as <see cref="Postpone"/> does.
    /// </summary>
    public Outcome Record(
        IEnumerable<string> tried, IReadOnlyDictionary<string, bool> failed, bool stoppedEarly, DateTime now,
        DateTime? startedUtc = null)
    {
        if (!stoppedEarly && (_scheduled.Count > 0 || _givenUp.Count > 0))
        {
            foreach (var path in tried)
            {
                if (failed.ContainsKey(path))
                    continue;
                _scheduled.Remove(path);
                _givenUp.Remove(path);
            }
        }

        var tries = new List<Scheduled>();
        var givenUp = new List<(string, bool)>();
        foreach (var (path, held) in failed)
        {
            if (!held && !_scheduled.ContainsKey(path))
                continue;   // a failure of its own, none of the tries' business
            if (_givenUp.Contains(path))
                continue;
            bool isScheduled = _scheduled.TryGetValue(path, out var entry);
            if (isScheduled && (startedUtc ?? now) < entry.DueUtc)
            {
                // Its try fell due while the run went on: put off by its delay
                // from now, not counted, rather than run straight after a run
                // that has just found the file held.
                if (now >= entry.DueUtc)
                    _scheduled[path] = (entry.Failures, now + Delays[entry.Failures - 1]);
                continue;
            }
            int failures = isScheduled ? entry.Failures + 1 : 1;
            bool chronic = _chronic.Contains(path);
            if (failures > Delays.Count)
            {
                _scheduled.Remove(path);
                _givenUp.Add(path);
                _chronic.Add(path);
                givenUp.Add((path, chronic));
                continue;
            }
            var delay = Delays[failures - 1];
            _scheduled[path] = (failures, now + delay);
            tries.Add(new Scheduled(path, delay, held, chronic));
        }
        return new Outcome(tries, givenUp);
    }

    /// <summary>
    /// A run of <paramref name="paths"/> threw, or was refused, before saying how
    /// each went: each of them that has a try scheduled is put off by its current
    /// delay, not counted, since nothing was learnt of the file; so a fault that
    /// persists cannot keep a try falling due.
    /// </summary>
    public void Postpone(IEnumerable<string> paths, DateTime now)
    {
        foreach (var path in paths)
        {
            if (_scheduled.TryGetValue(path, out var entry))
                _scheduled[path] = (entry.Failures, now + Delays[entry.Failures - 1]);
        }
    }

    /// <summary>
    /// The file at <paramref name="path"/> changed (a journal record): a run that
    /// fails it now starts its tries over, from the first delay, given up or not.
    /// </summary>
    public void Changed(string path)
    {
        _scheduled.Remove(path);
        _givenUp.Remove(path);
    }

    /// <summary>Forget <paramref name="path"/>, which is no longer the set's to back up.</summary>
    public void Remove(string path)
    {
        _scheduled.Remove(path);
        _givenUp.Remove(path);
        _chronic.Remove(path);
    }

    /// <summary>The files whose next try is due by <paramref name="now"/>.</summary>
    public List<string> Due(DateTime now) =>
        _scheduled.Where(e => e.Value.DueUtc <= now).Select(e => e.Key).ToList();

    /// <summary>
    /// When the next try falls due of the files <paramref name="include"/> says
    /// to count; null when none has one.
    /// </summary>
    public DateTime? NextDueUtc(Func<string, bool> include)
    {
        DateTime? next = null;
        foreach (var (path, entry) in _scheduled)
        {
            if (include(path) && (next is null || entry.DueUtc < next))
                next = entry.DueUtc;
        }
        return next;
    }

    /// <summary>When the next try of <paramref name="path"/> is due; null when it has none.</summary>
    public DateTime? DueUtc(string path) => _scheduled.TryGetValue(path, out var e) ? e.DueUtc : null;

    /// <summary>Whether <paramref name="path"/> is given up.</summary>
    public bool IsGivenUp(string path) => _givenUp.Contains(path);
}
