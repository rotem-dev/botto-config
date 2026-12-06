using System.Data;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Npgsql;
using NpgsqlTypes;

namespace ConfigurationService.Persistence.PostgreSql;

/// <summary>PostgreSQL implementation of the persistence ports (ADR-0001).</summary>
public sealed class PostgreSqlStore(NpgsqlDataSource dataSource) : IConfigurationStore, IRevisionSource, IRegistrySyncLog
{
    public async Task RecordRunAsync(SyncRun run, CancellationToken ct = default)
    {
        await using var c = dataSource.CreateCommand("INSERT INTO config.registry_sync_run (started_utc, finished_utc, succeeded, tenants, applications, service_accounts, deactivated, error_code, conflicts, conflict_details) VALUES (@s, @f, @ok, @t, @a, @sa, @d, @e, @cf, @cd)");
        c.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(run.StartedUtc, DateTimeKind.Utc) });
        c.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(run.FinishedUtc, DateTimeKind.Utc) });
        c.Parameters.AddWithValue("ok", run.Succeeded); c.Parameters.AddWithValue("t", run.Tenants); c.Parameters.AddWithValue("a", run.Applications);
        c.Parameters.AddWithValue("sa", run.ServiceAccounts); c.Parameters.AddWithValue("d", run.Deactivated);
        c.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)run.ErrorCode ?? DBNull.Value });
        c.Parameters.AddWithValue("cf", run.Conflicts);
        c.Parameters.Add(new NpgsqlParameter("cd", NpgsqlDbType.Text) { Value = (object?)run.ConflictDetails ?? DBNull.Value });
        await c.ExecuteNonQueryAsync(ct);
    }

    public async Task<SyncRun?> GetLastRunAsync(CancellationToken ct = default)
    {
        await using var c = dataSource.CreateCommand("SELECT started_utc, finished_utc, succeeded, tenants, applications, service_accounts, deactivated, error_code, conflicts, conflict_details FROM config.registry_sync_run ORDER BY id DESC LIMIT 1");
        await using var r = await c.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new SyncRun(r.GetDateTime(0), r.GetDateTime(1), r.GetBoolean(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9));
    }

    public async Task<IUnitOfWork> BeginWriteAsync(CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try { return new PgUnitOfWork(conn, await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)); }
        catch { await conn.DisposeAsync(); throw; }
    }

    public async Task<IReadScope> BeginReadAsync(CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            // Repeatable read: revision and content come from one snapshot.
            var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            return new PgReadScope(conn, tx);
        }
        catch { await conn.DisposeAsync(); throw; }
    }

    public async Task<Revision> GetCurrentRevisionAsync(CancellationToken ct = default)
    {
        await using var scope = await BeginReadAsync(ct);
        return await scope.GetRevisionAsync(ct);
    }

    private sealed class PgReadScope : PgReader, IReadScope
    {
        public PgReadScope(NpgsqlConnection conn, NpgsqlTransaction tx) : base(conn, tx) { }
        public IConfigurationReader Reader => this;
        public Task<Revision> GetRevisionAsync(CancellationToken ct = default) => ReadRevisionAsync(ct);
        public async ValueTask DisposeAsync() { await Tx.DisposeAsync(); await Conn.DisposeAsync(); }
    }

    private sealed class PgUnitOfWork : PgReader, IUnitOfWork, IConfigurationRepository
    {
        private bool _revisionAcquired;
        public PgUnitOfWork(NpgsqlConnection conn, NpgsqlTransaction tx) : base(conn, tx) { }
        public IConfigurationRepository Repository => this;

        public async Task<Revision> AcquireNextRevisionAsync(CancellationToken ct = default)
        {
            if (_revisionAcquired) throw new InvalidOperationException("Revision already acquired in this write scope.");
            _revisionAcquired = true;
            // Row lock on the single counter row serializes writers; a rolled-back scope releases it without a gap.
            await using var c = Cmd("UPDATE config.config_revision SET revision = revision + 1 WHERE id = 1 RETURNING epoch, revision");
            await using var r = await c.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return new Revision(r.GetGuid(0), r.GetInt64(1));
        }

        public Task CommitAsync(CancellationToken ct = default) => Tx.CommitAsync(ct);
        public async ValueTask DisposeAsync() { await Tx.DisposeAsync(); await Conn.DisposeAsync(); }

        private async Task ExecAsync(string sql, CancellationToken ct, params NpgsqlParameter[] ps)
        {
            try
            {
                await using var c = Cmd(sql, ps);
                await c.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new DuplicateException(e.ConstraintName ?? "unique");
            }
        }

        private static NpgsqlParameter Text(string n, string? v) => new(n, NpgsqlDbType.Text) { Value = (object?)v ?? DBNull.Value };
        private static NpgsqlParameter Ts(string n, DateTime v) => new(n, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(v, DateTimeKind.Utc) };

        public Task AddDefinitionAsync(KeyDefinition d, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.key_definition (id, name, value_type, element_type, validation, user_editable, retired_utc, row_version)
                        VALUES (@id, @n, @vt, @et, @v, @ue, @ru, @rv)", ct, DefParams(d));

        public Task UpdateDefinitionAsync(KeyDefinition d, CancellationToken ct = default) =>
            ExecAsync(@"UPDATE config.key_definition SET name = @n, value_type = @vt, element_type = @et, validation = @v,
                        user_editable = @ue, retired_utc = @ru, row_version = @rv WHERE id = @id", ct, DefParams(d));

        private static NpgsqlParameter[] DefParams(KeyDefinition d) =>
        [
            P("id", (Guid?)d.Id), Text("n", d.Name), Text("vt", ModelJson.TypeName(d.ValueType)),
            Text("et", d.ElementType is { } e ? ModelJson.TypeName(e) : null),
            Json("v", ModelJson.ToJson(d.Validation)), P("ue", d.UserEditable),
            new NpgsqlParameter("ru", NpgsqlDbType.TimestampTz) { Value = d.RetiredUtc is { } r ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : DBNull.Value },
            P("rv", d.RowVersion),
        ];

        public Task AddValueAsync(ScopedValue v, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.scoped_value (id, definition_id, scope_kind, tenant_id, application_id, value, row_version, updated_utc, updated_by)
                        VALUES (@id, @d, @sk, @t, @a, @val, @rv, @u, @ub)", ct, ValParams(v));

        public Task UpdateValueAsync(ScopedValue v, CancellationToken ct = default) =>
            ExecAsync(@"UPDATE config.scoped_value SET value = @val, row_version = @rv, updated_utc = @u, updated_by = @ub WHERE id = @id", ct, ValParams(v));

        private static NpgsqlParameter[] ValParams(ScopedValue v) =>
        [
            P("id", (Guid?)v.Id), P("d", (Guid?)v.DefinitionId), new NpgsqlParameter("sk", NpgsqlDbType.Smallint) { Value = (short)v.Scope.Kind },
            P("t", v.Scope.TenantId), P("a", v.Scope.ApplicationId), Json("val", v.Value), P("rv", v.RowVersion), Ts("u", v.UpdatedUtc), Text("ub", v.UpdatedBy),
        ];

        public Task DeleteValueAsync(Guid valueId, CancellationToken ct = default) =>
            ExecAsync("DELETE FROM config.scoped_value WHERE id = @id", ct, P("id", (Guid?)valueId));

        public Task AddGrantAsync(SharedGrant g, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.shared_grant (id, definition_id, scope_kind, tenant_id, application_id, role_type, role_client_id, role_name)
                        VALUES (@id, @d, @sk, @t, @a, @rt, @rc, @rn)", ct,
                P("id", (Guid?)g.Id), P("d", (Guid?)g.DefinitionId), new NpgsqlParameter("sk", NpgsqlDbType.Smallint) { Value = (short)g.Scope.Kind },
                P("t", g.Scope.TenantId), P("a", g.Scope.ApplicationId), Text("rt", g.RoleType == GrantRoleType.Realm ? "realm" : "client"),
                Text("rc", g.RoleClientId), Text("rn", g.RoleName));

        public Task DeleteGrantAsync(Guid grantId, CancellationToken ct = default) =>
            ExecAsync("DELETE FROM config.shared_grant WHERE id = @id", ct, P("id", (Guid?)grantId));

        public async Task AddChangeSetAsync(ChangeSet cs, CancellationToken ct = default)
        {
            await ExecAsync(@"INSERT INTO config.change_set (id, revision, actor_sub, actor_display, created_utc, kind, note, rollback_of_change_set_id, rollback_mode)
                              VALUES (@id, @rev, @sub, @disp, @c, @k, @note, @rb, @rm)", ct,
                P("id", (Guid?)cs.Id), P("rev", cs.Revision), Text("sub", cs.ActorSub), Text("disp", cs.ActorDisplay), Ts("c", cs.CreatedUtc),
                Text("k", cs.Kind == ChangeSetKind.Edit ? "edit" : "rollback"), Text("note", cs.Note), P("rb", cs.RollbackOfChangeSetId),
                Text("rm", cs.RollbackMode?.ToString().ToLowerInvariant()));
            foreach (var o in cs.Operations)
            {
                await ExecAsync(@"INSERT INTO config.change_operation
                    (change_set_id, ordinal, target_kind, definition_id, scope_kind, tenant_id, application_id, op, before_exists, before, after_exists, after, source_operation_id)
                    VALUES (@cs, @ord, @tk, @d, @sk, @t, @a, @op, @be, @b, @ae, @af, @src)", ct,
                    P("cs", (Guid?)cs.Id), P("ord", o.Ordinal), Text("tk", o.Target.ToString().ToLowerInvariant()), P("d", (Guid?)o.DefinitionId),
                    new NpgsqlParameter("sk", NpgsqlDbType.Smallint) { Value = o.Scope is { } s ? (short)s.Kind : DBNull.Value },
                    P("t", o.Scope?.TenantId), P("a", o.Scope?.ApplicationId), Text("op", o.Op.ToString().ToLowerInvariant()),
                    P("be", o.BeforeExists), Json("b", o.Before, o.BeforeExists), P("ae", o.AfterExists), Json("af", o.After, o.AfterExists),
                    new NpgsqlParameter("src", NpgsqlDbType.Bigint) { Value = (object?)o.SourceOperationId ?? DBNull.Value });
            }
        }

        public Task UpsertTenantAsync(Tenant t, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.tenant (id, keycloak_org_id, alias, display_name, active, row_version, source) VALUES (@id, @o, @al, @dn, @ac, @rv, @src)
                        ON CONFLICT (id) DO UPDATE SET keycloak_org_id = @o, alias = @al, display_name = @dn, active = @ac, row_version = @rv, source = @src", ct,
                P("id", (Guid?)t.Id), P("o", (Guid?)t.KeycloakOrgId), Text("al", t.Alias), Text("dn", t.DisplayName), P("ac", t.Active), P("rv", t.RowVersion), Text("src", SourceText(t.Source)));

        public Task UpsertApplicationAsync(Application a, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.application (id, keycloak_client_id, display_name, active, row_version, source) VALUES (@id, @c, @dn, @ac, @rv, @src)
                        ON CONFLICT (id) DO UPDATE SET keycloak_client_id = @c, display_name = @dn, active = @ac, row_version = @rv, source = @src", ct,
                P("id", (Guid?)a.Id), Text("c", a.KeycloakClientId), Text("dn", a.DisplayName), P("ac", a.Active), P("rv", a.RowVersion), Text("src", SourceText(a.Source)));

        public Task UpsertServiceAccountAsync(ServiceAccount s, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.service_account (id, keycloak_client_id, application_id, tenant_id, active, row_version, source) VALUES (@id, @c, @a, @t, @ac, @rv, @src)
                        ON CONFLICT (id) DO UPDATE SET keycloak_client_id = @c, application_id = @a, tenant_id = @t, active = @ac, row_version = @rv, source = @src", ct,
                P("id", (Guid?)s.Id), Text("c", s.KeycloakClientId), P("a", (Guid?)s.ApplicationId), P("t", (Guid?)s.TenantId), P("ac", s.Active), P("rv", s.RowVersion), Text("src", SourceText(s.Source)));

        public Task AddRegistryChangeAsync(RegistryChange c, CancellationToken ct = default) =>
            ExecAsync(@"INSERT INTO config.registry_change (revision, entity_type, entity_id, op, actor_sub, actor_display, created_utc, source, before, after)
                        VALUES (@rev, @et, @eid, @op, @sub, @disp, @c, @src, @b, @a)", ct,
                P("rev", c.Revision), Text("et", EntityText(c.Entity)), P("eid", (Guid?)c.EntityId), Text("op", OpText(c.Op)), Text("sub", c.ActorSub), Text("disp", c.ActorDisplay),
                Ts("c", c.CreatedUtc), Text("src", SourceText(c.Source)), Json("b", c.Before, c.Before is not null), Json("a", c.After, c.After is not null));
    }
}
