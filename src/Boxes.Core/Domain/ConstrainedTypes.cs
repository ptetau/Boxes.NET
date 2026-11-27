using Verifiable.Contracts;

namespace Boxes.Core.Domain;

[TypeAlias<string>("System IDs must be non-empty trimmed identifiers of at most 128 characters.")]
public readonly partial record struct SystemId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}

[TypeAlias<string>("Container IDs must be non-empty trimmed identifiers of at most 128 characters.")]
public readonly partial record struct ContainerId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}

[TypeAlias<string>("Component IDs must be non-empty identifiers of at most 128 characters so every symbol maps unambiguously.")]
public readonly partial record struct ComponentId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}

[TypeAlias<string>("Relationship IDs must be non-empty identifiers of at most 128 characters.")]
public readonly partial record struct RelationshipId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}

[TypeAlias<string>("Obligation IDs must be non-empty identifiers of at most 128 characters so prompts bind deterministically.")]
public readonly partial record struct ObligationId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}

[TypeAlias<string>("Schema versions must be non-empty version strings of at most 32 characters.")]
public readonly partial record struct SchemaVersion
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 32;
}

[TypeAlias<string>("Display names must be non-empty strings of at most 200 characters.")]
public readonly partial record struct DisplayName
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 200;
}

[TypeAlias<string>("Assembly names must be non-empty .NET assembly identifiers of at most 256 characters.")]
public readonly partial record struct AssemblyNameId
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
}

[TypeAlias<string>("Namespace prefixes must be non-empty dotted namespace names of at most 512 characters.")]
public readonly partial record struct NamespacePrefix
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512;
}

[TypeAlias<string>("Project paths must be non-empty relative or absolute paths of at most 512 characters.")]
public readonly partial record struct ProjectPath
{
    public static bool IsValid(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512;
}

[TypeAlias<int>("Architectural counts are non-negative and bounded to 10,000,000 so checked 32-bit sums never overflow.")]
public readonly partial record struct NonNegativeCount
{
    public static bool IsValid(int value) => value >= 0 && value <= 10_000_000;
}

[TypeAlias<int>("Source line numbers are 1-based positive integers.")]
public readonly partial record struct PositiveLineNumber
{
    public static bool IsValid(int value) => value >= 1;
}

[TypeAlias<decimal>("Normalized ratios (Martin's Instability and Git co-change score) lie strictly within [0.0, 1.0].")]
public readonly partial record struct UnitInterval
{
    public static bool IsValid(decimal value) => value >= 0m && value <= 1m;
}
