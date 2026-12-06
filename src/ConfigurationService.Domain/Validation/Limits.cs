namespace ConfigurationService.Domain.Validation;

/// <summary>Size and safety limits (ADR-0002 Q4). All configurable; exceeding one yields code <c>limit_exceeded</c>.</summary>
public sealed record ConfigurationLimits
{
    public int MaxSchemaBytes { get; init; } = 64 * 1024;
    public int MaxJsonValueBytes { get; init; } = 256 * 1024;
    public int MaxTextBytes { get; init; } = 64 * 1024;
    public int MaxListItems { get; init; } = 1_000;
    public int MaxNestingDepth { get; init; } = 32;
    public int MaxOperationsPerChangeSet { get; init; } = 100;
    /// <summary>Upper bound for one JSON Schema evaluation; exceeded => code <c>validation_timeout</c>.</summary>
    public TimeSpan SchemaEvaluationTimeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Match timeout applied to every regular expression of a JSON Schema (<c>pattern</c>, <c>patternProperties</c>), see <see cref="RegexGuard"/>.
    /// Process-wide: the last evaluator created wins. A match that exceeds it fails the evaluation with <c>validation_timeout</c>.
    /// </summary>
    public TimeSpan RegexMatchTimeout { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>
    /// Evaluations that may run at once, counting evaluations that timed out but are still burning CPU (they cannot be cancelled).
    /// Beyond this a new evaluation fails fast with <see cref="SchemaEvaluationBusyException"/> (HTTP 503) instead of queueing.
    /// </summary>
    public int MaxConcurrentSchemaEvaluations { get; init; } = Math.Max(2, Environment.ProcessorCount / 2);
    /// <summary>Total time one request (change set, definition update, rollback preview) may spend in JSON Schema evaluation.</summary>
    public TimeSpan RequestValidationBudget { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Upper bound for compiled schemas kept in memory (least recently used are evicted).</summary>
    public int MaxCompiledSchemas { get; init; } = 256;
    /// <summary>Longest chain of same-instance schema links ($ref, allOf/anyOf/oneOf members, not/if/then/else, dependentSchemas) a schema may have; guards the recursion of the checker and of the evaluator.</summary>
    public int MaxReferenceChainDepth { get; init; } = 32;
    /// <summary>
    /// Fan-out cap: the number of schema objects one evaluation can visit at a single instance location by following those links (a schema whose
    /// references fan out exponentially is refused at definition time with <c>limit_exceeded</c>).
    /// </summary>
    public int MaxReferenceExpansion { get; init; } = 10_000;
    /// <summary>
    /// An evaluation still running this long after its <see cref="SchemaEvaluationTimeout"/> counts as a stuck slot (it cannot be cancelled: JsonSchema.Net 9.x
    /// has no cancellation support). Exposed as the <c>configuration_schema_evaluation_stuck_slots</c> metric.
    /// </summary>
    public TimeSpan StuckEvaluationGrace { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>When every evaluation slot is stuck, readiness fails (503) so the replica leaves the load balancer; set false to only expose the metric.</summary>
    public bool FailReadinessOnStuckSlots { get; init; } = true;
    /// <summary>When <see cref="RegexGuard"/> could not be applied (library upgrade), readiness fails (fail closed, default); false = log a warning and expose the metric only.</summary>
    public bool RequireEffectiveRegexGuard { get; init; } = true;
}

/// <summary>Thrown when too many schema evaluations are running (or abandoned and still running). Retryable; the API answers 503.</summary>
public sealed class SchemaEvaluationBusyException() : TimeoutException("Too many JSON Schema evaluations are in progress.");

/// <summary>
/// Total time one request may spend in JSON Schema evaluation (M1). Share one instance across all evaluations of a request; once spent,
/// further evaluations report <c>validation_timeout</c> immediately.
/// </summary>
public sealed class ValidationBudget(TimeSpan total)
{
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    /// <summary>Time left; never negative.</summary>
    public TimeSpan Remaining { get { var left = total - System.Diagnostics.Stopwatch.GetElapsedTime(_started); return left < TimeSpan.Zero ? TimeSpan.Zero : left; } }
    public bool Exhausted => Remaining <= TimeSpan.Zero;
}

/// <summary>
/// Applies the regex match timeout to JSON Schema <c>pattern</c>/<c>patternProperties</c> (M1). JsonSchema.Net 9.7 builds those regular expressions with
/// a hard-coded 5 s timeout held in a private static readonly field and offers no option, and an explicit timeout ignores .NET's process-wide default,
/// so the field is rewritten once at startup (dynamic IL store). The result is verified by reading the field back: <see cref="IsEffective"/> is false
/// when a library upgrade renamed it, and the unit tests then fail. The per-evaluation timeout and the concurrency cap hold regardless.
/// The process-wide <c>REGEX_DEFAULT_MATCH_TIMEOUT</c> default is set too, for regular expressions without an explicit timeout.
/// </summary>
public static class RegexGuard
{
    private static readonly Lock Gate = new();
    private static readonly System.Reflection.FieldInfo? LibraryField = typeof(Json.Schema.JsonSchema).Assembly
        .GetType("Json.Schema.RegexOrPattern")?.GetField("_timeout", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
    private static TimeSpan? _applied;

    /// <summary>The match timeout JsonSchema.Net currently uses for schema patterns, or null when it cannot be read.</summary>
    public static TimeSpan? LibraryTimeout => LibraryField?.GetValue(null) as TimeSpan?;

    /// <summary>True when schema patterns are really limited to the timeout passed to <see cref="Apply"/>.</summary>
    public static bool IsEffective { get { lock (Gate) return _applied is { } a && LibraryTimeout == a; } }

    public static bool Apply(TimeSpan timeout)
    {
        lock (Gate)
        {
            if (AppContext.GetData("REGEX_DEFAULT_MATCH_TIMEOUT") is not TimeSpan) AppContext.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", timeout);
            if (LibraryField is null) return false;
            if (LibraryTimeout != timeout)
            {
                try
                {
                    var store = new System.Reflection.Emit.DynamicMethod("SetRegexTimeout", typeof(void), [typeof(TimeSpan)], typeof(Json.Schema.JsonSchema).Module, skipVisibility: true);
                    var il = store.GetILGenerator();
                    il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                    il.Emit(System.Reflection.Emit.OpCodes.Stsfld, LibraryField);
                    il.Emit(System.Reflection.Emit.OpCodes.Ret);
                    ((Action<TimeSpan>)store.CreateDelegate(typeof(Action<TimeSpan>)))(timeout);
                }
                catch (Exception e) when (e is InvalidOperationException or FieldAccessException or MethodAccessException or NotSupportedException or System.Security.SecurityException) { }
            }
            _applied = timeout;
            return LibraryTimeout == timeout;
        }
    }
}

/// <summary>An actionable, caller-safe validation error. Messages describe only the caller's own input.</summary>
public sealed record ValidationError(string Code, string Message, string Pointer = "");
