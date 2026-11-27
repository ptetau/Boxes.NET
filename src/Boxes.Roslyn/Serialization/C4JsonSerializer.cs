using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Roslyn.Serialization;

/// <summary>
/// Spec-compliant JSON serializer/deserializer for architecture.c4.json, architecture.rules.json,
/// migration-plan.json, and ResolutionPromptPackage artifacts.
/// Untrusted JSON strings are validated through Verifiable.NET [TypeAlias] TryFrom gates.
/// </summary>
public static class C4JsonSerializer
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    // --- C4Architecture (Section 2.1 schema) ---

    public static string SerializeArchitecture(C4Architecture architecture)
    {
        var dto = ToDto(architecture);
        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static Result<C4Architecture, ArchitectureError> DeserializeArchitecture(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<C4ArchitectureDto>(json, JsonOptions);
            if (dto is null || dto.System is null)
            {
                return Result<C4Architecture, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, "JSON did not contain a valid C4 architecture 'system' object."));
            }

            return FromDto(dto);
        }
        catch (JsonException ex)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid C4 JSON: {ex.Message}"));
        }
    }

    // --- CompiledRuleset (architecture.rules.json) ---

    public static string SerializeRuleset(CompiledRuleset ruleset)
    {
        var dto = new CompiledRulesetDto
        {
            Version = ruleset.Version.Value,
            SystemId = ruleset.SystemId.Value,
            Components = ruleset.Components.Select(c => new CompiledComponentRuleDto
            {
                ComponentId = c.ComponentId.Value,
                ContainerId = c.ContainerId.Value,
                AssemblyName = c.AssemblyName.Value,
                RootNamespaces = c.RootNamespaces.Select(n => n.Value).ToList(),
                MarkerAttribute = c.MarkerAttribute,
                Stereotype = c.Stereotype.ToString(),
                AllowExternalInfra = c.AllowExternalInfra,
                AllowedStereotypeTargets = c.AllowedStereotypeTargets.Select(s => s.ToString()).ToList()
            }).ToList(),
            AllowedEdges = ruleset.AllowedEdges.Select(e => new CompiledEdgeRuleDto
            {
                RelationshipId = e.RelationshipId.Value,
                SourceId = e.SourceId.Value,
                TargetId = e.TargetId.Value,
                AllowedSymbolKinds = e.AllowedSymbolKinds.Select(k => k.ToString()).ToList()
            }).ToList(),
            ForbiddenInfraPrefixes = ruleset.ForbiddenInfraPrefixes.ToList()
        };

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    // --- MigrationPlan (migration-plan.json) ---

    public static string SerializeMigrationPlan(MigrationPlan plan)
    {
        var dto = new MigrationPlanDto
        {
            PlanId = plan.PlanId,
            FromVersion = plan.FromVersion.Value,
            ToVersion = plan.ToVersion.Value,
            Status = plan.Status.ToString(),
            UnresolvedCount = plan.UnresolvedCount.Value,
            DeterministicOperations = plan.DeterministicOperations.Select(o => new DiffOperationDto
            {
                OperationId = o.OperationId,
                Kind = o.Kind.ToString(),
                Mode = o.Mode.ToString(),
                PrimaryComponentId = o.PrimaryComponentId.Value,
                TargetComponentId = o.TargetComponentId?.Value,
                SourceContainerId = o.SourceContainerId?.Value,
                TargetContainerId = o.TargetContainerId?.Value,
                NewName = o.NewName,
                OldNamespace = o.OldNamespace,
                NewNamespace = o.NewNamespace,
                AssignedTypeNames = o.AssignedTypeNames.ToList(),
                Summary = o.Summary
            }).ToList(),
            Obligations = plan.Obligations.Select(obl => new UnresolvedObligationDto
            {
                Id = obl.Id.Value,
                SourceComponentId = obl.SourceComponentId.Value,
                TargetComponentId = obl.TargetComponentId.Value,
                ReasonKind = obl.ReasonKind.ToString(),
                ViolationSites = obl.ViolationSites.Select(s => new ViolationSiteDto
                {
                    FilePath = s.FilePath,
                    Line = s.Line.Value,
                    CallerSymbol = s.CallerSymbol,
                    TargetSymbol = s.TargetSymbol,
                    TargetSymbolKind = s.TargetSymbolKind.ToString(),
                    Connascence = s.Connascence.ToString(),
                    Snippet = s.Snippet
                }).ToList(),
                ContextSlice = obl.ContextSlice is { } slice
                    ? new AstContextSliceDto
                    {
                        CallerMethodBody = slice.CallerMethodBody,
                        TargetSymbolSignature = slice.TargetSymbolSignature,
                        InputOutputTypes = slice.InputOutputTypes.ToList(),
                        DataFlowReads = slice.DataFlowReads.ToList(),
                        DataFlowWrites = slice.DataFlowWrites.ToList()
                    }
                    : null,
                ResolutionPrompt = obl.ResolutionPrompt is { } pkg ? ToPromptDto(pkg) : null
            }).ToList(),
            TargetArchitecture = ToDto(plan.TargetArchitecture)
        };

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static Result<MigrationPlan, ArchitectureError> DeserializeMigrationPlan(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<MigrationPlanDto>(json, JsonOptions);
            if (dto is null || dto.TargetArchitecture is null)
            {
                return Result<MigrationPlan, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, "Invalid migration-plan.json payload."));
            }

            var fromVer = SchemaVersion.TryFrom(dto.FromVersion ?? string.Empty);
            var toVer = SchemaVersion.TryFrom(dto.ToVersion ?? string.Empty);
            if (!fromVer.IsValid || !toVer.IsValid)
            {
                return Result<MigrationPlan, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, "MigrationPlan versions must be valid non-empty strings."));
            }

            if (!Enum.TryParse<MigrationPlanStatus>(dto.Status, ignoreCase: true, out var status))
            {
                return Result<MigrationPlan, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Unknown MigrationPlanStatus '{dto.Status}'."));
            }

            var targetArch = FromDto(dto.TargetArchitecture);
            if (!targetArch.IsSuccess)
            {
                return Result<MigrationPlan, ArchitectureError>.Fail(targetArch.Error);
            }

            var ops = ImmutableList.CreateBuilder<DiffOperation>();
            foreach (var o in dto.DeterministicOperations ?? [])
            {
                if (!Enum.TryParse<DiffOperationKind>(o.Kind, true, out var kind)
                    || !Enum.TryParse<ExecutionMode>(o.Mode, true, out var mode))
                {
                    return Result<MigrationPlan, ArchitectureError>.Fail(
                        new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid operation kind/mode '{o.Kind}'/'{o.Mode}'."));
                }

                var primary = ComponentId.TryFrom(o.PrimaryComponentId ?? string.Empty);
                if (!primary.IsValid)
                {
                    return Result<MigrationPlan, ArchitectureError>.Fail(
                        new ArchitectureError(ArchitectureErrorCode.InvalidInput, "Invalid PrimaryComponentId in DiffOperation."));
                }

                ops.Add(new DiffOperation(
                    o.OperationId ?? "op-000",
                    kind,
                    mode,
                    primary.Value,
                    string.IsNullOrWhiteSpace(o.TargetComponentId) ? null : ComponentId.From(o.TargetComponentId!),
                    string.IsNullOrWhiteSpace(o.SourceContainerId) ? null : ContainerId.From(o.SourceContainerId!),
                    string.IsNullOrWhiteSpace(o.TargetContainerId) ? null : ContainerId.From(o.TargetContainerId!),
                    o.NewName,
                    o.OldNamespace,
                    o.NewNamespace,
                    (o.AssignedTypeNames ?? []).ToImmutableList(),
                    o.Summary ?? string.Empty));
            }

            var obls = ImmutableList.CreateBuilder<UnresolvedObligation>();
            int unresolvedActual = 0;
            foreach (var obl in dto.Obligations ?? [])
            {
                var oblId = ObligationId.TryFrom(obl.Id ?? string.Empty);
                var srcId = ComponentId.TryFrom(obl.SourceComponentId ?? string.Empty);
                var tgtId = ComponentId.TryFrom(obl.TargetComponentId ?? string.Empty);
                if (!oblId.IsValid || !srcId.IsValid || !tgtId.IsValid
                    || !Enum.TryParse<DiffOperationKind>(obl.ReasonKind, true, out var reason))
                {
                    return Result<MigrationPlan, ArchitectureError>.Fail(
                        new ArchitectureError(ArchitectureErrorCode.InvalidInput, "Invalid UnresolvedObligation record."));
                }

                var sites = ImmutableList.CreateBuilder<ViolationSite>();
                foreach (var s in obl.ViolationSites ?? [])
                {
                    var line = PositiveLineNumber.TryFrom(s.Line);
                    if (!line.IsValid)
                    {
                        line = MarshalResult<PositiveLineNumber>.Ok(PositiveLineNumber.From(1));
                    }

                    Enum.TryParse<AllowedSymbolKind>(s.TargetSymbolKind, true, out var sk);
                    Enum.TryParse<ConnascenceLevel>(s.Connascence, true, out var cl);

                    sites.Add(new ViolationSite(
                        s.FilePath ?? string.Empty,
                        line.Value,
                        s.CallerSymbol ?? string.Empty,
                        s.TargetSymbol ?? string.Empty,
                        sk,
                        cl,
                        s.Snippet ?? string.Empty));
                }

                AstContextSlice? slice = obl.ContextSlice is { } sl
                    ? new AstContextSlice(
                        sl.CallerMethodBody ?? string.Empty,
                        sl.TargetSymbolSignature ?? string.Empty,
                        (sl.InputOutputTypes ?? []).ToImmutableList(),
                        (sl.DataFlowReads ?? []).ToImmutableList(),
                        (sl.DataFlowWrites ?? []).ToImmutableList())
                    : null;

                ResolutionPromptPackage? prompt = null;
                if (obl.ResolutionPrompt is { } pDto)
                {
                    var parsedPrompt = FromPromptDto(pDto);
                    if (!parsedPrompt.IsSuccess)
                    {
                        return Result<MigrationPlan, ArchitectureError>.Fail(parsedPrompt.Error);
                    }

                    prompt = parsedPrompt.Value;
                }
                else
                {
                    unresolvedActual++;
                }

                obls.Add(new UnresolvedObligation(
                    oblId.Value,
                    srcId.Value,
                    tgtId.Value,
                    reason,
                    sites.ToImmutable(),
                    slice,
                    prompt));
            }

            if ((status == MigrationPlanStatus.ReadyToExecute || status == MigrationPlanStatus.Verified)
                && unresolvedActual > 0)
            {
                return Result<MigrationPlan, ArchitectureError>.Fail(
                    new ArchitectureError(
                        ArchitectureErrorCode.UnresolvedObligationsRemaining,
                        $"MigrationPlan claims status '{status}' but still has {unresolvedActual} unresolved obligations."));
            }

            return Result<MigrationPlan, ArchitectureError>.Ok(
                new MigrationPlan(
                    dto.PlanId ?? "plan-001",
                    fromVer.Value,
                    toVer.Value,
                    status,
                    NonNegativeCount.From(unresolvedActual),
                    ops.ToImmutable(),
                    obls.ToImmutable(),
                    targetArch.Value));
        }
        catch (JsonException ex)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid MigrationPlan JSON: {ex.Message}"));
        }
    }

    public static string SerializePromptPackage(ResolutionPromptPackage pkg) =>
        JsonSerializer.Serialize(ToPromptDto(pkg), JsonOptions);

    public static Result<ResolutionPromptPackage, ArchitectureError> DeserializePromptPackage(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<ResolutionPromptPackageDto>(json, JsonOptions);
            return dto is null
                ? Result<ResolutionPromptPackage, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, "Empty prompt package JSON."))
                : FromPromptDto(dto);
        }
        catch (JsonException ex)
        {
            return Result<ResolutionPromptPackage, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid prompt package JSON: {ex.Message}"));
        }
    }

    // --- Internal DTO mapping ---

    private static C4ArchitectureDto ToDto(C4Architecture arch) => new()
    {
        Schema = arch.Schema,
        Version = arch.Version.Value,
        System = new C4SystemDto
        {
            Id = arch.System.Id.Value,
            Name = arch.System.Name.Value,
            Containers = arch.System.Containers.Select(c => new C4ContainerDto
            {
                Id = c.Id.Value,
                Name = c.Name.Value,
                Technology = c.Technology,
                Mapping = new ContainerMappingDto
                {
                    AssemblyName = c.Mapping.AssemblyName.Value,
                    ProjectPath = c.Mapping.ProjectPath.Value
                },
                Components = c.Components.Select(k => new C4ComponentDto
                {
                    Id = k.Id.Value,
                    Name = k.Name.Value,
                    Stereotype = k.Stereotype.ToString(),
                    Mapping = new ComponentMappingDto
                    {
                        RootNamespaces = k.Mapping.RootNamespaces.Select(ns => ns.Value).ToList(),
                        MarkerAttribute = k.Mapping.MarkerAttribute
                    },
                    Rules = new ComponentRulesDto
                    {
                        AllowExternalInfra = k.Rules.AllowExternalInfra,
                        AllowedStereotypeTargets = k.Rules.AllowedStereotypeTargets.Select(s => s.ToString()).ToList()
                    }
                }).ToList()
            }).ToList(),
            Relationships = arch.System.Relationships.Select(r => new C4RelationshipDto
            {
                Id = r.Id.Value,
                SourceId = r.SourceId.Value,
                TargetId = r.TargetId.Value,
                Protocol = r.Protocol,
                AllowedSymbolKinds = r.AllowedSymbolKinds.Select(k => k.ToString()).ToList(),
                Telemetry = new RelationshipTelemetryDto
                {
                    CallSiteCount = r.Telemetry.CallSiteCount.Value,
                    ConnascenceLevel = r.Telemetry.ConnascenceLevel.ToString(),
                    IsBidirectional = r.Telemetry.IsBidirectional,
                    GitCoChangeScore = r.Telemetry.GitCoChangeScore.Value
                }
            }).ToList()
        }
    };

    private static Result<C4Architecture, ArchitectureError> FromDto(C4ArchitectureDto dto)
    {
        var ver = SchemaVersion.TryFrom(dto.Version ?? "1.0.0");
        var sysId = SystemId.TryFrom(dto.System?.Id ?? string.Empty);
        var sysName = DisplayName.TryFrom(dto.System?.Name ?? string.Empty);
        if (!ver.IsValid || !sysId.IsValid || !sysName.IsValid)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, "C4 architecture requires valid version, system.id, and system.name."));
        }

        var containers = ImmutableList.CreateBuilder<C4Container>();
        foreach (var c in dto.System!.Containers ?? [])
        {
            var cId = ContainerId.TryFrom(c.Id ?? string.Empty);
            var cName = DisplayName.TryFrom(c.Name ?? string.Empty);
            var asm = AssemblyNameId.TryFrom(c.Mapping?.AssemblyName ?? string.Empty);
            var projPath = ProjectPath.TryFrom(c.Mapping?.ProjectPath ?? string.Empty);
            if (!cId.IsValid || !cName.IsValid || !asm.IsValid || !projPath.IsValid)
            {
                return Result<C4Architecture, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Container '{c.Id}' has invalid id, name, assemblyName, or projectPath."));
            }

            var comps = ImmutableList.CreateBuilder<C4Component>();
            foreach (var k in c.Components ?? [])
            {
                var kId = ComponentId.TryFrom(k.Id ?? string.Empty);
                var kName = DisplayName.TryFrom(k.Name ?? string.Empty);
                if (!kId.IsValid || !kName.IsValid)
                {
                    return Result<C4Architecture, ArchitectureError>.Fail(
                        new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Component '{k.Id}' has invalid id or name."));
                }

                if (!Enum.TryParse<ComponentStereotype>(k.Stereotype ?? "Custom", true, out var stereotype))
                {
                    stereotype = ComponentStereotype.Custom;
                }

                var namespaces = ImmutableList.CreateBuilder<NamespacePrefix>();
                foreach (var nsRaw in k.Mapping?.RootNamespaces ?? [])
                {
                    var ns = NamespacePrefix.TryFrom(nsRaw);
                    if (!ns.IsValid)
                    {
                        return Result<C4Architecture, ArchitectureError>.Fail(
                            new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid root namespace '{nsRaw}' on component '{k.Id}'."));
                    }

                    namespaces.Add(ns.Value);
                }

                var allowedTargets = ImmutableList.CreateBuilder<ComponentStereotype>();
                foreach (var stRaw in k.Rules?.AllowedStereotypeTargets ?? [])
                {
                    if (Enum.TryParse<ComponentStereotype>(stRaw, true, out var targetSt))
                    {
                        allowedTargets.Add(targetSt);
                    }
                }

                comps.Add(new C4Component(
                    kId.Value,
                    kName.Value,
                    stereotype,
                    new ComponentMapping(namespaces.ToImmutable(), k.Mapping?.MarkerAttribute),
                    new ComponentRules(k.Rules?.AllowExternalInfra ?? true, allowedTargets.ToImmutable())));
            }

            containers.Add(new C4Container(
                cId.Value,
                cName.Value,
                c.Technology ?? ".NET / C#",
                new ContainerMapping(asm.Value, projPath.Value),
                comps.ToImmutable()));
        }

        var rels = ImmutableList.CreateBuilder<C4Relationship>();
        foreach (var r in dto.System.Relationships ?? [])
        {
            var rId = RelationshipId.TryFrom(r.Id ?? string.Empty);
            var srcId = ComponentId.TryFrom(r.SourceId ?? string.Empty);
            var tgtId = ComponentId.TryFrom(r.TargetId ?? string.Empty);
            if (!rId.IsValid || !srcId.IsValid || !tgtId.IsValid)
            {
                return Result<C4Architecture, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Relationship '{r.Id}' has invalid id, sourceId, or targetId."));
            }

            if (srcId.Value == tgtId.Value)
            {
                return Result<C4Architecture, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.SelfRelationshipNotAllowed, $"Self-relationship on '{srcId.Value.Value}' is invalid."));
            }

            var kinds = ImmutableList.CreateBuilder<AllowedSymbolKind>();
            foreach (var kRaw in r.AllowedSymbolKinds ?? [])
            {
                if (Enum.TryParse<AllowedSymbolKind>(kRaw, true, out var sk))
                {
                    kinds.Add(sk);
                }
            }

            var callCount = NonNegativeCount.TryFrom(r.Telemetry?.CallSiteCount ?? 0);
            var coChange = UnitInterval.TryFrom(r.Telemetry?.GitCoChangeScore ?? 0m);
            if (!callCount.IsValid || !coChange.IsValid)
            {
                return Result<C4Architecture, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Relationship '{r.Id}' telemetry is out of bounds."));
            }

            if (!Enum.TryParse<ConnascenceLevel>(r.Telemetry?.ConnascenceLevel ?? "Name", true, out var conn))
            {
                conn = ConnascenceLevel.Name;
            }

            rels.Add(new C4Relationship(
                rId.Value,
                srcId.Value,
                tgtId.Value,
                r.Protocol ?? "InProcess / Synchronous",
                kinds.ToImmutable(),
                new RelationshipTelemetry(callCount.Value, conn, r.Telemetry?.IsBidirectional ?? false, coChange.Value)));
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            new C4Architecture(
                string.IsNullOrWhiteSpace(dto.Schema) ? C4Architecture.DefaultSchemaUri : dto.Schema!,
                ver.Value,
                new C4System(sysId.Value, sysName.Value, containers.ToImmutable(), rels.ToImmutable())));
    }

    private static ResolutionPromptPackageDto ToPromptDto(ResolutionPromptPackage pkg) => new()
    {
        ObligationId = pkg.ObligationId.Value,
        Pattern = pkg.Pattern.ToString(),
        ScaffoldContracts = pkg.ScaffoldContracts.Select(sc => new ScaffoldContractDto
        {
            TargetComponentId = sc.TargetComponentId.Value,
            Kind = sc.Kind.ToString(),
            Name = sc.Name,
            Definition = sc.Definition
        }).ToList(),
        ScopedFiles = pkg.ScopedFiles.ToList(),
        ForbiddenNamespaces = pkg.ForbiddenNamespaces.ToList(),
        ExecutionPrompt = pkg.ExecutionPrompt
    };

    private static Result<ResolutionPromptPackage, ArchitectureError> FromPromptDto(ResolutionPromptPackageDto dto)
    {
        var oblId = ObligationId.TryFrom(dto.ObligationId ?? string.Empty);
        if (!oblId.IsValid || string.IsNullOrWhiteSpace(dto.ExecutionPrompt))
        {
            return Result<ResolutionPromptPackage, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, "ResolutionPromptPackage requires valid obligationId and executionPrompt."));
        }

        if (!Enum.TryParse<DecouplingPattern>(dto.Pattern ?? "Custom", true, out var pattern))
        {
            pattern = DecouplingPattern.Custom;
        }

        var scaffolds = ImmutableList.CreateBuilder<ScaffoldContract>();
        foreach (var sc in dto.ScaffoldContracts ?? [])
        {
            var tgt = ComponentId.TryFrom(sc.TargetComponentId ?? string.Empty);
            if (!tgt.IsValid)
            {
                return Result<ResolutionPromptPackage, ArchitectureError>.Fail(
                    new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid scaffold targetComponentId '{sc.TargetComponentId}'."));
            }

            if (!Enum.TryParse<AllowedSymbolKind>(sc.Kind ?? "Interface", true, out var sk))
            {
                sk = AllowedSymbolKind.Interface;
            }

            scaffolds.Add(new ScaffoldContract(tgt.Value, sk, sc.Name ?? "IContract", sc.Definition ?? string.Empty));
        }

        return Result<ResolutionPromptPackage, ArchitectureError>.Ok(
            new ResolutionPromptPackage(
                oblId.Value,
                pattern,
                scaffolds.ToImmutable(),
                (dto.ScopedFiles ?? []).ToImmutableList(),
                (dto.ForbiddenNamespaces ?? []).ToImmutableList(),
                dto.ExecutionPrompt!));
    }

    // --- Wire DTOs matching exact JSON property names in the specification ---

    private sealed class C4ArchitectureDto
    {
        [JsonPropertyName("$schema")]
        public string? Schema { get; set; }
        public string? Version { get; set; }
        public C4SystemDto? System { get; set; }
    }

    private sealed class C4SystemDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public List<C4ContainerDto>? Containers { get; set; }
        public List<C4RelationshipDto>? Relationships { get; set; }
    }

    private sealed class C4ContainerDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Technology { get; set; }
        public ContainerMappingDto? Mapping { get; set; }
        public List<C4ComponentDto>? Components { get; set; }
    }

    private sealed class ContainerMappingDto
    {
        public string? AssemblyName { get; set; }
        public string? ProjectPath { get; set; }
    }

    private sealed class C4ComponentDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Stereotype { get; set; }
        public ComponentMappingDto? Mapping { get; set; }
        public ComponentRulesDto? Rules { get; set; }
    }

    private sealed class ComponentMappingDto
    {
        public List<string>? RootNamespaces { get; set; }
        public string? MarkerAttribute { get; set; }
    }

    private sealed class ComponentRulesDto
    {
        public bool AllowExternalInfra { get; set; } = true;
        public List<string>? AllowedStereotypeTargets { get; set; }
    }

    private sealed class C4RelationshipDto
    {
        public string? Id { get; set; }
        public string? SourceId { get; set; }
        public string? TargetId { get; set; }
        public string? Protocol { get; set; }
        public List<string>? AllowedSymbolKinds { get; set; }
        public RelationshipTelemetryDto? Telemetry { get; set; }
    }

    private sealed class RelationshipTelemetryDto
    {
        public int CallSiteCount { get; set; }
        public string? ConnascenceLevel { get; set; }
        public bool IsBidirectional { get; set; }
        public decimal GitCoChangeScore { get; set; }
    }

    private sealed class CompiledRulesetDto
    {
        public string? Version { get; set; }
        public string? SystemId { get; set; }
        public List<CompiledComponentRuleDto>? Components { get; set; }
        public List<CompiledEdgeRuleDto>? AllowedEdges { get; set; }
        public List<string>? ForbiddenInfraPrefixes { get; set; }
    }

    private sealed class CompiledComponentRuleDto
    {
        public string? ComponentId { get; set; }
        public string? ContainerId { get; set; }
        public string? AssemblyName { get; set; }
        public List<string>? RootNamespaces { get; set; }
        public string? MarkerAttribute { get; set; }
        public string? Stereotype { get; set; }
        public bool AllowExternalInfra { get; set; }
        public List<string>? AllowedStereotypeTargets { get; set; }
    }

    private sealed class CompiledEdgeRuleDto
    {
        public string? RelationshipId { get; set; }
        public string? SourceId { get; set; }
        public string? TargetId { get; set; }
        public List<string>? AllowedSymbolKinds { get; set; }
    }

    private sealed class MigrationPlanDto
    {
        public string? PlanId { get; set; }
        public string? FromVersion { get; set; }
        public string? ToVersion { get; set; }
        public string? Status { get; set; }
        public int UnresolvedCount { get; set; }
        public List<DiffOperationDto>? DeterministicOperations { get; set; }
        public List<UnresolvedObligationDto>? Obligations { get; set; }
        public C4ArchitectureDto? TargetArchitecture { get; set; }
    }

    private sealed class DiffOperationDto
    {
        public string? OperationId { get; set; }
        public string? Kind { get; set; }
        public string? Mode { get; set; }
        public string? PrimaryComponentId { get; set; }
        public string? TargetComponentId { get; set; }
        public string? SourceContainerId { get; set; }
        public string? TargetContainerId { get; set; }
        public string? NewName { get; set; }
        public string? OldNamespace { get; set; }
        public string? NewNamespace { get; set; }
        public List<string>? AssignedTypeNames { get; set; }
        public string? Summary { get; set; }
    }

    private sealed class UnresolvedObligationDto
    {
        public string? Id { get; set; }
        public string? SourceComponentId { get; set; }
        public string? TargetComponentId { get; set; }
        public string? ReasonKind { get; set; }
        public List<ViolationSiteDto>? ViolationSites { get; set; }
        public AstContextSliceDto? ContextSlice { get; set; }
        public ResolutionPromptPackageDto? ResolutionPrompt { get; set; }
    }

    private sealed class ViolationSiteDto
    {
        public string? FilePath { get; set; }
        public int Line { get; set; }
        public string? CallerSymbol { get; set; }
        public string? TargetSymbol { get; set; }
        public string? TargetSymbolKind { get; set; }
        public string? Connascence { get; set; }
        public string? Snippet { get; set; }
    }

    private sealed class AstContextSliceDto
    {
        public string? CallerMethodBody { get; set; }
        public string? TargetSymbolSignature { get; set; }
        public List<string>? InputOutputTypes { get; set; }
        public List<string>? DataFlowReads { get; set; }
        public List<string>? DataFlowWrites { get; set; }
    }

    private sealed class ResolutionPromptPackageDto
    {
        public string? ObligationId { get; set; }
        public string? Pattern { get; set; }
        public List<ScaffoldContractDto>? ScaffoldContracts { get; set; }
        public List<string>? ScopedFiles { get; set; }
        public List<string>? ForbiddenNamespaces { get; set; }
        public string? ExecutionPrompt { get; set; }
    }

    private sealed class ScaffoldContractDto
    {
        public string? TargetComponentId { get; set; }
        public string? Kind { get; set; }
        public string? Name { get; set; }
        public string? Definition { get; set; }
    }
}
