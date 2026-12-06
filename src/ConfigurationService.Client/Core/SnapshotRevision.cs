using System.Text.Json;

namespace ConfigurationService.Client.Core;

internal enum RevisionOrder { Newer, Same, Older, NewEpoch }

/// <summary>The opaque revision of a snapshot: an epoch plus a number that only grows within one epoch (ADR-0003).</summary>
internal readonly record struct SnapshotRevision(Guid Epoch, long Number)
{
    public override string ToString() => FormattableString.Invariant($"{Epoch}.{Number}");

    public string ETag => $"W/\"{ToString()}\"";

    /// <summary>How <paramref name="candidate"/> relates to the held revision (ADR-0004 (g)). Nothing held counts as a new epoch.</summary>
    public static RevisionOrder Compare(SnapshotRevision? held, SnapshotRevision candidate)
    {
        if (held is not { } h || h.Epoch != candidate.Epoch) return RevisionOrder.NewEpoch;
        if (candidate.Number == h.Number) return RevisionOrder.Same;
        return candidate.Number > h.Number ? RevisionOrder.Newer : RevisionOrder.Older;
    }

    public static bool TryRead(JsonElement element, out SnapshotRevision revision)
    {
        revision = default;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("epoch", out var epoch) || epoch.ValueKind != JsonValueKind.String || !epoch.TryGetGuid(out var id)
            || !element.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out var n)
            || n < 0)
            return false;
        revision = new SnapshotRevision(id, n);
        return true;
    }
}
