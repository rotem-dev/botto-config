using System.Text.Json.Nodes;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Npgsql;
using NpgsqlTypes;

namespace ConfigurationService.Persistence.PostgreSql;

/// <summary>
/// Turns a <see cref="VisibilityFilter"/> into native predicates (ADR-0002). The SQL mirrors the reference rule in
/// <c>VisibilityFilter</c>: active + user-editable key, and (pair-scope value of an allowed pair OR an explicit (key, scope) grant).
/// </summary>
internal sealed class PgVis
{
    private readonly bool _all;
    private readonly Func<NpgsqlParameter[]> _params;
    private PgVis(bool all, Func<NpgsqlParameter[]> ps) { _all = all; _params = ps; }
    /// <summary>Fresh parameter instances per command (a parameter can belong to one command only).</summary>
    public NpgsqlParameter[] Params => _params();

    public static PgVis For(VisibilityFilter f)
    {
        if (f.Unrestricted) return new PgVis(true, () => []);
        return new PgVis(false, () =>
        [
            new NpgsqlParameter("vpa", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = f.Pairs.Select(p => p.ApplicationId).ToArray() },
            new NpgsqlParameter("vpt", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = f.Pairs.Select(p => p.TenantId).ToArray() },
            new NpgsqlParameter("vgd", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = f.Grants.Select(g => g.DefinitionId).ToArray() },
            new NpgsqlParameter("vgk", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = f.Grants.Select(g => (short)g.Scope.Kind).ToArray() },
            new NpgsqlParameter("vgt", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = f.Grants.Select(g => g.Scope.TenantId).ToArray() },
            new NpgsqlParameter("vga", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = f.Grants.Select(g => g.Scope.ApplicationId).ToArray() },
        ]);
    }

    /// <summary>Key visible at all (some scope of it may be seen).</summary>
    public string Definition(string d) => _all ? "TRUE"
        : $"({d}.user_editable AND {d}.retired_utc IS NULL AND (cardinality(@vpa) > 0 OR {d}.id = ANY(@vgd)))";

    /// <summary>A stored value (or history operation) row <paramref name="v"/> of key <paramref name="d"/> is visible.</summary>
    public string Value(string v, string d) => _all ? "TRUE" : $@"({d}.user_editable AND {d}.retired_utc IS NULL AND (
        (cardinality(@vpa) > 0 AND {v}.scope_kind = 1 AND EXISTS (SELECT 1 FROM unnest(@vpa, @vpt) AS p(a, t) WHERE p.a = {v}.application_id AND p.t = {v}.tenant_id))
        OR (cardinality(@vgd) > 0 AND EXISTS (SELECT 1 FROM unnest(@vgd, @vgk, @vgt, @vga) AS g(d, k, t, a)
              WHERE g.d = {v}.definition_id AND g.k = {v}.scope_kind AND g.t IS NOT DISTINCT FROM {v}.tenant_id AND g.a IS NOT DISTINCT FROM {v}.application_id))))";

    /// <summary>A history operation is visible when it is a value operation whose row is visible (definition and grant operations: administrators only).</summary>
    public string Operation(string o, string d) => _all ? "TRUE" : $"({o}.target_kind = 'value' AND {Value(o, d)})";
}

internal partial class PgReader
{
    private const string DefColsD = "d.id, d.name::text, d.value_type, d.element_type, d.validation::text, d.user_editable, d.retired_utc, d.row_version";
    private const string ValColsV = "v.id, v.definition_id, v.scope_kind, v.tenant_id, v.application_id, v.value::text, v.row_version, v.updated_utc, v.updated_by";

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? v) => new(name, type) { Value = v ?? DBNull.Value };

    private NpgsqlCommand VisCmd(string sql, PgVis vis, params NpgsqlParameter[] ps)
    {
        var c = Cmd(sql, vis.Params);
        c.Parameters.AddRange(ps);
        return c;
    }

    private static string LikePattern(string search) => "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public async Task<KeyDefinition?> GetVisibleDefinitionAsync(Guid id, VisibilityFilter filter, CancellationToken ct = default)
    {
        var vis = PgVis.For(filter);
        return (await QueryAsync(VisCmd($"SELECT {DefColsD} FROM config.key_definition d WHERE d.id = @id AND {vis.Definition("d")}", vis, P("id", (Guid?)id)), ReadDefinition, ct)).FirstOrDefault();
    }

    private const string DefinitionFilter = @"(@ret OR d.retired_utc IS NULL)
        AND (@s::text IS NULL OR d.name::text ILIKE @s::text ESCAPE '\')
        AND (@defids::uuid[] IS NULL OR d.id = ANY(@defids::uuid[]))";

    private static NpgsqlParameter[] DefinitionParams(DefinitionQuery q) =>
    [
        new("ret", NpgsqlDbType.Boolean) { Value = q.IncludeRetired },
        Nullable("s", NpgsqlDbType.Text, string.IsNullOrEmpty(q.Search) ? null : LikePattern(q.Search)),
        Nullable("defids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, q.Ids?.ToArray()),
    ];

    public async Task<IReadOnlyList<KeyDefinition>> ListVisibleDefinitionsAsync(VisibilityFilter filter, DefinitionQuery query, CancellationToken ct = default)
    {
        var vis = PgVis.For(filter);
        return await QueryAsync(VisCmd($@"SELECT {DefColsD} FROM config.key_definition d
            WHERE {vis.Definition("d")} AND {DefinitionFilter} AND (@after::text IS NULL OR d.name > @after::citext)
            ORDER BY d.name LIMIT @lim", vis,
            [.. DefinitionParams(query), Nullable("after", NpgsqlDbType.Text, query.AfterName), new("lim", NpgsqlDbType.Integer) { Value = query.Limit }]), ReadDefinition, ct);
    }

    public async Task<int> CountVisibleDefinitionsAsync(VisibilityFilter filter, DefinitionQuery query, CancellationToken ct = default)
    {
        var vis = PgVis.For(filter);
        await using var c = VisCmd($"SELECT count(*) FROM config.key_definition d WHERE {vis.Definition("d")} AND {DefinitionFilter}", vis, DefinitionParams(query));
        return Convert.ToInt32(await c.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyList<ScopedValue>> ListVisibleValuesAsync(VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, Guid? tenantId, Guid? applicationId, CancellationToken ct = default)
    {
        if (definitionIds.Count == 0) return [];
        var vis = PgVis.For(filter);
        return await QueryAsync(VisCmd($@"SELECT {ValColsV} FROM config.scoped_value v JOIN config.key_definition d ON d.id = v.definition_id
            WHERE v.definition_id = ANY(@ids) AND {vis.Value("v", "d")}
              AND (@t IS NULL OR v.tenant_id IS NULL OR v.tenant_id = @t)
              AND (@a IS NULL OR v.application_id IS NULL OR v.application_id = @a)
            ORDER BY v.definition_id, v.scope_kind, v.tenant_id, v.application_id", vis,
            new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = definitionIds.ToArray() },
            P("t", tenantId), P("a", applicationId)), ReadValue, ct);
    }

    public Task<IReadOnlyList<EffectiveValue>> GetVisibleEffectiveValuesAsync(Guid applicationId, Guid tenantId, VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, CancellationToken ct = default) =>
        WinningValuesAsync(applicationId, tenantId, filter, definitionIds, includePair: true, ct);

    public Task<IReadOnlyList<EffectiveValue>> GetVisibleFallbackValuesAsync(Guid applicationId, Guid tenantId, VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, CancellationToken ct = default) =>
        filter.CanSeeEffective(applicationId, tenantId)
            ? WinningValuesAsync(applicationId, tenantId, filter, definitionIds, includePair: false, ct)
            : Task.FromResult<IReadOnlyList<EffectiveValue>>([]);

    private async Task<IReadOnlyList<EffectiveValue>> WinningValuesAsync(Guid applicationId, Guid tenantId, VisibilityFilter filter, IReadOnlyCollection<Guid> definitionIds, bool includePair, CancellationToken ct)
    {
        if (definitionIds.Count == 0) return [];
        var pairRung = includePair ? "(v.scope_kind = 1 AND v.tenant_id = @t AND v.application_id = @a) OR " : "";
        var vis = PgVis.For(filter);
        var list = await QueryAsync(VisCmd($@"
            SELECT DISTINCT ON (v.definition_id) v.definition_id, d.name::text, d.value_type, v.value::text, v.scope_kind, v.row_version
            FROM config.scoped_value v JOIN config.key_definition d ON d.id = v.definition_id
            WHERE v.definition_id = ANY(@ids) AND d.retired_utc IS NULL AND {vis.Definition("d")}
              AND ({pairRung}(v.scope_kind = 2 AND v.tenant_id = @t)
                OR (v.scope_kind = 3 AND v.application_id = @a) OR v.scope_kind = 4)
            ORDER BY v.definition_id, v.scope_kind", vis,
            new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = definitionIds.ToArray() },
            P("t", (Guid?)tenantId), P("a", (Guid?)applicationId)),
            r => new EffectiveValue(r.GetGuid(0), r.GetString(1), ModelJson.ParseType(r.GetString(2)), JsonNode.Parse(r.GetString(3)), (ScopeKind)r.GetInt16(4), r.GetInt64(5)), ct);
        return list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<ChangeSetView?> GetVisibleChangeSetAsync(Guid id, VisibilityFilter filter, CancellationToken ct = default)
    {
        var vis = PgVis.For(filter);
        var sets = await QueryAsync(VisCmd($@"SELECT {CsColsS} FROM config.change_set s WHERE s.id = @id AND EXISTS (
            SELECT 1 FROM config.change_operation o LEFT JOIN config.key_definition d ON d.id = o.definition_id
            WHERE o.change_set_id = s.id AND {vis.Operation("o", "d")})", vis, P("id", (Guid?)id)), ReadChangeSet, ct);
        return (await Views(sets, vis, filter, ct)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<ChangeSetView>> ListVisibleHistoryAsync(VisibilityFilter filter, HistoryQuery q, CancellationToken ct = default)
    {
        var vis = PgVis.For(filter);
        var sets = await QueryAsync(VisCmd($@"SELECT {CsColsS} FROM config.change_set s
            WHERE (@before IS NULL OR s.revision < @before) AND EXISTS (
              SELECT 1 FROM config.change_operation o LEFT JOIN config.key_definition d ON d.id = o.definition_id
              WHERE o.change_set_id = s.id AND {vis.Operation("o", "d")}
                AND (@d IS NULL OR o.definition_id = @d) AND (@k IS NULL OR o.scope_kind = @k)
                AND ((@t IS NULL AND @a IS NULL) OR (o.target_kind = 'value'
                  AND (@t IS NULL OR o.tenant_id IS NULL OR o.tenant_id = @t)
                  AND (@a IS NULL OR o.application_id IS NULL OR o.application_id = @a))))
            ORDER BY s.revision DESC LIMIT @lim", vis,
            Nullable("before", NpgsqlDbType.Bigint, q.BeforeRevision), P("d", q.DefinitionId), P("t", q.TenantId), P("a", q.ApplicationId),
            Nullable("k", NpgsqlDbType.Smallint, q.Scope is { } k ? (short)k : null), new("lim", NpgsqlDbType.Integer) { Value = q.Limit }), ReadChangeSet, ct);
        return await Views(sets, vis, filter, ct);
    }

    private async Task<IReadOnlyList<ChangeSetView>> Views(List<ChangeSet> sets, PgVis vis, VisibilityFilter filter, CancellationToken ct)
    {
        if (sets.Count == 0) return [];
        var withOps = await LoadOperations(sets, vis, ct);
        var partial = new HashSet<Guid>();
        if (!filter.Unrestricted)
        {
            var hidden = await QueryAsync(VisCmd($@"SELECT DISTINCT o.change_set_id FROM config.change_operation o LEFT JOIN config.key_definition d ON d.id = o.definition_id
                WHERE o.change_set_id = ANY(@ids) AND NOT {vis.Operation("o", "d")}", vis,
                new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sets.Select(s => s.Id).ToArray() }), r => r.GetGuid(0), ct);
            partial.UnionWith(hidden);
        }
        return withOps.Select(s => new ChangeSetView(s, partial.Contains(s.Id))).ToList();
    }

    private async Task<IReadOnlyList<ChangeSet>> LoadOperations(List<ChangeSet> sets, PgVis vis, CancellationToken ct)
    {
        if (sets.Count == 0) return sets;
        var ops = await QueryAsync(VisCmd($@"
            SELECT o.id, o.change_set_id, o.ordinal, o.target_kind, o.definition_id, o.scope_kind, o.tenant_id, o.application_id, o.op,
                   o.before_exists, o.before::text, o.after_exists, o.after::text, o.source_operation_id
            FROM config.change_operation o LEFT JOIN config.key_definition d ON d.id = o.definition_id
            WHERE o.change_set_id = ANY(@ids) AND {vis.Operation("o", "d")} ORDER BY o.change_set_id, o.ordinal", vis,
            new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sets.Select(s => s.Id).ToArray() }),
            r => (SetId: r.GetGuid(1), Op: new ChangeOperation
            {
                Id = r.GetInt64(0), Ordinal = r.GetInt32(2),
                Target = Enum.Parse<OperationTarget>(r.GetString(3), true), DefinitionId = r.GetGuid(4),
                Scope = r.IsDBNull(5) ? null : ScopeOf(r.GetInt16(5), G(r, 6), G(r, 7)),
                Op = Enum.Parse<OperationKind>(r.GetString(8), true),
                BeforeExists = r.GetBoolean(9), Before = r.IsDBNull(10) ? null : JsonNode.Parse(r.GetString(10)),
                AfterExists = r.GetBoolean(11), After = r.IsDBNull(12) ? null : JsonNode.Parse(r.GetString(12)),
                SourceOperationId = r.IsDBNull(13) ? null : r.GetInt64(13),
            }), ct);
        return sets.Select(s => s with { Operations = ops.Where(o => o.SetId == s.Id).Select(o => o.Op).ToList() }).ToList();
    }

    public async Task<IReadOnlyList<ChangeSet>> ListChangeSetsInRangeAsync(long afterRevision, long uptoRevision, CancellationToken ct = default) =>
        await WithOperations(await QueryAsync(Cmd($"SELECT {CsCols} FROM config.change_set WHERE revision > @a AND revision <= @u ORDER BY revision",
            new NpgsqlParameter("a", NpgsqlDbType.Bigint) { Value = afterRevision }, new NpgsqlParameter("u", NpgsqlDbType.Bigint) { Value = uptoRevision }), ReadChangeSet, ct), ct);

    // Registry reads.
    internal static Tenant ReadTenantRow(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetInt64(5), SourceOf(r.GetString(6)));
    internal static Application ReadAppRow(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt64(4), SourceOf(r.GetString(5)));
    internal static ServiceAccount ReadAccountRow(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetGuid(3), r.GetBoolean(4), r.GetInt64(5), SourceOf(r.GetString(6)));
    internal static RegistrySource SourceOf(string s) => s == "manual" ? RegistrySource.Manual : RegistrySource.Sync;
    internal static string SourceText(RegistrySource s) => s == RegistrySource.Manual ? "manual" : "sync";
    internal const string TenantCols = "id, keycloak_org_id, alias, display_name, active, row_version, source";
    internal const string AppCols = "id, keycloak_client_id, display_name, active, row_version, source";
    internal const string AccountCols = "id, keycloak_client_id, application_id, tenant_id, active, row_version, source";

    public async Task<Tenant?> GetTenantByOrgIdAsync(Guid keycloakOrgId, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {TenantCols} FROM config.tenant WHERE keycloak_org_id = @o", P("o", (Guid?)keycloakOrgId)), ReadTenantRow, ct)).FirstOrDefault();

    public async Task<Application?> GetApplicationByClientIdAsync(string keycloakClientId, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {AppCols} FROM config.application WHERE keycloak_client_id = @c", P("c", keycloakClientId)), ReadAppRow, ct)).FirstOrDefault();

    public async Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken ct = default) =>
        await QueryAsync(Cmd($"SELECT {TenantCols} FROM config.tenant ORDER BY alias"), ReadTenantRow, ct);

    public async Task<IReadOnlyList<Application>> ListApplicationsAsync(CancellationToken ct = default) =>
        await QueryAsync(Cmd($"SELECT {AppCols} FROM config.application ORDER BY keycloak_client_id"), ReadAppRow, ct);

    public async Task<IReadOnlyList<ServiceAccount>> ListServiceAccountsAsync(CancellationToken ct = default) =>
        await QueryAsync(Cmd($"SELECT {AccountCols} FROM config.service_account ORDER BY keycloak_client_id"), ReadAccountRow, ct);

    public async Task<ServiceAccount?> GetServiceAccountAsync(Guid id, CancellationToken ct = default) =>
        (await QueryAsync(Cmd($"SELECT {AccountCols} FROM config.service_account WHERE id = @id", P("id", (Guid?)id)), ReadAccountRow, ct)).FirstOrDefault();

    private const string RcCols = "id, revision, entity_type, entity_id, op, actor_sub, actor_display, created_utc, source, before::text, after::text";

    public async Task<IReadOnlyList<RegistryChange>> ListRegistryChangesAsync(RegistryEntity? entity, Guid? entityId, long? beforeId, int limit, CancellationToken ct = default) =>
        await QueryAsync(Cmd($@"SELECT {RcCols} FROM config.registry_change
            WHERE (@e IS NULL OR entity_type = @e) AND (@i IS NULL OR entity_id = @i) AND (@b IS NULL OR id < @b)
            ORDER BY id DESC LIMIT @lim",
            new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = entity is { } en ? EntityText(en) : DBNull.Value }, P("i", entityId),
            new NpgsqlParameter("b", NpgsqlDbType.Bigint) { Value = beforeId is { } b ? b : DBNull.Value }, P("lim", limit)),
            r => new RegistryChange
            {
                Id = r.GetInt64(0), Revision = r.GetInt64(1), Entity = EntityOf(r.GetString(2)), EntityId = r.GetGuid(3), Op = OpOf(r.GetString(4)),
                ActorSub = r.GetString(5), ActorDisplay = r.GetString(6), CreatedUtc = r.GetDateTime(7), Source = SourceOf(r.GetString(8)),
                Before = r.IsDBNull(9) ? null : JsonNode.Parse(r.GetString(9)), After = r.IsDBNull(10) ? null : JsonNode.Parse(r.GetString(10)),
            }, ct);

    public async Task<bool> HasRegistryChangesAsync(long afterRevision, long uptoRevision, CancellationToken ct = default)
    {
        await using var c = Cmd("SELECT EXISTS (SELECT 1 FROM config.registry_change WHERE revision > @a AND revision <= @u)",
            new NpgsqlParameter("a", NpgsqlDbType.Bigint) { Value = afterRevision }, new NpgsqlParameter("u", NpgsqlDbType.Bigint) { Value = uptoRevision });
        return (bool)(await c.ExecuteScalarAsync(ct))!;
    }

    internal static string EntityText(RegistryEntity e) => e switch { RegistryEntity.Tenant => "tenant", RegistryEntity.Application => "application", _ => "service_account" };
    internal static RegistryEntity EntityOf(string s) => s switch { "tenant" => RegistryEntity.Tenant, "application" => RegistryEntity.Application, _ => RegistryEntity.ServiceAccount };
    internal static string OpText(RegistryOp o) => o.ToString().ToLowerInvariant();
    internal static RegistryOp OpOf(string s) => Enum.Parse<RegistryOp>(s, true);
}
