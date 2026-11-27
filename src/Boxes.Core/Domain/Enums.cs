using Verifiable.Contracts;

namespace Boxes.Core.Domain;

[Verifiable]
public enum ComponentStereotype
{
    DomainCore = 0,
    SharedContract = 1,
    ApplicationService = 2,
    InfrastructureAdapter = 3,
    Presentation = 4,
    CompositionRoot = 5,
    Custom = 6
}

[Verifiable]
public enum AllowedSymbolKind
{
    Interface = 0,
    Record = 1,
    Enum = 2,
    Struct = 3,
    Class = 4,
    Delegate = 5
}

/// <summary>
/// Coupling severity ordered from weakest (Name) to strongest (Execution).
/// </summary>
[Verifiable]
public enum ConnascenceLevel
{
    Name = 0,
    Type = 1,
    Meaning = 2,
    Execution = 3
}

/// <summary>
/// Strict four-state lifecycle for MigrationPlan.json.
/// </summary>
[Verifiable]
public enum MigrationPlanStatus
{
    Draft = 0,
    PendingResolution = 1,
    ReadyToExecute = 2,
    Verified = 3
}

[Verifiable]
public enum DiffOperationKind
{
    RenameComponent = 0,
    MoveComponentToContainer = 1,
    AddRelationship = 2,
    SplitComponent = 3,
    SeverRelationship = 4,
    InvertDependency = 5
}

[Verifiable]
public enum ExecutionMode
{
    Deterministic = 0,
    Hybrid = 1,
    NonDeterministic = 2
}

[Verifiable]
public enum DecouplingPattern
{
    PortAndAdapter = 0,
    EventDrivenLocalProjection = 1,
    PrimitiveParameterPassing = 2,
    AntiCorruptionLayer = 3,
    Custom = 4
}

[Verifiable]
public enum SmellKind
{
    BidirectionalCycle = 0,
    ForbiddenInfrastructureReference = 1,
    HighConnascenceAcrossContainers = 2,
    HighTemporalCoChange = 3
}

[Verifiable]
public enum ArchitectureDiagnosticId
{
    C4ERR001 = 0,
    C4ARCH001 = 1,
    C4ARCH002 = 2,
    C4ARCH003 = 3,
    C4ARCH004 = 4
}

[Verifiable]
public enum ArchitectureErrorCode
{
    DuplicateId = 0,
    NotFound = 1,
    InvalidStateTransition = 2,
    UnresolvedObligationsRemaining = 3,
    SelfRelationshipNotAllowed = 4,
    InvalidScopeModification = 5,
    EmptyPartition = 6,
    InvalidInput = 7
}
