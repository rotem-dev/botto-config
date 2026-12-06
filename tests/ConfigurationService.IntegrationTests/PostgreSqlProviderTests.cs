using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ConfigurationService.Persistence.PostgreSql;
using Npgsql;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.IntegrationTests;

[Collection("postgres")]
public sealed class PostgreSqlProviderTests(PostgresFixture fx) : IAsyncLifetime
{
    private TestDatabase _db = null!;
    private (Tenant t, Application a, KeyDefinition d)? _seed;

    public async Task InitializeAsync() => _db = await fx.CreateDatabaseAsync();
    public async Task DisposeAsync() => await _db.DisposeAsync();

    private async Task<(Tenant t, Application a, KeyDefinition d)> SeedAsync()
    {
        if (_seed is { } s) return s;
        var t = NewTenant("t1"); var a = NewApp("app1"); var d = Def("Key.One");
        await using var uow = await _db.ApiStore.BeginWriteAsync();
        await uow.Repository.UpsertTenantAsync(t);
        await uow.Repository.UpsertApplicationAsync(a);
        await uow.Repository.AddDefinitionAsync(d);
        await uow.CommitAsync();
        _seed = (t, a, d);
        return (t, a, d);
    }

    [Fact]
    public async Task Scope_check_constraint_rejects_invalid_combinations_even_from_raw_sql()
    {
        var (t, _, d) = await SeedAsync();
        await using var cmd = _db.Admin.CreateCommand(
            "INSERT INTO config.scoped_value (id, definition_id, scope_kind, tenant_id, application_id, value, row_version, updated_utc, updated_by) " +
            "VALUES (gen_random_uuid(), @d, 1, @t, NULL, '1', 1, now(), 'x')");
        cmd.Parameters.AddWithValue("d", d.Id);
        cmd.Parameters.AddWithValue("t", t.Id);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal("ck_scoped_value_scope", ex.ConstraintName);
    }

    [Fact]
    public async Task Duplicate_values_are_rejected_at_every_scope_including_global()
    {
        var (t, a, d) = await SeedAsync();
        foreach (var scope in new[] { ScopeRef.Global(), ScopeRef.Tenant(t.Id), ScopeRef.Application(a.Id), ScopeRef.Pair(a.Id, t.Id) })
        {
            await using var uow = await _db.ApiStore.BeginWriteAsync();
            await uow.Repository.AddValueAsync(Val(d.Id, scope, J("\"a\"")));
            await uow.CommitAsync();
            await using var uow2 = await _db.ApiStore.BeginWriteAsync();
            await Assert.ThrowsAsync<DuplicateException>(() => uow2.Repository.AddValueAsync(Val(d.Id, scope, J("\"b\""))));
        }
    }

    [Fact]
    public async Task Absence_is_distinct_from_a_stored_json_null()
    {
        var (_, _, d) = await SeedAsync();
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.AddValueAsync(Val(d.Id, ScopeRef.Global(), null));
            await uow.CommitAsync();
        }
        await using var read = await _db.ApiStore.BeginReadAsync();
        var stored = await read.Reader.GetValueAsync(d.Id, ScopeRef.Global());
        Assert.NotNull(stored);
        Assert.True(stored!.IsJsonNull);
        Assert.Null(await read.Reader.GetValueAsync(d.Id, ScopeRef.Tenant(Guid.NewGuid())));
    }

    [Fact]
    public async Task Revision_increments_in_order_and_rolled_back_scopes_leave_no_gap()
    {
        var first = await _db.ApiStore.GetCurrentRevisionAsync();
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            Assert.Equal(first.Number + 1, (await uow.AcquireNextRevisionAsync()).Number);
            await uow.CommitAsync();
        }
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            await uow.AcquireNextRevisionAsync();
            // disposed without commit
        }
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            Assert.Equal(first.Number + 2, (await uow.AcquireNextRevisionAsync()).Number);
            await uow.CommitAsync();
        }
        var now = await _db.ApiStore.GetCurrentRevisionAsync();
        Assert.Equal(first.Number + 2, now.Number);
        Assert.Equal(first.Epoch, now.Epoch);
    }

    [Fact]
    public async Task Concurrent_writers_are_serialized_without_duplicates_or_gaps()
    {
        var start = (await _db.ApiStore.GetCurrentRevisionAsync()).Number;
        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var uow = await _db.ApiStore.BeginWriteAsync();
            var rev = await uow.AcquireNextRevisionAsync();
            await Task.Delay(5);
            await uow.CommitAsync();
            return rev.Number;
        });
        var revs = (await Task.WhenAll(tasks)).Order().ToArray();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => start + i), revs);
    }

    [Fact]
    public async Task Read_scope_returns_revision_and_content_from_one_snapshot()
    {
        var (_, _, d) = await SeedAsync();
        await using var read = await _db.ApiStore.BeginReadAsync();
        var rev = await read.GetRevisionAsync();
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            await uow.AcquireNextRevisionAsync();
            await uow.Repository.AddValueAsync(Val(d.Id, ScopeRef.Global(), J("1")));
            await uow.CommitAsync();
        }
        Assert.Empty(await read.Reader.ListValuesAsync(d.Id));   // concurrent commit not visible in this snapshot
        Assert.Equal(rev, await read.GetRevisionAsync());
    }

    private async Task<Guid> AddChangeSetAsync(DateTime created)
    {
        var (_, _, d) = await SeedAsync();
        await using var uow = await _db.ApiStore.BeginWriteAsync();
        var rev = await uow.AcquireNextRevisionAsync();
        var cs = new ChangeSet
        {
            Id = Guid.NewGuid(), Revision = rev.Number, ActorSub = "u", CreatedUtc = created,
            Operations =
            [
                new ChangeOperation { Ordinal = 0, Target = OperationTarget.Value, DefinitionId = d.Id, Scope = ScopeRef.Global(),
                    Op = OperationKind.Create, BeforeExists = false, AfterExists = true, After = J("{\"a\":1}") },
                new ChangeOperation { Ordinal = 1, Target = OperationTarget.Value, DefinitionId = d.Id, Scope = ScopeRef.Global(),
                    Op = OperationKind.Update, BeforeExists = true, Before = null, AfterExists = true, After = J("2") },
            ],
        };
        await uow.Repository.AddChangeSetAsync(cs);
        await uow.CommitAsync();
        return cs.Id;
    }

    [Fact]
    public async Task Change_sets_round_trip_with_before_and_after_states()
    {
        var id = await AddChangeSetAsync(DateTime.UtcNow);
        await using var read = await _db.ApiStore.BeginReadAsync();
        var cs = await read.Reader.GetChangeSetAsync(id);
        Assert.NotNull(cs);
        Assert.Equal(2, cs!.Operations.Count);
        Assert.False(cs.Operations[0].BeforeExists);
        Assert.Equal(1, (int)cs.Operations[0].After!["a"]!);
        Assert.True(cs.Operations[1].BeforeExists);
        Assert.Null(cs.Operations[1].Before);   // stored JSON null, distinct from "did not exist"
    }

    [Fact]
    public async Task Api_role_cannot_update_or_delete_history()
    {
        await AddChangeSetAsync(DateTime.UtcNow);
        foreach (var sql in new[]
        {
            "UPDATE config.change_set SET actor_sub = 'evil'",
            "DELETE FROM config.change_set",
            "UPDATE config.change_operation SET op = 'delete'",
            "DELETE FROM config.change_operation",
            "TRUNCATE config.change_set CASCADE",
        })
        {
            await using var c = _db.Api.CreateCommand(sql);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        }
        Assert.Equal(1, await _db.ScalarAsync(_db.Admin, "SELECT count(*) FROM config.change_set"));
    }

    [Fact]
    public async Task History_rows_cannot_be_updated_even_by_the_owner()
    {
        await AddChangeSetAsync(DateTime.UtcNow);
        await using var c = _db.Admin.CreateCommand("UPDATE config.change_operation SET op = 'delete'");
        var ex = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteNonQueryAsync());
        Assert.Contains("immutable", ex.MessageText);
    }

    [Fact]
    public async Task Retention_role_can_delete_whole_change_sets_but_not_live_values()
    {
        var (_, _, d) = await SeedAsync();
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.AddValueAsync(Val(d.Id, ScopeRef.Global(), J("1")));
            await uow.CommitAsync();
        }
        var id = await AddChangeSetAsync(DateTime.UtcNow.AddYears(-3));
        var retention = new PostgreSqlHistoryRetentionStore(_db.Retention);
        Assert.Equal([id], await retention.ListExpiredChangeSetIdsAsync(DateTime.UtcNow.AddYears(-2), 10));
        Assert.True(await retention.DeleteChangeSetAsync(id));
        Assert.Equal(0, await _db.ScalarAsync(_db.Admin, "SELECT count(*) FROM config.change_operation"));   // cascade
        await using var c = _db.Retention.CreateCommand("DELETE FROM config.scoped_value");
        var ex = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        Assert.Equal(1, await _db.ScalarAsync(_db.Admin, "SELECT count(*) FROM config.scoped_value"));
    }

    [Fact]
    public async Task Shared_grants_are_unique_per_key_scope_and_role_with_nulls_not_distinct()
    {
        var (_, _, d) = await SeedAsync();
        var grant = new SharedGrant { Id = Guid.NewGuid(), DefinitionId = d.Id, Scope = ScopeRef.Global(), RoleType = GrantRoleType.Realm, RoleName = "editor" };
        await using (var uow = await _db.ApiStore.BeginWriteAsync())
        {
            await uow.Repository.AddGrantAsync(grant);
            await uow.CommitAsync();
        }
        await using (var uow2 = await _db.ApiStore.BeginWriteAsync())
        {
            await Assert.ThrowsAsync<DuplicateException>(() => uow2.Repository.AddGrantAsync(grant with { Id = Guid.NewGuid() }));
        }
        await using (var uow3 = await _db.ApiStore.BeginWriteAsync())
        {
            await uow3.Repository.AddGrantAsync(grant with { Id = Guid.NewGuid(), RoleName = "other" });
            await uow3.CommitAsync();
        }
        await using var read = await _db.ApiStore.BeginReadAsync();
        Assert.Equal(2, (await read.Reader.ListGrantsAsync(d.Id)).Count);
    }

    [Fact]
    public async Task Service_account_allows_only_one_active_account_per_pair()
    {
        var (t, a, _) = await SeedAsync();
        await using var uow = await _db.ApiStore.BeginWriteAsync();
        await uow.Repository.UpsertServiceAccountAsync(new ServiceAccount(Guid.NewGuid(), "sa-1", a.Id, t.Id, true));
        await Assert.ThrowsAsync<DuplicateException>(() =>
            uow.Repository.UpsertServiceAccountAsync(new ServiceAccount(Guid.NewGuid(), "sa-2", a.Id, t.Id, true)));
    }
}
