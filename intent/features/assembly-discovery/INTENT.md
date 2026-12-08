# assembly-discovery intent

- **Scope:** assembly-discovery (`src/DotnetEfCoreMcp.Server/AssemblyLoading`, `DbContextDiscovery`, `tests/Fixtures`, `docs/development/assembly-*.md`, `dbcontext-discovery.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-ASM-01 — Load compiled output only

Targets are loaded as compiled DLLs in an isolated, collectible context, without running or modifying application source.

- **Strength:** SHOULD
- **Refines:** EFM-NOAPP
- **Rationale:** Loading build output keeps the target untouched and lets a rebuild be picked up without restarting the server.
- **Details:** [docs/development/assembly-loading.md](../../../docs/development/assembly-loading.md)

## EFM-ASM-02 — Mismatched EF Core versions are reported

A target built on a different EF Core major than the running server is reported with an actionable message, not crashed on or silently mis-served.

- **Strength:** SHOULD
- **Refines:** ORG-OBS-02, EFM-COMPAT
- **Rationale:** EF Core is only binary compatible within one major, so a mismatch is a setup problem the user can fix once told.
- **Details:** [docs/development/efcore-major-versions.md](../../../docs/development/efcore-major-versions.md)