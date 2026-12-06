using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace ConfigurationService.Domain.Validation;

/// <summary>The JSON Schema dialect stays behind this interface (ADR-0002 Q4).</summary>
public interface IJsonSchemaEvaluator
{
    /// <summary>Checks a schema document: size, 2020-12 dialect, local-only references that resolve, compilability. Returns errors or empty.</summary>
    IReadOnlyList<ValidationError> CheckSchema(string schemaText);

    /// <summary>
    /// Evaluates an instance against the (cached) schema, bounded in time (per evaluation and, when given, by the request's shared
    /// <paramref name="budget"/>). Never touches the network. Throws <see cref="SchemaEvaluationBusyException"/> when too many evaluations are running.
    /// </summary>
    IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null);
}

/// <summary>Slot accounting of the evaluator: how many evaluations run (abandoned ones included) and how many of those are stuck.</summary>
public readonly record struct SchemaSlotStatus(int Total, int InFlight, int Stuck)
{
    /// <summary>Every slot is held by an evaluation that overran its limit by more than the grace period: the replica cannot validate anything.</summary>
    public bool Exhausted => Total > 0 && Stuck >= Total;
}

public interface ISchemaEvaluationMonitor
{
    SchemaSlotStatus GetSlotStatus();
}

/// <summary>
/// JSON Schema Draft 2020-12 via JsonSchema.Net: local <c>#</c> references only (each must resolve inside the document and must not loop without
/// descending into the instance), remote fetching disabled, compiled once into a bounded LRU cache, regex matches time-limited
/// (<see cref="RegexGuard"/>), concurrent and abandoned evaluations capped.
/// </summary>
public sealed class JsonSchemaNetEvaluator : IJsonSchemaEvaluator, ISchemaEvaluationMonitor
{
    private const string Dialect2020 = "https://json-schema.org/draft/2020-12/schema";
    private readonly ConfigurationLimits _limits;
    private readonly SemaphoreSlim _gate;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, JsonSchema Schema)>> _cache = new();
    private readonly LinkedList<(string Key, JsonSchema Schema)> _lru = new();

    // Reference keywords that must stay local; $id/$anchor-style base changes are refused too.
    private static readonly string[] RefKeywords = ["$ref", "$dynamicRef"];

    public JsonSchemaNetEvaluator(ConfigurationLimits? limits = null)
    {
        _limits = limits ?? new ConfigurationLimits();
        _gate = new SemaphoreSlim(Math.Max(1, _limits.MaxConcurrentSchemaEvaluations));
        RegexGuard.Apply(_limits.RegexMatchTimeout);
        SchemaEvaluationMetrics.Register(this);
    }

    private readonly ConcurrentDictionary<long, long> _running = new();   // evaluation id -> start timestamp (until the evaluation really ends)
    private long _nextId;

    public SchemaSlotStatus GetSlotStatus()
    {
        var t = _limits.SchemaEvaluationTimeout; var g = _limits.StuckEvaluationGrace;
        var limit = t > TimeSpan.MaxValue - g ? TimeSpan.MaxValue : t + g;   // misconfigured huge values must not make the metric throw
        var now = Stopwatch.GetTimestamp();
        var stuck = 0;
        foreach (var started in _running.Values)
            if (Stopwatch.GetElapsedTime(started, now) > limit) stuck++;
        return new SchemaSlotStatus(Math.Max(1, _limits.MaxConcurrentSchemaEvaluations), _running.Count, stuck);
    }

    /// <summary>Number of compiled schemas currently cached (for tests and diagnostics).</summary>
    public int CachedSchemaCount { get { lock (_cacheGate) return _cache.Count; } }

    /// <summary>Test seam: replaces the evaluation body so tests can simulate slow or runaway evaluations deterministically.</summary>
    internal Func<JsonSchema, JsonElement, EvaluationResults>? EvaluateOverride { get; set; }

    public IReadOnlyList<ValidationError> CheckSchema(string schemaText)
    {
        if (Encoding.UTF8.GetByteCount(schemaText) > _limits.MaxSchemaBytes)
            return [new("limit_exceeded", "The JSON Schema exceeds the maximum size.", "/validation/jsonSchema")];
        JsonNode? node;
        try { node = JsonNode.Parse(schemaText, documentOptions: new JsonDocumentOptions { MaxDepth = _limits.MaxNestingDepth * 2, AllowDuplicateProperties = false }); }
        // Duplicate property names are refused at parse time (JsonException); without AllowDuplicateProperties = false they would only fail lazily, later, as ArgumentException.
        catch (Exception e) when (e is JsonException or ArgumentException)
        { return [new("invalid_schema", "The JSON Schema is not valid JSON (duplicate keys are not allowed).", "/validation/jsonSchema")]; }
        var isSchemaShape = node is JsonObject || (node is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False);
        if (!isSchemaShape)
            return [new("invalid_schema", "The JSON Schema must be an object or a boolean.", "/validation/jsonSchema")];

        var errors = new List<ValidationError>();
        Walk(node, errors);
        if (errors.Count == 0) CheckReferences(node!, errors);
        if (errors.Count > 0) return errors;

        JsonSchema schema;
        try { schema = Compile(schemaText); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return [new("invalid_schema", "The JSON Schema could not be compiled.", "/validation/jsonSchema")];
        }
        // Probe-evaluate against one instance of every JSON kind, bounded: a keyword that only fails when evaluated is caught here.
        foreach (var probe in Probes)
        {
            var outcome = RunBounded(schema, JsonSerializer.SerializeToElement(probe), null);
            if (outcome.Error is not null)
                return [new("invalid_schema", outcome.Error == "validation_timeout"
                    ? "The JSON Schema is too expensive to evaluate." : "The JSON Schema could not be evaluated.", "/validation/jsonSchema")];
        }
        return [];
    }

    private static readonly object?[] Probes = [null, new Dictionary<string, object?>(), Array.Empty<object>(), "", 0, true];

    private static void Walk(JsonNode? node, List<ValidationError> errors)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (k, child) in o)
                {
                    if (child is JsonValue s && s.TryGetValue<string>(out var text))
                    {
                        if (RefKeywords.Contains(k) && !(text == "#" || text.StartsWith("#/", StringComparison.Ordinal)))
                            errors.Add(new("remote_ref", "Only local references starting with '#' are allowed.", "/validation/jsonSchema"));
                        else if (k == "$id")
                            errors.Add(new("invalid_schema", "$id is not allowed; references must be local.", "/validation/jsonSchema"));
                        else if (k == "$schema" && text != Dialect2020)
                            errors.Add(new("invalid_schema", "Only JSON Schema 2020-12 is supported.", "/validation/jsonSchema"));
                    }
                    Walk(child, errors);
                }
                break;
            case JsonArray a:
                foreach (var child in a) Walk(child, errors);
                break;
        }
    }

    /// <summary>Every local reference must resolve to a schema inside the document (M8), and may not loop without consuming instance depth.</summary>
    private void CheckReferences(JsonNode root, List<ValidationError> errors)
    {
        var edges = new Dictionary<JsonNode, List<JsonNode>>(ReferenceEqualityComparer.Instance);
        void Visit(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    var same = new List<JsonNode>();
                    foreach (var (k, child) in o)
                    {
                        if (RefKeywords.Contains(k) && child is JsonValue v && v.TryGetValue<string>(out var text))
                        {
                            var target = Resolve(root, text);
                            if (target is null) errors.Add(new("invalid_schema", "A reference does not resolve to a schema inside the document.", "/validation/jsonSchema"));
                            else same.Add(target);
                        }
                        else if (k is "allOf" or "anyOf" or "oneOf" && child is JsonArray arr) same.AddRange(arr.OfType<JsonObject>());
                        else if (k is "not" or "if" or "then" or "else" && child is JsonObject sub) same.Add(sub);
                        else if (k == "dependentSchemas" && child is JsonObject deps) same.AddRange(deps.Select(d => d.Value).OfType<JsonObject>());
                        Visit(child);
                    }
                    edges[o] = same;
                    break;
                case JsonArray a:
                    foreach (var c in a) Visit(c);
                    break;
            }
        }
        Visit(root);
        if (errors.Count > 0) return;

        // Depth-first over the same-instance links. Recursion is bounded by MaxReferenceChainDepth (no stack overflow on a hostile chain), and the
        // number of schema objects one evaluation can reach (paths through the link graph, saturating) is capped against exponential fan-out.
        var maxDepth = Math.Max(1, _limits.MaxReferenceChainDepth);
        var maxExpansion = Math.Max(1, _limits.MaxReferenceExpansion);
        var done = new Dictionary<JsonNode, (int Height, long Paths)>(ReferenceEqualityComparer.Instance);
        var active = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance);
        // 0 = ok, 1 = cycle, 2 = chain too deep, 3 = expansion too large
        int Dfs(JsonNode n, int depth, out int height, out long paths)
        {
            height = 0; paths = 0;
            if (done.TryGetValue(n, out var memo)) { (height, paths) = memo; return 0; }
            if (depth > maxDepth) return 2;
            if (!active.Add(n)) return 1;
            var h = 1; long total = 1;
            if (edges.TryGetValue(n, out var next))
                foreach (var c in next)
                {
                    var r = Dfs(c, depth + 1, out var ch, out var cp);
                    if (r != 0) return r;
                    h = Math.Max(h, ch + 1);
                    total = Math.Min(total + cp, long.MaxValue / 2);
                    if (h > maxDepth) return 2;
                    if (total > maxExpansion) return 3;
                }
            active.Remove(n);
            done[n] = (h, total);
            height = h; paths = total;
            return 0;
        }
        foreach (var n in edges.Keys)
        {
            var r = Dfs(n, 1, out _, out _);
            if (r == 0) continue;
            errors.Add(r == 1
                ? new("invalid_schema", "A reference loops back to itself without descending into the value.", "/validation/jsonSchema")
                : new("limit_exceeded", "The JSON Schema's references are chained too deeply or fan out too far.", "/validation/jsonSchema"));
            return;
        }
    }

    /// <summary>Resolves a <c>#</c> or <c>#/json/pointer</c> reference inside the document; null when it does not lead to a schema object.</summary>
    private static JsonNode? Resolve(JsonNode root, string reference)
    {
        if (reference == "#") return root as JsonObject;
        JsonNode? cur = root;
        string[] parts;
        try { parts = Uri.UnescapeDataString(reference[2..]).Split('/'); }
        catch (UriFormatException) { return null; }
        foreach (var raw in parts)
        {
            var part = raw.Replace("~1", "/").Replace("~0", "~");
            cur = cur switch
            {
                JsonObject o => o.TryGetPropertyValue(part, out var v) ? v : null,
                JsonArray a => int.TryParse(part, out var i) && i >= 0 && i < a.Count && part == i.ToString() ? a[i] : null,
                _ => null,
            };
            if (cur is null) return null;
        }
        return cur is JsonObject ? cur : null;
    }

    private JsonSchema Compile(string schemaText)
    {
        var key = Hash(schemaText);
        lock (_cacheGate)
            if (_cache.TryGetValue(key, out var hit)) { _lru.Remove(hit); _lru.AddFirst(hit); return hit.Value.Schema; }

        var registry = new SchemaRegistry { Fetch = (uri, reg) => throw new InvalidOperationException("Schema fetching is disabled.") };
        var schema = JsonSchema.FromText(schemaText, new BuildOptions { Dialect = Dialect.Draft202012, SchemaRegistry = registry });
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var raced)) return raced.Value.Schema;
            _cache[key] = _lru.AddFirst((key, schema));
            while (_cache.Count > Math.Max(1, _limits.MaxCompiledSchemas))
            {
                var oldest = _lru.Last!;
                _lru.RemoveLast();
                _cache.Remove(oldest.Value.Key);
            }
        }
        return schema;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public IReadOnlyList<ValidationError> Evaluate(string schemaText, JsonNode? instance, ValidationBudget? budget = null)
    {
        JsonSchema schema;
        try { schema = Compile(schemaText); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return [new("invalid_schema", "The key's JSON Schema could not be compiled.", "/value")];
        }
        var outcome = RunBounded(schema, JsonSerializer.SerializeToElement(instance), budget);
        return outcome.Error switch
        {
            null => outcome.Valid ? [] : [new("schema_violation", "The value does not match the key's JSON Schema.", "/value")],
            "validation_timeout" => [new("validation_timeout", "Validation took too long.", "/value")],
            _ => [new("invalid_schema", "The key's JSON Schema could not be evaluated.", "/value")],
        };
    }

    private readonly record struct Outcome(bool Valid, string? Error);

    /// <summary>
    /// One evaluation on a pool thread, abandoned after min(per-evaluation timeout, request budget). The gate slot is released only when the
    /// evaluation really finishes, so abandoned evaluations keep counting against the cap and a flood fails fast instead of piling up CPU work.
    /// </summary>
    private Outcome RunBounded(JsonSchema schema, JsonElement element, ValidationBudget? budget)
    {
        var timeout = _limits.SchemaEvaluationTimeout;
        if (budget is not null)
        {
            var remaining = budget.Remaining;   // read once (it shrinks while we look at it); never negative
            if (remaining <= TimeSpan.Zero) return new(false, "validation_timeout");
            if (remaining < timeout) timeout = remaining;
        }
        // Never hand Wait a negative (-1 means infinite) or oversized timeout.
        if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
        else if (timeout.TotalMilliseconds > int.MaxValue - 1) timeout = TimeSpan.FromMilliseconds(int.MaxValue - 1);
        if (!_gate.Wait(0)) throw new SchemaEvaluationBusyException();
        var id = Interlocked.Increment(ref _nextId);
        _running[id] = Stopwatch.GetTimestamp();
        Task<bool> task;
        try
        {
            task = Task.Run(() =>
            {
                try
                {
                    var run = EvaluateOverride;
                    var r = run is not null ? run(schema, element) : schema.Evaluate(element, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
                    return r.IsValid;
                }
                finally { _running.TryRemove(id, out _); _gate.Release(); }
            });
        }
        catch { _running.TryRemove(id, out _); _gate.Release(); throw; }

        try
        {
            if (!task.Wait(timeout)) { SchemaEvaluationMetrics.Abandoned.Add(1); return new(false, "validation_timeout"); }
        }
        catch (AggregateException e)
        {
            return e.Flatten().InnerExceptions.Any(x => x is RegexMatchTimeoutException) ? new(false, "validation_timeout") : new(false, "invalid_schema");
        }
        return new(task.Result, null);
    }
}

/// <summary>
/// Process-wide metrics of the schema evaluators (meter <c>ConfigurationService.Validation</c>): slots, evaluations in flight and stuck slots.
/// JsonSchema.Net has no cancellation, so a runaway evaluation keeps its thread and slot; the stuck-slot gauge makes that visible and readiness
/// degrades when every slot is stuck (see <see cref="SchemaSlotStatus.Exhausted"/>).
/// </summary>
public static class SchemaEvaluationMetrics
{
    public const string MeterName = "ConfigurationService.Validation";
    private static readonly System.Diagnostics.Metrics.Meter Meter = new(MeterName);
    private static readonly Lock Gate = new();
    private static readonly List<WeakReference<ISchemaEvaluationMonitor>> Live = [];

    public static readonly System.Diagnostics.Metrics.Counter<long> Abandoned =
        Meter.CreateCounter<long>("configuration.schema_evaluation.abandoned", description: "Evaluations abandoned at their time limit (they keep running until they finish)");

    static SchemaEvaluationMetrics()
    {
        Meter.CreateObservableGauge("configuration.schema_evaluation.stuck_slots", () => Sum(s => s.Stuck), description: "Evaluation slots held by an evaluation that overran its limit plus the grace period");
        Meter.CreateObservableGauge("configuration.schema_evaluation.in_flight", () => Sum(s => s.InFlight), description: "Evaluations running, abandoned ones included");
        Meter.CreateObservableGauge("configuration.schema_evaluation.slots", () => Sum(s => s.Total), description: "Configured evaluation slots");
    }

    internal static void Register(ISchemaEvaluationMonitor monitor)
    {
        lock (Gate)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out _));
            Live.Add(new WeakReference<ISchemaEvaluationMonitor>(monitor));
        }
    }

    private static long Sum(Func<SchemaSlotStatus, int> pick)
    {
        lock (Gate)
        {
            long total = 0;
            foreach (var w in Live) if (w.TryGetTarget(out var m)) total += pick(m.GetSlotStatus());
            return total;
        }
    }
}
