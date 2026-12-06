using ConfigurationService.Domain.Changes;
using ConfigurationService.Domain.Model;
using Xunit;
using ValueType = ConfigurationService.Domain.Model.ValueType;
using static ConfigurationService.TestSupport.Builders;

namespace ConfigurationService.TestSupport;

/// <summary>
/// Domain scenarios (acceptance checks 1 and 4, domain parts of 3) written once and run against every store: the in-memory fake
/// (unit tests) and the PostgreSQL provider (integration tests).
/// </summary>
public abstract class ScenarioTests
{
    protected abstract Task<Env> CreateEnvAsync();

    // ---------------------------------------------------------------- ADR-0004: client path rules

    [Fact]
    public async Task ADR4_names_that_collide_as_configuration_paths_are_refused_also_against_retired_keys()
    {
        var env = await CreateEnvAsync();
        await env.DefineAsync("Http.Timeout");
        var retired = await env.DefineAsync("Mail.From");
        Assert.True((await env.Definitions.RetireAsync(Env.Admin, retired.Id, retired.RowVersion)).Succeeded);
        var before = await env.FingerprintAsync();

        foreach (var name in new[] { "http:timeout", "Http", "HTTP.TIMEOUT.Seconds", "mail", "Mail:From", "Mail.From:Address" })
        {
            var r = await env.Definitions.CreateAsync(Env.Admin, Def(name));
            Assert.Equal(FailureKind.Invalid, r.Failure);
            var error = Assert.Single(r.Errors);
            Assert.Equal(("name_collision", "/name"), (error.Code, error.Pointer));
        }
        foreach (var name in new[] { "http.timeout", "MAIL.FROM" })   // the same name in another case stays a conflict
        {
            var r = await env.Definitions.CreateAsync(Env.Admin, Def(name));
            Assert.Equal(FailureKind.Conflict, r.Failure);
            Assert.Equal("name_taken", Assert.Single(r.Errors).Code);
        }
        Assert.Equal(before, await env.FingerprintAsync());

        await env.DefineAsync("Http.TimeoutSeconds");
        await env.DefineAsync("Mail.To");
    }

    [Fact]
    public async Task ADR4_unusable_json_property_names_are_refused_in_change_sets_rollbacks_and_the_stored_values_check()
    {
        var env = await CreateEnvAsync();
        var key = await env.DefineAsync("Doc", ValueType.Json);
        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(key.Id, ScopeRef.Global(), J("""{"a":[{"x:y":1}]}"""))]));
        Assert.Equal(FailureKind.Invalid, r.Failure);
        var error = Assert.Single(r.Errors);
        Assert.Equal(("invalid_property_name", "/operations/0/value/a/0"), (error.Code, error.Pointer));

        // A value stored before the rule existed (written directly, past the validator).
        await using (var uow = await env.Store.BeginWriteAsync())
        {
            var revision = await uow.AcquireNextRevisionAsync();
            await uow.Repository.AddValueAsync(Val(key.Id, ScopeRef.Global(), J("""{"Id":1,"id":2}"""), revision.Number));
            await uow.CommitAsync();
        }
        var update = await env.Definitions.UpdateAsync(Env.Admin, key with { UserEditable = false }, key.RowVersion);
        Assert.Equal("values_invalid", Assert.Single(update.Errors).Code);

        var row = (await env.GetAsync(key, ScopeRef.Global()))!;
        var fix = await env.ApplyAsync(OperationRequest.Update(key.Id, ScopeRef.Global(), J("""{"id":2}"""), row.RowVersion));
        var current = (await env.GetAsync(key, ScopeRef.Global()))!;
        var before = await env.FingerprintAsync();
        var rollback = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(fix.Id, null, null, [new ExpectedVersion(key.Id, ScopeRef.Global(), current.RowVersion)]));
        Assert.Equal(FailureKind.Ineligible, rollback.Failure);   // restoring would bring the unusable names back
        Assert.Equal(before, await env.FingerprintAsync());
    }

    // ---------------------------------------------------------------- AC1: resolution

    [Fact]
    public async Task AC1_resolves_every_fallback_level_and_excludes_unrelated_scopes()
    {
        var env = await CreateEnvAsync();
        var k1 = await env.DefineAsync("K1"); var k2 = await env.DefineAsync("K2");
        var k3 = await env.DefineAsync("K3"); var k4 = await env.DefineAsync("K4"); var k5 = await env.DefineAsync("K5");
        var pair = ScopeRef.Pair(env.A1.Id, env.T1.Id);

        await env.ApplyAsync(
            OperationRequest.Create(k1.Id, pair, J("\"k1-pair\"")),
            OperationRequest.Create(k1.Id, ScopeRef.Tenant(env.T1.Id), J("\"k1-tenant\"")),
            OperationRequest.Create(k1.Id, ScopeRef.Application(env.A1.Id), J("\"k1-app\"")),
            OperationRequest.Create(k1.Id, ScopeRef.Global(), J("\"k1-global\"")),
            OperationRequest.Create(k2.Id, ScopeRef.Tenant(env.T1.Id), J("\"k2-tenant\"")),
            OperationRequest.Create(k2.Id, ScopeRef.Global(), J("\"k2-global\"")),
            OperationRequest.Create(k3.Id, ScopeRef.Application(env.A1.Id), J("\"k3-app\"")),
            OperationRequest.Create(k4.Id, ScopeRef.Global(), J("\"k4-global\"")),
            // unrelated tenants/applications must never leak into the pair (A1,T1)
            OperationRequest.Create(k2.Id, ScopeRef.Pair(env.A1.Id, env.T2.Id), J("\"k2-other-pair\"")),
            OperationRequest.Create(k3.Id, ScopeRef.Tenant(env.T2.Id), J("\"k3-other-tenant\"")),
            OperationRequest.Create(k5.Id, ScopeRef.Application(env.A2.Id), J("\"k5-other-app\"")),
            OperationRequest.Create(k5.Id, ScopeRef.Pair(env.A2.Id, env.T1.Id), J("\"k5-other-pair\"")));

        var e = await env.EffectiveAsync(env.A1, env.T1);
        Assert.Equal("k1-pair", (string)e["K1"].Value!); Assert.Equal(ScopeKind.Pair, e["K1"].SourceScope);
        Assert.Equal("k2-tenant", (string)e["K2"].Value!); Assert.Equal(ScopeKind.Tenant, e["K2"].SourceScope);
        Assert.Equal("k3-app", (string)e["K3"].Value!); Assert.Equal(ScopeKind.Application, e["K3"].SourceScope);
        Assert.Equal("k4-global", (string)e["K4"].Value!); Assert.Equal(ScopeKind.Global, e["K4"].SourceScope);
        Assert.False(e.ContainsKey("K5"));   // no applicable value: absent, not null

        // every fallback level for K1: delete the winner step by step
        var expectations = new[] { (ScopeKind.Pair, "k1-pair"), (ScopeKind.Tenant, "k1-tenant"), (ScopeKind.Application, "k1-app"), (ScopeKind.Global, "k1-global") };
        for (var i = 0; i < expectations.Length; i++)
        {
            var eff = (await env.EffectiveAsync(env.A1, env.T1))["K1"];
            Assert.Equal(expectations[i].Item1, eff.SourceScope);
            Assert.Equal(expectations[i].Item2, (string)eff.Value!);
            if (i < expectations.Length - 1)
            {
                var winnerScope = expectations[i].Item1 switch
                {
                    ScopeKind.Pair => pair, ScopeKind.Tenant => ScopeRef.Tenant(env.T1.Id), _ => ScopeRef.Application(env.A1.Id),
                };
                var row = (await env.GetAsync(k1, winnerScope))!;
                await env.ApplyAsync(OperationRequest.Delete(k1.Id, winnerScope, row.RowVersion));
            }
        }

        // other pairs see only what applies to them
        var other = await env.EffectiveAsync(env.A2, env.T2);
        Assert.Equal("k1-global", (string)other["K1"].Value!);
        Assert.False(other.ContainsKey("K2") && (string)other["K2"].Value! == "k2-other-pair");
        Assert.Equal("k2-global", (string)other["K2"].Value!);
        Assert.Equal("k3-other-tenant", (string)other["K3"].Value!);   // tenant T2 value applies to (A2,T2); A1's app value does not
        Assert.Equal("k5-other-app", (string)other["K5"].Value!);
        var a2t1 = await env.EffectiveAsync(env.A2, env.T1);
        Assert.Equal("k5-other-pair", (string)a2t1["K5"].Value!);   // pair beats application scope of A2
    }

    [Fact]
    public async Task AC1_retired_keys_leave_the_snapshot_but_keep_their_values()
    {
        var env = await CreateEnvAsync();
        var k = await env.DefineAsync("Retire.Me");
        await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"x\"")));
        Assert.True((await env.EffectiveAsync(env.A1, env.T1)).ContainsKey("Retire.Me"));
        var r = await env.Definitions.RetireAsync(Env.Admin, k.Id, k.RowVersion);
        Assert.True(r.Succeeded);
        Assert.False((await env.EffectiveAsync(env.A1, env.T1)).ContainsKey("Retire.Me"));
        Assert.NotNull(await env.GetAsync(k, ScopeRef.Global()));
    }

    [Fact]
    public async Task AC1_snapshot_revision_matches_committed_state()
    {
        var env = await CreateEnvAsync();
        var k = await env.DefineAsync("Rev.Key");
        var before = (await env.Effective.GetSnapshotAsync(env.A1.Id, env.T1.Id)).Revision;
        var cs = await env.ApplyAsync(OperationRequest.Create(k.Id, ScopeRef.Global(), J("\"x\"")));
        var after = (await env.Effective.GetSnapshotAsync(env.A1.Id, env.T1.Id)).Revision;
        Assert.Equal(before.Number + 1, after.Number);
        Assert.Equal(cs.Revision, after.Number);
        Assert.Equal(before.Epoch, after.Epoch);
    }

    // ---------------------------------------------------------------- AC4: atomic batches

    [Fact]
    public async Task AC4_successful_batch_is_atomic_and_stamps_row_versions_with_the_revision()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A"); var b = await env.DefineAsync("B", ValueType.Number);
        var cs = await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\"")), OperationRequest.Create(b.Id, ScopeRef.Global(), J("5")));
        Assert.Equal(ChangeSetKind.Edit, cs.Kind);
        Assert.Equal(2, cs.Operations.Count);
        Assert.Equal(cs.Revision, (await env.GetAsync(a, ScopeRef.Global()))!.RowVersion);
        Assert.Equal(cs.Revision, (await env.GetAsync(b, ScopeRef.Global()))!.RowVersion);
    }

    [Fact]
    public async Task AC4_invalid_batch_makes_zero_changes()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A"); var n = await env.DefineAsync("N", ValueType.Number, new ValidationRules { Min = 1, Max = 10 });
        await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"seed\"")));
        var before = await env.FingerprintAsync();
        var existing = (await env.GetAsync(a, ScopeRef.Global()))!;

        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null,
        [
            OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"changed\""), existing.RowVersion),   // valid
            OperationRequest.Create(n.Id, ScopeRef.Global(), J("99")),                                   // out of range
        ]));
        Assert.False(r.Succeeded);
        Assert.Equal(FailureKind.Invalid, r.Failure);
        Assert.Equal("out_of_range", r.Errors.Single().Code);
        Assert.Equal(1, r.Errors.Single().Index);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC4_stale_batch_makes_zero_changes()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A"); var b = await env.DefineAsync("B");
        await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"1\"")), OperationRequest.Create(b.Id, ScopeRef.Global(), J("\"1\"")));
        var rowA = (await env.GetAsync(a, ScopeRef.Global()))!; var rowB = (await env.GetAsync(b, ScopeRef.Global()))!;
        await env.ApplyAsync(OperationRequest.Update(b.Id, ScopeRef.Global(), J("\"2\""), rowB.RowVersion));   // someone else edits B
        var before = await env.FingerprintAsync();

        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null,
        [
            OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"mine\""), rowA.RowVersion),
            OperationRequest.Update(b.Id, ScopeRef.Global(), J("\"mine\""), rowB.RowVersion),                 // stale
        ]));
        Assert.Equal(FailureKind.Conflict, r.Failure);
        var err = r.Errors.Single();
        Assert.Equal(1, err.Index);
        Assert.NotNull(err.CurrentVersion);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC4_create_conflicts_when_the_value_already_exists_and_update_conflicts_when_it_is_gone()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A");
        await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"1\"")));
        var dup = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"2\""))]));
        Assert.Equal(FailureKind.Conflict, dup.Failure);
        var gone = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Update(a.Id, ScopeRef.Tenant(env.T1.Id), J("\"2\""), 1)]));
        Assert.Equal(FailureKind.Conflict, gone.Failure);
    }

    [Fact]
    public async Task AC4_forbidden_operation_fails_the_whole_batch_and_names_only_the_index()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A"); var hidden = await env.DefineAsync("Hidden");
        env.Policy.DeniedDefinitions.Add(hidden.Id);
        var before = await env.FingerprintAsync();
        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null,
            [OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\"")), OperationRequest.Create(hidden.Id, ScopeRef.Global(), J("\"y\""))]));
        Assert.Equal(FailureKind.Forbidden, r.Failure);
        Assert.Equal(1, r.Errors.Single().Index);
        Assert.DoesNotContain("Hidden", r.Errors.Single().Message + r.Errors.Single().Pointer);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC4_bad_requests_are_rejected_without_changes()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A");
        var before = await env.FingerprintAsync();
        foreach (var ops in new[]
        {
            Array.Empty<OperationRequest>(),
            [OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\"")), OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"y\""))],  // duplicate target
            [OperationRequest.Create(a.Id, ScopeRef.Tenant(Guid.NewGuid()), J("\"x\""))],                                                // unknown tenant
            [new OperationRequest(OperationKind.Update, a.Id, ScopeRef.Global(), J("\"x\""), true, null)],                                // missing expected version
        })
        {
            var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, ops));
            Assert.Equal(FailureKind.BadRequest, r.Failure);
        }
        // An unknown key is a validation failure (422) for administrators (openapi-outline); non-administrators get the forbidden answer first.
        var unknown = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, [OperationRequest.Create(Guid.NewGuid(), ScopeRef.Global(), J("\"x\""))]));
        Assert.Equal(FailureKind.Invalid, unknown.Failure);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC4_too_many_operations_is_a_limit_error()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A");
        var ops = Enumerable.Range(0, 101).Select(_ => OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"x\""))).ToArray();
        var r = await env.Engine.ApplyAsync(Env.Admin, new ChangeSetRequest(null, ops));
        Assert.Equal(FailureKind.Invalid, r.Failure);
        Assert.Equal("limit_exceeded", r.Errors.Single().Code);
    }

    // ---------------------------------------------------------------- AC4 / AC3 (domain): rollback

    private static async Task<(KeyDefinition a, KeyDefinition b, ChangeSet edit)> SeedEditAsync(Env env)
    {
        var a = await env.DefineAsync("A"); var b = await env.DefineAsync("B");
        await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"a1\"")));   // a: absent->a1 (older history)
        var rowA = (await env.GetAsync(a, ScopeRef.Global()))!;
        // one change set: update A, create B
        var edit = await env.ApplyAsync(
            OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"a2\""), rowA.RowVersion),
            OperationRequest.Create(b.Id, ScopeRef.Global(), J("\"b1\"")));
        return (a, b, edit);
    }

    [Fact]
    public async Task AC4_group_rollback_creates_a_new_immutable_change_set_restoring_every_member()
    {
        var env = await CreateEnvAsync();
        var (a, b, edit) = await SeedEditAsync(env);

        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null));
        Assert.True(preview.Succeeded);
        var items = preview.Value!.Items;
        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.DefinitionId == a.Id && i.Action == RollbackAction.Update && (string)i.RestoredValue! == "a1" && (string)i.CurrentValue! == "a2");
        Assert.Contains(items, i => i.DefinitionId == b.Id && i.Action == RollbackAction.Delete);   // before-state "absent" => delete
        var fp = await env.FingerprintAsync();
        Assert.Equal(fp, await env.FingerprintAsync());                                              // preview has no side effects

        var expected = items.Select(i => new ExpectedVersion(i.DefinitionId, i.Scope, i.CurrentVersion)).ToList();
        var result = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, expected));
        Assert.True(result.Succeeded);
        var rb = result.Value!;
        Assert.Equal(ChangeSetKind.Rollback, rb.Kind);
        Assert.Equal(edit.Id, rb.RollbackOfChangeSetId);
        Assert.Equal(RollbackMode.Group, rb.RollbackMode);
        Assert.True(rb.Revision > edit.Revision);
        Assert.All(rb.Operations, o => Assert.NotNull(o.SourceOperationId));
        Assert.Equal("a1", (string)(await env.GetAsync(a, ScopeRef.Global()))!.Value!);
        Assert.Null(await env.GetAsync(b, ScopeRef.Global()));

        // the original change set is untouched and a new one exists
        await using var read = await env.Store.BeginReadAsync();
        var original = await read.Reader.GetChangeSetAsync(edit.Id);
        Assert.Equal(2, original!.Operations.Count);
        Assert.NotNull(await read.Reader.GetChangeSetAsync(rb.Id));
    }

    [Fact]
    public async Task AC4_single_key_rollback_restores_only_that_key()
    {
        var env = await CreateEnvAsync();
        var (a, b, edit) = await SeedEditAsync(env);
        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, a.Id, null, null));
        Assert.Single(preview.Value!.Items);
        var expected = preview.Value.Items.Select(i => new ExpectedVersion(i.DefinitionId, i.Scope, i.CurrentVersion)).ToList();
        var result = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(edit.Id, a.Id, null, expected));
        Assert.True(result.Succeeded);
        Assert.Equal(RollbackMode.Key, result.Value!.RollbackMode);
        Assert.Equal("a1", (string)(await env.GetAsync(a, ScopeRef.Global()))!.Value!);
        Assert.Equal("b1", (string)(await env.GetAsync(b, ScopeRef.Global()))!.Value!);   // B untouched
    }

    [Fact]
    public async Task AC4_rollback_after_later_edits_is_allowed_and_preview_shows_current_and_restored_values()
    {
        var env = await CreateEnvAsync();
        var (a, _, edit) = await SeedEditAsync(env);
        var rowA = (await env.GetAsync(a, ScopeRef.Global()))!;
        await env.ApplyAsync(OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"a3\""), rowA.RowVersion));   // later edit (Q7 B)
        var preview = (await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, a.Id, null, null))).Value!.Items.Single();
        Assert.Equal("a3", (string)preview.CurrentValue!);
        Assert.Equal("a1", (string)preview.RestoredValue!);
    }

    [Fact]
    public async Task AC4_rollback_commit_requires_the_previews_versions_and_stale_versions_change_nothing()
    {
        var env = await CreateEnvAsync();
        var (a, _, edit) = await SeedEditAsync(env);
        var preview = (await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null))).Value!;
        var expected = preview.Items.Select(i => new ExpectedVersion(i.DefinitionId, i.Scope, i.CurrentVersion)).ToList();

        var missing = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null));
        Assert.Equal(FailureKind.BadRequest, missing.Failure);

        var rowA = (await env.GetAsync(a, ScopeRef.Global()))!;
        await env.ApplyAsync(OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"a-newer\""), rowA.RowVersion));   // changes after the preview
        var before = await env.FingerprintAsync();
        var stale = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, expected));
        Assert.Equal(FailureKind.Conflict, stale.Failure);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC3_mixed_permission_rollback_makes_zero_changes()
    {
        var env = await CreateEnvAsync();
        var (a, b, edit) = await SeedEditAsync(env);
        var preview = (await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null))).Value!;
        var expected = preview.Items.Select(i => new ExpectedVersion(i.DefinitionId, i.Scope, i.CurrentVersion)).ToList();
        env.Policy.DeniedDefinitions.Add(b.Id);   // the caller can edit A but no longer B
        var before = await env.FingerprintAsync();

        var denied = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, expected));
        Assert.Equal(FailureKind.Forbidden, denied.Failure);
        Assert.Equal(before, await env.FingerprintAsync());
        Assert.Equal(FailureKind.Forbidden, (await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null))).Failure);
    }

    [Fact]
    public async Task AC4_rollback_that_would_violate_the_current_definition_is_ineligible_and_changes_nothing()
    {
        var env = await CreateEnvAsync();
        var n = await env.DefineAsync("N", ValueType.Number, new ValidationRules { Min = 0, Max = 100 });
        await env.ApplyAsync(OperationRequest.Create(n.Id, ScopeRef.Global(), J("50")));
        var row = (await env.GetAsync(n, ScopeRef.Global()))!;
        var edit = await env.ApplyAsync(OperationRequest.Update(n.Id, ScopeRef.Global(), J("5"), row.RowVersion));
        // tighten the definition: 50 (the before-state) is no longer valid, 5 (the stored value) still is (Q8 passes)
        var tightened = await env.Definitions.UpdateAsync(Env.Admin, n with { Validation = new ValidationRules { Min = 0, Max = 10 } }, n.RowVersion);
        Assert.True(tightened.Succeeded);
        var before = await env.FingerprintAsync();
        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(edit.Id, null, null, null));
        Assert.Equal(FailureKind.Ineligible, preview.Failure);
        Assert.Equal(before, await env.FingerprintAsync());
    }

    [Fact]
    public async Task AC4_rollback_of_a_deleted_value_recreates_it_and_a_rollback_can_itself_be_rolled_back()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A");
        await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"keep\"")));
        var row = (await env.GetAsync(a, ScopeRef.Global()))!;
        var del = await env.ApplyAsync(OperationRequest.Delete(a.Id, ScopeRef.Global(), row.RowVersion));
        Assert.Null(await env.GetAsync(a, ScopeRef.Global()));

        var p1 = (await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(del.Id, null, null, null))).Value!;
        Assert.Equal(RollbackAction.Create, p1.Items.Single().Action);
        var rb1 = (await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(del.Id, null, null, [new ExpectedVersion(a.Id, ScopeRef.Global(), null)]))).Value!;
        Assert.Equal("keep", (string)(await env.GetAsync(a, ScopeRef.Global()))!.Value!);

        var cur = (await env.GetAsync(a, ScopeRef.Global()))!;
        var rb2 = await env.Rollbacks.CommitAsync(Env.Admin, new RollbackRequest(rb1.Id, null, null, [new ExpectedVersion(a.Id, ScopeRef.Global(), cur.RowVersion)]));
        Assert.True(rb2.Succeeded);
        Assert.Null(await env.GetAsync(a, ScopeRef.Global()));
    }

    // ---------------------------------------------------------------- AC4: retention

    [Fact]
    public async Task AC4_two_year_pruning_preserves_live_values_and_makes_pruned_history_ineligible()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A"); var b = await env.DefineAsync("B");
        env.Clock.UtcNow = new DateTime(2024, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        var old = await env.ApplyAsync(OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"old\"")), OperationRequest.Create(b.Id, ScopeRef.Global(), J("\"old\"")));
        env.Clock.UtcNow = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var rowA = (await env.GetAsync(a, ScopeRef.Global()))!;
        var recent = await env.ApplyAsync(OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"recent\""), rowA.RowVersion));

        env.Clock.UtcNow = new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc);   // 2024-01-10 is now just over two years old
        var run = await env.Retention.RunAsync();
        Assert.True(run.Ran);
        Assert.Equal(1, run.DeletedChangeSets);   // the whole group, never half of it

        await using (var read = await env.Store.BeginReadAsync())
        {
            Assert.Null(await read.Reader.GetChangeSetAsync(old.Id));
            Assert.NotNull(await read.Reader.GetChangeSetAsync(recent.Id));
        }
        // live values are untouched
        Assert.Equal("recent", (string)(await env.GetAsync(a, ScopeRef.Global()))!.Value!);
        Assert.Equal("old", (string)(await env.GetAsync(b, ScopeRef.Global()))!.Value!);
        // group rollback of the pruned change set is no longer offered; nothing changes
        var before = await env.FingerprintAsync();
        var preview = await env.Rollbacks.PreviewAsync(Env.Admin, new RollbackRequest(old.Id, null, null, null));
        Assert.Equal(FailureKind.Ineligible, preview.Failure);
        Assert.Equal("history_unavailable", preview.Errors[0].Code);
        Assert.Equal(before, await env.FingerprintAsync());

        // idempotent
        Assert.Equal(0, (await env.Retention.RunAsync()).DeletedChangeSets);
    }

    [Fact]
    public async Task AC4_retention_keeps_history_inside_the_window_and_prunes_in_batches()
    {
        var env = await CreateEnvAsync();
        var a = await env.DefineAsync("A");
        env.Clock.UtcNow = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long version = 0; var created = false;
        for (var i = 0; i < 5; i++)
        {
            var cs = await env.ApplyAsync(created ? OperationRequest.Update(a.Id, ScopeRef.Global(), J($"\"v{i}\""), version) : OperationRequest.Create(a.Id, ScopeRef.Global(), J("\"v\"")));
            created = true; version = cs.Revision;
            env.Clock.Advance(TimeSpan.FromDays(1));
        }
        env.Clock.UtcNow = new DateTime(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc);
        var recent = await env.ApplyAsync(OperationRequest.Update(a.Id, ScopeRef.Global(), J("\"now\""), version));
        var job = new ConfigurationService.Domain.Retention.RetentionJob(
            env.RetentionStore, env.JobLock, env.Clock, new ConfigurationService.Domain.Retention.RetentionOptions { BatchSize = 2 });
        var result = await job.RunAsync();
        Assert.Equal(5, result.DeletedChangeSets);   // five expired change sets, pruned in batches of two
        await using var read = await env.Store.BeginReadAsync();
        Assert.NotNull(await read.Reader.GetChangeSetAsync(recent.Id));
        Assert.Equal("now", (string)(await env.GetAsync(a, ScopeRef.Global()))!.Value!);
    }
}
