# MCP tool surface

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`src/DotnetEfCoreMcp.Server/Tools/EfCoreMcpTools.cs`](../../src/DotnetEfCoreMcp.Server/Tools/EfCoreMcpTools.cs)

See the [MCP tool contract](../mcp-tool-contract.md) section for the
per-tool parameter/response reference; this page tracks the surface's design decisions.

- [x] `list_contexts` — list discovered `DbContext` types available from the currently loaded assembly
- [x] `get_schema` — return the model/schema for a given context
- [x] `run_query` — execute a read-only LINQPad-style query expression against a selected context
- [x] `preview_query_sql` — return the provider-generated SQL for a `run_query`-style query without executing it
- [x] `test_connection` — run a bounded, redacted connection-health diagnostic for a given context/connection
- [x] `reload_connections` — force the connection registry to re-read its configuration source (#121)
- [x] `insert_entity` — insert a metadata-validated entity through a non-production `ReadWrite` connection
- [x] `update_entity` — update a metadata-validated entity through a non-production `ReadWrite` connection
- [x] `delete_entity` — delete a metadata-validated entity through a non-production `ReadWrite` connection
- [x] `get_entity_schema` — return the complete cached definition for one exact entity
- [x] `search_schema` — search the cached schema for compact entity/property/relationship matches

## P0 #1 — LINQPad-style `run_query`

`run_query` accepts a required `query: string` containing Roslyn-compiled LINQPad-style C# rooted
at a `DbSet<>` property on the selected `DbContext`. For example:

```csharp
ShopProducts
    .Where(c => c.Domain.ShortName == "nl")
    .Where(c => c.Slug == "polijstdoek-deluxe")
    .Select(c => new { c.Id, c.Slug })
```

The first identifier is case-sensitive and must resolve to an actual public `DbSet<T>` property
whose `T` is in the EF model. This is the only `run_query` request shape: the former structured
`entity`/`where`/`parameters`/`orderBy`/`skip`/`take`/`include` parameters are not supported.
Projection, grouping, joining, paging, and aggregate semantics belong to this one query surface.

The query text must parse as a single complete expression; the server emits `return <query>;`
around it. Because the query is compiled as real C#, the supported operator surface is the full
LINQ surface available to the loaded app and referenced assemblies, including `Join`, `GroupJoin`,
`SelectMany`, and cross-`DbSet` queries. Client-side operators remain possible after
`AsEnumerable()` or materialization, but non-`IQueryable` results are returned through the scalar
slot instead of row-shaped output.

**Note:** A single trailing `;` is accepted and stripped; anything beyond one expression is
intentionally unsupported (multiple statements, extra semicolons, top-level blocks, or local
variables). Queries remain expression-mode-only because entity-level access-policy enforcement
(P0 #9) relies on a pre-compilation, syntactic root/entity extraction over a single expression;
statement or block bodies are not analyzed by that pre-check. This is a permanent design
constraint, not a temporary gap.

Access policy is enforced by `RunQueryCore` pre-check before Roslyn execution. The Roslyn pipeline then applies
cancellation/timeout, take caps, and safe result projection. `IQueryable` results receive the configured 
default row-count capping (50 by default, clamped to a configured maximum of 200) when no `Take` is present, and any supplied `Take` is clamped 
to the configured maximum. Scalar results remain scalars. The generated `UserQuery` type defaults to
`QueryTrackingBehavior.NoTracking`; an explicit `.AsTracking()` can opt back into tracking, but
`SaveChanges()` remains blocked unless `QueryExecution:AllowMutationsInRunQuery=true` and the
selected connection is non-production `ReadWrite`. Focused executor tests cover expression-mode queries,
joins, projections, aggregates, mutation gating, and paging
behavior (statement/block syntax remains intentionally unsupported to preserve access-policy enforcement). See [Query execution](./query-execution.md) for the full operator/behavior reference, including the complexity limits (`MaxExpressionNodes`, `MaxExpressionDepth`, `MaxQueryOperators`) and the raw `Include`/`ThenInclude` rejection enforced alongside `MaxQueryLength`.

Execution location is configured with `QueryExecution:Mode` (`InProcess`, `OutOfProcess`,
`Pooled`, or `Auto`), and Roslyn compilation settings live under `QueryCompilation`; see
[Query execution](./query-execution.md) and
[Roslyn-compiled `UserQuery`](./roslyn-user-query.md).

## P0 #2 — `run_query` continuation indicator

Successful **sequence-returning** `run_query` responses carry `hasMoreRows: boolean`, reporting
whether another row matches after the effective `skip` and effective `take` window without adding a
row to `rows`, changing `rowCount`, or exposing a total count; `take: 0` always returns `rows: []`
and `hasMoreRows: false` without materializing or querying the database. Terminal scalar aggregates
have no page window and return no `hasMoreRows` signal. See
[`QueryExecutor.MaterializeWithContinuationAsync`](./query-execution.md#p0-2--run_query-continuation-indicator)
for the sentinel-row implementation and the executor/tool test coverage.
- [x] `run_sql_query` — execute explicitly enabled raw SQL only against development `ReadWrite` connections
- [x] `load_assembly` (or startup-only configuration) — point the server at a project's build output
  - Implemented as both: an optional `TargetAssemblyPath` startup config value AND a
    `load_assembly` MCP tool.
- [x] Decide whether assembly/connection configuration is done via server startup config only, or also exposed as MCP tools (weigh flexibility vs. attack surface)
  - Decision: expose `load_assembly` as a tool (in addition to startup config), and always
    require a `connectionName` (never a raw connection string) for `get_schema`/`run_query`.
    Rationale: `load_assembly` only grants filesystem read access already available to the
    server process itself (same trust boundary), so exposing it as a tool doesn't add a new
    privilege — but it *is* a code-execution primitive (any DLL on disk can be loaded and its
    types reflected over), so an optional `AssemblyLoader:AllowedRoots` allowlist
    (`AssemblyLoaderOptions`) restricts `load_assembly` to a configured set of root
    directories when set; empty (the default) remains unrestricted for trusted,
    single-user local dev setups.
- [x] Format successful tool payloads for agent-efficient consumption without changing MCP transport framing
  - Successful tool text content defaults to [TOON](https://github.com/CharlesHunt/ToonDotNet),
    while the stdio stream remains JSON-RPC and errors retain MCP-native behavior.
  - `IToolResultFormatter` keeps the tool surface independent of the encoding library.
    `ToonToolResultFormatter` is the default implementation and `JsonToolResultFormatter`
    preserves the former indented JSON payload for `ToolOutput:Format=json` compatibility.

## P0 #4 — `preview_query_sql`

`preview_query_sql` is a read-only tool with the same request inputs as `run_query` (`contextName`,
`query`, optional `connectionName`, optional `targetName`). It returns a single `sql` string
containing the SQL generated by the configured EF Core provider's `ToQueryString()` for queries
whose final result is still an `IQueryable`. When successful, the `ToQueryString()` call itself
never enumerates the query, opens a connection, creates or executes a database command, or calls
`SaveChanges` — however, a caller-supplied expression may force enumeration or side effects before
that point. It uses the same execution-mode routing as `run_query`, so it works in every
`QueryExecution:Mode`, compiling and evaluating the expression in the isolated query host whenever
the mode is `OutOfProcess`, `Pooled`, or `Auto`. Queries are also rejected if
they use statement-mode syntax (the same single-expression/multi-statement restriction `run_query`
enforces, with `NormalizeAndGetRoot` stripping a single trailing `;` and rejecting multiple/compound
statements), or if their final value is a scalar, list, or other client-side `IEnumerable` rather than
`IQueryable` (since there is no SQL to preview for those). See
[Query execution](./query-execution.md#preview_query_sql) for the shared root-resolution/
authorization/Roslyn-compilation path with `run_query`, the sanitization guarantees, and the
tool/executor test coverage.

## P0 #5 — `test_connection` diagnostics

`test_connection` takes a required `contextName: string` and optional `connectionName: string`. The
optional name follows the existing active-connection behavior; resolution goes through the same
`ResolveConnection` fail-closed path as `get_schema` and `run_query` (explicit name, active-connection
fallback, or an `McpException` for an unknown or inactive connection - no code path accepts a raw
connection string). It returns a compact, redacted result with the context name, logical connection
name, provider, environment classification, and a stable status: `healthy`, `failed`, or `timedOut`.
It never returns query rows, schema, raw configuration, or connection strings.

It is a non-mutating connectivity diagnostic: it constructs the requested `DbContext`, forwards the
resolved entry's `CommandTimeoutSeconds` and the MCP `CancellationToken` to
`ConnectionHealthChecker.CheckAsync`, and disposes the context immediately after the probe completes.
It never runs caller SQL, calls `SaveChanges`, or changes the active connection. Caller cancellation
propagates as a thrown `OperationCanceledException` rather than a status value; an internal timeout
(the command timeout plus `QueryExecutionOptions.CancellationMargin`) instead yields the `timedOut`
status; any provider failure yields `failed`. Only safe identifiers (context name, connection name,
provider, environment, status, elapsed time) are logged - provider exception text, inner exceptions,
stack traces, credentials, hosts, database names, and connection strings are never logged or returned.
See [`ConnectionHealthChecker`](../../src/DotnetEfCoreMcp.Server/Connections/ConnectionHealthChecker.cs)
for the bounded probe/timeout/cancellation classification logic.

Focused tool-surface tests
([`EfCoreMcpToolsTestConnectionTests`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Tools/EfCoreMcpToolsTestConnectionTests.cs))
cover required/optional parameter binding and active-connection fallback, the unknown- and
no-active-connection error paths, the redacted success and failure payload shapes, and cancellation
propagation. Connection-layer tests
([`ConnectionHealthCheckerTests`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Connections/ConnectionHealthCheckerTests.cs))
cover the `healthy`/`failed`/`timedOut` classifications and cancellation in isolation, without a real
slow provider, via an internal probe-delegate overload. See
[Connection management](./connections.md) for the registry-level design.

## #121 — `reload_connections`

`reload_connections` takes no parameters. It forces `ConnectionRegistry.Reload()` and returns the
active connection, `registryLoadedAtUtc`, `addedConnections`, `removedConnections`, and the refreshed
redacted connection list (identical shape to `list_connections`; connection strings are never
exposed). It opens no database connection, runs no query, and never accepts a raw connection string.

This tool is a **last resort**, not the primary refresh mechanism. Staleness is handled
automatically: the registry re-reads whenever its file-backed configuration source changes, which
covers the user-secrets and JSON cases the server actually ships with (see
[connections.md](./connections.md) for the two `AddUserSecrets` rooting traps that had to be closed
for that to hold on a fresh install). `reload_connections` exists for sources automatic detection
cannot observe at all, and as the explicit recovery action an agent can take instead of asking for an
MCP client restart it cannot perform. `list_connections`, the unknown-connection error, and the
no-active-connection error all name it for that reason: the original bug was that a stale registry
made a configured connection look like one that never existed. A reload that produces malformed
configuration surfaces the same actionable `ConnectionRegistryConfigurationException` message as a
malformed configuration at startup.

Tests:
[`EfCoreMcpToolsReloadConnectionsTests`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Tools/EfCoreMcpToolsReloadConnectionsTests.cs)
(tool surface, including that a connection added after startup stops being rejected as unknown) and
[`ConnectionRegistryRefreshTests`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Connections/ConnectionRegistryRefreshTests.cs)
(registry-level automatic refresh, added/removed reporting, active-connection preservation, and
malformed-configuration recovery).

## P0 #6 — schema slicing/search

`get_entity_schema(contextName: string, entityName: string)` and
`search_schema(contextName: string, query: string, maxResults?: number)` are read-only: after
resolving `contextName`, they operate on the schema already held by `SchemaCache` for that context,
or build and cache it themselves (the same `SchemaBuilder`/`DbContext` construction `get_schema`
uses) the first time they are called for a context with no cached schema yet, so callers never have
to call `get_schema` first just to prime the cache.

`get_entity_schema` returns the complete cached entity definition for an exact entity name.
`search_schema` returns compact entity/property/relationship match summaries rather than full
entities. Search is case-insensitive and deterministic; `query` must be non-empty. Its result count
defaults to 10 and cannot exceed 25, with invalid counts rejected, and returns `truncated` whenever
more matches exist than the effective limit.

The cached schema is passed through a policy-ready selector before slicing or searching; P0 #6
itself does not implement authorization; the connection-scoped access-policy evaluator filters the visible entities, properties, and relationships without changing either
public contract. See [Schema discovery](./schema-discovery.md#p0-6--schema-slicingsearch) for the
full contract and MCP binding/forwarding, lazy cache build, slice fidelity, unknown-name,
matching/order, cap/`truncated`, invalid-input, and policy-seam test coverage.

## Roslyn query complexity limits (implemented)

`run_query` and `preview_query_sql` add no caller-controlled limits for this item; all are
server-side `QueryExecution` configuration. In addition to `MaxQueryLength` (described in
[Query execution](./query-execution.md)), the server enforces `MaxExpressionNodes`,
`MaxExpressionDepth`, and `MaxQueryOperators` by parsing the query text into a Roslyn syntax tree
and checking node count, nesting depth, and LINQ query-operator call count, respectively - before
Roslyn compilation, provider translation, or any database access. Separately from those configured
caps, raw `Include`/`ThenInclude` calls in the query text are rejected outright and unconditionally,
regardless of count and with no corresponding configuration knob, directing callers to the
structured `include` request parameter (see "Bounded nested `run_query` includes" below) instead,
so requested navigations always go through path validation and the per-parent, database-side
collection cap described there.

All requests share the same validated pipeline (`RoslynQueryExecutor.CompileAndInvokeAsync`), so an
oversized or overly-complex query is rejected identically for `run_query` and `preview_query_sql`,
before provider translation or a database round-trip.

Tool descriptions note that `run_query` and `preview_query_sql` are subject to server-configured
limits, without hard-coding numeric limits. Failures surface through the existing
`QueryExecutionException`-to-MCP-error mapping and name only the exceeded limit, its configured
maximum, and the observed count — never caller query text.

Focused executor tests (`RoslynQueryExecutorTests`) cover each cap at its exact boundary and one
over, a combined-violation case exceeding several caps at once, and prove — using an uncreated
SQLite database — that rejected input never reaches provider translation or the database.

## Database-side `run_query` collection-include caps (P0 #8 implemented)

`MaxIncludedCollectionItems` remains server-side `QueryExecution` configuration; it adds no public
`run_query` parameter. Each requested included collection is bounded per parent in the translated
database query, using deterministic primary-key ordering and a filtered include `Take`. Collection
queries use split-query execution, so the response is not capped by truncating an already-loaded graph.
Reference includes and root paging continue to work unchanged, and a zero cap yields an empty
included collection.

Focused MCP and SQLite integration tests verify unchanged `include` binding, all cap boundaries,
independent per-parent caps, deterministic results, root paging, and a limiting clause in the executed
child SQL command.

## P0 #9: per-connection policy enforcement

Per-connection server-side `AccessPolicy` enforcement is complete. The public tool
parameters are unchanged, and clients cannot supply or override policy data.
`list_contexts`, `get_schema`, `get_entity_schema`, `search_schema`, `run_query`,
and `preview_query_sql` evaluate selectors using the selected connection's shared
policy evaluator. Discovery returns a filtered schema view; direct lookup and query
execution reject denied or unlisted selectors without disclosing excluded names.

See [Connection management](./connections.md#p0-9-per-connection-contextentity-access-policy)
and [Schema discovery](./schema-discovery.md#p0-9-policy-filtered-schema-discovery)
for configuration, precedence, filtered-view, and non-disclosure details.

## P1 #11 — migration inspection & script generation

Four structured, server-side tools for EF Core migration state, schema comparison, and scripting, reusing the
existing `ConnectionRegistry`/`DbContext` factory path (no raw connection strings from clients):

- `list_migrations` — non-mutating read of `appliedMigrations`, `pendingMigrations`,
  `databaseExists`, and `appliedStateAvailable`, plus `dotnet ef`-style `migrations[]`,
  `knownMigrationCount`, `lastAppliedMigration`, `unknownAppliedMigrations`,
  `pendingMigrations[].outOfOrder`, and `hasPendingModelChanges`, sourced from the migration assembly's known
  migration IDs and, when a live connection exists, `IHistoryRepository`'s read of
  `__EFMigrationsHistory`. Always available (no enable flag) on every connection, including
  production and `ReadOnly`.
- `describe_migration` — structured `Up`/`Down` operations of one migration (full ID or unique
  suffix), projected to `{ kind, schema?, table?, name?, columnType?, isNullable?, … }`. Uses
  `connectionName` only to pick the provider and never opens the database, so it's available on
  every connection.
- `compare_schema` — live catalog vs. EF Core model, via EfCore.SchemaCompare. Parameters:
  `contextName`, `connectionName?`, `migrationsAssembly?`, `tables?` (case-insensitive result
  filter), `includeExtras?` (default false). Returns `hasDifferences`, `notInDatabase`, `different`,
  `extraInDatabase`, `comparedTableCount`, `truncated`; missing tables/columns carry `introducedBy`
  and `introducedByIsPending` when available. Always available, including production and
  `ReadOnly`; whole-catalog reads have a timeout budget and results are capped by
  `Migrations:MaxDriftEntries` (500). See [limitations](./migrations.md#compare_schema).
- `generate_migration_script` — produces SQL via `IMigrator.GenerateScript(...)` as a preview
  only (never executes, opens no transaction, no `SaveChanges`). Gated by a `Migrations:Enabled`
  configuration flag (default `false`, restart-required to toggle — same convention as
  `RawSqlExecution:Enabled`) and rejected for production and `ReadOnly` connections. The
  response is capped by a configurable `Migrations:MaxScriptLength` (default 100,000 characters)
  and truncated at a best-effort statement boundary; the response carries `truncated: true` when
  cut short.

The `list_migrations` and `compare_schema` descriptions tell agents to call them when a query
fails with a missing-column or missing-table error, and `run_query`/`run_sql_query` append a
static pointer to both tools when their error matches those patterns (see
[Diagnosing schema drift](./migrations.md#diagnosing-schema-drift)). The design rationale is in
the [migration & schema-drift diagnostics design record](./migration-diagnostics.md).

`run_sql_query` remains a separate, independent opt-in escape hatch; see
[Migration inspection](./migrations.md) for the full contract, EF Core integration points
(`IMigrator`, `IMigrationsAssembly`, `IHistoryRepository`), read-only safety rules, and
configuration surface. Tests under
[`tests/DotnetEfCoreMcp.Server.Tests.Unit/Migrations/`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Migrations/)
cover parameter binding/response shape, the `Migrations:Enabled` gate, production/`ReadOnly`
connection rejection, script truncation, redacted failure messages (SQLite's lack of idempotent
script support, unknown migration IDs), and proof that the tools never mutate the target
database (no `Migrate()`, `ExecuteSqlRaw`, transaction, or `SaveChanges` call, and no database
file is created as a side effect of previewing a script).

### Config-gated tools are not advertised

`run_sql_query` (`RawSqlExecution:Enabled`), `generate_migration_script` (`Migrations:Enabled`) and
`insert_entity` / `update_entity` / `delete_entity` (`EntityMutations:Enabled`) are left out of the MCP
`tools/list` result while their option is off, so agents do not find the restriction by calling them.
`ServerComposition.IsToolAdvertised` decides this when the MCP tools are registered, after configuration is
bound; the in-handler guards remain as defence in depth, and the plain CLI still lists every command. The
advertised surface is pinned by `Tools/Snapshots/tools-list.json` (default configuration, so the gated
tools are absent there).

### Tool annotations (#254)

Every `[McpServerTool]` sets `ReadOnly` and `Destructive` explicitly, so MCP clients can decide when to
ask before a call. The SDK default for `Destructive` is `true` and an unset hint is not advertised, so
a tool added without them would look destructive to some clients and say nothing to others;
`McpToolAnnotationTests` fails for any tool that leaves them at the default, including the config-gated
tools that the `tools/list` snapshot hides.

| Tools | `readOnlyHint` | `destructiveHint` | `idempotentHint` |
| --- | --- | --- | --- |
| `list_assembly_candidates`, `list_contexts`, `get_schema`, `list_entities`, `get_entity_schema`, `search_schema`, `run_query`, `preview_query_sql`, `list_migrations`, `describe_migration`, `compare_schema`, `generate_migration_script`, `list_connections`, `list_loaded_assemblies`, `test_connection` | true | false | true |
| `load_assembly`, `select_target`, `swap_connection`, `reload_connections`, `onboard` (process or installation state, no database writes) | false | false | not set |
| `insert_entity`, `update_entity` | false | false | not set |
| `delete_entity`, `run_sql_query` | false | true | not set |

`run_query` is read-only because queries are read-only by default; `QueryExecution:AllowMutationsInRunQuery`
is an explicit opt-in on a non-production `ReadWrite` connection. `generate_migration_script` only
produces a script. `run_sql_query` runs arbitrary SQL, so it is destructive even though it is gated.
`openWorldHint` is left unset.

The hints do not change CLI behaviour: both surfaces import the tools with
`McpToolSafetyMapping.None`, so the hints are advertised as annotations and never turn an operation into
`Dangerous` (which would need a confirmation policy in the CLI).
## P1 #12 — structured mutation tools

The three structured, single-entity write tools — `insert_entity`, `update_entity`, and
`delete_entity` — are gated by `EntityMutations:Enabled` (default `false`) and restricted to
non-production `ReadWrite` connections resolved only through the existing
`ConnectionRegistry`/`DbContext` factory path. No tool accepts raw SQL, expressions, navigation
graphs, or connection strings.

Each tool binds structured parameters (`entity`, `values` and/or `key`, optional `concurrency`,
optional `connectionName`) and forwards them to a mutation executor that resolves the target
`IEntityType` from EF metadata before constructing, attaching, or saving anything. The executor
rejects unknown entities/properties, navigation/shadow properties, and any client-supplied value
for a computed, store-generated, or read-only property, then performs exactly one `SaveChanges`
call per request. Entities with EF concurrency tokens require original token values in
`concurrency`; a stale token, `DbUpdateConcurrencyException`, or zero-row result maps to a stable,
non-implementation-leaking conflict/not-found response rather than a success. See
[Structured mutations](./mutations.md) for the full contract, validation rules, concurrency and
affected-row result shape, and configuration surface.

Focused tool-surface tests cover binding/forwarding for all mutation tools, disabled/production/
`ReadOnly` rejection, and redacted failure classification; executor tests cover entity/property/key
validation and rejection of computed/store-generated/read-only/navigation/shadow properties;
mutation tests cover insert/update/delete success shape and accurate `affectedRows`; and
concurrency tests cover missing/stale token handling and conflict responses.

## Bounded nested `run_query` includes (P1 #13 implemented)

`include?: string[]` retains its legacy one-segment form and also accepts case-sensitive,
dot-separated EF navigation paths such as `Orders.OrderLines`. Arbitrary-LINQ mode rejects `include`
when the query changes the root entity shape. The tool forwards entries unchanged to `QueryRequest`;
`QueryExecutor` owns EF-model validation, bounded query construction, and recursive response shaping.

`QueryExecution:MaxIncludeDepth` and `QueryExecution:MaxIncludeCount` enforce server-side bounds in
addition to `MaxIncludedCollectionItems`. Before execution, malformed, over-depth, over-count,
unknown/scalar, duplicate, repeated-navigation, and cyclic paths fail rather than partially executing.
Successful responses contain scalar values and only requested navigation branches, with every
collection level independently database-capped per parent.

Focused MCP-tool, executor, and SQLite integration tests cover binding, validation and limit error
propagation, recursive projection, nested collection caps, and unchanged one-segment behavior.

## Proposed open work — P1 #14: `run_query` keyset/cursor pagination

Add an optional `pagination: { mode: "cursor", cursor?: string }` request object and an optional
`nextCursor: string | null` output to sequence-returning `run_query` results. Cursor mode is selected
explicitly; an omitted `cursor` requests its first page, whereas omitting `pagination` preserves the
current `skip`/`take` offset-paging contract unchanged. The two styles are mutually exclusive per
request — binding rejects cursor mode combined with `skip`. Terminal scalar aggregates reject
`pagination` and return no cursor or `hasMoreRows`. `nextCursor` is populated only when `hasMoreRows`
(P0 #2) is `true` for a sequence response and is otherwise `null`; a caller pages forward by
re-issuing the same request with `pagination.cursor` set to the previous response's `nextCursor`.

The tool passes the cursor-mode request through unchanged to `QueryExecutor`, which owns unique-key
tie-breaking, opaque encoding/decoding, and validation as described in
[Query execution](./query-execution.md#proposed-open-work--p1-14-keysetcursor-pagination). The tool
description should state plainly that v1 cursors are forward-only (no prior-page navigation) and that
a cursor is bound to the exact entity, context, and effective ordering that produced it; a mismatched
or tampered cursor is rejected with the existing sanitized error rather than any decoded key values.

Focused tool-surface tests cover `pagination`/`cursor` parameter binding, `nextCursor` response
serialization, rejection of combining cursor mode with `skip`, and forwarding of the sanitized
rejection for a malformed/mismatched cursor without leaking decoded values. Pair them with the
executor coverage in [Query execution](./query-execution.md#proposed-open-work--p1-14-keysetcursor-pagination).

## P2 #15 — named multi-target assembly registry

`load_assembly` accepts an optional `targetName` parameter so a client can register (or
reload) a compiled assembly under a stable logical name instead of always replacing the
server's single implicit target. `list_loaded_assemblies` returns every registered target's
name, source path, load timestamp, and current-default flag; `select_target` changes only
which registered name resolves when a call omits `targetName`, without unloading any other
target. The same optional `targetName` parameter, resolved the same way as `connectionName`,
is accepted by every tool that resolves an assembly-derived `DbContext` type: `list_contexts`,
`get_schema`, `run_query`, and `run_sql_query`.

Omitting `targetName` anywhere behaves exactly as before this feature: a single implicit
target is loaded/replaced and used, with no new required parameters and no response-shape
changes for existing callers. See [Multi-target assembly registry](./assembly-registry.md) for
the full configuration surface, isolation/caching/lifecycle model (each named target keeps its
own collectible `AssemblyLoadContext` and reload watcher; `SchemaCache`'s `Type`-keyed cache
already isolates correctly across targets), and how this composes with the per-connection
`AccessPolicy` (unaffected — policy stays scoped to the selected connection, not the selected
target).

Focused tool-surface tests cover registering/resolving multiple named targets, ALC/type
isolation between two targets, name-collision reload-in-place versus duplicate entries,
unknown-`targetName` rejection without leaking other registered names, the omitted-`targetName`
backward-compatibility path across all four downstream tools, and unaffected `AccessPolicy`
enforcement when a resolved context/entity comes from a non-default target.

## CLI mode (`dotnet-efcore-mcp cli`)

The same tools run as a plain command line. `Program.cs` hands off to
[`EfCoreSurface`](../../src/DotnetEfCoreMcp.Server/Cli/EfCoreSurface.cs), which uses
`DotNetAgentSurface.Hosting`'s `AgentSurfaceApplication`: `hooks`, `onboard` and `version` are host verbs,
`cli` selects CLI mode, and no arguments (or only `--Key=Value` configuration) starts the MCP server as
before. `--version` and `-v` run the `version` verb; any other unknown verb or flag (`verison`, `--foo`)
prints the usage to stderr and exits 2 instead of starting the server. Both modes import the same `[McpServerTool]` methods from `EfCoreMcpTools` into one operation
catalog, so descriptions, parameters, gates and redaction cannot drift between surfaces. The MCP
`tools/list` output is pinned by `McpToolsListSnapshotTests`.

- [x] MCP host on agent-surface: `WithOperations` over `AddMcpServerTools` (`SafetyMapping.None`, targets resolved from DI); instructions, stdio transport and the `FlushOnDisconnectStdioTransport` override untouched
- [x] CLI operations use the tool names (snake_case and kebab-case), with `--context-name`-style flags; a result string is written to stdout verbatim and untruncated
- [x] Global options: `--assembly` → `TargetAssemblyPath`, `--workspace` → `WorkspacePath`, `--target` → `targetName`, `--connection` → `connectionName`, `--config Key=Value`, `--session <id>`
- [x] An explicit `--assembly` that cannot be loaded fails the command (exit 1); with no target named, the CLI discovers one in the working directory unless the session remembers a target
- [x] Exit codes: 0 success, 1 operation error, 2 usage error, 130 cancelled; logs on stderr at `Warning`
- [x] `QueryExecution:Mode=Pooled` is treated as `Auto`; hosted services (reload watcher, update check, telemetry export) do not run
- [x] CLI-aware wording for missing target/connection errors through `IToolSurfaceHints` (`ToolSurfaceHints.Cli`); the MCP text is byte-identical
- [x] `cli skill generate|check` produce and verify an agent skill for the CLI
- [x] Session state (equal MCP/CLI flows): `load_assembly`, `select_target` and `swap_connection` persist `targets`, `defaultTarget` and `activeConnection` through `IAgentSession`; `EfCoreSessionInitializer` rehydrates them at CLI start; the stable `run_query` cursor HMAC key lives in the session as `cursorKey` unless `QueryExecution:CursorSigningKey` is configured. Names, paths and the cursor key are stored, never connection strings. MCP mode uses the in-memory session and is unchanged
- [x] Hooks: `ToolCallClassifier` recognises `dotnet-efcore-mcp cli <query-operation>` shell commands and `HookReminder` phrases its reminders as CLI commands for that session
- [ ] Future: a background daemon so the CLI is a thin client to a warm server (see [CLI surface](./cli-surface.md))

Tests: [`tests/DotnetEfCoreMcp.Server.Tests.Unit/Cli`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Cli).

## Tool-name stability

Until the `1.0` stable release, the tool surface is a preview and may change; the README status
paragraph says so. From `1.0` stable:

- Tool names and required parameters are only removed or renamed in a new major version.
- A minor version may add new tools and new optional parameters. Existing callers keep working.
- A change that removes or renames a tool or a required parameter is breaking and needs a `!`
  in the pull request title (see [CONTRIBUTING.md](../../CONTRIBUTING.md)).

The guard is the `tools/list` snapshot test, `McpToolsListSnapshotTests`: a change to a tool
name or a required parameter shows up as a snapshot diff in review, so it cannot land
unnoticed. Refresh the snapshot only for an intentional change, as
[DEVELOPMENT.md](../../DEVELOPMENT.md#solution-layout) describes.
