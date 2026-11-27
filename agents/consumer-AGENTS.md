<!--
  Copy this section into your .NET repository's AGENTS.md or CLAUDE.md when using Boxes.NET.
  It instructs coding agents how to respect compile-time C4 architecture boundaries and use `c4`.
-->

## Architecture Boundaries (Boxes.NET)

This repository enforces its C4 component architecture at compile time via `architecture.c4.json`, `architecture.rules.json`, and `C4ArchitectureAnalyzer.dll`.

Always set `BOXES_AGENT=1` (or pass `--format json`) when calling `c4`.

### Orient Before Editing
```bash
c4 status --sln <App.sln> --format json
c4 query  --sln <App.sln> --components --format json
```

### Before Adding a Cross-Component Reference
Check allowed edges and symbol kinds first:
```bash
c4 query --sln <App.sln> --dependencies-of <your-component-id> --format json
```

### When the Compiler Reports `C4ARCH001`–`C4ARCH004`
- **`C4ARCH001` (Illegal edge)**: Do NOT add undeclared dependencies between components. Pass data through an existing `SharedContract` record, invert the dependency behind a Port interface, or ask the user before altering `architecture.c4.json`.
- **`C4ARCH002` (Illegal symbol kind)**: Depend on an `Interface`, `Record`, or `Enum` in the target component—never instantiate or reference its concrete `Class`.
- **`C4ARCH003` (Unmapped type)**: Place new types under an existing component's `rootNamespaces`, or tag them with `[Component("cmp-id")]`.
- **`C4ARCH004` (Forbidden infrastructure)**: Components with `allowExternalInfra: false` (`DomainCore`) must stay pure—no `System.IO`, `System.Net.Http`, EF Core, SQL, or direct `InfrastructureAdapter` references. Define a Port interface in the domain component and implement it in an `InfrastructureAdapter`.
- Need details? Run `c4 explain --code <C4ARCH00X> --format json`.

### Never Bypass the Guardrails
- **Do NOT** add `#pragma warning disable C4ARCH...` or `[SuppressMessage]`.
- **Do NOT** edit `architecture.rules.json` by hand (it is compiled from `architecture.c4.json`; check sync with `c4 doctor --sln <App.sln>`).
- **Do NOT** bypass `.c4engine/migration-plan.json` gates—resolve obligations with `c4 resolve` and execute via `c4 apply`.
