# Connection management (security-sensitive)

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`src/DotnetEfCoreMcp.Server/Connections`](../../src/DotnetEfCoreMcp.Server/Connections) ·
Tests: [`tests/DotnetEfCoreMcp.Server.Tests.Unit/Connections`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Connections)

See also the [Configure connections](../configuration.md#configure-connections-server-side-only) section for user-facing setup instructions.

- [x] Define a "Connections" registry on the **server side** (not read from the target project's own config) mapping a logical connection name → provider + connection string
- [x] Support at least one connection string per configured `DbContext`/environment (e.g. `MyApp.Context` → SQL Server connection string)
- [x] Store connection strings securely at rest:
  - [x] Never persist secrets in plain text in the repo/config committed to source control
    - `appsettings.json` only ships an empty `Connections` placeholder; real entries go
      into `dotnet user-secrets` (dev) or environment variables (any environment).
  - [x] Support loading from environment variables and/or OS-level secret stores (e.g. `dotnet user-secrets`, environment variables, or a mounted secrets file) as the primary mechanism
    - MVP supports `dotnet user-secrets` + `DOTNETEFCOREMCP_`-prefixed environment
      variables (env vars naturally override user-secrets in the default
      `IConfiguration` provider order). Production deployments should instead mount a
      secrets file or use a real vault (e.g. Azure Key Vault, HashiCorp Vault) — that
      integration is out of scope for this MVP but the `ConnectionRegistry` only depends
      on `IConfiguration`, so adding another provider later is a Program.cs-only change.
  - [x] Redact connection strings from all logs, error messages, and MCP tool output
    - `ConnectionRegistryEntry.ToString()` never includes the raw connection string.
  - [x] Surface actionable tool-failure diagnostics while redacting credentials
    - MCP callers receive the underlying diagnostic, flattened to the innermost meaningful
      exception and rendered as `Cause: TypeName: message`, alongside an error reference that
      correlates with the full stack trace logged to server stderr.
    - This is deliberate: EF Core translation errors and provider SQL errors describe the
      *query*, not the data, and they are the signal a calling agent needs to correct itself.
      Withholding them made a genuinely broken query indistinguishable from a healthy tool
      refusing to work (issue #85).
    - `SensitiveTextRedactor` strips credential-bearing connection-string keywords
      (`Password`, `User ID`, `Server`, `Data Source`, `AccountKey`, ...) from any message
      before it is returned. Stack traces are still never returned.
    - `ToolDiagnostics:ExposeSafeErrorDetails` no longer gates whether the cause is disclosed.
      It now additionally names the *outer* exception type ("Failure category"), which the
      flattened cause omits and which matters when the wrapper itself is the interesting part
      (an assembly load failure, say). It is still forcibly ignored outside `Development`.
- [x] Validate/allowlist which providers are supported initially (e.g. SQL Server, PostgreSQL, SQLite) and reject unknown providers explicitly
  - Supported: `Sqlite`, `SqlServer`, `PostgreSql` (PostgreSQL). Unknown provider names throw
    `ConnectionRegistryConfigurationException` at registry construction time (fail fast,
    not on first use).
- [x] Enforce that a given `DbContext` type can only ever be connected using connection strings from the server-side registry, never arbitrary strings supplied by the MCP client/agent
  - The `run_query`/`get_schema` MCP tools accept only a `connectionName` string; there is
    no code path anywhere that accepts a raw connection string from a client.
- [x] Support per-connection access scoping (e.g. read-only vs. read-write) as a registry-level setting, independent of the database user's own permissions
  - `ConnectionRegistryEntry.AccessMode` (`ReadOnly`/`ReadWrite`, default `ReadOnly`) is
    parsed and validated. Implementation note / known limitation: this MVP exposes no
    write-capable MCP tool at all (query execution is unconditionally
    `.AsNoTracking()`, no `SaveChanges` path exists anywhere), so `AccessMode` is
    currently informational/forward-compatible only and not yet consulted by any code
    path. It becomes load-bearing once a future write tool is added — flagged here rather
    than silently doing nothing.
- [x] Fail closed: if no matching connection is configured for a requested context, refuse to connect rather than falling back to any default
  - `ConnectionRegistry.Get` throws `UnknownConnectionException` (listing known names) for
    any name not present in the registry; there is no fallback to an unconfigured connection.
- [x] Classify named connections as `Development`, `Staging`, `Production`, or `Unspecified`
  - Environment metadata is returned by `list_connections` without exposing connection
    strings. Existing configuration remains compatible by defaulting to `Unspecified`.
- [x] Maintain an active connection that can be changed at runtime
  - The first non-production connection is selected at startup, and `swap_connection` changes
    the active default. This active connection is used as a silent fallback by `get_schema`,
    `run_query`, and the other connection-scoped tools only when `connectionName` is omitted
    *and* at most one connection is registered overall. As soon as two or more connections are
    registered, an omitted `connectionName` throws a `McpException` listing every registered
    connection name (mirroring the `contextName` disambiguation behavior for multiple
    `DbContext`s) instead of silently using whichever connection happens to be active - this
    prevents a stale/unrelated "active" connection from being used unnoticed.
- [x] Keep the registry current instead of serving a startup snapshot (#121)
  - The parsed registry is a cache over `IConfiguration`, not a one-shot startup read. Every
    accessor (`ConnectionNames`, `Get`/`TryGet`, `ActiveConnection*`, `SetActive`,
    `ListConnections`) first calls `EnsureCurrent`, which re-reads when either a provider
    reload token fired or the fingerprint of every file-backed source (path + length + a
    SHA-256 of the file's contents) changed since the last load. This matters because
    `Program.cs` adds user-secrets and environment variables *without* `reloadOnChange`, so an
    external `dotnet user-secrets set` neither refreshes the provider nor raises a token — the
    fingerprint is what notices it.
  - The fingerprint hashes contents rather than trusting length plus last-write time, because
    a connection-string edit frequently preserves the file's length (one host or database name
    swapped for another of equal width) and two writes can land within a single timestamp tick
    or on a filesystem with coarse timestamp resolution. Either case leaves a metadata-only
    fingerprint unchanged, which would keep serving stale connections until someone called
    `reload_connections` — defeating the point of the automatic refresh. These files are small
    configuration documents, not data, and the hash is computed only on registry access, so
    correctness is the right trade. An unreadable file (a concurrent rewrite) falls back to its
    timestamp, which errs toward "changed" and is re-read on the next access.
  - Two startup traps had to be closed for that automatic path to actually work on the
    user-secrets store, rather than only on a file that already existed:
    - `AddUserSecrets` resolves the secrets file's directory eagerly and, when that directory
      is missing, silently roots its `PhysicalFileProvider` at the *application base
      directory* instead. The provider is then permanently unable to see the real
      `secrets.json` — creating it later changes nothing, and not even an explicit
      `IConfigurationRoot.Reload()` recovers. That is precisely the fresh-install case, so
      `Program.cs` calls `UserSecretsStore.EnsureDirectoryExists` *before* `AddUserSecrets`.
    - The registry constructor forces a refresh instead of trusting the provider's in-memory
      data, because the configuration may have been built before a source file existed. The
      provider would still hold no data while the file is already on disk; recording that
      file's signature against that stale data would make `EnsureCurrent` conclude everything
      is current and serve an empty registry indefinitely.
  - `reload_connections` is therefore a genuine **last resort**, not the primary mechanism: the
    automatic path is expected to handle the user-secrets and JSON cases. It exists for sources
    the fingerprint cannot observe at all (in-memory/custom providers, an environment variable
    changed in-process) and as the action an agent can take when it suspects staleness anyway.
    It calls `IConfigurationRoot.Reload()`, re-parses, and returns the added/removed
    connection names alongside the refreshed redacted list.
  - A `swap_connection` selection survives a refresh whenever that connection still exists;
    only a selection that disappeared falls back to the startup rule (first non-production
    connection). A selection *reclassified* as production is dropped as well — the
    `allowProduction: true` acknowledgment was given for a non-production target and must not
    silently carry over to a production one. A refresh that produces malformed configuration
    behaves exactly like a malformed configuration at startup — the error is captured, not
    thrown from a constructor, and surfaces from the next tool call. Fixing the configuration
    and reloading recovers without restarting the process. While it is broken the registry
    serves *nothing* (fail closed) rather than the previously loaded entries.
  - A provider-level reload failure is mapped to `ConnectionRegistryConfigurationException`
    with the underlying cause appended, because an external edit can momentarily leave invalid
    JSON on disk. Letting the raw `JsonException` escape would bypass the
    malformed-configuration handling entirely and reach MCP callers as a generic "failed
    unexpectedly". The parser's message names the offending file and position, which is the
    only part a caller can act on; a configuration *path* is not a secret, and the connection
    strings inside the file never appear in a parser message.
  - Because a reload can repoint one connection *name* at a different database,
    `SchemaCache` is keyed on `ConnectionRegistryEntry.SchemaCacheKey` rather than `Name`. The
    registry bumps that entry's `ConfigurationRevision` only when the reload actually changed
    its `Source`/`Provider`/`ConnectionString`, so an unrelated edit elsewhere in the
    configuration does not needlessly discard a built schema.
  - Revision tracking reads from a separate `_lastKnownGoodEntries` map that survives a failed
    reload. Clearing the served entries without retaining that history would let a later edit
    which *both* repairs the configuration and repoints a connection resolve back to revision
    0 — reproducing the pre-edit `SchemaCacheKey` and serving the previous database's cached
    schema for the new one.
  - `UnknownConnectionException` and the "no connection is active" error both now point at
    `reload_connections`. The original failure mode was *quiet*: a stale registry made a
    configured-but-unseen connection indistinguishable from one that was never configured, so
    an agent confidently reported the wrong finding instead of refreshing.
- [x] Apply RSFU safeguards to production connections
  - Production is forced to `ReadOnly`, never auto-selected, and requires an explicit
    `allowProduction: true` acknowledgement in `swap_connection`. A production-only
    registry starts with no active connection.
- [x] Add `test_connection` as a narrowly scoped, server-side connection-health diagnostic
  - `ConnectionHealthChecker` runs a single bounded `DbContext.Database.CanConnectAsync` probe,
    linking the MCP `CancellationToken` with a timeout derived from the resolved entry's
    `CommandTimeoutSeconds` plus `QueryExecutionOptions.CancellationMargin` (the same
    defense-in-depth shape used by query execution). Genuine caller cancellation propagates as
    `OperationCanceledException`; the internal timeout instead yields the `TimedOut` status, and any
    provider failure yields `Failed` - neither ever surfaces the underlying exception. The
    `test_connection` MCP tool resolves the connection through the existing fail-closed
    `ResolveConnection` path (explicit name, active-connection fallback, or `McpException` for
    unknown/inactive connections), constructs only the requested `DbContext`, and returns a redacted
    payload (context name, connection name, provider, environment, status) with only safe
    identifiers logged. It never accepts a raw connection string, executes user SQL, calls
    `SaveChanges`, or changes the active connection.

## P0 #9: per-connection context/entity access policy

Code: [`Connections/ConnectionAccessPolicy.cs`](../../src/DotnetEfCoreMcp.Server/Connections/ConnectionAccessPolicy.cs) ·
[`Schema/SchemaAccessPolicy.cs`](../../src/DotnetEfCoreMcp.Server/Schema/SchemaAccessPolicy.cs) ·
Tests: [`Connections/ConnectionAccessPolicyTests.cs`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Connections/ConnectionAccessPolicyTests.cs) ·
[`Schema/ConnectionSchemaAccessPolicyTests.cs`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Schema/ConnectionSchemaAccessPolicyTests.cs) ·
[`Tools/EfCoreMcpToolsAccessPolicyTests.cs`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Tools/EfCoreMcpToolsAccessPolicyTests.cs)

- [x] Extend each server-side `Connections:<connectionName>` entry with a `AccessPolicy` object

  ```json
  {
    "AccessPolicy": {
      "AllowContexts": ["MyApp.Data.AppDbContext"],
      "DenyContexts": ["MyApp.Data.AdminDbContext"],
      "AllowEntities": ["MyApp.Data.AppDbContext:Order"],
      "DenyEntities": ["MyApp.Data.AppDbContext:AuditEntry"]
    }
  }
  ```

  All selectors are exact, case-sensitive CLR `DbContext` full names and exact EF entity
  names; an entity selector is scoped as `<context full name>:<entity name>`. Empty/omitted
  arrays are allowed within an `AccessPolicy` section (everything denied — fail-closed, not
  fail-open), but the `AccessPolicy` section itself is mandatory: a connection with no
  `AccessPolicy` section at all throws `ConnectionRegistryConfigurationException` rather than
  defaulting to an empty policy, so a missing policy is a startup configuration error, not a
  silent fail-closed default. A malformed entity selector (missing/empty `context:entity`
  parts) or a selector that cannot resolve against the loaded model throws the same exception
  type — the registry/connection resolution rejects invalid policy before serving the
  connection rather than silently ignoring it.
- [x] Fail-closed evaluator with allow-over-deny precedence
  - `ConnectionAccessPolicy.IsContextReachable`/`IsContextAllowed`/`IsEntityAllowed` in
    [`ConnectionAccessPolicy.cs`](../../src/DotnetEfCoreMcp.Server/Connections/ConnectionAccessPolicy.cs):
    a matching `AllowEntities` or `AllowContexts` selector permits a candidate even if the
    corresponding deny list also matches (allowlist-over-deny precedence). Otherwise, a
    candidate that matches no allow selector is denied by default — deny lists therefore never
    widen access, they only exist for future policy audit/documentation clarity.
  - Entity access requires the context to be reachable; a narrower entity-level allow makes
    that one entity visible without granting blanket access to the rest of the context.
- [x] Enforce before context construction and query parsing
  - `EfCoreMcpTools.ResolveConnection` calls `AccessPolicy.EnsureResolvable` against the
    discovered `DbContext`/entity model of the requested target, or the default target when omitted,
    on every connection resolution. An assembly with no discovered contexts reports that discovery
    failure; otherwise a misconfigured policy surfaces as `ConnectionRegistryConfigurationException`,
    distinct from a runtime denial.
  - `EnsureContextReachable`/`EnsureEntityAllowed` gate `GetSchema`, `GetEntitySchema`,
    `SearchSchema`, `RunQuery` (root `DbSet` name plus any additional public `DbSet` roots
    referenced by the Roslyn query),
    and the entity mutation tools (`InsertEntity`/`UpdateEntity`/`DeleteEntity`) — all run
    before a `DbContext` is constructed or a query string is parsed.
- [x] Hook into `ISchemaAccessPolicy` to filter schema output without mutating the cache
  - `ConnectionSchemaAccessPolicy` (in
    [`Schema/SchemaAccessPolicy.cs`](../../src/DotnetEfCoreMcp.Server/Schema/SchemaAccessPolicy.cs))
    implements `ISchemaAccessPolicy.Apply` by projecting a filtered `SchemaDto` — denied
    entities, and their foreign keys/navigations/base-type references from other entities, are
    stripped from the copy returned to the caller. `GetSchema`, `GetEntitySchema`, and
    `SearchSchema` all route the shared, cached `SchemaDocument`/`SchemaDto` through a
    freshly-constructed policy instance per request via `SchemaSlicer`, so the cache entry
    itself is never mutated or replaced.
- [x] Reject denied/unknown requests through a unified, non-disclosing path
  - `AccessPolicyDeniedException`/`ConnectionRegistryConfigurationException` are translated to
    a plain `McpException` in `EfCoreMcpTools.Execute`/`ExecuteAsync`. Denial messages name
    only the requested selector and connection — never the set of permitted/prohibited
    alternatives — so a denied name is indistinguishable from a name that doesn't exist in the
    model at all (verified by `GetEntitySchema_DeniedEntityLooksIdenticalToAnUnknownEntity` and
    the "known entities" list in `get_entity_schema` being drawn only from the
    policy-filtered/visible schema).
  - `ListContexts` filters its `Descriptors` list to what the active connection's policy makes
    reachable when a connection is active; with no active connection (nothing configured yet)
    it stays unfiltered, since there is no policy to consult.

Focused tests cover precedence, default denial, reachability vs. blanket context allow,
`EnsureResolvable` selector-resolution failures, entity-selector parsing, schema filtering/
non-mutation/non-disclosure, and enforcement across `get_schema`/`get_entity_schema`/
`search_schema`/`run_query`/entity-mutation tool paths plus `list_contexts` filtering.
