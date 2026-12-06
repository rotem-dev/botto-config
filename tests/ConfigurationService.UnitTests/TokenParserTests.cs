using ConfigurationService.Api.Auth;
using ConfigurationService.Domain.Access;
using ConfigurationService.Domain.Model;
using ConfigurationService.TestSupport;

namespace ConfigurationService.UnitTests;

/// <summary>Claim parsing and principal construction (ADR-0002): missing, ambiguous, duplicate and malformed claims never grant anything.</summary>
public sealed class TokenParserTests
{
    private static readonly AuthOptions Options = new() { Authority = "https://idp/realms/x", Audience = "configuration-api" };
    private static readonly Guid OrgA = Guid.NewGuid(), OrgB = Guid.NewGuid();

    private static string T1Org = "", T2Org = "";
    private static string Fill(string json) => json.Replace("@OrgA@", OrgA.ToString()).Replace("@OrgB@", OrgB.ToString()).Replace("@Scope@", "\"scope\":\"configuration-api\"")
        .Replace("@T1Org@", T1Org).Replace("@T2Org@", T2Org);
    private static ParsedToken Parse(string json) => TokenParser.Parse(Fill(json), Options);

    [Fact]
    public void A_well_formed_token_is_read_with_scope_roles_and_organizations()
    {
        var t = Parse("""
        {"sub":"u1","scope":"openid configuration-api","preferred_username":"alice","azp":"ui","exp":4102444800,
         "realm_access":{"roles":["r1"]},
         "resource_access":{"configuration-api":{"roles":["platform-admin"]},"shared":{"roles":["g"]}},
         "organization":{"acme":{"id":"@OrgA@","resource_access":{"billing":{"roles":["configuration-editor"]}}}}}
        """);
        Assert.Null(t.Denial);
        Assert.True(t.HasRequiredScope);
        Assert.Equal("alice", t.Display);
        Assert.Contains(new RoleRef(GrantRoleType.Realm, null, "r1"), t.TopLevelRoles);
        Assert.Contains(new RoleRef(GrantRoleType.Client, "configuration-api", "platform-admin"), t.TopLevelRoles);
        var org = Assert.Single(t.Organizations);
        Assert.Equal(("acme", OrgA), (org.Alias, org.Id));
        Assert.Contains("configuration-editor", org.ClientRoles["billing"]);
        Assert.NotNull(t.Expires);
    }

    [Theory]
    [InlineData("""{"sub":"a","sub":"b","scope":"configuration-api"}""", "duplicate_claim")]
    [InlineData("""{"sub":"a","scope":"configuration-api","organization":{},"organization":{}}""", "duplicate_claim")]
    [InlineData("""{"sub":"a","resource_access":{},"resource_access":{}}""", "duplicate_claim")]
    [InlineData("""{"scope":"configuration-api"}""", "missing_subject")]
    [InlineData("""{"sub":"","scope":"configuration-api"}""", "missing_subject")]
    [InlineData("""{"sub":"a","azp":"x","client_id":"y"}""", "ambiguous_client_id")]
    [InlineData("""{"sub":"a","azp":42}""", "malformed_client_id")]
    [InlineData("""[1,2]""", "malformed_token")]
    [InlineData("""not json""", "malformed_token")]
    public void Unusable_tokens_are_denied_with_a_coarse_reason(string json, string reason) => Assert.Equal(reason, Parse(json).Denial);

    [Fact]
    public void Scope_is_required_by_name_and_accepts_string_or_array_forms()
    {
        Assert.False(Parse("""{"sub":"a"}""").HasRequiredScope);
        Assert.False(Parse("""{"sub":"a","scope":"configuration-apix openid"}""").HasRequiredScope);
        Assert.True(Parse("""{"sub":"a","scope":["openid","configuration-api"]}""").HasRequiredScope);
        Assert.False(Parse("""{"sub":"a","scope":7}""").HasRequiredScope);
    }

    [Fact]
    public void Wrong_shaped_role_containers_grant_nothing()
    {
        Assert.Empty(Parse("""{"sub":"a","resource_access":{"configuration-api":{"roles":"platform-admin"}}}""").TopLevelRoles);
        Assert.Empty(Parse("""{"sub":"a","resource_access":{"configuration-api":{"roles":[1]}}}""").TopLevelRoles);
        Assert.Empty(Parse("""{"sub":"a","resource_access":{"c":{"roles":["x"]},"c":{"roles":["y"]}}}""").TopLevelRoles);   // duplicate client keys: ambiguous
        Assert.Empty(Parse("""{"sub":"a","realm_access":["x"]}""").TopLevelRoles);
        Assert.Empty(Parse("""{"sub":"a","realm_access":{"roles":["x"],"roles":["y"]}}""").TopLevelRoles);
    }

    [Fact]
    public void Organization_claim_deny_rules()
    {
        // absent, not an object, entry without id, id not a guid: no organization
        Assert.Empty(Parse("""{"sub":"a"}""").Organizations);
        Assert.Empty(Parse("""{"sub":"a","organization":["acme"]}""").Organizations);
        Assert.Empty(Parse("""{"sub":"a","organization":{"acme":{}}}""").Organizations);
        Assert.Empty(Parse("""{"sub":"a","organization":{"acme":{"id":"nope"}}}""").Organizations);
        Assert.Empty(Parse("""{"sub":"a","organization":{"acme":"x"}}""").Organizations);
        // duplicate alias keys, and two entries claiming the same id: ambiguous, nothing is trusted
        Assert.Empty(Parse("""{"sub":"a","organization":{"acme":{"id":"@OrgA@"},"acme":{"id":"@OrgB@"}}}""").Organizations);
        Assert.Empty(Parse("""{"sub":"a","organization":{"acme":{"id":"@OrgA@"},"beta":{"id":"@OrgA@"}}}""").Organizations);
        // one bad entry does not poison another independent organization
        var mixed = Parse("""{"sub":"a","organization":{"bad":{"id":"nope"},"acme":{"id":"@OrgA@"}}}""");
        Assert.Equal("acme", Assert.Single(mixed.Organizations).Alias);
    }

    [Fact]
    public void Organization_roles_of_the_wrong_shape_are_ignored_for_that_organization_only()
    {
        var t = Parse("""
        {"sub":"a","organization":{
          "acme":{"id":"@OrgA@","resource_access":{"billing":{"roles":"configuration-editor"}}},
          "beta":{"id":"@OrgB@","resource_access":{"billing":{"roles":["configuration-editor"]}}}}}
        """);
        Assert.Empty(t.Organizations.Single(o => o.Alias == "acme").ClientRoles);
        Assert.Contains("configuration-editor", t.Organizations.Single(o => o.Alias == "beta").ClientRoles["billing"]);
    }

    [Fact]
    public async Task Principal_factory_applies_the_policy_order_consumer_administrator_pair_editor_shared_editor()
    {
        var store = new InMemoryStore();
        var env = new Env(store, store, store);
        await env.SeedRegistryAsync();
        var account = new ServiceAccount(Guid.NewGuid(), "sa-1", env.A1.Id, env.T1.Id, true);
        var def = await env.DefineAsync("Grant.Key");
        await using (var uow = await store.BeginWriteAsync())
        {
            await uow.Repository.UpsertServiceAccountAsync(account);
            await uow.Repository.AddGrantAsync(new SharedGrant { Id = Guid.NewGuid(), DefinitionId = def.Id, Scope = ScopeRef.Global(), RoleType = GrantRoleType.Client, RoleClientId = "shared", RoleName = "g" });
            await uow.CommitAsync();
        }

        PrincipalFactory Factory(bool orgs) => new(store, Options, new AuthorizationOptions { OrganizationClaimsEnabled = orgs });
        async Task<AuthResult> Build(string json, bool orgs = true) => await Factory(orgs).BuildAsync(Parse(json));
        T1Org = env.T1.KeycloakOrgId.ToString(); T2Org = env.T2.KeycloakOrgId.ToString();

        var consumer = await Build("""{"sub":"s","azp":"sa-1",@Scope@}""");
        Assert.Equal(PrincipalKind.Consumer, consumer.Principal!.Kind);
        Assert.Equal(new PairRef(env.A1.Id, env.T1.Id), consumer.Principal.ConsumerPair);
        Assert.Equal("ambiguous_subject", (await Build("""{"sub":"s","azp":"sa-1","sid":"x",@Scope@}""")).Denial);
        Assert.Equal("missing_scope", (await Build("""{"sub":"s","azp":"sa-1"}""")).Denial);

        // a consumer's roles are irrelevant: it can never become an administrator
        var sneaky = await Build("""{"sub":"s","azp":"sa-1",@Scope@,"resource_access":{"configuration-api":{"roles":["platform-admin"]}}}""");
        Assert.Equal(PrincipalKind.Consumer, sneaky.Principal!.Kind);

        var admin = await Build("""{"sub":"s","sid":"x",@Scope@,"resource_access":{"configuration-api":{"roles":["platform-admin"]}}}""");
        Assert.Equal(PrincipalKind.Administrator, admin.Principal!.Kind);
        Assert.True(admin.Principal.Access.Unrestricted);

        var orgToken = """{"sub":"s","sid":"x",@Scope@,"organization":{"t1":{"id":"@T1Org@","resource_access":{"app1":{"roles":["configuration-editor"]}}}}}""";
        var editor = await Build(orgToken);
        Assert.Equal(PrincipalKind.Editor, editor.Principal!.Kind);
        Assert.Equal([new PairRef(env.A1.Id, env.T1.Id)], editor.Principal.Access.Pairs);
        Assert.Equal(PrincipalKind.None, (await Build(orgToken, orgs: false)).Principal!.Kind);   // switch off: no tenant privilege from organization claims

        // the editor role in a tenant where the pair has no active service account (not in the registry) grants nothing
        var noPair = """{"sub":"s","sid":"x",@Scope@,"organization":{"t2":{"id":"@T2Org@","resource_access":{"app1":{"roles":["configuration-editor"]}}}}}""";
        Assert.Equal(PrincipalKind.None, (await Build(noPair)).Principal!.Kind);

        var shared = await Build("""{"sub":"s","sid":"x",@Scope@,"resource_access":{"shared":{"roles":["g"]}}}""", orgs: false);   // works with the organization switch off
        Assert.Equal(PrincipalKind.Editor, shared.Principal!.Kind);
        Assert.Equal([new ScopeGrant(def.Id, ScopeRef.Global())], shared.Principal.Access.Grants);
        Assert.Equal(PrincipalKind.None, (await Build("""{"sub":"s","sid":"x",@Scope@,"resource_access":{"shared":{"roles":["other"]}}}""")).Principal!.Kind);
        Assert.Equal(PrincipalKind.None, (await Build("""{"sub":"s","sid":"x",@Scope@,"realm_access":{"roles":["g"]}}""")).Principal!.Kind);   // realm role is a different reference
    }
}
