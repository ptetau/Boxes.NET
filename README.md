# Boxes.NET — Architecture-as-Code & Deterministic C4 Refactoring Engine

A functional, formally verified (correct-by-construction via **Verifiable.NET + Z3**) neuro-symbolic Architecture-as-Code workbench for .NET solutions.

Boxes.NET closes the loop between high-level C4 architectural intent (`architecture.c4.json`) and low-level C# implementation (Roslyn ASTs, `SemanticModel`, and MSBuild graphs) across four deterministic and human-in-the-loop stages:

1. **Engine 1 — Deterministic Extraction & Telemetry Profiler (`c4 extract`, `c4 verify`)**: Opens `.sln` / `.csproj` via `MSBuildWorkspace`, compiles projects concurrently, walks every `SyntaxTree` + `SemanticModel` + `IOperation`, classifies coupling severity (**Connascence**: `Name`, `Type`, `Meaning`, `Execution`), computes **Martin's Instability** ($I = C_e / (C_a + C_e)$), overlays **Git temporal co-change volatility**, verifies conformance against `architecture.c4.json`, and renders deterministic Mermaid (`architecture.mmd`) and Structurizr DSL views.
2. **Engine 2 — Human-Agent Co-Design Studio (`c4 codesign`)**: Flags concrete architectural smells (bidirectional cycles, pure components referencing infrastructure, high cross-container connascence, high Git co-change), applies atomic schema mutations (`add-component`, `rename-component`, `move-component`, `split-component`, `merge-components`, `add-rel`, `sever-rel`, `invert-dep`), and prints a **live Blast-Radius Preview** after every mutation.
3. **Engine 3 — Graph-Diff & Gated Migration Planner (`c4 plan`)**: Computes `Diff(C4_v1, C4_v2)`, partitions deterministic Roslyn/MSBuild moves from non-deterministic decoupling obligations, slices Minimal AST Contexts (caller method body, target signature, I/O types, Roslyn `AnalyzeDataFlow` reads/writes), suggests decoupling patterns, and compiles self-contained `ResolutionPromptPackage` artifacts (`.c4engine/prompts/obl-xxx.md`).
4. **Engine 4 — Constrained Execution & Guardrail Generator (`c4 apply`)**: Enforces the `ReadyToExecute` gate, executes **Stage A** (deterministic Roslyn namespace rewrites, file moves, `<ProjectReference>` XML rewrites, and `scaffoldContracts`), **Stage B** (scoped coding-agent pass with Z3-verified file-scope sandboxing), and **Stage C** (emits `architecture.rules.json`, `architecture.mmd`, `ArchitectureConformanceTests.g.cs`, and runs post-condition `c4 verify`).

---

## Correct-by-Construction Guarantees (`Boxes.Core` + Verifiable.NET + Z3)

`Boxes.Core` is sealed inside `[assembly: Verifiable]` with `<VerifiableClosedEnums>true</VerifiableClosedEnums>` and zero mutable state, zero exceptions, and zero ambient authority. On every build, Z3 formally proves:

- **Constrained Domain Primitives (`[TypeAlias<T>]`)**: Distinct nominal zero-allocation `readonly partial record struct` types (`SystemId`, `ContainerId`, `ComponentId`, `RelationshipId`, `ObligationId`, `NamespacePrefix`, `AssemblyNameId`, `ProjectPath`, `NonNegativeCount`, `PositiveLineNumber`, `UnitInterval`).
- **Structural Invariants (`[Invariant]`)**:
  - `C4Relationship.IsNonSelfEdge`: `SourceId != TargetId`.
  - `CouplingMetrics.SatisfiesInstabilityBoundaryLaws`: $I \in [0, 1]$, $C_e = 0 \implies I = 0$, $(C_a = 0 \land C_e > 0) \implies I = 1$.
  - `MigrationPlan.RespectsExecutionGate`: `Status` can **never** be `ReadyToExecute` or `Verified` while `UnresolvedCount > 0`.
  - `VerificationReport.IsConformantConsistent`: `IsConformant == (ErrorCount == 0)`.
  - `ScopeValidationReport.IsScopeConsistent`: `IsValid == (OutOfScopeFiles.Count == 0)`.
- **Linear Verification Gate (`[MustConsume]` / `[ConsumesObligation]`)**: `MigrationPlanner.BeginExecution(plan)` issues a `[MustConsume]` `PendingVerificationGate` linear token enforced across `Boxes.Roslyn` (`VER007`), guaranteeing that disk-mutating execution can never silently bypass `MigrationPlanner.CompleteVerification(...)` or explicit rollback `Obligation.Discard(...)`.
- **Method & Loop Proofs (`Spec.Requires`, `Spec.Ensures`, `Spec.LoopInvariant`, `Spec.Decreases`, `[CheckedArithmetic]`)**: Termination, bounds safety, connascence lattice dominance, Martin's Instability bounds, and Operation Classification Matrix soundness.

---

## Solution Layout

| Project | Role |
|---|---|
| `src/Boxes.Core` | `[assembly: Verifiable]` pure functional core (C4-IR, telemetry math, 3-tier symbol resolver, conformance verifier, smell detector, co-design engine, gated migration planner, prompt compiler, Mermaid/Structurizr/NetArchTest/Ruleset projectors). |
| `src/Boxes.Analyzer` | Standalone zero-dependency `netstandard2.0` Roslyn analyzer (`C4ArchitectureAnalyzer.dll`) configured via `<AdditionalFiles Include="architecture.rules.json" />` enforcing `C4ARCH001`–`C4ARCH004`. |
| `src/Boxes.Attributes` | Lightweight `netstandard2.0` `[Component("cmp-id")]` marker attribute for explicit symbol mapping. |
| `src/Boxes.Roslyn` | Imperative shell (`MSBuildWorkspace`, concurrent project compilation, Roslyn syntax/operation walker, Git volatility profiler, AST dataflow slicer, Stage A/B/C execution, JSON serialization). |
| `src/Boxes.Cli` | `c4` CLI workbench (`extract`, `verify`, `codesign`, `plan`, `apply`). |
| `tests/Boxes.Core.Tests` | Unit tests for the verified functional core and JSON round-tripping. |
| `tests/Boxes.Analyzer.Tests` | Roslyn analyzer tests for `C4ARCH001`–`C4ARCH004`. |
| `tests/Boxes.Integration.Tests` | End-to-end 4-stage multi-project `.sln` integration test. |
| `samples/BigBallOfMudDemo` | Worked demo: zero-boundary flat app → in-place `[Component]` X-ray → clean Hexagonal architecture → hardened with `C4ARCH001`–`C4ARCH004`. |
| `samples/CommerceDemo` | Worked demo: modular monolith with bidirectional cycle & cross-container coupling → decoupled event-driven `Ledger`. |
| `docs/manual.md` | Full User Manual with 8 real-world use cases, diagnostic recipes, and CLI reference. |
| `AGENTS.md` / `llms.txt` | Agent UX operating guide & compact LLM reference sheet (`BOXES_AGENT=1`, `--format json\|elm`, stateless CLI). |
| `agents/consumer-AGENTS.md` | Drop-in `AGENTS.md` snippet for .NET repositories enforcing architecture boundaries with Boxes.NET. |

---

## Compile-Time Roslyn Analyzer (`C4ArchitectureAnalyzer.dll`)

Add to any target `.csproj` or `Directory.Build.props`:

```xml
<ItemGroup>
  <AdditionalFiles Include="$(SolutionDir)architecture.rules.json" />
  <Analyzer Include="$(SolutionDir)tools/C4ArchitectureAnalyzer.dll" />
</ItemGroup>
```

| Diagnostic ID | Severity | Trigger Condition |
|---|---|---|
| `C4ARCH001` | Error | Illegal cross-component dependency not declared in `architecture.rules.json`. |
| `C4ARCH002` | Error | Illegal symbol kind across a valid edge (e.g. concrete `Class` when only `Interface`/`Record`/`Enum` allowed). |
| `C4ARCH003` | Warning | Unmapped type inside an architectural assembly matching no component namespace or `[Component]` attribute. |
| `C4ARCH004` | Error | Forbidden external infrastructure dependency (`allowExternalInfra: false`) or disallowed stereotype target. |

---

## Building & Testing

```bash
export VERIFIABLE_AGENT=1
export VERIFIABLE_Z3_PATH="$HOME/.verifiable/z3/z3"

dotnet test Boxes.NET.slnx
```

### CLI Examples

```bash
# 1. Extract C4_v1 + coupling telemetry + Mermaid diagram
dotnet run --project src/Boxes.Cli -- extract --sln path/to/App.sln --write-baseline

# 2. Verify live codebase against architecture.c4.json (non-zero exit on violation)
dotnet run --project src/Boxes.Cli -- verify --sln path/to/App.sln

# 3. Interactive or scripted Co-Design Studio with live blast-radius preview
dotnet run --project src/Boxes.Cli -- codesign --sln path/to/App.sln

# 4. Generate MigrationPlan.json + slice AST context + compile obligation prompts
dotnet run --project src/Boxes.Cli -- plan --from .c4engine/architecture.derived.json --to architecture.c4.json --sln path/to/App.sln

# 5. Execute ReadyToExecute plan (Stage A deterministic + Stage B sandboxed agent + Stage C guardrails & verify)
dotnet run --project src/Boxes.Cli -- apply --plan .c4engine/migration-plan.json --sln path/to/App.sln
```
