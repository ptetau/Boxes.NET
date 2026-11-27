# AGENTS.md — Agent UX Guide for Boxes.NET

Boxes.NET is built primarily for LLM coding agents to inspect, reshape, refactor, and harden .NET architectures in tight, deterministic, zero-REPL loops.

## 1. Environment Variables (Always Set These in Agent Runs)

| Variable | Effect |
| --- | --- |
| `BOXES_AGENT=1` | Switches default output to Elm-style diagnostics with source snippets, caps noisy lists, never blocks waiting for interactive stdin, and appends a single-line `<boxes-<cmd>>{...}</boxes-<cmd>>` JSON envelope to every command. |
| `BOXES_MAX_ITEMS=n` | Overrides the default cap (`25` in agent mode) on findings/smells/call-sites to protect context window budget. |
| `VERIFIABLE_AGENT=1` | Emits single-line `<verifiable-counterexample>{...}</verifiable-counterexample>` JSON on Z3 proof failures (`VER102`) when modifying `Boxes.Core`. |
| `VERIFIABLE_Z3_PATH` | Optional explicit path to `z3` binary (auto-discovers `~/.verifiable/z3/z3` and `PATH`). |

## 2. Deterministic Agent Workflow (Zero-REPL, Stateless Commands)

Always pass `--format json` for pure JSON, or run with `BOXES_AGENT=1` (`--format elm`) for Elm diagnostics + `<boxes-*>` JSON envelopes.

```bash
# 1. Orient in one call — prints repo state + exact nextCommands[]
c4 status --sln App.sln --format json

# 2. Onboard & harden a new repo in one command (baseline + rules + Mermaid + NetArchTest + Directory.Build.props)
c4 init --sln App.sln --harden --format json

# 3. Ask targeted, token-efficient architecture questions (never dump giant JSON into context)
c4 query --sln App.sln --components --format json
c4 query --sln App.sln --smells --format json
c4 query --sln App.sln --cycles --format json
c4 query --sln App.sln --who-depends-on cmp-orders --format json
c4 query --sln App.sln --dependencies-of cmp-orders --format json
c4 query --sln App.sln --call-sites cmp-orders --to cmp-infra --format json

# 4. Reshape target architecture atomically (returns Smell Delta + Blast-Radius Preview + typo suggestions)
c4 mutate --in .c4engine/architecture.derived.json --out architecture.v2.json --sln App.sln \
  --op "sever-rel cmp-pricing cmp-orders" \
  --op "invert-dep cmp-orders cmp-infra rel-ports" \
  --format json

# 5. Compute gated MigrationPlan + Minimal AST DataFlow slices (never prompts stdin in agent mode)
c4 plan --from .c4engine/architecture.derived.json --to architecture.v2.json --sln App.sln --format json

# 6. Resolve obligations one-by-one via CLI flags (promotes PendingResolution -> ReadyToExecute automatically)
c4 resolve --plan .c4engine/migration-plan.json --obligation obl-001 \
  --pattern PortAndAdapter \
  --scaffold "cmp-orders:Interface:IOrderStorePort:public interface IOrderStorePort { void Save(); }" \
  --forbid "App.Infrastructure.*" \
  --prompt "Inject IOrderStorePort into OrderService instead of instantiating SqlStore directly." \
  --format json

# 7. Execute ReadyToExecute plan (Stage A deterministic + Stage B sandboxed agent + Stage C guardrails & verify)
c4 apply --plan .c4engine/migration-plan.json --sln App.sln --agent-cmd "./agent-runner.sh" --format json

# 8. Verify health & compile-time analyzer wiring
c4 doctor --sln App.sln --format json
c4 explain --code C4ARCH004 --format json
```

## 3. Deterministic Exit Codes

| Exit Code | Meaning |
| --- | --- |
| `0` | Success / Conformant / Verified / Healthy |
| `1` | Architectural drift (`c4 verify`), blocked execution gate (`PendingResolution`), sandbox violation (`InvalidScopeModification`), or unhealthy `c4 doctor` |
| `2` | Invalid arguments, malformed JSON, or unknown ID/command (includes Damerau-Levenshtein `"Did you mean ...?"` suggestion + valid IDs) |

## 4. Working on Boxes.NET Itself

- **`src/Boxes.Core`** is sealed under `[assembly: Verifiable]` with `<VerifiableClosedEnums>true</VerifiableClosedEnums>`. Keep it strictly pure functional (no mutation, no exceptions, no ambient authority) and prove invariants/state transitions with Z3.
- **`src/Boxes.Roslyn`** is checked by `Verifiable.Analyzers` (`VER007`) so linear `[MustConsume] PendingVerificationGate` tokens can never be dropped.
- **`src/Boxes.Analyzer`** targets `netstandard2.0` with **zero runtime dependencies** (`MinimalJson.cs`) so `C4ArchitectureAnalyzer.dll` loads standalone in MSBuild/`csc`.
- **One-command verification**: `./scripts/verify.sh` (runs Z3 compile-time proofs + all unit, Roslyn analyzer, and end-to-end integration tests).

## 5. Documentation & Drop-In Consumer Guide

- Compact LLM prompt reference: `llms.txt`
- Drop-in `AGENTS.md` for consumer `.NET` repositories: `agents/consumer-AGENTS.md`
- Full recipe manual (8 use cases): `docs/manual.md`
