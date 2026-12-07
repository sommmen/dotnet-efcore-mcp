# MCP tool contract

All tools are `[McpServerTool]`-attributed methods on a single class and operate against
exactly one currently-loaded target assembly at a time (see `load_assembly`).
Errors are surfaced as `ModelContextProtocol.McpException` with an actionable message
(no connection strings, no raw stack traces).

Successful tool payloads use [TOON](https://github.com/CharlesHunt/ToonDotNet) by default,
which reduces structural overhead for agent consumption. This affects only the text content
returned by each tool: the stdio transport remains MCP JSON-RPC. To retain the legacy,
indented JSON tool payloads, set `ToolOutput:Format` to `json` (for example,
`dotnet user-secrets set "ToolOutput:Format" "json"`).

| Tool | Parameters | Returns |
|---|---|---|
| `list_assembly_candidates` | `workspacePath?: string` (defaults to the working directory; the CLI's `--workspace`), `pathFilter?: string`, `includeAllBuilds?: bool` | `workspacePath` and DbContext-first (application assemblies before test projects), preference-ordered `candidates` (assembly path, project, configuration, target framework, write time, preferred flag). By default, one preferred candidate per project is returned with `otherBuildsOfThisProject`; set `includeAllBuilds` to list every configuration/TFM output. |
| `load_assembly` | `assemblyPath: string`, `targetName?: string` | Loaded assembly path/time and discovered `DbContext` names, full names, and construction kinds. Pass `targetName` to register an additional named target instead of replacing the default one. |
| `list_contexts` | `targetName?: string` | Current assembly path, stale flag, and discovered contexts; `hiddenByAccessPolicy` counts contexts the active connection's access policy hides (with a warning) |
| `get_schema` | `contextName?: string`, `connectionName?: string`, `page?: int`, `pageSize?: int`, `cursor?: string`, `targetName?: string` | A bounded entity page with properties (CLR type, nullability, PK/FK/concurrency-token flags, column name/type), keys, relationships, navigations, and inheritance metadata. Follow `nextCursor` for page-size-independent continuation. |
| `list_entities` | `contextName?: string`, `connectionName?: string`, `targetName?: string` | Lightweight policy-filtered list of entity CLR names and relational table names for discovery before requesting a full schema. |
| `get_entity_schema` | `entityName: string`, `contextName?: string`, `connectionName?: string`, `targetName?: string` | Complete policy-filtered definition for one exact entity (same shape as `get_schema`'s `entities`). Builds and caches the resolved context's schema on demand. |
| `search_schema` | `contextName?: string`, `query: string`, `maxResults?: int`, `connectionName?: string`, `targetName?: string` | Compact, case-insensitive substring matches (`entityName`, `entityNameMatched`, `matchingProperties`, `matchingRelationships`) across entity/property/relationship names, plus `totalMatchCount` and `truncated`. `maxResults` defaults to 10 and is capped at 25. Same lazy cache-build behavior as `get_entity_schema`. |
| `run_query` | `contextName: string`, `query: string`, `connectionName?: string`, `targetName?: string`, `include?: string[]`, `pagination?: { mode: "cursor", cursor?: string }` | Root DbSet name, scalar-or-sequence result, effective sequence page size, safely projected rows, a `hasMoreRows` continuation flag, and (in cursor mode) a `nextCursor`. `include` accepts dot-separated navigation paths (e.g. `["Orders.OrderLines"]`), validated against the EF Core model before execution (unknown/scalar segments, cycles, repeated navigations, and duplicate paths are rejected, subject to `MaxIncludeDepth`/`MaxIncludeCount`); when supplied, each collection level is deterministically ordered and capped server-side at `MaxIncludedCollectionItems` before materialization, and only the requested branches are projected. |
| `preview_query_sql` | `contextName: string`, `query: string`, `connectionName?: string`, `targetName?: string`, `include?: string[]` | The provider-generated SQL for a `run_query`-style expression, obtained from the compiled, unexecuted `IQueryable` via `ToQueryString()`. Uses the same execution-mode routing as `run_query`, so it works in every `QueryExecution:Mode` (including the default `Auto`); `ApplicationFactory` connections require an isolated mode (`OutOfProcess`, `Pooled`, or `Auto`). When successful, the `ToQueryString()` call itself never opens a database connection, runs a command, or reads/writes rows — however, a caller-supplied expression may force enumeration or execute side effects before that point. Rejects scalar/element results, already-materialized results, and non-translatable operators (e.g. `Zip`) with a message directing the caller to `run_query` instead. `include` is validated identically to `run_query` and reflected in the previewed SQL (including any split-query plan applied for nested collection includes). |
| `run_sql_query` | `contextName: string`, `sql: string`, `connectionName?: string`, `parameters?: object[]` | Rows, row count, affected rows, maximum rows, and more-rows flag; disabled by default and restricted to development `ReadWrite` connections |
| `test_connection` | `contextName: string`, `connectionName?: string` | Redacted connection-health diagnostic: context name, resolved connection name, provider, environment, and a `healthy`/`failed`/`timedOut` status. Never returns query rows, schema, or a connection string, and never changes the active connection |
| `insert_entity` | `contextName: string`, `entity: string`, `values: object`, `connectionName?: string` | Inserted scalar values and actual affected rows; disabled by default and restricted to development `ReadWrite` connections |
| `update_entity` | `contextName: string`, `entity: string`, `key: object`, `values: object`, `concurrency?: object`, `connectionName?: string` | Updated scalar values and actual affected rows, or a stable not-found-or-concurrency-conflict result |
| `delete_entity` | `contextName: string`, `entity: string`, `key: object`, `concurrency?: object`, `connectionName?: string` | Actual affected rows, or a stable not-found-or-concurrency-conflict result |
| `list_migrations` | `contextName: string`, `connectionName?: string`, `migrationsAssembly?: string`, `fullLists?: bool` | Known, applied, and pending migrations plus `databaseExists` and `appliedStateAvailable`, and `dotnet ef`-style diagnostics: `migrations[]`, `knownMigrationCount`, `lastAppliedMigration`, `unknownAppliedMigrations`, `pendingMigrations[].outOfOrder`, `hasPendingModelChanges`. Always available on every connection, including production and `ReadOnly` (read-only, no DDL/DML) |
| `describe_migration` | `contextName: string`, `migrationId: string`, `connectionName?: string`, `migrationsAssembly?: string`, `direction?: "up" \| "down"` | The structured operations (`kind`, table, column, type, nullability, …) of one migration, matched by full ID or unique suffix, plus `operationCount`. Never opens the database; available on every connection |
| `compare_schema` | `contextName: string`, `connectionName?: string`, `migrationsAssembly?: string`, `tables?: string[]`, `includeExtras?: bool` | Live catalog vs. EF model: `notInDatabase`, `different`, optional `extraInDatabase`, `hasDifferences`, `comparedTableCount`, `truncated`. Missing tables/columns include migration attribution. Always available, including production and `ReadOnly` |
| `generate_migration_script` | `contextName: string`, `connectionName?: string`, `fromMigration?: string`, `toMigration?: string`, `idempotent?: bool`, `migrationsAssembly?: string` | The SQL EF Core's `IMigrator.GenerateScript` would produce between two migration IDs — never executed. Disabled by default |
| `list_connections` | *(none)* | Registered connections with provider, access mode, environment, source, production flag, and which is active, plus `registryLoadedAtUtc`. Connection strings are never exposed |
| `reload_connections` | *(none)* | Forces a re-read of the connection registry configuration and reports `addedConnections`/`removedConnections` plus the refreshed list. Opens no database connection and runs no query; the active connection is preserved when it still exists |
| `swap_connection` | `connectionName: string`, `allowProduction?: bool` | The new active connection. Production connections require `allowProduction: true` |
| `list_loaded_assemblies` | *(none)* | Every registered target assembly (logical name, source path, load timestamp, default flag) |
| `select_target` | `targetName: string` | The new default target used when `targetName` is omitted elsewhere. Does not unload any other target. The target loaded without a `targetName` is named `default` and can be selected by that name; warns when the selected target contains no DbContext |
| `onboard` | `workspacePath?: string`, `apply?: bool`, `scope?: string`, `what?: string`, `force?: bool` | What hooks/skills exist and what is installed (read-only by default), plus any pending update notice. `apply: true` also requires the server-side `Onboarding:AllowInstall` setting |

`query` is Roslyn-compiled C# rooted at an exact, public `DbSet<T>` property on the selected
context, such as `Customers.Where(c => c.Age > 18).Select(c => new { c.Id, c.Name })`.
If the trimmed text parses as one complete expression, the server wraps it as `return <query>;` (this is the currently supported execution path). An optional single trailing `;` is accepted and stripped.
If the query uses a top-level `{ ... }` block or contains multiple statements, the server rejects it: statement mode is **not supported** by design due to access-policy enforcement constraints. Expression-mode queries (the currently supported path) allow the server to validate entity access before compilation. For full P0 #9 status, see the [development guide](development/query-execution.md).

The compiled query source automatically brings in a `using` for the DbContext's own namespace
and every `DbSet<T>` entity type's namespace (plus one level of enum properties declared on
those entities), so sibling types that live alongside the context or its entities — including
enums such as `PartnerType.Transport` — can usually be referenced unqualified, the same way an
inherited `DbSet` property like `Orders` already resolves without qualification. If a type lives
in a different namespace than the context/entities (or its short name collides with another
type reachable this way), qualify it explicitly (e.g. `MyNamespace.PartnerType.Transport`).

`IQueryable` results are materialized server-side and capped at 50 rows by default (up to a configured maximum of 200 rows, unless
reconfigured); no terminal `.ToList()`/`.FirstOrDefault()` call is required. Results are not
automatically ordered; add an explicit `OrderBy()` when using `Skip()`/`Take()` to ensure stable
pagination. Scalars are returned as scalars. Non-`IQueryable` results (for example a client-side
`Zip` after `AsEnumerable()` or an already-materialized `List<T>`) are also returned as scalars
rather than row-shaped query results.

For forward-only keyset paging, pass `pagination: { mode: "cursor" }` with an explicitly
ordered mapped-entity query; each response with `hasMoreRows: true` returns an opaque
`nextCursor` for the next request. Cursor mode appends primary-key tie-breakers, rejects
`Skip()`, and is omitted entirely for legacy offset/`Take` paging.

Queries default to `QueryTrackingBehavior.NoTracking`. An explicit `.AsTracking()` can opt back
into tracking, but `SaveChanges()` remains blocked unless the server operator enables
`QueryExecution:AllowMutationsInRunQuery` and the selected connection is both non-production and
`ReadWrite`.

`run_sql_query` is an explicitly opt-in escape hatch for development diagnostics and migrations;
prefer the always-on `run_query` whenever its LINQPad-style C# contract is sufficient.
Enable raw SQL only in a local or development server configuration, then restart the MCP server;
it cannot be enabled per request or per agent session:

```powershell
dotnet user-secrets set "RawSqlExecution:Enabled" "true"
# Or for the current process:
$env:DOTNETEFCOREMCP_RAWSQLEXECUTION__ENABLED = "true"
```

Disabled gated tools (`run_sql_query`, `generate_migration_script`, `insert_entity`, `update_entity`,
`delete_entity`) are not listed by `tools/list` at all, so an MCP client only sees them once the matching
gate is enabled and the server restarted. The CLI still lists every command.

Raw SQL positional values must use provider parameters named `@p0`, `@p1`, and so on (for
example, `SELECT * FROM Users WHERE Id = @p0` with `parameters: [42]`); values are passed as
ADO.NET parameters rather than interpolated. Result rows are materialized up to the configured
maximum (200 by default), but the command itself is not rewritten with a dialect-specific
`LIMIT` or `TOP`. The tool remains unavailable for production and `ReadOnly` connections even
when globally enabled. On an eligible development `ReadWrite` connection it can run mutating
SQL, including `DELETE`, `TRUNCATE`, or schema changes—enable it only where that risk is
acceptable.

Schema and query tools need a configured connection because constructing the `DbContext` (even
for schema-only inspection) needs its provider and connection string. With multiple configured
connections, omitting `connectionName` uses the active connection selected by `swap_connection`;
pass `connectionName` to override that selection. `get_schema`, `get_entity_schema`,
`search_schema`, and query tools all follow this same rule.

`list_migrations` is always-on, read-only inspection (no DDL/DML, never mutates the target
database): it reports which migrations the assembly knows about, which are recorded as applied
in `__EFMigrationsHistory`, and which are pending. When the target database is unreachable,
`databaseExists` is `false`, every known migration is reported pending, and
`appliedStateAvailable` is `false` rather than presenting metadata as confirmed applied state.
Like `dotnet ef migrations list`, it also returns every known migration in order with its applied
state (`migrations[]`), `knownMigrationCount`, `lastAppliedMigration`, history rows the loaded code
doesn't know (`unknownAppliedMigrations`), pending migrations that sort before the last applied one
(`outOfOrder`), and `hasPendingModelChanges` (model differs from the latest snapshot).
It is available on every connection, including production and `ReadOnly` connections, because it only reads
`__EFMigrationsHistory` and migration metadata.

`describe_migration` shows what one migration does (for example, `AddColumn Customers.Email TEXT
NULL`) as structured operations, without generating SQL or opening the database. Pass a full
migration ID or a unique suffix such as `AddCustomerEmail`, and `direction: "down"` for the
rollback operations.

`compare_schema` compares the model with the live database catalog using
[EfCore.SchemaCompare](https://github.com/JonPSmith/EfCore.SchemaCompare) (MIT, Jon P Smith).
It reports missing/different tables, columns, keys, and indexes; missing tables/columns include
`introducedBy` and `introducedByIsPending` migration attribution. Like `list_migrations`, it is
always available, including production and `ReadOnly` connections. Optional `tables` filters
results (case-insensitive, schema-qualified or not); `includeExtras: true` adds database-only
columns/indexes in mapped tables. It still reads the **whole catalog**, and TPT/TPC, name-case
mismatches, complex types, and JSON mappings have limitations; see the
[contract and limitations](development/migrations.md#compare_schema). Output is capped at
`Migrations:MaxDriftEntries` entries (default 500, `truncated: true` when capped). The wall-clock
budget is the connection's `CommandTimeoutSeconds` plus `Migrations:CancellationMargin` (default
5 seconds); on timeout/cancellation the caller stops waiting, while the synchronous reader may
finish in the background. It never applies migrations or fixes the schema.

`generate_migration_script` previews the SQL EF Core's `IMigrator.GenerateScript` would produce
between two migration IDs — it never executes the script, opens a transaction, or calls
`SaveChanges`. It is disabled by default; enable it (and restart the server, the same as
`RawSqlExecution:Enabled`) with:

```powershell
dotnet user-secrets set "Migrations:Enabled" "true"
# Or for the current process:
$env:DOTNETEFCOREMCP_MIGRATIONS__ENABLED = "true"
```

Even when enabled, it is rejected for production and `ReadOnly` connections. The returned script
is capped at `Migrations:MaxScriptLength` characters (100,000 by default) and truncated at a
best-effort statement boundary, with `truncated` set to `true` when that happens. Not every
provider supports idempotent scripts (for example, SQLite does not); retry with
`idempotent: false` if `generate_migration_script` reports that limitation.
