using System.Text.Json.Nodes;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Npgsql;
using NpgsqlTypes;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.Persistence.PostgreSql;

/// <summary>Read side over one connection/transaction. Raw SQL on purpose: constraints, jsonb and DISTINCT ON stay visible and isolated here.</summary>
internal partial class PgReader(NpgsqlConnection conn, NpgsqlTransaction tx) : IConfigurationReader
{
    protected NpgsqlConnection Conn { get; } = conn;
    protected NpgsqlTransaction Tx { get; } = tx;

    protected NpgsqlCommand Cmd(string sql, params NpgsqlParameter[] ps)
    {
        var c = new NpgsqlCommand(sql, Conn, Tx);
        c.Parameters.AddRange(ps);
        return c;
    }

    protected static NpgsqlParameter P(string name, object? value) => new(name, value ?? DBNull.Value);
    protected static NpgsqlParameter P(string name, Guid? value) => new(name, NpgsqlDbType.Uuid) { Value = value is null ? DBNull.Value : value.Value };
    protected static NpgsqlParameter Json(string name, JsonNode? value, bool exists = true) =>
        new(name, NpgsqlDbType.Jsonb) { Value = exists ? ModelJson.ToText(value) : DBNull.Value };

    private const string DefCols = "id, name::text, value_type, element_type, validation::text, user_editable, retired_utc, row_version";
    private const string ValCols = "id, definition_id, scope_kind, tenant_id, application_id, value::text, row_version, updated_utc, updated_by";

    internal static KeyDefinition ReadDefinition(NpgsqlDataReader r) => new()
    {
        Id = r.GetGuid(0),
        Name = r.GetString(1),
        ValueType = ModelJson.ParseType(r.GetString(2)),
        ElementType = r.IsDBNull(3) ? null : ModelJson.ParseType(r.GetString(3)),
        Validation = ModelJson.RulesFromJson(JsonNode.Parse(r.GetString(4))),
        UserEditable = r.GetBoolean(5),
        RetiredUtc = r.IsDBNull(6) ? null : r.GetDateTime(6),
        RowVersion = r.GetInt64(7),
    };

    internal static Guid? G(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);

    internal static ScopeRef ScopeOf(short kind, Guid? tenant, Guid? app) =>
        ScopeRef.TryCreate((ScopeKind)kind, tenant, app) ?? throw new InvalidOperationException("Stored scope is invalid.");

    internal static ScopedValue ReadValue(NpgsqlDataReader r) => new()
    {
        Id = r.GetGuid(0),
        DefinitionId = r.GetGuid(1),
        Scope = ScopeOf(r.GetInt16(2), G(r, 3), G(r, 4)),
        Value = JsonNode.Parse(r.GetString(5)),
        RowVersion = r.GetInt64(6),
        UpdatedUtc = r.GetDateTime(7),
        UpdatedBy = r.GetString(8),
    };

    private protected async Task<List<T>> QueryAsync<T>(NpgsqlCommand cmd, Func<NpgsqlDataReader, T> map, CancellationToken ct)
    {
        await using (cmd)
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<T>();
            while (await r.ReadAsync(ct)) list.Add(map(r));
            return list;
        }
    }

    public async Task<KeyDefinition?> GetDefinitionAsync(Guid id, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {DefCols} FROM config.key_definition WHERE id = @id", P("id", (Guid?)id)), ReadDefinition, ct)).FirstOrDefault();

    public async Task<IReadOnlyList<string>> ListDefinitionNamesAsync(CancellationToken ct = default) =>
        await QueryAsync(Cmd("SELECT name::text FROM config.key_definition ORDER BY name"), r => r.GetString(0), ct);

    public Task<IReadOnlyList<KeyDefinition>> ListDefinitionsAsync(bool includeRetired, CancellationToken ct = default) =>
        QueryAsync(Cmd($"SELECT {DefCols} FROM config.key_definition WHERE @all OR retired_utc IS NULL ORDER BY name", P("all", includeRetired)), ReadDefinition, ct)
            .ContinueWith(t => (IReadOnlyList<KeyDefinition>)t.Result, ct);

    public async Task<ScopedValue?> GetValueAsync(Guid definitionId, ScopeRef scope, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {ValCols} FROM config.scoped_value WHERE definition_id = @d AND tenant_id IS NOT DISTINCT FROM @t AND application_id IS NOT DISTINCT FROM @a",
            P("d", (Guid?)definitionId), P("t", scope.TenantId), P("a", scope.ApplicationId)), ReadValue, ct)).FirstOrDefault();

    public Task<IReadOnlyList<ScopedValue>> ListValuesAsync(Guid definitionId, CancellationToken ct = default) =>
        QueryAsync(Cmd($"SELECT {ValCols} FROM config.scoped_value WHERE definition_id = @d ORDER BY scope_kind, tenant_id, application_id", P("d", (Guid?)definitionId)), ReadValue, ct)
            .ContinueWith(t => (IReadOnlyList<ScopedValue>)t.Result, ct);

    public Task<IReadOnlyList<EffectiveValue>> GetEffectiveValuesAsync(Guid applicationId, Guid tenantId, CancellationToken ct = default) =>
        // One set-based query. Filtering on the exact pair ids means unrelated tenants/applications can never match.
        QueryAsync(Cmd(@"
            SELECT DISTINCT ON (v.definition_id) v.definition_id, d.name::text, d.value_type, v.value::text, v.scope_kind, v.row_version
            FROM config.scoped_value v
            JOIN config.key_definition d ON d.id = v.definition_id
            WHERE d.retired_utc IS NULL
              AND ((v.scope_kind = 1 AND v.tenant_id = @t AND v.application_id = @a)
                OR (v.scope_kind = 2 AND v.tenant_id = @t)
                OR (v.scope_kind = 3 AND v.application_id = @a)
                OR  v.scope_kind = 4)
            ORDER BY v.definition_id, v.scope_kind",
            P("t", (Guid?)tenantId), P("a", (Guid?)applicationId)),
            r => new EffectiveValue(r.GetGuid(0), r.GetString(1), ModelJson.ParseType(r.GetString(2)), JsonNode.Parse(r.GetString(3)),
                (ScopeKind)r.GetInt16(4), r.GetInt64(5)), ct)
            .ContinueWith(t => (IReadOnlyList<EffectiveValue>)t.Result.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList(), ct);

    public Task<IReadOnlyList<SharedGrant>> ListGrantsAsync(Guid? definitionId, CancellationToken ct = default) =>
        QueryAsync(Cmd("SELECT id, definition_id, scope_kind, tenant_id, application_id, role_type, role_client_id, role_name FROM config.shared_grant WHERE @d IS NULL OR definition_id = @d ORDER BY id",
            P("d", definitionId)),
            r => new SharedGrant
            {
                Id = r.GetGuid(0), DefinitionId = r.GetGuid(1), Scope = ScopeOf(r.GetInt16(2), G(r, 3), G(r, 4)),
                RoleType = r.GetString(5) == "realm" ? GrantRoleType.Realm : GrantRoleType.Client,
                RoleClientId = r.IsDBNull(6) ? null : r.GetString(6), RoleName = r.GetString(7),
            }, ct).ContinueWith(t => (IReadOnlyList<SharedGrant>)t.Result, ct);

    private const string CsCols = "id, revision, actor_sub, actor_display, created_utc, kind, note, rollback_of_change_set_id, rollback_mode";
    private const string CsColsS = "s.id, s.revision, s.actor_sub, s.actor_display, s.created_utc, s.kind, s.note, s.rollback_of_change_set_id, s.rollback_mode";

    internal static ChangeSet ReadChangeSet(NpgsqlDataReader r) => new()
    {
        Id = r.GetGuid(0), Revision = r.GetInt64(1), ActorSub = r.GetString(2), ActorDisplay = r.GetString(3),
        CreatedUtc = r.GetDateTime(4), Kind = r.GetString(5) == "edit" ? ChangeSetKind.Edit : ChangeSetKind.Rollback,
        Note = r.IsDBNull(6) ? null : r.GetString(6), RollbackOfChangeSetId = G(r, 7),
        RollbackMode = r.IsDBNull(8) ? null : r.GetString(8) == "key" ? RollbackMode.Key : RollbackMode.Group,
    };

    private Task<IReadOnlyList<ChangeSet>> WithOperations(List<ChangeSet> sets, CancellationToken ct) => LoadOperations(sets, PgVis.For(VisibilityFilter.All), ct);

    public async Task<ChangeSet?> GetChangeSetAsync(Guid id, CancellationToken ct = default) =>
        (await WithOperations(await QueryAsync(Cmd($"SELECT {CsCols} FROM config.change_set WHERE id = @id", P("id", (Guid?)id)), ReadChangeSet, ct), ct)).FirstOrDefault();

    public async Task<IReadOnlyList<ChangeSet>> ListChangeSetsAsync(Guid? definitionId, int limit, CancellationToken ct = default) =>
        await WithOperations(await QueryAsync(Cmd($@"SELECT {CsCols} FROM config.change_set s
            WHERE @d IS NULL OR EXISTS (SELECT 1 FROM config.change_operation o WHERE o.change_set_id = s.id AND o.definition_id = @d)
            ORDER BY revision DESC LIMIT @lim", P("d", definitionId), P("lim", limit)), ReadChangeSet, ct), ct);

    public async Task<Tenant?> GetTenantAsync(Guid id, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {TenantCols} FROM config.tenant WHERE id = @id", P("id", (Guid?)id)), ReadTenantRow, ct)).FirstOrDefault();

    public async Task<Application?> GetApplicationAsync(Guid id, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {AppCols} FROM config.application WHERE id = @id", P("id", (Guid?)id)), ReadAppRow, ct)).FirstOrDefault();

    public async Task<ServiceAccount?> GetServiceAccountByClientAsync(string keycloakClientId, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {AccountCols} FROM config.service_account WHERE keycloak_client_id = @c", P("c", keycloakClientId)), ReadAccountRow, ct)).FirstOrDefault();

    internal async Task<Revision> ReadRevisionAsync(CancellationToken ct)
    {
        await using var c = Cmd("SELECT epoch, revision FROM config.config_revision WHERE id = 1");
        await using var r = await c.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new Revision(r.GetGuid(0), r.GetInt64(1));
    }
}
