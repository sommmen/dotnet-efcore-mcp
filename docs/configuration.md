# Configuration

Connections, target discovery, reload, query limits and running the server. The VS Code `mcp.json` example is in [Visual Studio Code setup](vscode-setup.md).

> **`AccessPolicy` is mandatory for every connection.** Before your first tool call succeeds,
> each connection configured under `Connections:<name>` must also declare an `AccessPolicy`
> (at minimum `AllowContexts` naming your `DbContext`'s full CLR type name) — there is no
> default/implicit policy. Omitting it makes every MCP tool call fail immediately with a
> `ConnectionRegistryConfigurationException`-derived error identifying the missing section; see
> [Configure connections](#configure-connections-server-side-only) below for the exact shape,
> and [Per-connection access policy](development/connections.md) for the full
> `AllowContexts`/`DenyContexts`/`AllowEntities`/`DenyEntities` reference.



## Configure connections (server-side only)

Connection strings are **never** read from the target project's own configuration and are
**never** accepted from an MCP client — only a logical connection *name* is ever passed
across the MCP boundary. Configure real connections on the server via `dotnet user-secrets`
(local/dev) and/or environment variables (any environment); the two sources are additive,
with environment variables overriding user-secrets for the same key, per the standard
`IConfiguration` provider order.

Each connection needs `ConnectionString`, plus optional `Provider` (one of `Sqlite`,
`SqlServer`, `PostgreSql`), `Environment` (`Development`, `Staging`, `Production`, or
`Unspecified`), `AccessMode` (`ReadOnly` — the default — or `ReadWrite`; see the note in
[`docs/development/connections.md`](development/connections.md) about its current
scope), and `CommandTimeoutSeconds` (defaults to 30). It also **requires** an `AccessPolicy`
section — there is no default policy, and a connection without one fails every tool call with
an actionable "missing a required `AccessPolicy` section" error. At minimum, set
`AccessPolicy:AllowContexts:0` to your `DbContext`'s full CLR type name (e.g.
`MyApp.Data.AppDbContext`); see
[Per-connection access policy](development/connections.md) for the full
`AllowContexts`/`DenyContexts`/`AllowEntities`/`DenyEntities` shape.

`Provider` is optional because it's normally **inferred** from the EF Core provider package
referenced by the currently loaded target project assembly (e.g. referencing
`Microsoft.EntityFrameworkCore.SqlServer` infers `SqlServer`). Inference only ever looks at
the target assembly's compiled package references — never at the target project's own
configuration or connection strings. An explicit `Provider` always takes precedence over
inference, and is required if the target project references zero or more than one supported
EF Core provider package (inference then fails with an actionable error naming the
`Connections:<name>:Provider` key to set).

Keep the committed `appsettings.json` placeholder empty. For example, configure three named
environments with user-secrets, letting the provider be inferred:

```powershell
cd src/DotnetEfCoreMcp.Server
dotnet user-secrets init

dotnet user-secrets set "Connections:MyApp.Development:ConnectionString" "Server=...;Database=...;..."
dotnet user-secrets set "Connections:MyApp.Development:Environment" "Development"
dotnet user-secrets set "Connections:MyApp.Development:AccessPolicy:AllowContexts:0" "MyApp.Data.AppDbContext"

dotnet user-secrets set "Connections:MyApp.Staging:ConnectionString" "Server=...;Database=...;..."
dotnet user-secrets set "Connections:MyApp.Staging:Environment" "Staging"
dotnet user-secrets set "Connections:MyApp.Staging:AccessPolicy:AllowContexts:0" "MyApp.Data.AppDbContext"

dotnet user-secrets set "Connections:MyApp.Production:ConnectionString" "Server=...;Database=...;..."
dotnet user-secrets set "Connections:MyApp.Production:Environment" "Production"
dotnet user-secrets set "Connections:MyApp.Production:AccessPolicy:AllowContexts:0" "MyApp.Data.AppDbContext"
```

Or use environment variables (useful in containers/CI, and always takes precedence over
user-secrets for the same key):

```powershell
$env:DOTNETEFCOREMCP_Connections__MyApp.Development__ConnectionString = "Server=...;Database=...;..."
$env:DOTNETEFCOREMCP_Connections__MyApp.Development__Environment = "Development"
$env:DOTNETEFCOREMCP_Connections__MyApp.Development__AccessPolicy__AllowContexts__0 = "MyApp.Data.AppDbContext"
```

If a target project references more than one supported EF Core provider (or none), set
`Provider` explicitly for the affected connection(s):

```powershell
dotnet user-secrets set "Connections:MyApp.Development:Provider" "SqlServer"
```

The first non-production connection is active at startup. Use the `list_connections` MCP
tool to inspect redacted connection metadata and `swap_connection` to change the active
default used by `get_schema` and `run_query` when no connection name is supplied.

Connections can be added, changed, or removed while the server is running. The registry
re-reads its configuration source whenever that source changed on disk, so a connection
added with `dotnet user-secrets set` becomes visible to `list_connections`, `run_query`, and
`swap_connection` without restarting the MCP client. If an expected connection is still
missing — for example because it comes from a configuration source whose changes cannot be
detected from file metadata — call `reload_connections` to force a re-read; it reports which
connection names were added or removed. An active connection selected with `swap_connection`
survives a refresh as long as it still exists.

Production connections are always forced to `ReadOnly`, even if configured otherwise. They
are never selected automatically and `swap_connection` requires an explicit
`allowProduction: true` acknowledgement before activating one. A production-only registry
therefore starts without an active connection.

## Point the server at a target project

For clients other than VS Code, set `WorkspacePath` to a repository/workspace root to get the same
automatic discovery behavior. Alternatively, set `TargetAssemblyPath` in configuration (it takes
precedence over discovery and is loaded once at startup; failures are logged as a warning, not
fatal) — e.g. via `dotnet user-secrets set "TargetAssemblyPath" "C:\path\to\MyApp\bin\Debug\net8.0\MyApp.dll"` —
or call the `load_assembly` MCP tool at runtime with the same path. `load_assembly` can be called
again any time (e.g. after rebuilding the target project) to reload it.

By default, `load_assembly` accepts any absolute path (trusted local/dev usage is assumed —
the MCP client is presumed to run at the same trust level as whoever launched the server).
To restrict which directories may be loaded from, configure one or more allowed roots; any
path outside them is rejected before the assembly is touched:

```powershell
dotnet user-secrets set "AssemblyLoader:AllowedRoots:0" "C:\repos\MyApp\bin"
```

## Automatic reload after rebuild

Once an assembly has been loaded (via startup discovery, `TargetAssemblyPath`, or `load_assembly`),
the server watches its DLL on disk and automatically reloads it whenever the file changes — e.g.
when `dotnet build`/MSBuild finishes rebuilding the target project — so `load_assembly` normally
never needs to be called again after the first load. File-change events are debounced (MSBuild
writes the DLL more than once per build) and a reload attempt is retried a few times if the file is
still locked because a build is still in progress. If every retry fails (or the rebuilt assembly
fails to load, e.g. bad IL mid-write), the server logs a warning and keeps serving the previously
loaded assembly; call `load_assembly` manually once the issue is resolved. Disable this behavior
with:

```powershell
dotnet user-secrets set "AssemblyLoader:AutoReloadEnabled" "false"
```

## Using Git worktrees

The server, the target project, or both can live in a [Git worktree](https://git-scm.com/docs/git-worktree)
(e.g. `git worktree add ../myapp-feature`) instead of the primary checkout — `WorkspacePath`,
`TargetAssemblyPath`, and `load_assembly` all operate on plain absolute filesystem paths, so
worktrees need no special handling. Two things worth knowing:

- In VS Code, `${workspaceFolder}` resolves to whichever worktree is currently open, so the
  `mcp.json` example in [Visual Studio Code setup](vscode-setup.md) works unchanged when the whole repo (server + target project) is
  checked out as a worktree — just open that worktree's folder.
- If the server and the target project live in **different** worktrees (or different repos
  entirely), point `WorkspacePath`/`TargetAssemblyPath` at the target project's worktree path
  explicitly rather than relying on `${workspaceFolder}`, since that variable only reflects the
  workspace VS Code currently has open, not the server's own working directory.

## Tune query execution limits

Two safety limits are configurable under `QueryExecution` (both have sane defaults, so this
section is optional):

- `MaxTake` (default `200`) — the hard cap on rows returned by a single query, regardless of
  the client-requested `take`.
- `MaxIncludedCollectionItems` (default `5`) — caps how many items are materialized per
  parent and included collection navigation (for example `include: ["Orders.OrderLines"]`).
  Requested collection branches use deterministic, database-side filtered includes, so a
  customer with 100,000 orders cannot blow up the response.
- `MaxIncludeDepth` (default `3`) and `MaxIncludeCount` (default `5`) — bound, respectively,
  the maximum number of dot-separated segments in one `include` path and the maximum number
  of `include` paths accepted per request.

```powershell
dotnet user-secrets set "QueryExecution:MaxTake" "100"
dotnet user-secrets set "QueryExecution:DefaultTake" "50"
dotnet user-secrets set "QueryExecution:MaxQueryLength" "4000"
```

## Run the server

The server communicates over **stdio** (standard input/output carries the MCP JSON-RPC
protocol; all logging goes to standard error instead, so it never corrupts the protocol
stream):

```powershell
dotnet run --project src/DotnetEfCoreMcp.Server
```

Configure your MCP client (e.g. an agent host) to launch this as a stdio-based MCP server
process, or reference the same command from an `mcp.json`/equivalent client configuration.
