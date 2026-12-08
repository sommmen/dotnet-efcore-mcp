# connections intent

- **Scope:** connections (`src/DotnetEfCoreMcp.Server/Connections`, `docs/development/connections.md`, `startup-derived-connections.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-CON-01 — Explicit access policy, fail closed

Every connection names the `DbContext` types it may use through a mandatory `AccessPolicy`; with no matching entry the server refuses rather than falling back.

- **Strength:** MUST
- **Refines:** EFM-SAFE
- **Rationale:** An implicit default connection is how an agent ends up querying the wrong database.
- **Details:** [docs/configuration.md](../../../docs/configuration.md#configure-connections-server-side-only)

## EFM-CON-02 — Startup-derived connections are opt-in

Connections derived from the target application's own startup code are explicitly enabled and run out of process only, never by default.

- **Strength:** MUST
- **Refines:** EFM-SECRET
- **Rationale:** Executing application startup code is a trust decision the operator must make knowingly.
- **Details:** [docs/development/startup-derived-connections.md](../../../docs/development/startup-derived-connections.md)

## EFM-CON-03 — Registry changes apply without restart

Edits to the connection registry are picked up by a running server.

- **Strength:** SHOULD
- **Refines:** ORG-OOB
- **Rationale:** Restarting a stdio server drops the agent session, so config changes should not force it.
- **Status:** proposed