using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Validation;

namespace ConfigurationService.Domain.Changes;

/// <summary>
/// Key-definition lifecycle. Each change is a change set (audit; not rollback-able in v1). Q8: a definition change is rejected unless every
/// stored value still passes; Q10: definitions are retired, never deleted; names are never reused. Administrators only (checked here as well as by the API).
/// </summary>
public sealed class DefinitionService(IConfigurationStore store, DefinitionValidator definitionValidator, ValueValidator valueValidator, IClock clock,
    ConfigurationLimits? limits = null)
{
    private readonly ConfigurationLimits _limits = limits ?? new ConfigurationLimits();

    /// <summary>Defense in depth (M9): the API layer already restricts these routes, the domain refuses non-administrators too.</summary>
    internal static Outcome<T>? RequireAdministrator<T>(Principal principal) =>
        principal.IsAdministrator ? null : Outcome<T>.Fail(FailureKind.Forbidden, new OperationError(null, "forbidden", "This operation is not permitted."));

    public async Task<Outcome<KeyDefinition>> CreateAsync(Principal principal, KeyDefinition definition, CancellationToken ct = default)
    {
        if (RequireAdministrator<KeyDefinition>(principal) is { } denied) return denied;
        var errors = definitionValidator.Validate(definition);
        if (errors.Count > 0) return Invalid(errors);

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        // Checked under the writer lock, so two concurrent creates cannot both pass. Retired names count (ADR-0004).
        if (NameCollisionRule.FindConflict(definition.Name, await repo.ListDefinitionNamesAsync(ct)) is { } conflict)
            return conflict.SameName
                ? Outcome<KeyDefinition>.Fail(FailureKind.Conflict, new OperationError(null, "name_taken", "A key with this name already exists (names are never reused).", "/name"))
                : Outcome<KeyDefinition>.Fail(FailureKind.Invalid, new OperationError(null, "name_collision",
                    $"The name collides with the existing key '{conflict.ExistingName}' as a .NET configuration path ('.' and ':' are the same, case is ignored, and one name may not sit below another).", "/name"));

        var created = definition with { Id = definition.Id == Guid.Empty ? Guid.NewGuid() : definition.Id, RowVersion = rev.Number, RetiredUtc = null };
        try { await repo.AddDefinitionAsync(created, ct); }
        catch (DuplicateException) { return Outcome<KeyDefinition>.Fail(FailureKind.Conflict, new OperationError(null, "name_taken", "A key with this name already exists.", "/name")); }
        await Record(repo, rev, principal, created.Id, OperationKind.Create, null, created, ct);
        await uow.CommitAsync(ct);
        return Outcome<KeyDefinition>.Ok(created);
    }

    /// <summary>Everything the update needs that can be computed without the writer lock (schema evaluation over all stored values).</summary>
    private sealed record Precheck(long ExistingVersion, string ValuesFingerprint, IReadOnlyList<ValidationError> DefinitionErrors, int Failing, bool TimedOut);

    private static string Fingerprint(IEnumerable<ScopedValue> values) =>
        string.Join(';', values.OrderBy(v => v.Id).Select(v => $"{v.Id:N}:{v.RowVersion}"));

    private (int Failing, bool TimedOut) CountFailing(KeyDefinition candidate, IEnumerable<ScopedValue> values, ValidationBudget budget)
    {
        var failing = 0;
        foreach (var v in values)
        {
            var errs = valueValidator.Validate(candidate, v.Value, "/value", budget);
            if (errs.Any(e => e.Code == "validation_timeout")) return (failing, true);
            if (errs.Count > 0) failing++;
        }
        return (failing, false);
    }

    /// <summary>
    /// Updates type/validation/editability. The name is immutable. Rejected with the count of failing scopes when stored values would no longer pass.
    /// The check of the stored values (schema evaluation) runs before the writer lock against a snapshot; under the lock the definition row version
    /// and the set of (value id, row version) pairs are compared and the check is repeated only if either moved.
    /// </summary>
    public async Task<Outcome<KeyDefinition>> UpdateAsync(Principal principal, KeyDefinition update, long expectedVersion, CancellationToken ct = default)
    {
        if (RequireAdministrator<KeyDefinition>(principal) is { } denied) return denied;
        var budget = new ValidationBudget(_limits.RequestValidationBudget);

        Precheck? pre = null;
        KeyDefinition? snapshotDef;
        IReadOnlyList<ScopedValue> snapshotValues = [];
        await using (var scope = await store.BeginReadAsync(ct))
        {
            snapshotDef = await scope.Reader.GetDefinitionAsync(update.Id, ct);
            if (snapshotDef is { IsRetired: false } && snapshotDef.RowVersion == expectedVersion) snapshotValues = await scope.Reader.ListValuesAsync(update.Id, ct);
        }
        if (snapshotDef is { IsRetired: false } && snapshotDef.RowVersion == expectedVersion)
        {
            var probe = update with { Name = snapshotDef.Name, RetiredUtc = null, RowVersion = snapshotDef.RowVersion };
            var defErrors = definitionValidator.Validate(probe, newName: false);
            var (failing, timedOut) = defErrors.Count == 0 ? CountFailing(probe, snapshotValues, budget) : (0, false);
            pre = new Precheck(snapshotDef.RowVersion, Fingerprint(snapshotValues), defErrors, failing, timedOut);
        }

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        var existing = await repo.GetDefinitionAsync(update.Id, ct);
        if (existing is null) return Outcome<KeyDefinition>.Fail(FailureKind.NotFound, new OperationError(null, "not_found", "The key does not exist."));
        if (existing.RowVersion != expectedVersion)
            return Outcome<KeyDefinition>.Fail(FailureKind.Conflict, new OperationError(null, "stale_version", "The key changed since it was read.", "", existing.RowVersion));
        if (existing.IsRetired) return Outcome<KeyDefinition>.Fail(FailureKind.Invalid, new OperationError(null, "retired_key", "The key is retired."));

        var candidate = update with { Name = existing.Name, RetiredUtc = null, RowVersion = rev.Number };
        var usable = pre is not null && pre.ExistingVersion == existing.RowVersion;
        var errors = (usable ? pre!.DefinitionErrors : definitionValidator.Validate(candidate, newName: false)).ToList();
        if (errors.Count == 0)
        {
            var values = await repo.ListValuesAsync(existing.Id, ct);
            var (failing, timedOut) = usable && pre!.ValuesFingerprint == Fingerprint(values)
                ? (pre.Failing, pre.TimedOut)
                : CountFailing(candidate, values, budget);   // something moved since the snapshot: re-check here, still bounded by the budget
            if (timedOut)
                errors.Add(new("validation_timeout", "Checking the stored values took too long; try again.", "/validation"));
            else if (failing > 0)
                errors.Add(new("values_invalid", $"{failing} stored value(s) would no longer be valid; fix or remove them first.", "/validation"));
        }
        if (errors.Count > 0) return Invalid(errors);

        await repo.UpdateDefinitionAsync(candidate, ct);
        await Record(repo, rev, principal, existing.Id, OperationKind.Update, existing, candidate, ct);
        await uow.CommitAsync(ct);
        return Outcome<KeyDefinition>.Ok(candidate);
    }

    /// <summary>Soft retirement: values and history stay; the key leaves snapshots and lists.</summary>
    public async Task<Outcome<KeyDefinition>> RetireAsync(Principal principal, Guid id, long expectedVersion, CancellationToken ct = default)
    {
        if (RequireAdministrator<KeyDefinition>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        var existing = await repo.GetDefinitionAsync(id, ct);
        if (existing is null) return Outcome<KeyDefinition>.Fail(FailureKind.NotFound, new OperationError(null, "not_found", "The key does not exist."));
        if (existing.RowVersion != expectedVersion)
            return Outcome<KeyDefinition>.Fail(FailureKind.Conflict, new OperationError(null, "stale_version", "The key changed since it was read.", "", existing.RowVersion));
        if (existing.IsRetired) return Outcome<KeyDefinition>.Ok(existing);

        var retired = existing with { RetiredUtc = clock.UtcNow, RowVersion = rev.Number };
        await repo.UpdateDefinitionAsync(retired, ct);
        await Record(repo, rev, principal, id, OperationKind.Update, existing, retired, ct);
        await uow.CommitAsync(ct);
        return Outcome<KeyDefinition>.Ok(retired);
    }

    private static Outcome<KeyDefinition> Invalid(IReadOnlyList<ValidationError> errors) =>
        Outcome<KeyDefinition>.Fail(FailureKind.Invalid, errors.Select(e => new OperationError(null, e.Code, e.Message, e.Pointer)).ToList());

    private async Task Record(IConfigurationRepository repo, Revision rev, Principal p, Guid definitionId, OperationKind op, KeyDefinition? before, KeyDefinition? after, CancellationToken ct)
    {
        var cs = new ChangeSet
        {
            Id = Guid.NewGuid(), Revision = rev.Number, ActorSub = p.Sub, ActorDisplay = p.Display, CreatedUtc = clock.UtcNow, Kind = ChangeSetKind.Edit,
            Operations =
            [
                new ChangeOperation
                {
                    Ordinal = 0, Target = OperationTarget.Definition, DefinitionId = definitionId, Op = op,
                    BeforeExists = before is not null, Before = before is null ? null : ModelJson.ToJson(before),
                    AfterExists = after is not null, After = after is null ? null : ModelJson.ToJson(after),
                },
            ],
        };
        await repo.AddChangeSetAsync(cs, ct);
    }
}
