using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Xunit;
using ValueType = ConfigurationService.Domain.Model.ValueType;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.TestSupport;

/// <summary>
/// ADR-0002 visibility enforcement, written once and run against every store. Hidden keys must not appear in lookups, lists, search,
/// counts, effective values, history or rollback sources (acceptance check 3), and the filter predicate must behave identically in the
/// in-memory fake and in the PostgreSQL provider's native predicates.
/// </summary>
public abstract class VisibilityScenarioTests
{
    protected abstract Task<Env> CreateEnvAsync();

    private sealed record World(Env Env, KeyDefinition Editable, KeyDefinition Hidden, KeyDefinition Retiring, ScopeRef Pair, ScopeRef OtherPair);

    private async Task<World> BuildAsync()
    {
        var env = await CreateEnvAsync();
        var editable = await env.DefineAsync("Feature.Editable", userEditable: true);
        var hidden = await env.DefineAsync("Secret.Hidden", userEditable: false);
        var retiring = await env.DefineAsync("Old.Editable", userEditable: true);
        var pair = ScopeRef.Pair(env.A1.Id, env.T1.Id);
        var other = ScopeRef.Pair(env.A1.Id, env.T2.Id);
        await env.ApplyAsync(
            OperationRequest.Create(editable.Id, pair, J("\"mine\"")),
            OperationRequest.Create(editable.Id, other, J("\"theirs\"")),
            OperationRequest.Create(editable.Id, ScopeRef.Tenant(env.T1.Id), J("\"tenant\"")),
            OperationRequest.Create(editable.Id, ScopeRef.Global(), J("\"global\"")),
            OperationRequest.Create(hidden.Id, pair, J("\"top-secret\"")),
            OperationRequest.Create(hidden.Id, ScopeRef.Global(), J("\"top-secret-global\"")),
            OperationRequest.Create(retiring.Id, pair, J("\"old\"")));
        return new World(env, editable, hidden, retiring, pair, other);
    }

    private static VisibilityFilter PairEditor(Env env) => new() { Pairs = [new PairRef(env.A1.Id, env.T1.Id)] };

    [Fact]
    public async Task Pair_editor_sees_only_editable_keys_at_own_pair_scope_in_lookups_lists_search_and_counts()
    {
        var w = await BuildAsync();
        var f = PairEditor(w.Env);
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;

        Assert.NotNull(await r.GetVisibleDefinitionAsync(w.Editable.Id, f));
        Assert.Null(await r.GetVisibleDefinitionAsync(w.Hidden.Id, f));          // hidden == not existing
        Assert.Null(await r.GetVisibleDefinitionAsync(Guid.NewGuid(), f));

        var list = await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Limit: 50));
        Assert.Equal(["Feature.Editable", "Old.Editable"], list.Select(d => d.Name).ToArray());
        Assert.Equal(2, await r.CountVisibleDefinitionsAsync(f, new DefinitionQuery()));

        // search runs inside the authorized set: a hidden key cannot be found by name, nor inferred from a count
        Assert.Empty(await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Search: "secret")));
        Assert.Equal(0, await r.CountVisibleDefinitionsAsync(f, new DefinitionQuery(Search: "secret")));
        Assert.Equal(1, await r.CountVisibleDefinitionsAsync(f, new DefinitionQuery(Search: "feature")));
        Assert.Equal(3, await r.CountVisibleDefinitionsAsync(VisibilityFilter.All, new DefinitionQuery()));

        // paging cursor: stable and confined to the visible set
        var page = await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Limit: 1));
        var next = await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(AfterName: page[0].Name, Limit: 5));
        Assert.Equal(["Old.Editable"], next.Select(d => d.Name).ToArray());

        var ids = new[] { w.Editable.Id, w.Hidden.Id, w.Retiring.Id };
        var values = await r.ListVisibleValuesAsync(f, ids, null, null);
        Assert.Equal(2, values.Count);                                            // own pair values of the two editable keys only
        Assert.All(values, v => Assert.Equal(w.Pair, v.Scope));
        Assert.DoesNotContain(values, v => v.DefinitionId == w.Hidden.Id);
    }

    [Fact]
    public async Task Effective_values_for_editors_exclude_hidden_keys_but_show_inherited_values_of_editable_keys()
    {
        var w = await BuildAsync();
        var f = PairEditor(w.Env);
        // remove the pair value so the inherited tenant value is effective (Q5 A: value and source scope shown for editable keys)
        var row = (await w.Env.GetAsync(w.Editable, w.Pair))!;
        await w.Env.ApplyAsync(OperationRequest.Delete(w.Editable.Id, w.Pair, row.RowVersion));

        await using var read = await w.Env.Store.BeginReadAsync();
        var eff = await read.Reader.GetVisibleEffectiveValuesAsync(w.Env.A1.Id, w.Env.T1.Id, f, [w.Editable.Id, w.Hidden.Id]);
        var one = Assert.Single(eff.Where(e => e.Name == "Feature.Editable"));
        Assert.Equal(ScopeKind.Tenant, one.SourceScope);
        Assert.DoesNotContain(eff, e => e.Name == "Secret.Hidden");
    }

    [Fact]
    public async Task Q2_shared_grant_needs_the_user_editable_marker_and_is_confined_to_its_key_and_scope()
    {
        var w = await BuildAsync();
        var onEditable = new VisibilityFilter { Grants = [new ScopeGrant(w.Editable.Id, ScopeRef.Global())] };
        var onHidden = new VisibilityFilter { Grants = [new ScopeGrant(w.Hidden.Id, ScopeRef.Global())] };

        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        var ids = new[] { w.Editable.Id, w.Hidden.Id };

        var v = await r.ListVisibleValuesAsync(onEditable, ids, null, null);
        var only = Assert.Single(v);
        Assert.Equal((w.Editable.Id, ScopeRef.Global()), (only.DefinitionId, only.Scope));   // exactly one key at exactly one scope
        Assert.Equal(["Feature.Editable"], (await r.ListVisibleDefinitionsAsync(onEditable, new DefinitionQuery())).Select(d => d.Name).ToArray());

        // grant on a key without the marker: nothing at all (the marker is a kill switch for every non-admin edit)
        Assert.Empty(await r.ListVisibleValuesAsync(onHidden, ids, null, null));
        Assert.Empty(await r.ListVisibleDefinitionsAsync(onHidden, new DefinitionQuery()));
        Assert.Null(await r.GetVisibleDefinitionAsync(w.Hidden.Id, onHidden));

        // a shared grant is not pair assignment: no effective view of any pair
        Assert.False(onEditable.CanSeeEffective(w.Env.A1.Id, w.Env.T1.Id));
    }

    [Fact]
    public async Task History_shows_only_visible_operations_and_flags_partially_visible_change_sets_without_counts()
    {
        var w = await BuildAsync();
        var f = PairEditor(w.Env);

        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        var history = await r.ListVisibleHistoryAsync(f, new HistoryQuery(null, null, null, 50));
        // definitions were created as admin change sets (definition ops are admin-only): no visible operation, not listed
        var mixed = Assert.Single(history);
        Assert.True(mixed.PartiallyVisible);
        Assert.All(mixed.Set.Operations, o => Assert.Equal(w.Pair, o.Scope));
        Assert.DoesNotContain(mixed.Set.Operations, o => o.DefinitionId == w.Hidden.Id);
        Assert.Equal(2, mixed.Set.Operations.Count);

        var admin = await r.ListVisibleHistoryAsync(VisibilityFilter.All, new HistoryQuery(null, null, null, 50));
        Assert.Equal(4, admin.Count);                                                            // 3 definitions + the value change set
        Assert.All(admin, v => Assert.False(v.PartiallyVisible));

        // filters narrow inside the visible set; a hidden key id yields nothing
        Assert.Empty(await r.ListVisibleHistoryAsync(f, new HistoryQuery(w.Hidden.Id, null, null, 50)));
        Assert.Single(await r.ListVisibleHistoryAsync(f, new HistoryQuery(w.Editable.Id, ScopeKind.Pair, null, 50)));
        Assert.Empty(await r.ListVisibleHistoryAsync(f, new HistoryQuery(w.Editable.Id, ScopeKind.Global, null, 50)));

        Assert.Null(await r.GetVisibleChangeSetAsync(Guid.NewGuid(), f));
        var viewOfMixed = await r.GetVisibleChangeSetAsync(mixed.Set.Id, f);
        Assert.NotNull(viewOfMixed);
        Assert.True(viewOfMixed!.PartiallyVisible);
    }

    [Fact]
    public async Task Definition_id_filter_narrows_inside_the_authorized_set_in_lists_and_counts()
    {
        var w = await BuildAsync();
        var f = PairEditor(w.Env);
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        Guid[] ids = [w.Editable.Id, w.Hidden.Id, Guid.NewGuid()];

        Assert.Equal(["Feature.Editable"], (await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Ids: ids))).Select(d => d.Name).ToArray());
        Assert.Equal(1, await r.CountVisibleDefinitionsAsync(f, new DefinitionQuery(Ids: ids)));
        Assert.Equal(["Feature.Editable", "Secret.Hidden"], (await r.ListVisibleDefinitionsAsync(VisibilityFilter.All, new DefinitionQuery(Ids: ids))).Select(d => d.Name).ToArray());
        Assert.Equal(2, await r.CountVisibleDefinitionsAsync(VisibilityFilter.All, new DefinitionQuery(Ids: ids)));
        Assert.Empty(await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Ids: [w.Hidden.Id])));
        Assert.Empty(await r.ListVisibleDefinitionsAsync(VisibilityFilter.All, new DefinitionQuery(Ids: [])));   // empty keeps none; null means no filter
        Assert.Empty(await r.ListVisibleDefinitionsAsync(f, new DefinitionQuery(Search: "secret", Ids: ids)));    // combined with the other filters
    }

    [Fact]
    public async Task Rollback_preview_items_carry_the_name_and_type_of_their_key()
    {
        var w = await BuildAsync();
        var row = (await w.Env.GetAsync(w.Editable, w.Pair))!;
        var cs = await w.Env.ApplyAsync(OperationRequest.Update(w.Editable.Id, w.Pair, J("\"next\""), row.RowVersion));
        var plan = await w.Env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(cs.Id, null, null, null));
        var item = Assert.Single(plan.Value!.Items);
        Assert.Equal(("Feature.Editable", ValueType.Text), (item.Name, item.Type));
    }

    [Fact]
    public async Task Creatable_scopes_follow_the_context_and_never_offer_a_forbidden_or_occupied_scope()
    {
        var w = await BuildAsync();
        var (app, t1, t2) = (w.Env.A1.Id, w.Env.T1.Id, w.Env.T2.Id);
        var fresh = await w.Env.DefineAsync("Feature.Fresh", userEditable: true);
        var grants = new VisibilityFilter { Grants = [new ScopeGrant(fresh.Id, ScopeRef.Application(app)), new ScopeGrant(fresh.Id, ScopeRef.Tenant(t2)), new ScopeGrant(w.Editable.Id, ScopeRef.Global())] };
        await using var read = await w.Env.Store.BeginReadAsync();

        var registry = ActiveRegistry.Of(await read.Reader.ListTenantsAsync(), await read.Reader.ListApplicationsAsync());

        async Task<IReadOnlyList<ScopeRef>> Creatable(VisibilityFilter f, KeyDefinition d, Guid? tenant, Guid? application) =>
            CreatableScopes.For(f, d, tenant, application, (await read.Reader.ListVisibleValuesAsync(f, [d.Id], tenant, application)).Select(v => v.Scope).ToList(), registry);

        // administrator: every candidate of the context that has no value yet
        var all = VisibilityFilter.All;
        Assert.Equal([ScopeRef.Pair(app, t1), ScopeRef.Tenant(t1), ScopeRef.Application(app), ScopeRef.Global()], await Creatable(all, fresh, t1, app));
        Assert.Equal([ScopeRef.Application(app)], await Creatable(all, w.Editable, t1, app));   // pair, tenant and global are occupied
        Assert.Equal([ScopeRef.Tenant(t2), ScopeRef.Global()], await Creatable(all, fresh, t2, null));
        Assert.Equal([ScopeRef.Application(app), ScopeRef.Global()], await Creatable(all, fresh, null, app));
        Assert.Equal([ScopeRef.Global()], await Creatable(all, fresh, null, null));
        Assert.Empty(await Creatable(all, w.Editable, null, null));

        // pair editor: only the own pair scope, and nothing without both ids or for a foreign tenant
        var pair = PairEditor(w.Env);
        Assert.Equal([ScopeRef.Pair(app, t1)], await Creatable(pair, fresh, t1, app));
        Assert.Empty(await Creatable(pair, w.Editable, t1, app));
        Assert.Empty(await Creatable(pair, fresh, t2, app));
        Assert.Empty(await Creatable(pair, fresh, t1, null));
        Assert.Empty(await Creatable(pair, fresh, null, null));

        // shared editor: exactly the granted scopes the context allows; without a context the own grants of this key
        Assert.Equal([ScopeRef.Tenant(t2), ScopeRef.Application(app)], await Creatable(grants, fresh, null, null));
        Assert.Equal([ScopeRef.Application(app)], await Creatable(grants, fresh, t1, app));
        Assert.Equal([ScopeRef.Tenant(t2), ScopeRef.Application(app)], await Creatable(grants, fresh, t2, app));
        Assert.Equal([ScopeRef.Tenant(t2)], await Creatable(grants, fresh, t2, null));
        Assert.Empty(await Creatable(grants, fresh, t1, null));
        Assert.Empty(await Creatable(grants, w.Editable, null, null));                            // the granted global value exists
        Assert.Empty(await Creatable(grants, w.Hidden, null, null));
    }

    [Fact]
    public async Task Creatable_scopes_never_offer_a_scope_of_an_inactive_tenant_or_application_and_match_what_a_change_set_accepts()
    {
        var w = await BuildAsync();
        var (app, t1, t2) = (w.Env.A1.Id, w.Env.T1.Id, w.Env.T2.Id);
        var fresh = await w.Env.DefineAsync("Feature.Fresh", userEditable: true);
        var all = VisibilityFilter.All;
        var shared = new VisibilityFilter
        {
            Grants = [new ScopeGrant(fresh.Id, ScopeRef.Application(app)), new ScopeGrant(fresh.Id, ScopeRef.Tenant(t1)), new ScopeGrant(fresh.Id, ScopeRef.Tenant(t2)), new ScopeGrant(fresh.Id, ScopeRef.Global())],
        };
        var pair = PairEditor(w.Env);

        async Task<IReadOnlyList<ScopeRef>> Creatable(VisibilityFilter f, Guid? tenant, Guid? application)
        {
            await using var read = await w.Env.Store.BeginReadAsync();
            var existing = (await read.Reader.ListVisibleValuesAsync(f, [fresh.Id], tenant, application)).Select(v => v.Scope).ToList();
            return CreatableScopes.For(f, fresh, tenant, application, existing, ActiveRegistry.Of(await read.Reader.ListTenantsAsync(), await read.Reader.ListApplicationsAsync()));
        }

        async Task SetActive(bool tenant, bool application)
        {
            await using var uow = await w.Env.Store.BeginWriteAsync();
            await uow.Repository.UpsertTenantAsync(w.Env.T1 with { Active = tenant });
            await uow.Repository.UpsertApplicationAsync(w.Env.A1 with { Active = application });
            await uow.CommitAsync();
        }

        // inactive tenant: every scope that names it goes; the application and global scopes stay
        await SetActive(tenant: false, application: true);
        Assert.Equal([ScopeRef.Application(app), ScopeRef.Global()], await Creatable(all, t1, app));
        Assert.Equal([ScopeRef.Global()], await Creatable(all, t1, null));
        Assert.Equal([ScopeRef.Application(app), ScopeRef.Global()], await Creatable(shared, t1, app));
        Assert.Equal([ScopeRef.Tenant(t2), ScopeRef.Application(app), ScopeRef.Global()], await Creatable(shared, null, null));
        Assert.Empty(await Creatable(pair, t1, app));

        // inactive application
        await SetActive(tenant: true, application: false);
        Assert.Equal([ScopeRef.Tenant(t1), ScopeRef.Global()], await Creatable(all, t1, app));
        Assert.Equal([ScopeRef.Global()], await Creatable(all, null, app));
        Assert.Equal([ScopeRef.Tenant(t1), ScopeRef.Global()], await Creatable(shared, t1, app));
        Assert.Equal([ScopeRef.Tenant(t1), ScopeRef.Tenant(t2), ScopeRef.Global()], (await Creatable(shared, null, null)).OrderBy(s => s.Kind).ThenBy(s => s.TenantId == t1 ? 0 : 1).ToList());
        Assert.Empty(await Creatable(pair, t1, app));

        // both: only global is left; unknown ids are treated like inactive ones
        await SetActive(tenant: false, application: false);
        Assert.Equal([ScopeRef.Global()], await Creatable(all, t1, app));
        Assert.Equal([ScopeRef.Global()], await Creatable(shared, t1, app));
        Assert.Equal([ScopeRef.Global()], await Creatable(all, Guid.NewGuid(), Guid.NewGuid()));

        // the same rule as the write side: a refused scope answers unknown_scope, every offered one is accepted
        foreach (var refused in new[] { ScopeRef.Pair(app, t1), ScopeRef.Tenant(t1), ScopeRef.Application(app) })
        {
            var result = await w.Env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(fresh.Id, refused, J("\"x\""))]));
            Assert.False(result.Succeeded);
            Assert.All(result.Errors, e => Assert.Equal("unknown_scope", e.Code));
        }
        await SetActive(tenant: false, application: true);
        foreach (var offered in await Creatable(all, t1, app))
            await w.Env.ApplyAsync(OperationRequest.Create(fresh.Id, offered, J("\"x\"")));
        Assert.Empty(await Creatable(all, t1, app));

        // active again: the tenant scopes come back
        await SetActive(tenant: true, application: true);
        Assert.Equal([ScopeRef.Pair(app, t1), ScopeRef.Tenant(t1)], await Creatable(all, t1, app));
    }

    [Fact]
    public async Task Values_at_a_scope_of_an_inactive_tenant_or_application_offer_no_change_and_match_what_a_change_set_accepts()
    {
        var w = await BuildAsync();
        var (app, t1) = (w.Env.A1.Id, w.Env.T1.Id);
        var key = await w.Env.DefineAsync("Feature.Stored", userEditable: true);
        ScopeRef[] scopes = [ScopeRef.Pair(app, t1), ScopeRef.Tenant(t1), ScopeRef.Application(app), ScopeRef.Global()];
        await w.Env.ApplyAsync(scopes.Select(s => OperationRequest.Create(key.Id, s, J("\"x\""))).ToArray());
        var shared = new VisibilityFilter { Grants = scopes.Skip(1).Select(s => new ScopeGrant(key.Id, s)).ToList() };

        async Task<ScopeRef[]> Changeable(VisibilityFilter f)
        {
            await using var read = await w.Env.Store.BeginReadAsync();
            var registry = ActiveRegistry.Of(await read.Reader.ListTenantsAsync(), await read.Reader.ListApplicationsAsync());
            var values = await read.Reader.ListVisibleValuesAsync(f, [key.Id], t1, app);
            return values.Select(v => v.Scope).Where(s => ValueActions.CanChange(f, key, s, registry)).OrderBy(s => s.Kind).ToArray();
        }

        async Task SetActive(bool tenant, bool application)
        {
            await using var uow = await w.Env.Store.BeginWriteAsync();
            await uow.Repository.UpsertTenantAsync(w.Env.T1 with { Active = tenant });
            await uow.Repository.UpsertApplicationAsync(w.Env.A1 with { Active = application });
            await uow.CommitAsync();
        }

        // the same rule as the write side: update and delete of a value without actions answer unknown_scope
        async Task AssertRefused(params ScopeRef[] refused)
        {
            foreach (var scope in refused)
            {
                var row = (await w.Env.GetAsync(key, scope))!;
                foreach (var op in new[] { OperationRequest.Update(key.Id, scope, J("\"y\""), row.RowVersion), OperationRequest.Delete(key.Id, scope, row.RowVersion) })
                {
                    var result = await w.Env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [op]));
                    Assert.False(result.Succeeded);
                    Assert.All(result.Errors, e => Assert.Equal("unknown_scope", e.Code));
                }
            }
        }

        Assert.Equal(scopes, await Changeable(VisibilityFilter.All));
        Assert.Equal(scopes.Skip(1), await Changeable(shared));
        Assert.Equal(scopes.Take(1), await Changeable(PairEditor(w.Env)));

        await SetActive(tenant: false, application: true);
        Assert.Equal([ScopeRef.Application(app), ScopeRef.Global()], await Changeable(VisibilityFilter.All));
        Assert.Equal([ScopeRef.Application(app), ScopeRef.Global()], await Changeable(shared));
        Assert.Empty(await Changeable(PairEditor(w.Env)));
        await AssertRefused(ScopeRef.Pair(app, t1), ScopeRef.Tenant(t1));

        await SetActive(tenant: true, application: false);
        Assert.Equal([ScopeRef.Tenant(t1), ScopeRef.Global()], await Changeable(VisibilityFilter.All));
        Assert.Equal([ScopeRef.Tenant(t1), ScopeRef.Global()], await Changeable(shared));
        Assert.Empty(await Changeable(PairEditor(w.Env)));
        await AssertRefused(ScopeRef.Pair(app, t1), ScopeRef.Application(app));

        // active again: every action comes back, and a change set accepts it
        await SetActive(tenant: true, application: true);
        Assert.Equal(scopes, await Changeable(VisibilityFilter.All));
        Assert.Equal(scopes.Skip(1), await Changeable(shared));
        Assert.Equal(scopes.Take(1), await Changeable(PairEditor(w.Env)));
        foreach (var scope in scopes)
            await w.Env.ApplyAsync(OperationRequest.Update(key.Id, scope, J("\"y\""), (await w.Env.GetAsync(key, scope))!.RowVersion));
    }

    [Fact]
    public async Task Fallback_values_are_the_winner_without_the_pair_rung_for_visible_keys_only()
    {
        var w = await BuildAsync();
        var (app, t1, t2) = (w.Env.A1.Id, w.Env.T1.Id, w.Env.T2.Id);
        var onlyPair = await w.Env.DefineAsync("Feature.OnlyPair", userEditable: true);
        var jsonNull = await w.Env.DefineAsync("Feature.Null", userEditable: true, rules: new ValidationRules { Nullable = true });
        await w.Env.ApplyAsync(
            OperationRequest.Create(onlyPair.Id, w.Pair, J("\"p\"")),
            OperationRequest.Create(jsonNull.Id, w.Pair, J("\"p\"")),
            OperationRequest.Create(jsonNull.Id, ScopeRef.Application(app), null),
            OperationRequest.Create(jsonNull.Id, ScopeRef.Global(), J("\"g\"")));
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        Guid[] ids = [w.Editable.Id, w.Hidden.Id, w.Retiring.Id, onlyPair.Id, jsonNull.Id];
        var fallback = (await r.GetVisibleFallbackValuesAsync(app, t1, PairEditor(w.Env), ids)).ToDictionary(v => v.Name);

        Assert.Equal(["Feature.Editable", "Feature.Null"], fallback.Keys.Order().ToArray());      // no hidden key; a pair-only key has no fallback
        Assert.Equal((ScopeKind.Tenant, "tenant"), (fallback["Feature.Editable"].SourceScope, (string)fallback["Feature.Editable"].Value!));
        Assert.Equal(ScopeKind.Application, fallback["Feature.Null"].SourceScope);                 // a stored JSON null is a value, it wins over global
        Assert.Null(fallback["Feature.Null"].Value);
        var other = (await r.GetVisibleFallbackValuesAsync(app, t2, VisibilityFilter.All, ids)).ToDictionary(v => v.Name);
        Assert.Equal(ScopeKind.Global, other["Feature.Editable"].SourceScope);                     // tenant 1's value does not apply to tenant 2
        Assert.Contains("Secret.Hidden", other.Keys);
    }

    [Fact]
    public async Task Effective_and_fallback_values_cover_exactly_the_requested_keys_inside_the_authorized_set()
    {
        var w = await BuildAsync();
        var (app, t1) = (w.Env.A1.Id, w.Env.T1.Id);
        var second = await w.Env.DefineAsync("Feature.Second", userEditable: true);
        await w.Env.ApplyAsync(OperationRequest.Create(second.Id, ScopeRef.Global(), J("\"second\"")));
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        Guid[] everything = [w.Editable.Id, w.Hidden.Id, w.Retiring.Id, second.Id];

        static (Guid, ScopeKind, string)[] Rows(IReadOnlyList<EffectiveValue> values) => values.Select(v => (v.DefinitionId, v.SourceScope, v.Value!.ToJsonString())).ToArray();

        foreach (var f in new[] { VisibilityFilter.All, PairEditor(w.Env) })
        {
            var effective = await r.GetVisibleEffectiveValuesAsync(app, t1, f, everything);
            var fallback = await r.GetVisibleFallbackValuesAsync(app, t1, f, everything);
            // a page of keys gives the same rows as the whole set, cut to those keys; unknown ids are absent
            Guid[] page = [second.Id, w.Hidden.Id, Guid.NewGuid()];
            Assert.Equal(Rows(effective).Where(v => page.Contains(v.Item1)), Rows(await r.GetVisibleEffectiveValuesAsync(app, t1, f, page)));
            Assert.Equal(Rows(fallback).Where(v => page.Contains(v.Item1)), Rows(await r.GetVisibleFallbackValuesAsync(app, t1, f, page)));
            Assert.Empty(await r.GetVisibleEffectiveValuesAsync(app, t1, f, []));
            Assert.Empty(await r.GetVisibleFallbackValuesAsync(app, t1, f, []));
        }
        Assert.Equal(["Feature.Editable", "Feature.Second"],
            (await r.GetVisibleFallbackValuesAsync(app, t1, PairEditor(w.Env), everything)).Select(v => v.Name).ToArray());   // asking for a hidden id does not reveal it
    }

    [Fact]
    public async Task Fallback_values_are_empty_for_a_caller_who_may_not_see_the_effective_value_of_the_pair()
    {
        var w = await BuildAsync();
        var (app, t1, t2) = (w.Env.A1.Id, w.Env.T1.Id, w.Env.T2.Id);
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;
        Guid[] ids = [w.Editable.Id];
        var shared = new VisibilityFilter { Grants = [new ScopeGrant(w.Editable.Id, ScopeRef.Global()), new ScopeGrant(w.Editable.Id, ScopeRef.Tenant(t1))] };

        // the provider refuses on its own, even if a caller of the port forgot the check: shared grants, a foreign pair, no rights at all
        Assert.Empty(await r.GetVisibleFallbackValuesAsync(app, t1, shared, ids));
        Assert.Empty(await r.GetVisibleFallbackValuesAsync(app, t2, PairEditor(w.Env), ids));
        Assert.Empty(await r.GetVisibleFallbackValuesAsync(app, t1, VisibilityFilter.None, ids));
        Assert.Single(await r.GetVisibleFallbackValuesAsync(app, t1, PairEditor(w.Env), ids));
    }

    [Fact]
    public async Task A_retired_key_with_tenant_or_global_values_has_no_fallback()
    {
        var w = await BuildAsync();
        var (app, t1) = (w.Env.A1.Id, w.Env.T1.Id);
        var onTenant = await w.Env.DefineAsync("Gone.Tenant", userEditable: true);
        var onGlobal = await w.Env.DefineAsync("Gone.Global", userEditable: true);
        await w.Env.ApplyAsync(
            OperationRequest.Create(onTenant.Id, ScopeRef.Tenant(t1), J("\"t\"")),
            OperationRequest.Create(onGlobal.Id, ScopeRef.Global(), J("\"g\"")));
        Guid[] ids = [onTenant.Id, onGlobal.Id];
        await using (var before = await w.Env.Store.BeginReadAsync())
            Assert.Equal(2, (await before.Reader.GetVisibleFallbackValuesAsync(app, t1, VisibilityFilter.All, ids)).Count);

        foreach (var d in new[] { onTenant, onGlobal })
            Assert.True((await w.Env.Definitions.RetireAsync(Env.Admin, d.Id, d.RowVersion)).Succeeded);

        await using var read = await w.Env.Store.BeginReadAsync();
        Assert.NotNull(await read.Reader.GetValueAsync(onTenant.Id, ScopeRef.Tenant(t1)));      // the rows are still stored
        Assert.NotNull(await read.Reader.GetValueAsync(onGlobal.Id, ScopeRef.Global()));
        foreach (var f in new[] { VisibilityFilter.All, PairEditor(w.Env) })
        {
            Assert.Empty(await read.Reader.GetVisibleFallbackValuesAsync(app, t1, f, ids));
            Assert.Empty(await read.Reader.GetVisibleEffectiveValuesAsync(app, t1, f, ids));
        }
    }

    [Fact]
    public async Task History_tenant_and_application_filters_match_visible_value_operations_only_and_page_correctly()
    {
        var w = await BuildAsync();
        var (a1, a2, t1, t2) = (w.Env.A1.Id, w.Env.A2.Id, w.Env.T1.Id, w.Env.T2.Id);
        var grantChange = (await new SharedGrantService(w.Env.Store, w.Env.Clock).CreateAsync(Env.Admin,
            new SharedGrant { Id = Guid.Empty, DefinitionId = w.Editable.Id, Scope = ScopeRef.Tenant(t2), RoleType = GrantRoleType.Realm, RoleName = "r" })).Succeeded;
        Assert.True(grantChange);
        var beta = await w.Env.ApplyAsync(OperationRequest.Create(w.Editable.Id, ScopeRef.Tenant(t2), J("\"beta\"")));
        var app2 = await w.Env.ApplyAsync(OperationRequest.Create(w.Editable.Id, ScopeRef.Application(a2), J("\"two\"")));
        // visible to the pair editor through the own pair operation; the only tenant-2 operation in it is on the hidden key
        var hiddenMatch = await w.Env.ApplyAsync(
            OperationRequest.Create(w.Hidden.Id, ScopeRef.Tenant(t2), J("\"hush\"")),
            OperationRequest.Update(w.Editable.Id, w.Pair, J("\"again\""), (await w.Env.GetAsync(w.Editable, w.Pair))!.RowVersion));
        await using var read = await w.Env.Store.BeginReadAsync();
        var r = read.Reader;

        async Task<IReadOnlyList<ChangeSetView>> History(VisibilityFilter f, Guid? tenant = null, Guid? application = null, ScopeKind? kind = null, long? before = null, int limit = 50, Guid? definition = null) =>
            await r.ListVisibleHistoryAsync(f, new HistoryQuery(definition, kind, before, limit, tenant, application));
        static Guid[] Ids(IReadOnlyList<ChangeSetView> views) => views.Select(v => v.Set.Id).ToArray();

        var all = VisibilityFilter.All;
        var unfiltered = await History(all);
        var seed = unfiltered.Single(v => v.Set.Operations.Count == 7).Set.Id;      // pair(a1,t1), pair(a1,t2), tenant t1, global, ...

        // definition and grant operations never match: only change sets with value operations remain
        var byTenant2 = await History(all, tenant: t2);
        Assert.Equal([hiddenMatch.Id, app2.Id, beta.Id, seed], Ids(byTenant2));     // application-wide and global apply to every tenant
        Assert.All(byTenant2, v => Assert.Contains(v.Set.Operations, o => o.Target == OperationTarget.Value));
        Assert.Equal(7, byTenant2.Single(v => v.Set.Id == seed).Set.Operations.Count);   // listed with all its visible operations
        Assert.Equal([hiddenMatch.Id, beta.Id, seed], Ids(await History(all, tenant: t2, application: a1)));
        Assert.Equal([app2.Id], Ids(await History(all, application: a2, kind: ScopeKind.Application)));
        Assert.Equal([hiddenMatch.Id, beta.Id], Ids(await History(all, tenant: t2, kind: ScopeKind.Tenant)));
        Assert.Equal([beta.Id], Ids(await History(all, tenant: t2, kind: ScopeKind.Tenant, definition: w.Editable.Id)));   // one operation must match all filters
        Assert.Equal([seed], Ids(await History(all, tenant: Guid.NewGuid(), application: Guid.NewGuid())));          // unknown ids: global rows only

        // paging over a filtered list: every change set once
        var paged = new List<Guid>();
        long? cursor = null;
        while (true)
        {
            var page = await History(all, tenant: t2, before: cursor, limit: 1);
            if (page.Count == 0) break;
            paged.Add(page[0].Set.Id); cursor = page[0].Set.Revision;
        }
        Assert.Equal(Ids(byTenant2), paged);

        // a hidden operation never makes a change set match
        var editor = PairEditor(w.Env);
        Assert.Contains(hiddenMatch.Id, Ids(await History(editor)));
        Assert.Empty(await History(editor, tenant: t2));
        Assert.Empty(await History(editor, application: a2));
        Assert.Empty(await History(editor, kind: ScopeKind.Tenant, tenant: t1));
        Assert.Equal([hiddenMatch.Id, seed], Ids(await History(editor, tenant: t1, application: a1)));
        Assert.All((await History(editor, tenant: t1)).SelectMany(v => v.Set.Operations), o => Assert.Equal(w.Pair, o.Scope));

        // a shared grant on tenant 2 sees that rung, and never the hidden key's operation there
        var shared = new VisibilityFilter { Grants = [new ScopeGrant(w.Editable.Id, ScopeRef.Tenant(t2))] };
        Assert.Equal([beta.Id], Ids(await History(shared, tenant: t2)));
        Assert.Empty(await History(shared, tenant: t1));
        Assert.Equal([beta.Id], Ids(await History(shared, application: a1)));                          // tenant-wide applies to every application
    }

    [Fact]
    public async Task A_change_set_touching_only_hidden_keys_is_invisible()
    {
        var w = await BuildAsync();
        var row = (await w.Env.GetAsync(w.Hidden, w.Pair))!;
        var cs = await w.Env.ApplyAsync(OperationRequest.Update(w.Hidden.Id, w.Pair, J("\"changed\""), row.RowVersion));
        await using var read = await w.Env.Store.BeginReadAsync();
        Assert.Null(await read.Reader.GetVisibleChangeSetAsync(cs.Id, PairEditor(w.Env)));
        Assert.DoesNotContain(await read.Reader.ListVisibleHistoryAsync(PairEditor(w.Env), new HistoryQuery(null, null, null, 50)), v => v.Set.Id == cs.Id);
    }

    [Fact]
    public async Task Principal_policy_allows_only_the_visibility_set_and_group_rollback_by_mixed_permission_changes_nothing()
    {
        var w = await BuildAsync();
        var policy = new PrincipalAccessPolicy();
        var editor = new Principal("editor", "Editor") { Kind = PrincipalKind.Editor, Access = PairEditor(w.Env) };
        Assert.True(policy.CanEditValue(editor, w.Editable, w.Pair));
        Assert.False(policy.CanEditValue(editor, w.Editable, w.OtherPair));      // grant in Tenant A is useless in Tenant B (acceptance check 2)
        Assert.False(policy.CanEditValue(editor, w.Editable, ScopeRef.Global())); // pair editors cannot edit shared scopes
        Assert.False(policy.CanEditValue(editor, w.Hidden, w.Pair));
        Assert.False(policy.CanEditValue(editor, null, w.Pair));                  // unknown == forbidden

        // a rollback through the real policy over a mixed change set is all-or-nothing
        var rollbacks = new RollbackService(w.Env.Store, new ChangeSetEngine(w.Env.Store, w.Env.Validator, policy, w.Env.Clock), w.Env.Validator, policy);
        var history = await w.Env.Store.BeginReadAsync();
        var set = (await history.Reader.ListChangeSetsAsync(w.Hidden.Id, 10)).First(c => c.Operations.Any(o => o.Target == OperationTarget.Value));
        await history.DisposeAsync();
        var before = await w.Env.FingerprintAsync();
        var result = await rollbacks.CommitAsync(editor, new RollbackRequest(set.Id, null, null, []));
        Assert.False(result.Succeeded);
        Assert.Equal(FailureKind.Forbidden, result.Failure);
        Assert.Equal(before, await w.Env.FingerprintAsync());
    }

    [Fact]
    public async Task Registry_reads_find_tenants_and_applications_by_stable_identity()
    {
        var env = await CreateEnvAsync();
        await using var read = await env.Store.BeginReadAsync();
        Assert.Equal(env.T1.Id, (await read.Reader.GetTenantByOrgIdAsync(env.T1.KeycloakOrgId))!.Id);
        Assert.Null(await read.Reader.GetTenantByOrgIdAsync(Guid.NewGuid()));
        Assert.Equal(env.A1.Id, (await read.Reader.GetApplicationByClientIdAsync(env.A1.KeycloakClientId))!.Id);
        Assert.Equal(2, (await read.Reader.ListTenantsAsync()).Count);
        Assert.Equal(2, (await read.Reader.ListApplicationsAsync()).Count);
    }

    [Fact]
    public async Task Change_feed_returns_operations_in_the_revision_range()
    {
        var w = await BuildAsync();
        var row = (await w.Env.GetAsync(w.Editable, w.Pair))!;
        var start = (await w.Env.Effective.GetSnapshotAsync(w.Env.A1.Id, w.Env.T1.Id)).Revision.Number;
        await w.Env.ApplyAsync(OperationRequest.Update(w.Editable.Id, w.Pair, J("\"v2\""), row.RowVersion));
        var feed = new StoreChangeFeed(w.Env.Store);
        var changes = await feed.GetChangesAsync(start, start + 1);
        var cs = Assert.Single(changes);
        Assert.Equal(start + 1, cs.Revision);
        Assert.Equal(w.Pair, cs.Operations.Single().Scope);
        Assert.Empty(await feed.GetChangesAsync(start + 1, start + 1));
    }
}
