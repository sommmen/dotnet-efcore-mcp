# Development guide

This is the entry point for developing `dotnet-efcore-mcp`. For what the project does and
how to run it, see [README.md](./README.md); this guide covers the internal module
breakdown, implementation status, and where to track outstanding work.

## Solution layout

- [`src/DotnetEfCoreMcp.Server`](./src/DotnetEfCoreMcp.Server) - the MCP server itself,
  organized by module (see slices below).
- [`tests/DotnetEfCoreMcp.Server.Tests.Unit`](./tests/DotnetEfCoreMcp.Server.Tests.Unit) - xUnit tests,
  mirroring the server's module folders.
- [`tests/Fixtures/SampleApp`](./tests/Fixtures/SampleApp) - a small EF Core app built as
  part of the test run so tests can load its real compiled DLL.
- Build/test: `dotnet build dotnet-efcore-mcp.slnx` / `dotnet test dotnet-efcore-mcp.slnx`
  (auto-discovered from the repo root; see [Build & test](./docs/build-and-test.md)). The EF Core 11 flavour is
  `-p:EfCoreMajor=11` run from `eng/sdk11` (see [EF Core major versions](./docs/development/efcore-major-versions.md)).
- `McpToolsListSnapshotTests` starts the built server and compares its `tools/list`, server name
  and instructions with `tests/DotnetEfCoreMcp.Server.Tests.Unit/Tools/Snapshots/tools-list.json`. After
  an intentional change to the advertised surface, regenerate it with
  `$env:UPDATE_SNAPSHOTS = '1'; dotnet test tests/DotnetEfCoreMcp.Server.Tests.Unit --filter-class "*McpToolsListSnapshotTests"`
  and commit the file.

## Prerequisites and build

- .NET SDK pinned in [`global.json`](./global.json) (`rollForward: latestFeature`); CI installs the
  same version through `global-json-file`. Node.js 18+ is only needed for the [`npm/`](./npm) launcher.
- Build output goes to the git-ignored `.a/` folder (`UseArtifactsOutput`, see
  [`Directory.Build.props`](./Directory.Build.props)): `.a/bin/<Project>/<config>` with a lower-case
  configuration. Delete `.a/` for a clean build.
- `dotnet restore dotnet-efcore-mcp.slnx`, then `dotnet build dotnet-efcore-mcp.slnx --no-restore -c Release`
  and `dotnet test dotnet-efcore-mcp.slnx --no-build -c Release`.
- Package versions live in [`Directory.Packages.props`](./Directory.Packages.props); warnings are errors.
- Dependency updates run through self-hosted Renovate, see [`docs/Renovate/Renovate.md`](./docs/Renovate/Renovate.md).
  The workflow authenticates as a GitHub App and needs the `RENOVATE_APP_CLIENT_ID` Actions variable and the
  `RENOVATE_APP_PRIVATE_KEY` Actions secret.

## Branch protection

The `ci` workflow ends in a terminal job named `ci`, which is the single status check the `main` ruleset requires.
## Feature and module guides

Each module has its own implementation checklist, design decisions, and notes:

| Module | Description |
|---|---|
| [Project scaffolding](./docs/development/project-scaffolding.md) | Solution/project setup, analyzers, test project, CI. |
| [Agent onboarding](./docs/development/agent-onboarding.md) | `onboard` CLI verb and MCP tool making the hooks and skills discoverable, plus workspace vs user-wide install scope. |
| [Agent hooks](./docs/development/agent-hooks.md) | `hooks` CLI verb installing Claude Code/Copilot CLI/Codex hooks that announce this server at session start and remind the agent to validate LINQ with it. |
| [Agent skills](./docs/development/agent-skills.md) | Skills shipped under [`skills/`](./skills), their install script, and how to develop/evaluate them. |
| [Update notification](./docs/development/update-notification.md) | #98: notify-only update check and the `version` CLI verb, telling global-tool users when a newer version is published without ever self-updating. |
| [Assembly loading](./docs/development/assembly-loading.md) | Loading a target project's compiled output into an isolated, collectible `AssemblyLoadContext`. |
| [EF Core major versions](./docs/development/efcore-major-versions.md) | #183: one server build per EF Core major (`-p:EfCoreMajor=11`), side-by-side `DotnetEfCoreMcp.Server.EfCore11` package, what differs between flavours and the `compare_schema` limitation on EF Core 11. |
| [Multi-target assembly registry](./docs/development/assembly-registry.md) | P2 #15: named registry for holding several loaded target assemblies at once. |
| [`DbContext` discovery](./docs/development/dbcontext-discovery.md) | Finding and constructing `DbContext` types in a loaded assembly. |
| [Connection management](./docs/development/connections.md) | Server-side connection registry, secret storage, provider allowlisting (security-sensitive). |
| [Startup-derived connections](./docs/development/startup-derived-connections.md) | P2 #16: opt-in, out-of-process-only connection source that trusts a target app's own `IDesignTimeDbContextFactory<TContext>` instead of a server-configured connection string. |
| [Schema / model discovery](./docs/development/schema-discovery.md) | Building and caching an agent-friendly serialization of the EF Core model. |
| [Query execution](./docs/development/query-execution.md) | Roslyn/LINQPad-style `run_query` execution, read-only defaults, result shaping, and limits. |
| [Out-of-process query host pooling](./docs/development/query-execution-host-pooling.md) | Design background and implementation notes for the opt-in bounded pooled out-of-process `run_query` host (`QueryExecution:Mode=Pooled`). |
| [Roslyn-compiled `UserQuery`](./docs/development/roslyn-user-query.md) | Current LINQPad-style `UserQuery : TDbContext` model, statement-mode authoring guidance, safety boundaries, and result-shaping notes. |
| [MCP tool surface](./docs/development/mcp-tools.md) | The `list_contexts` / `get_schema` / `run_query` / `run_sql_query` / `load_assembly` tools and their exposure decisions. |
| [CLI surface](./docs/development/cli-surface.md) | MCP server and plain CLI (`dotnet-efcore-mcp cli`) as two equal surfaces on `dotnet-agent-surface`: design, what shipped, and the remaining future work (daemon, CLI-only package). |
| [Migration inspection](./docs/development/migrations.md) | P1 #11 / #11a / #11b: canonical reference for `list_migrations`, `describe_migration`, `compare_schema`, and `generate_migration_script`, plus the schema-drift troubleshooting workflow. |
| [Migration & schema-drift diagnostics](./docs/development/migration-diagnostics.md) | P1 #11b design record (implemented): motivation, principles, EfCore.SchemaCompare investigation and spike outcome, non-goals, and decisions. |
| [Structured mutations](./docs/development/mutations.md) | P1 #12: gated single-entity insert, update, and delete tooling. |
| [Visual Studio Code integration](./docs/development/vscode-integration.md) | Workspace assembly discovery, `.vscode/mcp.json` setup, and `list_assembly_candidates`. |
| [Auditing & observability](./docs/development/observability.md) | Query logging and structured logging configuration. |

## Samples

Runnable samples of the read-only `cli` verbs live in [`samples/`](./samples); see [samples/README.md](./samples/README.md).

## Review threads

Resolving a review thread raises no workflow event, so `review-threads-rerun.yml` re-runs the eview-threads job of the pull request's latest `ci` run after a review or review comment. It waits 60 seconds after a reply and then for the run to finish; a thread resolved later, or after a top-level review, needs a manual re-run:

```powershell
ghx run rerun <run-id> --job <review-threads job id>
```n
## Ongoing work

Outstanding and in-progress work is tracked as [GitHub issues](https://github.com/sommmen/dotnet-efcore-mcp/issues).

## Security

Because this server can execute arbitrary queries against a real database on behalf of an
agent, security is a first-class concern. See [Connection
management](./docs/development/connections.md) for connection string storage and provider
allowlisting, and [Query execution](./docs/development/query-execution.md) for read-only
enforcement, result limits, and query-shape restrictions.
