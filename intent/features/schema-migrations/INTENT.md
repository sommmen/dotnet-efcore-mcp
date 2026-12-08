# schema-migrations intent

- **Scope:** schema-migrations (`src/DotnetEfCoreMcp.Server/Schema`, `Migrations`, `docs/development/schema-discovery.md`, `migration*.md`, `efcore-major-versions.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-SCH-01 — Reflect the real EF model

Schema comes from the target's compiled `DbContext`, so Fluent API configuration, value converters and owned types are what the agent sees.

- **Strength:** SHOULD
- **Rationale:** A schema reconstructed from the database would disagree with the model the queries actually run against.
- **Details:** [docs/development/schema-discovery.md](../../../docs/development/schema-discovery.md)

## EFM-SCH-02 — Investigate, never apply

Migration and schema-drift tools only inspect and generate script text; they never apply migrations or change the database.

- **Strength:** MUST
- **Refines:** EFM-SAFE
- **Rationale:** Reporting drift is safe on any connection precisely because nothing here can change the schema.
- **Details:** [docs/development/migration-diagnostics.md](../../../docs/development/migration-diagnostics.md)