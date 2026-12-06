namespace ConfigurationService.Client.Core;

/// <summary>ADR-0004 (a): how setting names become .NET configuration paths, and which names cannot coexist.</summary>
internal static class PathMapping
{
    /// <summary>Every '.' in a setting name becomes ':'. A ':' already in the name stays.</summary>
    public static string ToPath(string name) => name.Replace('.', ':');

    /// <summary>
    /// The names of every key pair that is equal as a .NET path (ignoring case) or where one path is a section above the other.
    /// Empty when the names can coexist. The API refuses such names; this is the client's safety net.
    /// </summary>
    public static IReadOnlyList<string> FindCollisions(IReadOnlyList<string> names)
    {
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var offending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var path = ToPath(name);
            if (byPath.TryAdd(path, name)) continue;
            offending.Add(byPath[path]);
            offending.Add(name);
        }

        var lookup = byPath.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var name in names)
        {
            var path = ToPath(name);
            for (var i = path.IndexOf(':'); i >= 0; i = path.IndexOf(':', i + 1))
            {
                if (!lookup.TryGetValue(path.AsSpan(0, i), out var section)) continue;
                offending.Add(section);
                offending.Add(name);
            }
        }
        return [.. offending.Order(StringComparer.Ordinal)];
    }
}
