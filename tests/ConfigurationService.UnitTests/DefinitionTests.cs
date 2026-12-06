using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using ConfigurationService.TestSupport;
using static ConfigurationService.TestSupport.Builders;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.UnitTests;

public sealed class DefinitionTests
{
    private static async Task<Env> NewEnv()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        return env;
    }

    [Fact]
    public async Task Names_are_unique_case_insensitively_and_never_reused_after_retirement()
    {
        var env = await NewEnv();
        var k = await env.DefineAsync("Some.Key");
        var dup = await env.Definitions.CreateAsync(Env.Admin, Def("some.key"));
        Assert.Equal(FailureKind.Conflict, dup.Failure);
        await env.Definitions.RetireAsync(Env.Admin, k.Id, k.RowVersion);
        Assert.Equal(FailureKind.Conflict, (await env.Definitions.CreateAsync(Env.Admin, Def("Some.Key"))).Failure);
    }

    [Fact]
    public async Task Tightening_validation_is_rejected_with_the_count_of_failing_scopes_Q8()
    {
        var env = await NewEnv();
        var n = await env.DefineAsync("N", ValueType.Number, new ValidationRules { Min = 0, Max = 100 });
        await env.ApplyAsync(
            OperationRequest.Create(n.Id, ScopeRef.Global(), J("50")),
            OperationRequest.Create(n.Id, ScopeRef.Tenant(env.T1.Id), J("60")),
            OperationRequest.Create(n.Id, ScopeRef.Application(env.A1.Id), J("5")));
        var before = await env.FingerprintAsync();
        var r = await env.Definitions.UpdateAsync(Env.Admin, n with { Validation = new ValidationRules { Min = 0, Max = 10 } }, n.RowVersion);
        Assert.Equal(FailureKind.Invalid, r.Failure);
        var err = r.Errors.Single(e => e.Code == "values_invalid");
        Assert.StartsWith("2 stored", err.Message);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task Changing_the_type_is_rejected_when_stored_values_would_fail_and_allowed_when_none_exist()
    {
        var env = await NewEnv();
        var k = await env.DefineAsync("K");
        await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"text\"")));
        Assert.Equal(FailureKind.Invalid, (await env.Definitions.UpdateAsync(Env.Admin, k with { ValueType = ValueType.Number }, k.RowVersion)).Failure);
        var empty = await env.DefineAsync("Empty");
        Assert.True((await env.Definitions.UpdateAsync(Env.Admin, empty with { ValueType = ValueType.Number }, empty.RowVersion)).Succeeded);
    }

    [Fact]
    public async Task Update_and_retire_require_the_current_version_and_record_history()
    {
        var env = await NewEnv();
        var k = await env.DefineAsync("K");
        var stale = await env.Definitions.UpdateAsync(Env.Admin, k with { UserEditable = false }, k.RowVersion - 1);
        Assert.Equal(FailureKind.Conflict, stale.Failure);
        var updated = (await env.Definitions.UpdateAsync(Env.Admin, k with { UserEditable = false }, k.RowVersion)).Value!;
        Assert.False(updated.UserEditable);
        Assert.True(updated.RowVersion > k.RowVersion);
        var retired = (await env.Definitions.RetireAsync(Env.Admin, k.Id, updated.RowVersion)).Value!;
        Assert.True(retired.IsRetired);

        await using var read = await env.Store.BeginReadAsync();
        var history = await read.Reader.ListChangeSetsAsync(k.Id, 10);
        Assert.Equal(3, history.Count);   // create, update, retire
        Assert.All(history, h => Assert.Equal(OperationTarget.Definition, h.Operations.Single().Target));
    }

    [Fact]
    public async Task Retired_keys_reject_new_values_but_allow_delete()
    {
        var env = await NewEnv();
        var k = await env.DefineAsync("K");
        await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"x\"")));
        var cur = await env.Definitions.RetireAsync(Env.Admin, k.Id, k.RowVersion);
        var create = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(k.Id, ScopeRef.Tenant(env.T1.Id), J("\"y\""))]));
        Assert.Equal("retired_key", create.Errors.Single().Code);
        var row = (await env.GetAsync(k, ScopeRef.Global()))!;
        Assert.True((await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Delete(k.Id, ScopeRef.Global(), row.RowVersion)]))).Succeeded);
        Assert.True(cur.Succeeded);
    }

    [Fact]
    public async Task Invalid_definitions_are_rejected()
    {
        var env = await NewEnv();
        var r = await env.Definitions.CreateAsync(Env.Admin, Def("n", ValueType.Number, new ValidationRules { Min = 9, Max = 1 }));
        Assert.Equal(FailureKind.Invalid, r.Failure);
    }

    [Fact]
    public void Scope_combinations_are_enforced_by_the_factory()
    {
        var id = Guid.NewGuid();
        Assert.Null(ScopeRef.TryCreate(ScopeKind.Pair, id, null));
        Assert.Null(ScopeRef.TryCreate(ScopeKind.Tenant, id, id));
        Assert.Null(ScopeRef.TryCreate(ScopeKind.Global, id, null));
        Assert.Null(ScopeRef.TryCreate(ScopeKind.Application, null, null));
        Assert.NotNull(ScopeRef.TryCreate(ScopeKind.Pair, id, id));
        Assert.NotNull(ScopeRef.TryCreate(ScopeKind.Global, null, null));
    }
}
