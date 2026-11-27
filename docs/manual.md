# Boxes.NET User Manual

A practical, recipe-driven guide to **Architecture-as-Code & Deterministic C4 Refactoring** for .NET solutions—from zero-config legacy discovery and taming a "Big Ball of Mud" with no boundaries to permanent compile-time hardening with `C4ArchitectureAnalyzer.dll`.

---

## Table of Contents

1. [Core Mental Model](#1-core-mental-model)
2. [Use Case 1 — Zero-Config Discovery on an Undocumented Solution](#2-use-case-1--zero-config-discovery-on-an-undocumented-solution)
3. [Use Case 2 — Taming a "Big Ball of Mud" (Zero Architectural Boundaries → Hardened Hexagonal)](#3-use-case-2--taming-a-big-ball-of-mud-zero-architectural-boundaries--hardened-hexagonal)
4. [Use Case 3 — Breaking Bidirectional Cycles in a Modular Monolith](#4-use-case-3--breaking-bidirectional-cycles-in-a-modular-monolith)
5. [Use Case 4 — Dependency Inversion for Clean / Hexagonal Architecture](#5-use-case-4--dependency-inversion-for-clean--hexagonal-architecture)
6. [Use Case 5 — Deterministic Renaming & Moving Components Across Assemblies](#6-use-case-5--deterministic-renaming--moving-components-across-assemblies)
7. [Use Case 6 — Enforcing Contract-Only Boundaries (`C4ARCH002`)](#7-use-case-6--enforcing-contract-only-boundaries-c4arch002)
8. [Use Case 7 — Hardening & CI/CD Guardrails (`C4ArchitectureAnalyzer` + NetArchTest)](#8-use-case-7--hardening--cicd-guardrails-c4architectureanalyzer--netarchtest)
9. [Use Case 8 — Safe AI Coding-Agent Refactoring with Gated Prompts & Sandboxing](#9-use-case-8--safe-ai-coding-agent-refactoring-with-gated-prompts--sandboxing)
10. [Diagnostic Reference (`C4ERR001`, `C4ARCH001`–`C4ARCH004`)](#10-diagnostic-reference-c4err001-c4arch001c4arch004)
11. [CLI Command Reference](#11-cli-command-reference)
12. [Correct-by-Construction Guarantees (`Verifiable.NET` + Z3)](#12-correct-by-construction-guarantees-verifiablenet--z3)

---

## 1. Core Mental Model

Boxes.NET treats **`architecture.c4.json`** (Canonical C4-IR) as the single version-controlled source of truth:

- **Diagrams are read-only projections**: Mermaid (`architecture.mmd`) and Structurizr DSL (`.c4engine/architecture.dsl`) are deterministically generated from `architecture.c4.json`. Layout coordinates are never stored as source truth.
- **Every C# `ISymbol` maps to at most one `ComponentId`** using strict precedence:
  1. Explicit `[Component("cmp-id")]` attribute on the type or assembly (`Boxes.Attributes`).
  2. Longest-prefix match against `mapping.rootNamespaces` within `mapping.assemblyName`.
  3. Unmapped symbols inside an architectural assembly raise `C4ERR001` / `C4ARCH003`.
- **Four-Stage Closed Loop**:
  1. **Extract & Verify (`c4 extract`, `c4 verify`)** — Derives live `C4_v1` via Roslyn `MSBuildWorkspace` + `SemanticModel` + `IOperation`, computes Martin's Instability $I = C_e / (C_a + C_e)$, Connascence severity (`Name < Type < Meaning < Execution`), and Git temporal co-change `[0.0, 1.0]`.
  2. **Co-Design (`c4 codesign`)** — Flags automated architectural smells, applies atomic mutations (`add-component`, `split-component`, `merge-components`, `move-component`, `rename-component`, `add-rel`, `sever-rel`, `invert-dep`), and prints a **live Blast-Radius Preview** on every edit.
  3. **Plan & Compile Prompts (`c4 plan`)** — Computes `Diff(C4_v1, C4_v2)`, separates deterministic Roslyn/MSBuild operations from non-deterministic obligations, slices Minimal AST Contexts (with `SemanticModel.AnalyzeDataFlow` reads/writes), and blocks execution until every obligation has a locked `ResolutionPromptPackage` (`PendingResolution` → `ReadyToExecute`).
  4. **Apply & Harden (`c4 apply`)** — Executes Stage A (deterministic Roslyn moves & contract scaffolding), Stage B (scoped coding-agent pass inside a Z3-verified file sandbox), and Stage C (emits `architecture.rules.json`, `architecture.mmd`, `ArchitectureConformanceTests.g.cs`, and runs post-condition `c4 verify` → `Verified`).

---

## 2. Use Case 1 — Zero-Config Discovery on an Undocumented Solution

**Problem:** You inherited a multi-project `.sln` with outdated wiki diagrams and need an exact map of real dependencies, coupling hotspots, and hidden cycles right now.

**Recipe:**

```bash
c4 extract --sln App.sln --out-dir . --git-commits 100
```

**What Boxes.NET does automatically:**
- Opens every C# project concurrently via `MSBuildWorkspace` and walks every `SyntaxTree` + `SemanticModel` + `IOperation`.
- Infers containers (1 per project), components (by `[Component]` or top-level namespace), and every cross-component edge.
- Computes **Martin's Instability** ($I = C_e / (C_a + C_e)$), **Connascence** (`Name`, `Type`, `Meaning`, `Execution`), and **Git co-change ratio** across the last 100 commits.
- Emits `.c4engine/architecture.derived.json`, `architecture.mmd` (Mermaid C4), and `.c4engine/architecture.dsl` (Structurizr).
- Prints concrete architectural smells:
  - `BidirectionalCycle` ($A \leftrightarrow B$)
  - `ForbiddenInfrastructureReference` (pure `DomainCore` touching `InfrastructureAdapter`)
  - `HighConnascenceAcrossContainers` (`Execution` or `Meaning` crossing container boundaries)
  - `HighTemporalCoChange` (co-change score ≥ 0.50 across container boundaries)

Pass `--write-baseline` if you want to snapshot the current shape immediately into `architecture.c4.json` and `architecture.rules.json` to prevent further regressions while you plan cleanup.

---

## 3. Use Case 2 — Taming a "Big Ball of Mud" (Zero Architectural Boundaries → Hardened Hexagonal)

**Problem:** Everything in your legacy app—controllers, domain rules, pricing calculations, file I/O, and `HttpClient` calls—lives in a **single flat project and namespace** (`BigBallOfMud`) with zero boundaries, circular service dependencies, API-to-DB bypasses, and inline `File.AppendAllText` / `new HttpClient()` calls inside business logic.

See the complete runnable sample in [`samples/BigBallOfMudDemo`](../samples/BigBallOfMudDemo/).

### Step 1: Confirm the Opaque Starting Shape (`c4 extract`)

Running `c4 extract --sln BigBallOfMud.sln` on the flat app immediately demonstrates the problem:

```text
Extracted C4_v1 from 'BigBallOfMud.sln':
  Containers    : 2
  Relationships : 0
  Observed Refs : 61
```

All **61 AST references** are hidden inside one opaque monolithic component (`cmp-bigballofmud`).

### Step 2: X-Ray Hidden Coupling In-Place with `[Component("...")]` (Zero File Moves!)

You do **not** have to reorganize folders or break namespaces to see what is wrong. Reference `Boxes.Attributes` and tag the tangled classes in-place with their intended logical boundaries:

```csharp
[Component("cmp-contracts")] public sealed record OrderRequest(...);
[Component("cmp-infra")]     public sealed class SqlInvoiceStore { ... }
[Component("cmp-infra")]     public sealed class EmailNotifier { ... }
[Component("cmp-pricing")]   public sealed class PricingService { ... }
[Component("cmp-orders")]    public sealed class OrderService { ... }
[Component("cmp-api")]       public sealed class CheckoutController { ... }
```

Author your target clean Hexagonal `architecture.target.json` declaring 5 components (`cmp-api`, `cmp-contracts`, `cmp-orders` with `allowExternalInfra: false`, `cmp-pricing` with `allowExternalInfra: false`, `cmp-infra` with `allowExternalInfra: true`) and allowed edges (inverting `cmp-orders -> cmp-infra` into `cmp-infra -> cmp-orders`).

Now X-ray the mud and run `c4 verify`:

```bash
c4 extract --sln BigBallOfMud.sln --baseline architecture.target.json
c4 verify  --sln BigBallOfMud.sln --baseline architecture.target.json
```

Boxes.NET instantly exposes every hidden boundary violation before a single file is moved:

```text
Relationships : 9   |   Detected Architectural Smells (4):
  [ForbiddenInfrastructureReference] Pure component 'cmp-api' depends on infrastructure adapter 'cmp-infra'.
  [ForbiddenInfrastructureReference] Pure component 'cmp-orders' depends on infrastructure adapter 'cmp-infra'.
  [BidirectionalCycle] Bidirectional dependency cycle detected between 'cmp-orders' and 'cmp-pricing'.

FAIL: Architectural drift detected (13 errors, 0 warnings):
  ERROR [C4ARCH001] BigBallOfMud.cs:38 - Illegal cross-component dependency: 'cmp-pricing' references 'OrderService' in 'cmp-orders'.
  ERROR [C4ARCH001] BigBallOfMud.cs:56 - Illegal cross-component dependency: 'cmp-orders' references 'SqlInvoiceStore' in 'cmp-infra'.
  ERROR [C4ARCH004] BigBallOfMud.cs:69 - Component 'cmp-orders' forbids external infrastructure but references 'File'.
  ERROR [C4ARCH001] BigBallOfMud.cs:81 - Illegal cross-component dependency: 'cmp-api' references 'SqlInvoiceStore' in 'cmp-infra'.
```

### Step 3: Compile a Gated Migration Plan (`c4 plan`)

```bash
# Compute Diff + Roslyn DataFlow slices -> PendingResolution (blocks c4 apply!)
c4 plan --from .c4engine/architecture.derived.json --to architecture.target.json \
        --sln BigBallOfMud.sln --out .c4engine/migration-plan.json --non-interactive

# Attempting to execute before resolving obligations is blocked by the Z3-proved gate:
c4 apply --plan .c4engine/migration-plan.json --sln BigBallOfMud.sln
# -> APPLY BLOCKED/FAILED [UnresolvedObligationsRemaining] (exit code 1)
```

Resolve the 3 obligations with concrete patterns:
- `obl-001` (`cmp-api -> cmp-infra`, `SeverRelationship`): `AntiCorruptionLayer` — route checkout queries through `OrderService`.
- `obl-002` (`cmp-orders -> cmp-infra`, `InvertDependency`): `PortAndAdapter` — scaffold `IOrderStorePort` and `INotificationPort` into `cmp-orders`; move `File.AppendAllText` behind `IOrderStorePort.WriteAuditEntry`.
- `obl-003` (`cmp-pricing -> cmp-orders`, `SeverRelationship`): `PrimitiveParameterPassing` — pass `decimal loyaltyMultiplier` directly into `PricingService.CalculateDiscountedTotal`.

Compile the prompts to transition `PendingResolution` → `ReadyToExecute`:

```bash
c4 plan --from .c4engine/architecture.derived.json --to architecture.target.json \
        --sln BigBallOfMud.sln --out .c4engine/migration-plan.json --resolve mud-resolutions.json
```

### Step 4: Execute Cleanup & Harden Permanently (`c4 apply`)

```bash
c4 apply --plan .c4engine/migration-plan.json --sln BigBallOfMud.sln --agent-cmd ./mud-scoped-agent.sh
```

Result:
- **Stage A**: Scaffolds `IOrderStorePort.cs` and `INotificationPort.cs` inside `BigBallOfMud.Orders`.
- **Stage B**: Splits the monolithic file into clean namespace-bounded components (`BigBallOfMud.Api`, `BigBallOfMud.Contracts`, `BigBallOfMud.Orders`, `BigBallOfMud.Pricing`, `BigBallOfMud.Infrastructure`) inside the strict file sandbox.
- **Stage C**: Emits `architecture.c4.json`, `architecture.rules.json`, `architecture.mmd`, and `tests/Architecture.Tests/ArchitectureConformanceTests.g.cs`; re-runs `c4 verify` (**0 errors, 0 warnings**); consumes the `[MustConsume]` verification gate; marks `migration-plan.json` **`Verified`**.
- **Instability Shift**: `cmp-infra` flips from `Ca=2, Ce=1, I=0.3333` (rigid dependency hub) to **`Ca=0, Ce=2, I=1.0000`** (pure unstable outer adapter depending inward on domain ports).

### Step 5: Permanent Compile-Time Hardening (`C4ARCH001`–`C4ARCH004`)

With `Directory.Build.props` referencing `architecture.rules.json` and `C4ArchitectureAnalyzer.dll`, `dotnet build BigBallOfMud.sln` now compiles with **0 Warnings, 0 Errors**, and **immediately fails the C# compiler** on any future regression:
- Adding `new SqlInvoiceStore()` inside `BigBallOfMud.Orders` → **`error C4ARCH001`**
- Referencing a concrete `Class` in `BigBallOfMud.Contracts` → **`error C4ARCH002`**
- Creating an unmapped type in `BigBallOfMud.UnmappedLegacy` → **`warning C4ARCH003`**
- Adding `new HttpClient()` or `File.AppendAllText(...)` in `BigBallOfMud.Orders` → **`error C4ARCH004`**

---

## 4. Use Case 3 — Breaking Bidirectional Cycles in a Modular Monolith

**Problem:** Two domain modules inside a modular monolith (`Orders` and `Invoicing`) call each other directly (`Orders <-> Invoicing`), and `Invoicing` also instantiates a concrete repository in a sibling assembly (`Membership`).

See the complete runnable sample in [`samples/CommerceDemo`](../samples/CommerceDemo/).

**Recipe (`c4 codesign`):**

```bash
c4 codesign --sln CommerceDemo.sln
```

Inside the Co-Design Studio, each mutation immediately updates the live **Blast-Radius Preview**:

```text
c4-codesign> sever-rel cmp-commerce-core-invoicing cmp-commerce-core-orders
  [Blast Radius] Deterministic moves: 0 | Severed edges: 1 | Affected C# call sites: 3 | Unresolved obligations: 1
c4-codesign> sever-rel cmp-commerce-core-invoicing cmp-commerce-membership
  [Blast Radius] Deterministic moves: 0 | Severed edges: 2 | Affected C# call sites: 6 | Unresolved obligations: 2
c4-codesign> rename-component cmp-commerce-core-invoicing Ledger Commerce.Core.Ledger
  [Blast Radius] Deterministic moves: 1 | Severed edges: 2 | Affected C# call sites: 6 | Unresolved obligations: 2
c4-codesign> smells
Smells: None detected.
c4-codesign> save architecture.v2.json
```

Then compile prompts (`EventDrivenLocalProjection` scaffolding `MemberTierChangedEvent` in `Commerce.Contracts` + `PrimitiveParameterPassing` for `OrderSummary`) and run `c4 apply` to execute the deterministic Roslyn namespace rename and scoped decoupling automatically.

---

## 5. Use Case 4 — Dependency Inversion for Clean / Hexagonal Architecture

**Problem:** A `DomainCore` component directly depends on an `InfrastructureAdapter` component (`cmp-domain -> cmp-sql`), violating Clean Architecture and preventing pure unit testing.

**Recipe:**

1. In `c4 codesign`, invert the edge in one atomic command:
   ```text
   c4-codesign> invert-dep cmp-domain cmp-sql rel-sql-port
   ```
   This removes `cmp-domain -> cmp-sql` and adds `cmp-sql -> cmp-domain` restricted to `["Interface", "Record", "Enum"]`.
2. Run `c4 plan`: Boxes.NET classifies `InvertDependency` as **Hybrid**—generating both a deterministic `<ProjectReference>` update (for cross-assembly inversions) and an obligation suggesting `PortAndAdapter`.
3. Declare the Port interface under `scaffoldContracts` targeting `cmp-domain`:
   ```json
   {
     "targetComponentId": "cmp-domain",
     "kind": "Interface",
     "name": "IOrderStorePort",
     "definition": "public interface IOrderStorePort { void Save(OrderReceipt receipt); }"
   }
   ```
4. Run `c4 apply`: Stage A scaffolds the Port interface and wires `<ProjectReference>`, Stage B rewires the implementation in `cmp-sql`, and Stage C locks `allowExternalInfra: false` on `cmp-domain`.

---

## 6. Use Case 5 — Deterministic Renaming & Moving Components Across Assemblies

**Problem:** You want to rename a component's namespace (`App.Billing.Invoicing` → `App.Billing.Ledger`) or move a component from one `.csproj` container to another without touching unrelated code.

**Recipe:**

```text
c4-codesign> rename-component cmp-invoicing Ledger App.Billing.Ledger
c4-codesign> move-component cmp-tax cnt-shared App.Shared.Tax
c4-codesign> save architecture.v2.json
```

Because `RenameComponent` and `MoveComponentToContainer` have `ExecutionMode.Deterministic` (zero `UnresolvedObligation`s!), `c4 plan` immediately enters **`ReadyToExecute`** with no LLM prompt needed:

```bash
c4 plan  --from .c4engine/architecture.derived.json --to architecture.v2.json --sln App.sln
c4 apply --plan .c4engine/migration-plan.json --sln App.sln
```

Stage A moves matching `.cs` files into the target `.csproj`, rewrites namespace declarations and `using` directives across the entire solution via Roslyn's `CSharpSyntaxRewriter`, updates `<ProjectReference>` XML nodes, and verifies compilation.

---

## 7. Use Case 6 — Enforcing Contract-Only Boundaries (`C4ARCH002`)

**Problem:** Component `A` is allowed to depend on Component `B`, but developers keep instantiating concrete helper/service classes from `B` instead of programming against `B`'s interfaces and immutable DTO records.

**Recipe:**

In `architecture.c4.json`, set `allowedSymbolKinds` on the relationship:

```json
{
  "id": "rel-01",
  "sourceId": "cmp-invoicing",
  "targetId": "cmp-contracts",
  "protocol": "InProcess / Synchronous",
  "allowedSymbolKinds": ["Interface", "Record", "Enum"]
}
```

Re-emit `architecture.rules.json` (via `c4 apply` or `c4 extract --baseline architecture.c4.json --write-baseline`). Any reference from `cmp-invoicing` to a concrete `Class` or `Struct` in `cmp-contracts` immediately becomes a compile error:

```text
error C4ARCH002: Component 'cmp-invoicing' references 'ConcreteHelper' (Class) in component 'cmp-contracts',
which violates allowedSymbolKinds [Enum, Interface, Record] for this relationship
```

---

## 8. Use Case 7 — Hardening & CI/CD Guardrails (`C4ArchitectureAnalyzer` + NetArchTest)

### Layer 1: Zero-Latency Compile-Time Guardrails (IDE & `dotnet build`)

Add the following to your solution's `Directory.Build.props`:

```xml
<ItemGroup Condition="Exists('$(MSBuildThisFileDirectory)architecture.rules.json')">
  <AdditionalFiles Include="$(MSBuildThisFileDirectory)architecture.rules.json" />
  <Analyzer Include="$(MSBuildThisFileDirectory)tools/C4ArchitectureAnalyzer.dll" />
</ItemGroup>
```

`C4ArchitectureAnalyzer.dll` targets `netstandard2.0` with **zero external runtime dependencies** and reloads automatically whenever `architecture.rules.json` is updated—no analyzer regeneration required.

### Layer 2: CI Pipeline Conformance Gate (`c4 verify`)

Add to GitHub Actions / Azure Pipelines:

```bash
dotnet run --project tools/Boxes.Cli -- verify --sln App.sln --baseline architecture.c4.json
```

Exits `0` if conformant, `1` if any error-level architectural drift exists.

### Layer 3: Auto-Generated NetArchTest Unit Suite

Stage C automatically generates `tests/Architecture.Tests/ArchitectureConformanceTests.g.cs` asserting `ShouldNot().HaveDependencyOnAny(...)` for every forbidden component namespace and external infrastructure namespace (`Microsoft.EntityFrameworkCore`, `System.Net.Http`, `System.IO`, `System.Data`, `Npgsql`, `Dapper`, `StackExchange.Redis`, etc.).

---

## 9. Use Case 8 — Safe AI Coding-Agent Refactoring with Gated Prompts & Sandboxing

**Problem:** Autonomous coding agents frequently overshoot refactoring scope, edit unrelated files, or silently bypass architecture rules.

**How Boxes.NET constrains agents:**
1. **No Unplanned Edits**: `MigrationPlan` cannot open the execution gate (`MigrationPlanner.BeginExecution`) while `Status != ReadyToExecute` or `UnresolvedCount > 0`.
2. **Minimal AST Context Slices**: Every `.c4engine/prompts/obl-xxx.md` artifact contains only the exact caller method body, target signature, parameter/return types, `SemanticModel.AnalyzeDataFlow` reads/writes, scaffolded contracts, and `forbiddenNamespaces`.
3. **Strict File-Scope Sandbox**: Before and after each obligation runs via `--agent-cmd`, `ScopedAgentExecutor` hashes every workspace file with SHA-256 and runs the Z3-verified `PromptCompiler.ValidateFileScope`. Any modification outside `scopedFiles` (or newly created files inside the owning component's container directory) immediately halts execution with `InvalidScopeModification`.
4. **Post-Condition Verification Gate**: `MigrationRunner` holds a compile-time linear `[MustConsume] PendingVerificationGate` token (`VER007`) that can only be discharged by running post-condition `c4 verify` (`CompleteVerification`) or explicitly rolling back (`Obligation.Discard`).

**Environment variables passed to `--agent-cmd`:**
- `BOXES_OBLIGATION_ID` — e.g. `obl-002`
- `BOXES_PROMPT_JSON` — path to `.c4engine/prompts/obl-002.json`
- `BOXES_PROMPT_MD` — path to `.c4engine/prompts/obl-002.md`
- `BOXES_REPO_ROOT` — absolute repository root
- `BOXES_SCOPED_FILES` — semicolon-separated list of permitted files

---

## 10. Diagnostic Reference (`C4ERR001`, `C4ARCH001`–`C4ARCH004`)

| Diagnostic ID | Default Severity | Trigger Condition | Typical Fix |
|---|---|---|---|
| `C4ERR001` | Warning (Extractor) | Type resides in a non-excluded architectural assembly but matches no component namespace or `[Component]` attribute during `c4 extract`. | Move type into a mapped namespace, add `[Component("cmp-id")]`, or register a new component in `architecture.c4.json`. |
| `C4ARCH001` | **Error** | Illegal cross-component dependency: Component `A` references a symbol in Component `B` with no declared edge `A -> B` in `architecture.rules.json`. | Remove the coupling, introduce a shared contract/event, invert via a Port interface, or explicitly declare `A -> B` in `c4 codesign`. |
| `C4ARCH002` | **Error** | Illegal symbol kind across a valid edge: Component `A` references a concrete `Class` or `Struct` in `B` where `allowedSymbolKinds` restricts the edge (e.g. `Interface`, `Record`, `Enum`). | Depend on an interface or immutable record contract instead of the concrete implementation class. |
| `C4ARCH003` | Warning | Unmapped symbol: Type in an architectural assembly matches no component `rootNamespaces` or `[Component]` attribute at compile time. | Place the type under a declared component namespace or annotate with `[Component("cmp-id")]`. |
| `C4ARCH004` | **Error** | Forbidden infrastructure dependency: Component marked `allowExternalInfra: false` references a banned namespace (`System.IO`, `System.Net.Http`, `Microsoft.EntityFrameworkCore`, etc.) or disallowed target stereotype. | Invert the dependency behind a domain Port interface implemented inside an `InfrastructureAdapter` component (`allowExternalInfra: true`). |

---

## 11. CLI Command Reference

All commands support `--format text|elm|json`, `--agent` (or `BOXES_AGENT=1`), and `--max-items <N>`.

| Command | Purpose | Key Flags |
|---|---|---|
| `c4 init` | One-command onboarding: baseline `architecture.c4.json`, `architecture.rules.json`, Mermaid, NetArchTest, and optional MSBuild analyzer wiring | `--sln <path>`, `--harden`, `--out-dir <dir>` |
| `c4 status` | One-shot agent orientation reporting baseline/rules/plan state + exact `nextCommands[]` | `--sln <path>`, `--fast` |
| `c4 doctor` | Verify C4-IR validity, `architecture.rules.json` freshness, MSBuild analyzer wiring, and live conformance | `--sln <path>` |
| `c4 query` | Token-efficient targeted architecture queries (never dumps giant JSON into LLM context) | `--sln <path>`, `--components`, `--smells`, `--cycles`, `--who-depends-on <id>`, `--dependencies-of <id>`, `--call-sites <src> --to <tgt>` |
| `c4 explain` | Instant structured rule rationale, severity, and fix commands (with typo suggestions) | `--code <C4ARCH001..004\|C4ERR001\|all>` |
| `c4 extract` | Derive live `C4_v1`, telemetry, smells, Mermaid & Structurizr views | `--sln <path>`, `--baseline <c4.json>`, `--out-dir <dir>`, `--git-commits <N>`, `--write-baseline` |
| `c4 verify` | Verify live codebase conformance against `architecture.c4.json` (Elm source snippets + non-zero exit on errors) | `--sln <path>`, `--baseline <c4.json>` |
| `c4 mutate` | Stateless atomic C4 mutations with live Smell Delta, Blast-Radius Preview, and `"Did you mean ...?"` typo hints | `--in <v1.json>`, `--out <v2.json>`, `--sln <path>`, `--op "<mutation>"`, `--dry-run` |
| `c4 codesign` | Interactive or scripted studio with smell inspection, atomic mutations, and live blast-radius preview | `--sln <path>`, `--out <c4.json>`, `--script <file>` |
| `c4 plan` | Compute `Diff(C4_v1, C4_v2)`, slice AST DataFlow contexts, compile scoped prompt packages | `--from <v1.json>`, `--to <v2.json>`, `--sln <path>`, `--out <plan.json>`, `--resolve <prompts.json>`, `--non-interactive` |
| `c4 resolve` | Stateless single-obligation prompt compiler advancing `PendingResolution` → `ReadyToExecute` | `--plan <plan.json>`, `--obligation <obl-id>`, `--pattern <Pattern>`, `--prompt "<text>"`, `--scaffold "<comp:Kind:Name:Def>"`, `--forbid "<ns>"`, `--scoped-file "<path>"` |
| `c4 apply` | Execute `ReadyToExecute` plan (Stage A deterministic + Stage B sandboxed agent + Stage C guardrails & verify) | `--plan <plan.json>`, `--sln <path>`, `--agent-cmd <cmd>`, `--git-checkpoint`, `--run-tests` |

---

## 12. Correct-by-Construction Guarantees (`Verifiable.NET` + Z3)

Every build of `Boxes.Core` runs Z3 SMT verification (`VERIFIABLE_AGENT=1 ./scripts/verify.sh`), formally proving:

- **No invalid IDs or out-of-range ratios**: All entity IDs, line numbers, bounded counts, and `[0.0, 1.0]` ratios (`UnitInterval`) are enforced by `[TypeAlias<T>]` predicates.
- **No self-edges**: `C4Relationship.IsNonSelfEdge` (`SourceId != TargetId`).
- **Exact Instability boundary laws**: `CouplingMetrics.SatisfiesInstabilityBoundaryLaws` (`Ce == 0 => I == 0`; `Ca == 0 && Ce > 0 => I == 1`; `0 <= I <= 1`; no overflow or division by zero).
- **Unbypassable execution gate**: `MigrationPlan.RespectsExecutionGate` proved across all 4 plan-producing methods via `Verifiable.Query` (`Status ∈ {ReadyToExecute, Verified} => UnresolvedCount == 0`).
- **Linear verification obligation**: `[MustConsume] PendingVerificationGate` enforced across `Boxes.Roslyn` (`VER007`) so `MigrationRunner` cannot silently skip post-condition verification.
- **Exact sandbox soundness**: `ScopeValidationReport.IsScopeConsistent` (`IsValid == (OutOfScopeFiles.Count == 0)`).
