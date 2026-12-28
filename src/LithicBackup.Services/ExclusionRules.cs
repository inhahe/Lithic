using System.Collections.Concurrent;
using System.Text.Json;
using LithicBackup.Core.Models;

namespace LithicBackup.Services;

/// <summary>
/// What a set leaves out of its backups - its excluded patterns, and the tier sets
/// that exclude the files they match - and which tier set every other file goes
/// by, with the tests built from them. Building compiles a regular expression or
/// two per pattern, and a continuous set starts a run every few seconds, so the
/// same rules are built once: <see cref="Of(JobOptions?)"/> returns the instance
/// in use, if there is one. Immutable, and safe to share.
/// </summary>
public sealed class ExclusionRules
{
    private readonly List<string> _patterns;
    private readonly List<TierSetRule> _tierSets;
    private readonly string _key;

    /// <summary>The part of a tier set that decides which files it claims, and whether it excludes them.</summary>
    private sealed record TierSetRule(bool IsDefault, bool Excludes, List<string> Claims, List<string> Exempts);

    /// <summary>The instances in use, by <see cref="_key"/>.</summary>
    private static readonly ConcurrentDictionary<string, WeakReference<ExclusionRules>> InUse = new();

    /// <summary>The rules made of these patterns and tier sets.</summary>
    /// <param name="excludedPatterns">The set's excluded patterns (<see cref="JobOptions.ExcludedExtensions"/>).</param>
    /// <param name="tierSets">Its tier sets, in the order they are tried.</param>
    public static ExclusionRules Of(IReadOnlyList<string> excludedPatterns, IReadOnlyList<VersionTierSet> tierSets)
    {
        string key = KeyOf(excludedPatterns, tierSets);
        if (InUse.TryGetValue(key, out var known) && known.TryGetTarget(out var rules))
            return rules;
        rules = new ExclusionRules(key, excludedPatterns, tierSets);
        InUse[key] = new WeakReference<ExclusionRules>(rules);
        return rules;
    }

    private ExclusionRules(
        string key, IReadOnlyList<string> excludedPatterns, IReadOnlyList<VersionTierSet> tierSets)
    {
        _key = key;
        RetentionKey = JsonSerializer.Serialize(tierSets);
        // Copied: the caller's lists belong to options that are edited in place.
        _patterns = [.. excludedPatterns];
        _tierSets = [.. tierSets.Select(t =>
            new TierSetRule(t.IsDefault, t.ExcludesFromBackup, [.. t.FilePatterns], [.. t.FileExemptPatterns]))];
        Excludes = DirectoryBackupService.BuildExclusionFilter(excludedPatterns, tierSets) ?? (_ => false);
        PrunesDirectory = DirectoryBackupService.BuildDirectoryPruneFilter(excludedPatterns, tierSets) ?? (_ => false);
        // The resolver hands out the tier sets themselves: copies, likewise.
        TierSetOf = tierSets.Count == 0 ? null : VersionTierSet.BuildTierResolver(
            JsonSerializer.Deserialize<List<VersionTierSet>>(RetentionKey)!);
    }

    /// <summary>Whether the file at a full path is left out: the filter every backup applies.</summary>
    public Func<string, bool> Excludes { get; }

    /// <summary>
    /// Whether every file beneath a directory is left out, so that a scan need not
    /// enter it, answered for that directory alone and not for its ancestors.
    /// </summary>
    public Func<string, bool> PrunesDirectory { get; }

    /// <summary>
    /// The tier set a file goes by, which says how many of its versions are kept;
    /// null for a set without tier sets, whose files all go by its flat tiers.
    /// </summary>
    public Func<string, VersionTierSet>? TierSetOf { get; }

    /// <summary>The tier sets as one string: equal for two rules that keep the same versions of every file.</summary>
    public string RetentionKey { get; }

    /// <summary>Whether these are the rules <paramref name="options"/> has, and need not be built again.</summary>
    public bool AreFrom(JobOptions? options)
        => _key == KeyOf(options?.ExcludedExtensions ?? [], options?.TierSets ?? []);

    /// <summary>The rules of a set's saved options; those of a set with none leave out nothing but the hard exclusions.</summary>
    public static ExclusionRules Of(JobOptions? options)
        => Of(options?.ExcludedExtensions ?? [], options?.TierSets ?? []);

    private static string KeyOf(IReadOnlyList<string> excludedPatterns, IReadOnlyList<VersionTierSet> tierSets)
        => JsonSerializer.Serialize(new { excludedPatterns, tierSets });

    /// <summary>
    /// Whether these rules may back up a file that <paramref name="older"/> kept
    /// out. Decided from the rules alone, so a yes may be wrong - a pattern was
    /// removed that another one covers - but a no is not: they only leave out more.
    /// </summary>
    public bool MayLetInWhatWasKeptOutBy(ExclusionRules older)
    {
        static bool HasOthersThan(List<string> patterns, List<string> known)
            => patterns.Except(known, StringComparer.OrdinalIgnoreCase).Any();

        if (HasOthersThan(older._patterns, _patterns))
            return true;
        if (!older._tierSets.Any(t => t.Excludes && t.Claims.Count > 0))
            return false;

        // A file goes to the first tier set that claims it. One the older rules
        // excluded still is, if each excluding set claims all it did, and no
        // versioning set tried before it claims more. Sets added after them all
        // claim only what these leave.
        for (int i = 0; i < older._tierSets.Count; i++)
        {
            if (i >= _tierSets.Count)
                return true;
            var was = older._tierSets[i];
            var now = _tierSets[i];
            if (was.IsDefault && now.IsDefault)
                continue;   // the fallback, tried last wherever it stands
            if (was.IsDefault != now.IsDefault)
                return true;
            bool claimsLess = HasOthersThan(was.Claims, now.Claims) || HasOthersThan(now.Exempts, was.Exempts);
            bool claimsMore = HasOthersThan(now.Claims, was.Claims) || HasOthersThan(was.Exempts, now.Exempts);
            if (was.Excludes ? !now.Excludes || claimsLess : !now.Excludes && claimsMore)
                return true;
        }
        return false;
    }
}
