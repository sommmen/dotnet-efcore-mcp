# query-execution intent

- **Scope:** query-execution (`src/DotnetEfCoreMcp.QueryHost`, `src/DotnetEfCoreMcp.Server/Querying`, `Mutations`, `Compilation`, `docs/development/query-execution*.md`, `mutations.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-QRY-01 — Read-only by default

`run_query` cannot write; mutations and raw SQL are off by default and never available for production or read-only connections.

- **Strength:** MUST
- **Refines:** EFM-SAFE
- **Rationale:** Writes must be a deliberate operator decision, not something a query can do by accident.
- **Details:** [docs/development/mutations.md](../../../docs/development/mutations.md#security-model)

## EFM-QRY-02 — Query isolation out of process

User queries are compiled and run in a separate query host so a bad query cannot take down or pollute the server.

- **Strength:** SHOULD
- **Rationale:** Compiled agent-authored code is untrusted and its dependencies must not clash with the server's.
- **Details:** [docs/development/query-execution.md](../../../docs/development/query-execution.md)

## EFM-QRY-03 — Bounded results

Result size, compile time and query time are capped by default, and the response says when a cap truncated it.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-02, ORG-FRUGAL
- **Rationale:** Unbounded result sets burn agent context and database time, and a silent cap reads as the whole answer.
- **Status:** proposed