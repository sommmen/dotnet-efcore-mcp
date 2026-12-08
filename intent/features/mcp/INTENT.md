# mcp intent

- **Scope:** mcp (`src/DotnetEfCoreMcp.Server/Tools`, `Hosting`, `Telemetry`, `docs/mcp-tool-contract.md`, `docs/development/mcp-tools.md`, `observability.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-MCP-01 — One catalog for MCP and CLI

Every operation is defined once in the tool catalog and exposed through both the MCP server and the CLI.

- **Strength:** SHOULD
- **Refines:** ORG-EVOL-03
- **Rationale:** Two parallel definitions drift apart and double the surface to test and document.
- **Details:** [docs/development/cli-surface.md](../../../docs/development/cli-surface.md)

## EFM-MCP-02 — Stable tool contract

Tool names, parameters and response shapes change deliberately, and a change to the advertised tool list is visible in a test.

- **Strength:** SHOULD
- **Rationale:** Agents, hooks and skills are written against the contract, so silent changes break them.
- **Details:** [docs/mcp-tool-contract.md](../../../docs/mcp-tool-contract.md)
- **Status:** proposed

## EFM-MCP-03 — stdout belongs to the protocol

Nothing but valid MCP messages is written to stdout in MCP mode; diagnostics and notices go to stderr, and telemetry export is off by default.

- **Strength:** MUST
- **Refines:** ORG-OBS-05
- **Rationale:** A stray stdout line corrupts the MCP stream.
- **Details:** [docs/development/update-notification.md](../../../docs/development/update-notification.md)