namespace ConfigurationService.Client.Core;

/// <summary>A validated snapshot, already flattened to configuration paths. Paths are held ordinally, so a change of case is a change.</summary>
internal sealed record Snapshot(SnapshotRevision Revision, IReadOnlyDictionary<string, string> Values)
{
    /// <summary>The number of paths that were added, removed or changed (ordinal comparison of paths and values).</summary>
    public static int CountChanges(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var changes = 0;
        var kept = 0;
        foreach (var (path, value) in after)
        {
            if (!before.TryGetValue(path, out var old)) { changes++; continue; }
            kept++;
            if (!string.Equals(old, value, StringComparison.Ordinal)) changes++;
        }
        return changes + (before.Count - kept);
    }
}

/// <summary>
/// The whole snapshot is unusable (ADR-0004 (b) and (g)). The message and <see cref="Keys"/> name setting keys only, never values or
/// property names inside values. <see cref="BreaksPathRules"/>: the content is well formed but cannot be used as .NET configuration.
/// </summary>
internal sealed class SnapshotRejectedException(string reason, IReadOnlyList<string>? keys = null, bool breaksPathRules = false)
    : Exception(keys is { Count: > 0 } ? $"{reason} Keys: {Describe(keys)}." : reason)
{
    public string Reason { get; } = reason;
    public IReadOnlyList<string> Keys { get; } = keys ?? [];
    public bool BreaksPathRules { get; } = breaksPathRules;

    /// <summary>Key names made safe for one log line: at most 20, each at most 200 characters, without control characters.</summary>
    public static string Describe(IReadOnlyList<string> keys)
    {
        var shown = keys.Take(20).Select(k => string.Concat(k.Take(200).Select(c => char.IsControl(c) ? '?' : c)));
        return string.Join(", ", shown) + (keys.Count > 20 ? FormattableString.Invariant($" and {keys.Count - 20} more") : "");
    }
}
