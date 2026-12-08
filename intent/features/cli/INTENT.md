# cli intent

- **Scope:** cli (`src/DotnetEfCoreMcp.Server/Cli`, `Updates`, `docs/cli.md`, `docs/development/cli-surface.md`, `update-notification.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-CLI-01 — MCP stays the default mode

Launching with no arguments still starts the MCP server; the CLI is additive and never changes MCP behavior.

- **Strength:** MUST
- **Rationale:** Existing MCP client registrations must keep working unchanged.
- **Details:** [docs/development/cli-surface.md](../../../docs/development/cli-surface.md)

## EFM-CLI-02 — Notify about updates, never auto-update

The server tells the user a newer version exists and never installs one.

- **Strength:** SHOULD
- **Refines:** ORG-OOB
- **Rationale:** Ecosystem tools that auto-update do so only opt-in, and a silent upgrade can break a working setup.
- **Details:** [docs/development/update-notification.md](../../../docs/development/update-notification.md)

## EFM-CLI-03 — Token-efficient agent output

CLI output is compact and structured for agents, with explicit truncation and a `--full` escape hatch.

- **Strength:** SHOULD
- **Refines:** ORG-FRUGAL, ORG-OOB-02
- **Rationale:** Agent context is a budget and output it cannot act on is waste.
- **Status:** proposed