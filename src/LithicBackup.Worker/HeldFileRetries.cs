namespace LithicBackup.Worker;

/// <summary>
/// The files of one continuous set that a run failed because another program
/// held them (a sharing or lock violation, or let go to its program at every
/// read), and when each is tried again. Nothing else would try them: a program
/// that keeps a file it has just saved to itself, and then closes it unchanged,
/// leaves no journal record.
/// </summary>
/// <remarks>
/// A file held at every try is given up, and not tried again until a run gets
/// through it (backs it up, or fails it otherwise), or the service restarts: a
/// file some program always holds, a registry hive say, costs four tries once,
/// not four at every change. The schedule is not persisted; the whole-tree scan
/// is the net.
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

    /// <summary>
    /// What a failure did: how many files are tried again after each delay, and
    /// which were given up.
    /// </summary>
    public sealed record Outcome(IReadOnlyDictionary<TimeSpan, int> Scheduled, IReadOnlyList<string> GivenUp);

    /// <summary>
    /// A run got through <paramref name="tried"/>, backing each up or failing
    /// it, and failed <paramref name="held"/> because another program held them.
    /// Each held file is tried again after its next delay, or given up; a file
    /// tried and not held ends its tries. <paramref name="stoppedEarly"/>: the
    /// run stopped before it got through all of them (the destination full), so
    /// only the held are known, and no file's tries end.
    /// </summary>
    public Outcome Record(IEnumerable<string> tried, IReadOnlySet<string> held, bool stoppedEarly, DateTime now)
    {
        if (!stoppedEarly)
        {
            foreach (var path in tried)
            {
                if (held.Contains(path))
                    continue;
                _scheduled.Remove(path);
                _givenUp.Remove(path);
            }
        }
        return Fail(held, now);
    }

    /// <summary>
    /// A run of <paramref name="paths"/> threw, or was refused, before saying how
    /// each went: each of them that has a try scheduled counts it as failed, so
    /// that a fault that persists cannot keep its tries falling due.
    /// </summary>
    public Outcome Postpone(IEnumerable<string> paths, DateTime now) =>
        Fail(paths.Where(_scheduled.ContainsKey).ToList(), now);

    private Outcome Fail(IEnumerable<string> paths, DateTime now)
    {
        var scheduled = new SortedDictionary<TimeSpan, int>();
        var givenUp = new List<string>();
        foreach (var path in paths)
        {
            if (_givenUp.Contains(path))
                continue;
            int failures = _scheduled.TryGetValue(path, out var entry) ? entry.Failures + 1 : 1;
            if (failures > Delays.Count)
            {
                _scheduled.Remove(path);
                _givenUp.Add(path);
                givenUp.Add(path);
                continue;
            }
            var delay = Delays[failures - 1];
            _scheduled[path] = (failures, now + delay);
            scheduled[delay] = scheduled.GetValueOrDefault(delay) + 1;
        }
        return new Outcome(scheduled, givenUp);
    }

    /// <summary>
    /// The file at <paramref name="path"/> changed (a journal record): a run
    /// that fails it now starts its tries over, from the first delay. One given
    /// up stays given up.
    /// </summary>
    public void Changed(string path) => _scheduled.Remove(path);

    /// <summary>Forget <paramref name="path"/>, which is no longer the set's to back up.</summary>
    public void Remove(string path)
    {
        _scheduled.Remove(path);
        _givenUp.Remove(path);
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

    /// <summary>Whether <paramref name="path"/> was given up.</summary>
    public bool IsGivenUp(string path) => _givenUp.Contains(path);
}
