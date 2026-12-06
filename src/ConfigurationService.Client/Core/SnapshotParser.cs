using System.Globalization;
using System.Text.Json;

namespace ConfigurationService.Client.Core;

/// <summary>Validates a runtime snapshot body and flattens its typed values into configuration paths (ADR-0004 (b), (c) and (g)).</summary>
internal static class SnapshotParser
{
    private static readonly JsonDocumentOptions Documents = new() { MaxDepth = 128 };   // json values are at most 32 levels deep

    private readonly record struct Entry(string Key, string Type, JsonElement Value);

    public static Snapshot Parse(ReadOnlyMemory<byte> body)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(body, Documents); }
        catch (JsonException) { throw new SnapshotRejectedException("The snapshot is not valid JSON."); }   // the parser message may quote content
        using (document)
        {
            try { return Read(document.RootElement); }
            catch (InvalidOperationException) { throw new SnapshotRejectedException("The snapshot contains text that cannot be read."); }   // for example an unpaired surrogate
        }
    }

    private static Snapshot Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("revision", out var rev) || !SnapshotRevision.TryRead(rev, out var revision))
            throw new SnapshotRejectedException("The snapshot has no valid revision.");
        if (!root.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new SnapshotRejectedException("The snapshot has no list of values.");

        var entries = new List<Entry>(values.GetArrayLength());
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String
                || k.GetString() is not { Length: > 0 } key)
                throw new SnapshotRejectedException("A snapshot entry has no key.");
            if (!item.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String
                || t.GetString() is not ("text" or "number" or "boolean" or "list" or "json") || !item.TryGetProperty("value", out var value))
                throw new SnapshotRejectedException("A snapshot entry has no known type or no value.", [key]);
            entries.Add(new Entry(key, t.GetString()!, value));
        }

        var colliding = PathMapping.FindCollisions(entries.ConvertAll(e => e.Key));
        if (colliding.Count > 0) throw new SnapshotRejectedException("Setting names collide as configuration paths.", colliding, breaksPathRules: true);

        var paths = new Dictionary<string, (string Path, string Value)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) Flatten(entry, paths);
        return new Snapshot(revision, paths.Values.ToDictionary(p => p.Path, p => p.Value, StringComparer.Ordinal));
    }

    private static void Flatten(Entry entry, Dictionary<string, (string, string)> paths)
    {
        var path = PathMapping.ToPath(entry.Key);
        var value = entry.Value;
        if (value.ValueKind == JsonValueKind.Null) return;   // "null" and "not set" are the same to the application

        switch (entry.Type)
        {
            case "text" when value.ValueKind == JsonValueKind.String:
                Add(entry.Key, path, value.GetString()!, paths);
                return;
            case "number" when value.ValueKind == JsonValueKind.Number:
                Add(entry.Key, path, Number(entry.Key, value), paths);
                return;
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                Add(entry.Key, path, Boolean(value), paths);
                return;
            case "list" when value.ValueKind == JsonValueKind.Array:
                FlattenList(entry.Key, path, value, paths);
                return;
            case "json":
                FlattenJson(entry.Key, path, value, paths);
                return;
            default:
                throw Mismatch(entry.Key);
        }
    }

    private static void FlattenList(string key, string path, JsonElement list, Dictionary<string, (string, string)> paths)
    {
        JsonValueKind? first = null;
        var i = 0;
        foreach (var item in list.EnumerateArray())
        {
            // A list has one element type (text, number or boolean); null and nested items are not possible.
            var kind = item.ValueKind == JsonValueKind.False ? JsonValueKind.True : item.ValueKind;
            if (kind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True) || (first ??= kind) != kind) throw Mismatch(key);
            var text = kind switch
            {
                JsonValueKind.String => item.GetString()!,
                JsonValueKind.Number => Number(key, item),
                _ => Boolean(item),
            };
            Add(key, Child(path, i++), text, paths);
        }
    }

    private static void FlattenJson(string key, string path, JsonElement value, Dictionary<string, (string, string)> paths)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in value.EnumerateObject())
                {
                    var name = property.Name;
                    if (name.Length == 0 || name.Contains(':') || !seen.Add(name))
                        throw new SnapshotRejectedException("A json value has a property name that is empty, contains ':' or differs from another only by case.",
                            [key], breaksPathRules: true);
                    FlattenJson(key, path + ":" + name, property.Value, paths);   // a '.' inside a property name is kept literally
                }
                return;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in value.EnumerateArray()) FlattenJson(key, Child(path, i++), item, paths);
                return;
            case JsonValueKind.String:
                Add(key, path, value.GetString()!, paths);
                return;
            case JsonValueKind.Number:
                Add(key, path, NumberFormatting.FormatJsonNumber(value.GetRawText()), paths);
                return;
            case JsonValueKind.True or JsonValueKind.False:
                Add(key, path, Boolean(value), paths);
                return;
            default:
                return;   // null: no entry
        }
    }

    private static string Child(string path, int index) => path + ":" + index.ToString(CultureInfo.InvariantCulture);

    private static string Boolean(JsonElement value) => value.ValueKind == JsonValueKind.True ? "true" : "false";

    private static string Number(string key, JsonElement value) =>
        NumberFormatting.TryFormatDecimal(value.GetRawText(), out var formatted) ? formatted : throw Mismatch(key);

    private static SnapshotRejectedException Mismatch(string key) => new("A value does not match its type.", [key]);

    private static void Add(string key, string path, string value, Dictionary<string, (string, string)> paths)
    {
        if (!paths.TryAdd(path, (path, value)))
            throw new SnapshotRejectedException("Two values map to the same configuration path.", [key], breaksPathRules: true);
    }
}
