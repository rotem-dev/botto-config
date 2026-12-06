namespace ConfigurationService.Domain.Validation;

/// <summary>An existing key that blocks a new name. <see cref="SameName"/>: equal ignoring case (<c>name_taken</c>), otherwise <c>name_collision</c>.</summary>
public sealed record NameConflict(string ExistingName, bool SameName);

/// <summary>
/// ADR-0004 (a): clients read a key name as a .NET configuration path ('.' becomes ':', case ignored). After that mapping no name may equal
/// another or be a path prefix of it. Type and retirement do not matter.
/// </summary>
public static class NameCollisionRule
{
    /// <summary>The conflict of <paramref name="name"/> with the existing names, or null. An equal name wins over a path collision.</summary>
    public static NameConflict? FindConflict(string name, IReadOnlyCollection<string> existingNames)
    {
        if (existingNames.FirstOrDefault(e => string.Equals(e, name, StringComparison.OrdinalIgnoreCase)) is { } same) return new(same, true);
        var path = ToPath(name);
        return existingNames.FirstOrDefault(e => PathsCollide(path, ToPath(e))) is { } other ? new(other, false) : null;
    }

    private static string ToPath(string name) => name.Replace('.', ':');

    private static bool PathsCollide(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || IsBelow(a, b) || IsBelow(b, a);

    private static bool IsBelow(string path, string section) =>
        path.Length > section.Length && path[section.Length] == ':' && path.StartsWith(section, StringComparison.OrdinalIgnoreCase);
}
