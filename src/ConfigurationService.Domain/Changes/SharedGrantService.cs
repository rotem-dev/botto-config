using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;

namespace ConfigurationService.Domain.Changes;

/// <summary>
/// Shared grants (ADR-0002 path 4): a role gets edit rights on exactly one key at exactly one shared scope (tenant-wide, application-wide
/// or global). Every change is a change set (audit) written in the same write scope as the grant itself. Administrators only (enforced by the API layer).
/// </summary>
public sealed class SharedGrantService(IConfigurationStore store, IClock clock)
{
    public async Task<Outcome<SharedGrant>> CreateAsync(Principal principal, SharedGrant grant, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<SharedGrant>(principal) is { } denied) return denied;
        var errors = new List<OperationError>();
        if (grant.Scope.Kind == ScopeKind.Pair || !Enum.IsDefined(grant.Scope.Kind))
            errors.Add(new(null, "invalid_scope", "A shared grant is limited to tenant-wide, application-wide or global scope.", "/scope"));
        if (string.IsNullOrWhiteSpace(grant.RoleName) || grant.RoleName.Length > 256)
            errors.Add(new(null, "invalid_role", "A role name is required.", "/role/name"));
        if (grant.RoleType == GrantRoleType.Client && string.IsNullOrWhiteSpace(grant.RoleClientId))
            errors.Add(new(null, "invalid_role", "A client role needs the client id.", "/role/clientId"));
        if (grant.RoleType == GrantRoleType.Realm && grant.RoleClientId is not null)
            errors.Add(new(null, "invalid_role", "A realm role has no client id.", "/role/clientId"));
        if (errors.Count > 0) return Outcome<SharedGrant>.Fail(FailureKind.Invalid, errors);

        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        var def = await repo.GetDefinitionAsync(grant.DefinitionId, ct);
        if (def is null || def.IsRetired)
            return Outcome<SharedGrant>.Fail(FailureKind.Invalid, new OperationError(null, "unknown_definition", "The key does not exist or is retired.", "/definitionId"));
        if (grant.Scope.TenantId is { } t && await repo.GetTenantAsync(t, ct) is not { Active: true })
            return Outcome<SharedGrant>.Fail(FailureKind.Invalid, new OperationError(null, "unknown_scope", "The tenant does not exist.", "/scope"));
        if (grant.Scope.ApplicationId is { } a && await repo.GetApplicationAsync(a, ct) is not { Active: true })
            return Outcome<SharedGrant>.Fail(FailureKind.Invalid, new OperationError(null, "unknown_scope", "The application does not exist.", "/scope"));

        var created = grant with { Id = grant.Id == Guid.Empty ? Guid.NewGuid() : grant.Id };
        try { await repo.AddGrantAsync(created, ct); }
        catch (DuplicateException)
        {
            return Outcome<SharedGrant>.Fail(FailureKind.Conflict, new OperationError(null, "grant_exists", "This grant already exists.", ""));
        }
        await RecordAsync(repo, rev, principal, created, OperationKind.Create, ct);
        await uow.CommitAsync(ct);
        return Outcome<SharedGrant>.Ok(created);
    }

    public async Task<Outcome<SharedGrant>> DeleteAsync(Principal principal, Guid grantId, CancellationToken ct = default)
    {
        if (DefinitionService.RequireAdministrator<SharedGrant>(principal) is { } denied) return denied;
        await using var uow = await store.BeginWriteAsync(ct);
        var rev = await uow.AcquireNextRevisionAsync(ct);
        var repo = uow.Repository;
        var grant = (await repo.ListGrantsAsync(null, ct)).FirstOrDefault(g => g.Id == grantId);
        if (grant is null) return Outcome<SharedGrant>.Fail(FailureKind.NotFound, new OperationError(null, "not_found", "The grant does not exist."));
        await repo.DeleteGrantAsync(grantId, ct);
        await RecordAsync(repo, rev, principal, grant, OperationKind.Delete, ct);
        await uow.CommitAsync(ct);
        return Outcome<SharedGrant>.Ok(grant);
    }

    private async Task RecordAsync(IConfigurationRepository repo, Revision rev, Principal p, SharedGrant g, OperationKind op, CancellationToken ct)
    {
        var json = GrantJson.ToJson(g);
        var cs = new ChangeSet
        {
            Id = Guid.NewGuid(), Revision = rev.Number, ActorSub = p.Sub, ActorDisplay = p.Display, CreatedUtc = clock.UtcNow, Kind = ChangeSetKind.Edit,
            Operations =
            [
                new ChangeOperation
                {
                    Ordinal = 0, Target = OperationTarget.Grant, DefinitionId = g.DefinitionId, Scope = g.Scope, Op = op,
                    BeforeExists = op == OperationKind.Delete, Before = op == OperationKind.Delete ? json : null,
                    AfterExists = op == OperationKind.Create, After = op == OperationKind.Create ? json : null,
                },
            ],
        };
        await repo.AddChangeSetAsync(cs, ct);
    }
}
