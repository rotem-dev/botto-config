using System.Text.Json.Nodes;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Validation;

namespace ConfigurationService.Domain.Changes;

/// <summary>Immutable result of the single policy component (ADR-0002); endpoints never read raw claims.</summary>
public sealed record Principal(string Sub, string Display = "")
{
    public PrincipalKind Kind { get; init; } = PrincipalKind.None;
    /// <summary>What the caller may view and edit. Empty for consumers and for principals without any grant.</summary>
    public VisibilityFilter Access { get; init; } = VisibilityFilter.None;
    /// <summary>The single pair of a consumer principal.</summary>
    public PairRef? ConsumerPair { get; init; }
    public bool IsAdministrator => Kind == PrincipalKind.Administrator;
}

/// <summary>Access-policy abstraction (ADR-0002). The domain asks; the API layer supplies the Keycloak-backed implementation.</summary>
public interface IAccessPolicy
{
    /// <summary>May the principal create/update/delete a value of this key at this scope? <paramref name="definition"/> is null when the key is unknown.</summary>
    bool CanEditValue(Principal principal, KeyDefinition? definition, ScopeRef scope);
}

/// <summary>The production policy: editing is exactly the principal's visibility set.</summary>
public sealed class PrincipalAccessPolicy : IAccessPolicy
{
    public bool CanEditValue(Principal principal, KeyDefinition? definition, ScopeRef scope) => principal.Access.CanEdit(definition, scope);
}

public sealed class AllowAllAccessPolicy : IAccessPolicy
{
    public bool CanEditValue(Principal principal, KeyDefinition? definition, ScopeRef scope) => true;
}

public sealed record OperationRequest(OperationKind Op, Guid DefinitionId, ScopeRef Scope, JsonNode? Value, bool HasValue, long? ExpectedVersion)
{
    /// <summary>Create: the value must not exist yet.</summary>
    public static OperationRequest Create(Guid definitionId, ScopeRef scope, JsonNode? value) => new(OperationKind.Create, definitionId, scope, value, true, null);
    public static OperationRequest Update(Guid definitionId, ScopeRef scope, JsonNode? value, long expectedVersion) => new(OperationKind.Update, definitionId, scope, value, true, expectedVersion);
    public static OperationRequest Delete(Guid definitionId, ScopeRef scope, long expectedVersion) => new(OperationKind.Delete, definitionId, scope, null, false, expectedVersion);
}

public sealed record ChangeSetRequest(string? Note, IReadOnlyList<OperationRequest> Operations);

public enum FailureKind { Forbidden, BadRequest, Conflict, Invalid, Ineligible, NotFound }

/// <summary>Caller-safe error; carries only the operation index and the caller's own data.</summary>
public sealed record OperationError(int? Index, string Code, string Message, string Pointer = "", long? CurrentVersion = null);

public sealed class Outcome<T>
{
    public bool Succeeded { get; private init; }
    public T? Value { get; private init; }
    public FailureKind? Failure { get; private init; }
    public IReadOnlyList<OperationError> Errors { get; private init; } = [];

    public static Outcome<T> Ok(T value) => new() { Succeeded = true, Value = value };
    public static Outcome<T> Fail(FailureKind kind, IReadOnlyList<OperationError> errors) => new() { Failure = kind, Errors = errors };
    public static Outcome<T> Fail(FailureKind kind, params OperationError[] errors) => new() { Failure = kind, Errors = errors };
    public Outcome<U> As<U>() => Outcome<U>.Fail(Failure!.Value, Errors);
}

public sealed record PlannedOperation(OperationRequest Request, long? SourceOperationId = null);

/// <summary>
/// Applies a batch atomically. Evaluation order (openapi-outline): per-operation authorization (403), body validity (400),
/// expected versions (409), validation (422), commit. Any failure disposes the write scope without commit: zero changes, no revision gap.
/// JSON Schema evaluation (the only expensive validation) runs BEFORE the revision lock is taken, against definitions read from a snapshot; under
/// the lock the definitions are re-read and a result is reused only when the definition row version is unchanged, otherwise it is recomputed there.
/// Rollbacks validate under the lock (their writer scope is already open); they share the same per-request <see cref="ValidationBudget"/>.
/// </summary>
public sealed class ChangeSetEngine(IConfigurationStore store, ValueValidator validator, IAccessPolicy policy, IClock clock, ConfigurationLimits? limits = null)
{
    private readonly ConfigurationLimits _limits = limits ?? new ConfigurationLimits();

    public async Task<Outcome<ChangeSet>> ApplyAsync(Principal principal, ChangeSetRequest request, CancellationToken ct = default)
    {
        var budget = new ValidationBudget(_limits.RequestValidationBudget);
        var pre = await PreValidateAsync(principal, request.Operations, budget, ct);   // no writer lock held while schemas run
        await using var uow = await store.BeginWriteAsync(ct);
        var revision = await uow.AcquireNextRevisionAsync(ct);   // serializes writers before anything is read
        var planned = request.Operations.Select(o => new PlannedOperation(o)).ToList();
        var result = await ExecuteAsync(uow, revision, principal, request.Note, planned, ChangeSetKind.Edit, null, null, ct, pre, budget);
        if (result.Succeeded) await uow.CommitAsync(ct);
        return result;
    }

    /// <summary>Validation results computed outside the writer lock, keyed by operation index with the definition row version they were computed against.</summary>
    internal sealed class PreValidated : Dictionary<int, (long DefinitionVersion, IReadOnlyList<ValidationError> Errors)>;

    private async Task<PreValidated?> PreValidateAsync(Principal principal, IReadOnlyList<OperationRequest> ops, ValidationBudget budget, CancellationToken ct)
    {
        if (ops.Count == 0 || ops.Count > _limits.MaxOperationsPerChangeSet) return null;
        var defs = new Dictionary<Guid, KeyDefinition?>();
        await using (var scope = await store.BeginReadAsync(ct))   // released before the (possibly slow) evaluation
            foreach (var id in ops.Select(o => o.DefinitionId).Distinct()) defs[id] = await scope.Reader.GetDefinitionAsync(id, ct);
        // Unauthorized or malformed requests fail before validation under the lock anyway: do not spend schema time on them.
        if (ops.Any(o => !policy.CanEditValue(principal, defs[o.DefinitionId], o.Scope))) return null;

        var result = new PreValidated();
        for (var i = 0; i < ops.Count; i++)
        {
            var o = ops[i];
            if (o.Op == OperationKind.Delete || !o.HasValue || defs[o.DefinitionId] is not { IsRetired: false } def) continue;
            result[i] = (def.RowVersion, validator.Validate(def, o.Value, $"/operations/{i}/value", budget));
        }
        return result;
    }

    internal async Task<Outcome<ChangeSet>> ExecuteAsync(IUnitOfWork uow, Revision revision, Principal principal, string? note,
        IReadOnlyList<PlannedOperation> planned, ChangeSetKind kind, Guid? rollbackOf, RollbackMode? mode, CancellationToken ct,
        PreValidated? pre = null, ValidationBudget? budget = null)
    {
        budget ??= new ValidationBudget(_limits.RequestValidationBudget);
        var repo = uow.Repository;
        if (planned.Count == 0) return Outcome<ChangeSet>.Fail(FailureKind.BadRequest, new OperationError(null, "empty_change_set", "A change set needs at least one operation.", "/operations"));
        if (planned.Count > _limits.MaxOperationsPerChangeSet)
            return Outcome<ChangeSet>.Fail(FailureKind.Invalid, new OperationError(null, "limit_exceeded", $"A change set may contain at most {_limits.MaxOperationsPerChangeSet} operations.", "/operations"));

        // 1. per-operation authorization
        var defs = new Dictionary<Guid, KeyDefinition?>();
        foreach (var id in planned.Select(p => p.Request.DefinitionId).Distinct())
            defs[id] = await repo.GetDefinitionAsync(id, ct);
        var forbidden = planned.Select((p, i) => (p, i))
            .Where(x => !policy.CanEditValue(principal, defs[x.p.Request.DefinitionId], x.p.Request.Scope))
            .Select(x => new OperationError(x.i, "forbidden", "This operation is not permitted.", $"/operations/{x.i}")).ToList();
        if (forbidden.Count > 0) return Outcome<ChangeSet>.Fail(FailureKind.Forbidden, forbidden);

        // 2. body validity
        var bad = new List<OperationError>();
        var unknown = new List<OperationError>();
        var seen = new HashSet<(Guid, ScopeRef)>();
        for (var i = 0; i < planned.Count; i++)
        {
            var o = planned[i].Request; var ptr = $"/operations/{i}";
            if (defs[o.DefinitionId] is null) { unknown.Add(new(i, "unknown_definition", "The key does not exist.", ptr + "/definitionId")); continue; }
            if (!Enum.IsDefined(o.Scope.Kind)) { bad.Add(new(i, "invalid_scope", "The scope is not valid.", ptr + "/scope")); continue; }
            if (!seen.Add((o.DefinitionId, o.Scope))) bad.Add(new(i, "duplicate_operation", "A change set may touch each key and scope only once.", ptr));
            if (o.Op != OperationKind.Delete && !o.HasValue) bad.Add(new(i, "value_required", "A value is required.", ptr + "/value"));
            if (o.Op == OperationKind.Create && o.ExpectedVersion is not null) bad.Add(new(i, "expected_version_invalid", "Create must not carry an expected version.", ptr + "/expectedVersion"));
            if (o.Op != OperationKind.Create && o.ExpectedVersion is null) bad.Add(new(i, "expected_version_required", "An expected version is required.", ptr + "/expectedVersion"));
            if (o.Scope.TenantId is { } t && await repo.GetTenantAsync(t, ct) is not { Active: true }) bad.Add(new(i, "unknown_scope", "The tenant does not exist.", ptr + "/scope"));
            if (o.Scope.ApplicationId is { } a && await repo.GetApplicationAsync(a, ct) is not { Active: true }) bad.Add(new(i, "unknown_scope", "The application does not exist.", ptr + "/scope"));
        }
        if (bad.Count > 0) return Outcome<ChangeSet>.Fail(FailureKind.BadRequest, bad);
        // Only administrators reach this point with an unknown key (others are forbidden first, identically to a forbidden key): 422.
        if (unknown.Count > 0) return Outcome<ChangeSet>.Fail(FailureKind.Invalid, unknown);

        // 3. expected versions (stale => nothing is written)
        var current = new ScopedValue?[planned.Count];
        var conflicts = new List<OperationError>();
        for (var i = 0; i < planned.Count; i++)
        {
            var o = planned[i].Request;
            var row = current[i] = await repo.GetValueAsync(o.DefinitionId, o.Scope, ct);
            var stale = o.Op == OperationKind.Create ? row is not null : row is null || row.RowVersion != o.ExpectedVersion;
            if (stale) conflicts.Add(new(i, "stale_version", "The value changed since it was read.", $"/operations/{i}/expectedVersion", row?.RowVersion));
        }
        if (conflicts.Count > 0) return Outcome<ChangeSet>.Fail(FailureKind.Conflict, conflicts);

        // 4. validation against the current definition
        var invalid = new List<OperationError>();
        for (var i = 0; i < planned.Count; i++)
        {
            var o = planned[i].Request;
            if (o.Op == OperationKind.Delete) continue;
            if (defs[o.DefinitionId]!.IsRetired) { invalid.Add(new(i, "retired_key", "The key is retired.", $"/operations/{i}/definitionId")); continue; }
            var def = defs[o.DefinitionId]!;
            var errs = pre is not null && pre.TryGetValue(i, out var done) && done.DefinitionVersion == def.RowVersion
                ? done.Errors   // computed outside the lock against this very definition version
                : validator.Validate(def, o.Value, $"/operations/{i}/value", budget);
            invalid.AddRange(errs.Select(e => new OperationError(i, e.Code, e.Message, e.Pointer)));
        }
        if (invalid.Count > 0) return Outcome<ChangeSet>.Fail(FailureKind.Invalid, invalid);

        // 5. apply, record history in the same scope
        var now = clock.UtcNow;
        var ops = new List<ChangeOperation>();
        try
        {
            for (var i = 0; i < planned.Count; i++)
            {
                var o = planned[i].Request; var before = current[i];
                switch (o.Op)
                {
                    case OperationKind.Create:
                        await repo.AddValueAsync(new ScopedValue { Id = Guid.NewGuid(), DefinitionId = o.DefinitionId, Scope = o.Scope, Value = o.Value?.DeepClone(), RowVersion = revision.Number, UpdatedUtc = now, UpdatedBy = principal.Sub }, ct);
                        break;
                    case OperationKind.Update:
                        await repo.UpdateValueAsync(before! with { Value = o.Value?.DeepClone(), RowVersion = revision.Number, UpdatedUtc = now, UpdatedBy = principal.Sub }, ct);
                        break;
                    case OperationKind.Delete:
                        await repo.DeleteValueAsync(before!.Id, ct);
                        break;
                }
                ops.Add(new ChangeOperation
                {
                    Ordinal = i, Target = OperationTarget.Value, DefinitionId = o.DefinitionId, Scope = o.Scope, Op = o.Op,
                    BeforeExists = before is not null, Before = before?.Value?.DeepClone(),
                    AfterExists = o.Op != OperationKind.Delete, After = o.Op == OperationKind.Delete ? null : o.Value?.DeepClone(),
                    SourceOperationId = planned[i].SourceOperationId,
                });
            }
            var cs = new ChangeSet
            {
                Id = Guid.NewGuid(), Revision = revision.Number, ActorSub = principal.Sub, ActorDisplay = principal.Display, CreatedUtc = now,
                Kind = kind, Note = note, RollbackOfChangeSetId = rollbackOf, RollbackMode = mode, Operations = ops,
            };
            await repo.AddChangeSetAsync(cs, ct);
            return Outcome<ChangeSet>.Ok(cs);
        }
        catch (DuplicateException)
        {
            return Outcome<ChangeSet>.Fail(FailureKind.Conflict, new OperationError(null, "stale_version", "The value changed since it was read."));
        }
    }
}
