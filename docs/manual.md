# Boxes.NET Manual

**Architecture-as-Code & Deterministic C4 Refactoring for .NET.**
Source of truth: `architecture.c4.json`. Diagrams (`architecture.mmd`, `.c4engine/architecture.dsl`) are read-only projections.

---

## 1. Mental Model

```
Code (.sln) ──[c4 extract]──▶ C4_v1 + Telemetry + Smells
                                  │
                            [c4 mutate / codesign]
                                  ▼
Code (.sln) ◀──[c4 apply]─── MigrationPlan ◀──[c4 plan / resolve]── C4_v2
                    │
                    ▼
        architecture.rules.json + C4ArchitectureAnalyzer.dll (C4ARCH001–004)
```

**Symbol-to-Component Precedence:**
1. `[Component("cmp-id")]` on type or assembly (`Boxes.Attributes`).
2. Longest `rootNamespaces` prefix within `assemblyName`.
3. Unmapped type in tracked assembly → `C4ERR001` / `C4ARCH003`.

---

## 2. Agent-First Setup

```bash
export BOXES_AGENT=1        # Elm snippets + <boxes-*> JSON envelopes; never blocks stdin
export BOXES_MAX_ITEMS=25   # Cap findings/smells/call-sites
```

| Exit Code | Meaning |
|---|---|
| `0` | Success / Conformant / Verified / Healthy |
| `1` | Drift (`c4 verify`), gated plan blocked (`PendingResolution`), sandbox violation, unhealthy `c4 doctor` |
| `2` | Invalid args / JSON / unknown ID (returns `"suggestion"` via Damerau-Levenshtein) |

---

## 3. Use Cases & Examples

### UC1 — Orient & Onboard in One Call

```bash
c4 status --sln App.sln --format json
c4 init   --sln App.sln --harden --format json
```

`c4 init --harden` extracts `architecture.c4.json`, compiles `architecture.rules.json`, renders `architecture.mmd`, emits `ArchitectureConformanceTests.g.cs`, and wires `C4ArchitectureAnalyzer.dll` into `Directory.Build.props`.

---

### UC2 — Extract Live Topology, Instability & Smells

```bash
c4 extract --sln CommerceDemo.sln --out-dir . --git-commits 100
```

Computes Martin's Instability $I = \frac{C_e}{C_a + C_e}$, Connascence (`Name < Type < Meaning < Execution`), and Git co-change `[0.0, 1.0]`.

![Stage 1: Deterministic Roslyn Extraction & Telemetry Profiler](images/01_stage1_extract_before.png)

---

### UC3 — Query Graph Without Dumping Giant JSON

```bash
c4 query --sln App.sln --components --format json
c4 query --sln App.sln --smells --format json
c4 query --sln App.sln --cycles --format json
c4 query --sln App.sln --who-depends-on cmp-membership --format json
c4 query --sln App.sln --dependencies-of cmp-orders --format json
c4 query --sln App.sln --call-sites cmp-orders --to cmp-infra --format json
```

---

### UC4 — Tame a "Big Ball of Mud" (Zero Boundaries → Hardened Hexagonal)

Sample: [`samples/BigBallOfMudDemo`](../samples/BigBallOfMudDemo/).

**1. Unbounded monolith:** `c4 extract` sees 1 opaque blob (`61` refs, `0` edges).
**2. In-place `[Component]` X-ray (zero files moved):**

```csharp
[Component("cmp-contracts")] public sealed record OrderRequest(...);
[Component("cmp-infra")]     public sealed class SqlInvoiceStore { ... }
[Component("cmp-pricing")]   public sealed class PricingService { ... }
[Component("cmp-orders")]    public sealed class OrderService { ... }
[Component("cmp-api")]       public sealed class CheckoutController { ... }
```

`c4 extract` + `c4 verify` immediately surface **9 hidden edges, 4 smells, and 13 errors** (`C4ARCH001` API→Infra, Domain→Infra, Pricing↔Orders cycle; `C4ARCH004` `File.AppendAllText` in `DomainCore`).

![Big Ball of Mud: Unbounded Monolith to In-Place Component X-Ray](images/mud_01_unbounded_to_xray.png)

**3. Plan, invert via Ports, and apply:**

```bash
c4 plan --from .c4engine/architecture.derived.json --to architecture.target.json --sln BigBallOfMud.sln --format json
c4 resolve --plan .c4engine/migration-plan.json --obligation obl-002 \
  --pattern PortAndAdapter \
  --scaffold "cmp-orders:Interface:IOrderStorePort:public interface IOrderStorePort { void SaveInvoice(OrderReceipt r); }" \
  --forbid "BigBallOfMud.Infrastructure.*" --forbid "System.IO.*" \
  --prompt "Inject IOrderStorePort into OrderService."
c4 apply --plan .c4engine/migration-plan.json --sln BigBallOfMud.sln --agent-cmd ./agent.sh
```

`cmp-infra` flips from rigid hub (`Ca=2, Ce=1, I=0.33`) to pure outer adapter (`Ca=0, Ce=2, I=1.00`).

![Big Ball of Mud: Before vs After Hardened Hexagonal Shape](images/mud_02_xray_vs_hardened_shape.png)

---

### UC5 — Break Bidirectional Cycles (`c4 mutate` / `c4 codesign`)

Sample: [`samples/CommerceDemo`](../samples/CommerceDemo/).

Stateless mutation with live Smell Delta & Blast-Radius Preview:

```bash
c4 mutate --in .c4engine/architecture.derived.json --out architecture.v2.json --sln CommerceDemo.sln \
  --op "sever-rel cmp-commerce-core-invoicing cmp-commerce-core-orders" \
  --op "sever-rel cmp-commerce-core-invoicing cmp-commerce-membership" \
  --op "rename-component cmp-commerce-core-invoicing Ledger Commerce.Core.Ledger" \
  --format json
```

![Stage 2: Co-Design Studio & Live Blast-Radius Preview](images/02_stage2_codesign_studio.png)

---

### UC6 — Gated Migration Planning & Scoped Agent Sandboxing

`c4 apply` **blocks (`exit 1`)** while any obligation lacks a compiled `ResolutionPromptPackage` (`MigrationPlan.RespectsExecutionGate`, Z3-proved).

```bash
c4 plan    --from v1.json --to v2.json --sln CommerceDemo.sln --format json
c4 resolve --plan .c4engine/migration-plan.json --obligation obl-002 \
  --pattern EventDrivenLocalProjection \
  --scaffold "cmp-commerce-contracts:Record:MemberTierChangedEvent:public sealed record MemberTierChangedEvent(Guid MemberId, decimal DiscountRate, DateTimeOffset OccurredAt);" \
  --forbid "Commerce.Membership.*" \
  --prompt "Replace MembershipRepository with MemberTierChangedEvent."
```

![Stage 3: Gated Migration Plan & AST DataFlow Prompt](images/03_stage3_plan_and_prompts.png)

During `c4 apply`:
- **Stage A**: Roslyn renames namespaces, updates `<ProjectReference>`s, writes `scaffoldContracts`.
- **Stage B**: Invokes `--agent-cmd` per obligation (`BOXES_OBLIGATION_ID`, `BOXES_PROMPT_MD`, `BOXES_PROMPT_JSON`, `BOXES_SCOPED_FILES`) and enforces SHA-256 `PromptCompiler.ValidateFileScope`.
- **Stage C**: Emits guardrails, runs `c4 verify`, discharges `[MustConsume] PendingVerificationGate` (`VER007`), sets plan → `Verified`.

![Before vs After Shape & Code Diff](images/04_before_vs_after_shape.png)

---

### UC7 — Dependency Inversion & Contract-Only Edges

```bash
c4 mutate --in c4.json --out c4.v2.json --op "invert-dep cmp-domain cmp-sql rel-port"
```

Removes `cmp-domain -> cmp-sql`; adds `cmp-sql -> cmp-domain` locked to `["Interface", "Record", "Enum"]`. Any concrete `Class` reference across that edge fails compile with `C4ARCH002`.

---

### UC8 — Compile-Time & CI Hardening

Wire in `Directory.Build.props` (auto-done by `c4 init --harden`):

```xml
<ItemGroup Condition="Exists('$(MSBuildThisFileDirectory)architecture.rules.json')">
  <AdditionalFiles Include="$(MSBuildThisFileDirectory)architecture.rules.json" />
  <Analyzer Include="$(MSBuildThisFileDirectory)tools/C4ArchitectureAnalyzer.dll" />
</ItemGroup>
```

Check health anytime:

```bash
c4 doctor --sln App.sln --format json
c4 verify --sln App.sln --format elm
```

![Stage 4: Verified Execution & Compile-Time Guardrail](images/05_stage4_verified_and_guardrail.png)

All 4 compile-time Roslyn diagnostics firing on a drift probe:

![Hardening Proof: All 4 Compile-Time Diagnostics C4ARCH001-C4ARCH004](images/mud_03_hardening_all4_diagnostics.png)

---

## 4. Diagnostics

Run `c4 explain --code <ID|all>` for live help.

| ID | Severity | Trigger | Fix |
|---|---|---|---|
| `C4ERR001` | Warning | Unmapped type in `c4 extract` | Move to `rootNamespaces` or add `[Component("...")]` |
| `C4ARCH001` | **Error** | Undeclared edge `A -> B` | Remove ref, invert via Port, or `c4 mutate ... add-rel` |
| `C4ARCH002` | **Error** | Disallowed symbol kind (e.g. `Class` vs `Interface`) | Depend on contract `Interface`/`Record`/`Enum` |
| `C4ARCH003` | Warning | Unmapped type at compile time | Move to `rootNamespaces` or add `[Component("...")]` |
| `C4ARCH004` | **Error** | Infra ref (`System.IO`, `HttpClient`, EF Core) in `allowExternalInfra: false` | `invert-dep` behind a Port in `InfrastructureAdapter` |

---

## 5. CLI Reference

Global flags: `--format text|elm|json`, `--agent` (`BOXES_AGENT=1`), `--max-items <N>`.

| Command | Purpose |
|---|---|
| `c4 init --sln <S> [--harden]` | Baseline + rules + Mermaid + NetArchTest + `Directory.Build.props` |
| `c4 status --sln <S> [--fast]` | Repo state + `nextCommands[]` |
| `c4 doctor --sln <S>` | Validate C4-IR, ruleset freshness, MSBuild wiring, conformance |
| `c4 query --sln <S> <flag>` | `--components`, `--smells`, `--cycles`, `--who-depends-on`, `--dependencies-of`, `--call-sites` |
| `c4 extract --sln <S> [--write-baseline]` | Derive `C4_v1`, Instability, Connascence, Git co-change, Mermaid |
| `c4 verify --sln <S> [--baseline <F>]` | Verify conformance (Elm snippets; exit `1` on drift) |
| `c4 mutate --in <V1> --out <V2> --op "..."` | Atomic mutations + Smell Delta + Blast Radius |
| `c4 codesign --sln <S> [--script <F>]` | Interactive / scripted co-design studio |
| `c4 plan --from <V1> --to <V2> [--sln <S>]` | Diff + AST DataFlow slices + `MigrationPlan` |
| `c4 resolve --plan <P> --obligation <ID> ...` | Compile prompt package (`PendingResolution` → `ReadyToExecute`) |
| `c4 apply --plan <P> --sln <S> [--agent-cmd <C>]` | Stage A + Stage B sandbox + Stage C guardrails → `Verified` |
| `c4 explain --code <ID\|all>` | Diagnostic rationale and fix command |

---

## 6. Formal Guarantees (`Boxes.Core` + Z3)

`Boxes.Core` compiles under `[assembly: Verifiable]` + `<VerifiableClosedEnums>true</VerifiableClosedEnums>`:
- **`[TypeAlias<T>]`**: non-empty IDs, 1-based lines, bounded counts, `UnitInterval ∈ [0, 1]`.
- **`[Invariant]`**: `SourceId != TargetId`; Instability boundary laws; `RespectsExecutionGate`; `IsConformantConsistent`; `IsScopeConsistent`.
- **`[MustConsume]`**: `PendingVerificationGate` prevents skipping Stage C verification (`VER007`).
