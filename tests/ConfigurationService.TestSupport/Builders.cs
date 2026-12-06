using System.Text.Json.Nodes;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using ValueType = ConfigurationService.Domain.Model.ValueType;

namespace ConfigurationService.TestSupport;

public sealed class FakeClock(DateTime start) : IClock
{
    public DateTime UtcNow { get; set; } = start;
    public void Advance(TimeSpan by) => UtcNow += by;
}

public static class Builders
{
    public static KeyDefinition Def(string name, ValueType type = ValueType.Text, ValidationRules? rules = null,
        bool userEditable = true, ValueType? element = null, long version = 0) => new()
    {
        Id = Guid.NewGuid(), Name = name, ValueType = type,
        ElementType = type == ValueType.List ? element ?? ValueType.Text : null,
        Validation = rules ?? new ValidationRules(), UserEditable = userEditable, RowVersion = version,
    };

    public static Tenant NewTenant(string alias) => new(Guid.NewGuid(), Guid.NewGuid(), alias, alias, true);
    public static Application NewApp(string id) => new(Guid.NewGuid(), id, id, true);

    public static ScopedValue Val(Guid definitionId, ScopeRef scope, JsonNode? value, long version = 1) => new()
    {
        Id = Guid.NewGuid(), DefinitionId = definitionId, Scope = scope, Value = value, RowVersion = version,
        UpdatedUtc = DateTime.UtcNow, UpdatedBy = "test",
    };

    public static JsonNode J(string json) => JsonNode.Parse(json)!;
}
