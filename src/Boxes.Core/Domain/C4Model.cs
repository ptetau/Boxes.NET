using System.Collections.Immutable;
using Verifiable.Contracts;

namespace Boxes.Core.Domain;

public readonly record struct ArchitectureError(
    ArchitectureErrorCode Code,
    string Message);

public readonly record struct ContainerMapping(
    AssemblyNameId AssemblyName,
    ProjectPath ProjectPath);

public readonly record struct ComponentMapping(
    ImmutableList<NamespacePrefix> RootNamespaces,
    string? MarkerAttribute);

public readonly record struct ComponentRules(
    bool AllowExternalInfra,
    ImmutableList<ComponentStereotype> AllowedStereotypeTargets);

public readonly record struct C4Component(
    ComponentId Id,
    DisplayName Name,
    ComponentStereotype Stereotype,
    ComponentMapping Mapping,
    ComponentRules Rules);

public readonly record struct C4Container(
    ContainerId Id,
    DisplayName Name,
    string Technology,
    ContainerMapping Mapping,
    ImmutableList<C4Component> Components);

public readonly record struct RelationshipTelemetry(
    NonNegativeCount CallSiteCount,
    ConnascenceLevel ConnascenceLevel,
    bool IsBidirectional,
    UnitInterval GitCoChangeScore);

public readonly record struct C4Relationship(
    RelationshipId Id,
    ComponentId SourceId,
    ComponentId TargetId,
    string Protocol,
    ImmutableList<AllowedSymbolKind> AllowedSymbolKinds,
    RelationshipTelemetry Telemetry)
{
    [Invariant("A C4 relationship must connect two distinct components; self-loops are represented internally, not as cross-component edges.")]
    public bool IsNonSelfEdge() => SourceId != TargetId;
}

public readonly record struct C4System(
    SystemId Id,
    DisplayName Name,
    ImmutableList<C4Container> Containers,
    ImmutableList<C4Relationship> Relationships);

public readonly record struct C4Architecture(
    string Schema,
    SchemaVersion Version,
    C4System System)
{
    public const string DefaultSchemaUri = "https://c4engine.local/schemas/c4-ir-v1.json";
}
