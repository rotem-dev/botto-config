using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Validation;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.Domain.Changes;

public enum RollbackAction { None, Create, Update, Delete }

/// <summary>One member of a rollback plan: what the value is now and what it would be restored to, with the key's current name and type.</summary>
public sealed record RollbackPlanItem(
    Guid DefinitionId, string Name, ValueType Type, ScopeRef Scope, bool CurrentExists, long? CurrentVersion, JsonNode? CurrentValue,
    bool RestoredExists, JsonNode? RestoredValue, RollbackAction Action, long SourceOperationId);

public sealed record RollbackPlan(Guid SourceChangeSetId, RollbackMode Mode, IReadOnlyList<RollbackPlanItem> Items);

/// <summary>The current version the caller saw in the preview for one member (null = it did not exist).</summary>
public sealed record ExpectedVersion(Guid DefinitionId, ScopeRef Scope, long? Version);

public sealed record RollbackRequest(Guid ChangeSetId, Guid? DefinitionId, ScopeRef? Scope, IReadOnlyList<ExpectedVersion>? ExpectedVersions);

/// <summary>
/// Plans and executes rollbacks (ADR-0001 Q7 B). Group mode restores every value operation of a change set; key mode only those of one key
/// (optionally one scope). Restoring writes the operation's before-state through the normal change-set pipeline as a NEW change set, so current
/// validation and authorization apply and the result is all-or-nothing. Only value operations are rollback-able in v1.
/// </summary>
public sealed class RollbackService(IConfigurationStore store, ChangeSetEngine engine, ValueValidator validator, IAccessPolicy policy, ConfigurationLimits? limits = null)
{
    private readonly ConfigurationLimits _limits = limits ?? new ConfigurationLimits();

    public async Task<Outcome<RollbackPlan>> PreviewAsync(Principal principal, RollbackRequest request, CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        return await PlanAsync(scope.Reader, principal, request, new ValidationBudget(_limits.RequestValidationBudget), null, ct);
    }

    /// <summary>
    /// Cheap eligibility for history listings: the same checks as <see cref="PreviewAsync"/> except that the restored values are NOT evaluated against
    /// the current JSON Schema (listing a page must not run a schema evaluation per item). It is a hint; preview and commit stay authoritative.
    /// </summary>
    public async Task<Outcome<RollbackPlan>> CheckEligibilityAsync(Principal principal, RollbackRequest request, CancellationToken ct = default)
    {
        await using var scope = await store.BeginReadAsync(ct);
        return await PlanAsync(scope.Reader, principal, request, null, null, ct);
    }

    /// <summary>Validation results of the restored values, keyed by source operation id with the definition row version they were computed against.</summary>
    private sealed class RestoreValidations : Dictionary<long, (long DefinitionVersion, IReadOnlyList<ValidationError> Errors)>;

    /// <summary>
    /// Like change sets (<see cref="ChangeSetEngine"/>), the schema evaluation of the restored values runs BEFORE the writer lock, against a snapshot.
    /// Under the lock the plan is rebuilt from current state and a result is reused only when the definition row version is unchanged; the same results
    /// are handed to the engine, so no schema is evaluated twice under the lock.
    /// </summary>
    public async Task<Outcome<ChangeSet>> CommitAsync(Principal principal, RollbackRequest request, CancellationToken ct = default)
    {
        var budget = new ValidationBudget(_limits.RequestValidationBudget);
        var validations = new RestoreValidations();
        await using (var scope = await store.BeginReadAsync(ct))   // released before the lock is taken
        {
            var early = await PlanAsync(scope.Reader, principal, request, budget, validations, ct);
            if (!early.Succeeded) return early.As<ChangeSet>();   // ineligible, forbidden or timed out: no reason to take the writer lock
        }

        await using var uow = await store.BeginWriteAsync(ct);
        var revision = await uow.AcquireNextRevisionAsync(ct);
        var plan = await PlanAsync(uow.Repository, principal, request, budget, validations, ct);
        if (!plan.Succeeded) return plan.As<ChangeSet>();

        var actionable = plan.Value!.Items.Where(i => i.Action != RollbackAction.None).ToList();
        var expected = request.ExpectedVersions ?? [];
        var errors = new List<OperationError>();
        for (var i = 0; i < actionable.Count; i++)
        {
            var item = actionable[i];
            var match = expected.FirstOrDefault(e => e.DefinitionId == item.DefinitionId && e.Scope == item.Scope);
            if (match is null) errors.Add(new(i, "expected_version_required", "The previewed version of every affected value is required.", "/expectedVersions"));
            else if (match.Version != item.CurrentVersion) errors.Add(new(i, "stale_version", "The value changed since the preview.", "/expectedVersions", item.CurrentVersion));
        }
        if (errors.Count > 0)
            return Outcome<ChangeSet>.Fail(errors.Any(e => e.Code == "stale_version") ? FailureKind.Conflict : FailureKind.BadRequest, errors);

        var planned = actionable.Select(item => new PlannedOperation(item.Action switch
        {
            RollbackAction.Create => OperationRequest.Create(item.DefinitionId, item.Scope, item.RestoredValue),
            RollbackAction.Update => OperationRequest.Update(item.DefinitionId, item.Scope, item.RestoredValue, item.CurrentVersion!.Value),
            _ => OperationRequest.Delete(item.DefinitionId, item.Scope, item.CurrentVersion!.Value),
        }, item.SourceOperationId)).ToList();

        var mode = request.DefinitionId is null ? RollbackMode.Group : RollbackMode.Key;
        var pre = new ChangeSetEngine.PreValidated();
        for (var i = 0; i < actionable.Count; i++)
            if (actionable[i].Action != RollbackAction.Delete && validations.TryGetValue(actionable[i].SourceOperationId, out var done)) pre[i] = done;
        var result = await engine.ExecuteAsync(uow, revision, principal, null, planned, ChangeSetKind.Rollback, request.ChangeSetId, mode, ct, pre, budget);
        if (result.Succeeded) await uow.CommitAsync(ct);
        return result;
    }

    private async Task<Outcome<RollbackPlan>> PlanAsync(IConfigurationReader reader, Principal principal, RollbackRequest request, ValidationBudget? budget, RestoreValidations? validations, CancellationToken ct)
    {
        // History may have been pruned: a missing change set is simply not eligible (generic reason, no detail).
        var source = await reader.GetChangeSetAsync(request.ChangeSetId, ct);
        if (source is null) return Ineligible("history_unavailable");

        var members = source.Operations.Where(o => o.Target == OperationTarget.Value && o.Scope is not null)
            .Where(o => request.DefinitionId is null || o.DefinitionId == request.DefinitionId)
            .Where(o => request.Scope is null || o.Scope == request.Scope)
            .ToList();
        if (members.Count == 0) return Ineligible("nothing_to_restore");

        var defs = new Dictionary<Guid, KeyDefinition?>();
        foreach (var id in members.Select(m => m.DefinitionId).Distinct()) defs[id] = await reader.GetDefinitionAsync(id, ct);

        // Authorization: every affected value must be editable now, otherwise the whole request is forbidden (zero changes).
        var denied = members.Select((m, i) => (m, i)).Where(x => !policy.CanEditValue(principal, defs[x.m.DefinitionId], x.m.Scope!.Value))
            .Select(x => new OperationError(x.i, "forbidden", "This operation is not permitted.", $"/operations/{x.i}")).ToList();
        if (denied.Count > 0) return Outcome<RollbackPlan>.Fail(FailureKind.Forbidden, denied);

        var items = new List<RollbackPlanItem>();
        var errors = new List<OperationError>();
        var timedOut = false;
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i]; var scope = m.Scope!.Value; var def = defs[m.DefinitionId];
            if (def is null || def.IsRetired) { errors.Add(new(i, "ineligible_member", "The change set cannot be rolled back.")); continue; }
            var cur = await reader.GetValueAsync(m.DefinitionId, scope, ct);

            RollbackAction action;
            if (!m.BeforeExists) action = cur is null ? RollbackAction.None : RollbackAction.Delete;
            else if (cur is null) action = RollbackAction.Create;
            else action = ModelJson.JsonEquals(cur.Value, m.Before) ? RollbackAction.None : RollbackAction.Update;

            // The restored value must pass the CURRENT definition (it may have been tightened since). Skipped for the cheap history hint (budget null).
            if (budget is not null && m.BeforeExists && action != RollbackAction.None)
            {
                IReadOnlyList<ValidationError> errs;
                if (validations is not null && validations.TryGetValue(m.Id, out var done) && done.DefinitionVersion == def.RowVersion) errs = done.Errors;
                else
                {
                    errs = validator.Validate(def, m.Before, "/value", budget);
                    if (validations is not null) validations[m.Id] = (def.RowVersion, errs);
                }
                if (errs.Any(e => e.Code == "validation_timeout")) { timedOut = true; errors.Add(new(i, "validation_timeout", "Validation took too long.")); continue; }
                if (errs.Count > 0) { errors.Add(new(i, "ineligible_member", "The change set cannot be rolled back.")); continue; }
            }
            items.Add(new RollbackPlanItem(m.DefinitionId, def.Name, def.ValueType, scope, cur is not null, cur?.RowVersion, cur?.Value, m.BeforeExists, m.Before, action, m.Id));
        }
        // A schema evaluation that ran out of time says nothing about eligibility: report it as such (422 validation_timeout, retryable), not as ineligible.
        if (timedOut) return Outcome<RollbackPlan>.Fail(FailureKind.Invalid, errors.Where(e => e.Code == "validation_timeout").ToList());
        if (errors.Count > 0) return Outcome<RollbackPlan>.Fail(FailureKind.Ineligible, errors);
        if (items.All(i => i.Action == RollbackAction.None)) return Ineligible("nothing_to_restore");

        return Outcome<RollbackPlan>.Ok(new RollbackPlan(request.ChangeSetId, request.DefinitionId is null ? RollbackMode.Group : RollbackMode.Key, items));
    }

    /// <summary>Code carries the internal reason; the API maps it to a generic message for non-admins.</summary>
    private static Outcome<RollbackPlan> Ineligible(string reason) =>
        Outcome<RollbackPlan>.Fail(FailureKind.Ineligible, new OperationError(null, reason, "The change set cannot be rolled back."));
}
