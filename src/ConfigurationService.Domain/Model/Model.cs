using System.Text.Json.Nodes;

namespace ConfigurationService.Domain.Model;

public enum ValueType { Text, Number, Boolean, List, Json }

/// <summary>Scope kinds; the numeric value is the precedence (lower wins).</summary>
public enum ScopeKind { Pair = 1, Tenant = 2, Application = 3, Global = 4 }

/// <summary>Identifies where a value lives. Constructed only through the factory methods, which enforce valid combinations.</summary>
public readonly record struct ScopeRef
{
    public ScopeKind Kind { get; }
    public Guid? TenantId { get; }
    public Guid? ApplicationId { get; }

    private ScopeRef(ScopeKind kind, Guid? tenantId, Guid? applicationId)
    {
        Kind = kind; TenantId = tenantId; ApplicationId = applicationId;
    }

    public static ScopeRef Pair(Guid applicationId, Guid tenantId) => new(ScopeKind.Pair, tenantId, applicationId);
    public static ScopeRef Tenant(Guid tenantId) => new(ScopeKind.Tenant, tenantId, null);
    public static ScopeRef Application(Guid applicationId) => new(ScopeKind.Application, null, applicationId);
    public static ScopeRef Global() => new(ScopeKind.Global, null, null);

    /// <summary>Validates a (kind, tenant, application) tuple coming from outside; returns null when the combination is invalid.</summary>
    public static ScopeRef? TryCreate(ScopeKind kind, Guid? tenantId, Guid? applicationId) => kind switch
    {
        ScopeKind.Pair when tenantId is { } t && applicationId is { } a => Pair(a, t),
        ScopeKind.Tenant when tenantId is { } t && applicationId is null => Tenant(t),
        ScopeKind.Application when applicationId is { } a && tenantId is null => Application(a),
        ScopeKind.Global when tenantId is null && applicationId is null => Global(),
        _ => null,
    };
}

public sealed record ValidationRules
{
    public bool Required { get; init; }
    /// <summary>A stored JSON null is legal only when true (ADR-0001).</summary>
    public bool Nullable { get; init; }
    /// <summary>Number: numeric bound. Lists: applies to each element when the element type is number.</summary>
    public decimal? Min { get; init; }
    public decimal? Max { get; init; }
    /// <summary>Text: length in characters. List: item count.</summary>
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    /// <summary>Allowed values (text, number, boolean; for lists each element must be one of them).</summary>
    public IReadOnlyList<JsonNode>? AllowedChoices { get; init; }
    /// <summary>JSON Schema 2020-12 document as text (type json only). Local $ref only.</summary>
    public string? JsonSchema { get; init; }
}

public sealed record KeyDefinition
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required ValueType ValueType { get; init; }
    /// <summary>Element type for lists (Text, Number or Boolean).</summary>
    public ValueType? ElementType { get; init; }
    public ValidationRules Validation { get; init; } = new();
    public bool UserEditable { get; init; }
    public DateTime? RetiredUtc { get; init; }
    /// <summary>The configuration revision of the write that last changed this definition.</summary>
    public long RowVersion { get; init; }
    public bool IsRetired => RetiredUtc is not null;
}

public sealed record ScopedValue
{
    public required Guid Id { get; init; }
    public required Guid DefinitionId { get; init; }
    public required ScopeRef Scope { get; init; }
    /// <summary>Stored value; a null node is a stored JSON null (absence is the lack of a row, see <see cref="IsJsonNull"/>).</summary>
    public JsonNode? Value { get; init; }
    /// <summary>The configuration revision of the write that last changed this row.</summary>
    public long RowVersion { get; init; }
    public DateTime UpdatedUtc { get; init; }
    public string UpdatedBy { get; init; } = "";
    public bool IsJsonNull => Value is null;
}

public sealed record EffectiveValue(Guid DefinitionId, string Name, ValueType ValueType, JsonNode? Value, ScopeKind SourceScope, long RowVersion);

public readonly record struct Revision(Guid Epoch, long Number);

public sealed record Snapshot(Revision Revision, IReadOnlyList<EffectiveValue> Values);

public enum GrantRoleType { Realm, Client }

public sealed record SharedGrant
{
    public required Guid Id { get; init; }
    public required Guid DefinitionId { get; init; }
    /// <summary>Tenant, Application or Global only.</summary>
    public required ScopeRef Scope { get; init; }
    public required GrantRoleType RoleType { get; init; }
    public string? RoleClientId { get; init; }
    public required string RoleName { get; init; }
}

/// <summary>
/// Who owns a registry row. <c>Manual</c> rows are administrator-managed and are never overwritten or deactivated by the Keycloak sync;
/// <c>Sync</c> rows were created by the sync (or predate the admin registry). A manual edit adopts a sync row (it becomes manual).
/// </summary>
public enum RegistrySource { Sync, Manual }

/// <summary><c>RowVersion</c> is the configuration revision of the write that last changed the row (the If-Match version of the admin routes).</summary>
public sealed record Tenant(Guid Id, Guid KeycloakOrgId, string Alias, string DisplayName, bool Active, long RowVersion = 0, RegistrySource Source = RegistrySource.Sync);
public sealed record Application(Guid Id, string KeycloakClientId, string DisplayName, bool Active, long RowVersion = 0, RegistrySource Source = RegistrySource.Sync);
public sealed record ServiceAccount(Guid Id, string KeycloakClientId, Guid ApplicationId, Guid TenantId, bool Active, long RowVersion = 0, RegistrySource Source = RegistrySource.Sync);

public enum RegistryEntity { Tenant, Application, ServiceAccount }
public enum RegistryOp { Create, Update, Deactivate, Activate }

/// <summary>
/// An immutable audit record of one registry change (admin routes and the sync). Before/after hold the row as JSON (identifiers and labels only:
/// no secrets, no configuration values). <c>Id</c> is assigned by the store.
/// </summary>
public sealed record RegistryChange
{
    public long Id { get; init; }
    public required long Revision { get; init; }
    public required RegistryEntity Entity { get; init; }
    public required Guid EntityId { get; init; }
    public required RegistryOp Op { get; init; }
    public required string ActorSub { get; init; }
    public string ActorDisplay { get; init; } = "";
    public required DateTime CreatedUtc { get; init; }
    public required RegistrySource Source { get; init; }
    public JsonNode? Before { get; init; }
    public JsonNode? After { get; init; }
}

public enum ChangeSetKind { Edit, Rollback }
public enum RollbackMode { Key, Group }
public enum OperationTarget { Value, Definition, Grant }
public enum OperationKind { Create, Update, Delete }

/// <summary>An immutable record of one mutation. Before/after hold the JSON of the value (or definition) when it exists.</summary>
public sealed record ChangeOperation
{
    public long Id { get; init; }
    public required int Ordinal { get; init; }
    public required OperationTarget Target { get; init; }
    public required Guid DefinitionId { get; init; }
    public ScopeRef? Scope { get; init; }
    public required OperationKind Op { get; init; }
    public bool BeforeExists { get; init; }
    public JsonNode? Before { get; init; }
    public bool AfterExists { get; init; }
    public JsonNode? After { get; init; }
    public long? SourceOperationId { get; init; }
}

public sealed record ChangeSet
{
    public required Guid Id { get; init; }
    public required long Revision { get; init; }
    public required string ActorSub { get; init; }
    public string ActorDisplay { get; init; } = "";
    public required DateTime CreatedUtc { get; init; }
    public ChangeSetKind Kind { get; init; }
    public string? Note { get; init; }
    public Guid? RollbackOfChangeSetId { get; init; }
    public RollbackMode? RollbackMode { get; init; }
    public IReadOnlyList<ChangeOperation> Operations { get; init; } = [];
}
