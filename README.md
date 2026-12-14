# dotnet-efcore-mcp

<!-- mcp-name: io.github.sommmen/dotnet-efcore-mcp -->
<!-- mcp-name: io.github.sommmen/dotnet-efcore-mcp-ef11 -->

An [MCP](https://modelcontextprotocol.io/) (Model Context Protocol) server that lets an AI agent query an existing **Entity Framework Core** application's database, without writing any app code. It also runs as a plain CLI for agents that use shell commands.

Point it at a compiled project (its `bin/Debug/**/*.dll` output), give it a connection string, and it will:

1. Load the assembly and discover the `DbContext` type(s) it contains.
2. Reflect over the EF Core model (entities, properties, keys, relationships) to build a schema the agent can understand.
3. Run LINQ-style queries from the agent against the real database through the real `DbContext`, read-only by default.

## Quick start

Install the .NET tool (needs the .NET SDK 10):

```powershell
dotnet tool install --global DotnetEfCoreMcp.Server --prerelease
```

Register it with an MCP client, for example `.vscode/mcp.json` for VS Code. Every connection needs an `AccessPolicy` naming the `DbContext` it may use:

```jsonc
{
  "servers": {
    "dotnet-efcore": {
      "type": "stdio",
      "command": "dotnet-efcore-mcp",
      "cwd": "${workspaceFolder}",
      "env": {
        "DOTNETEFCOREMCP_WORKSPACEPATH": "${workspaceFolder}",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__PROVIDER": "SqlServer",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__CONNECTIONSTRING": "<connection string>",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ACCESSMODE": "ReadOnly",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ENVIRONMENT": "Development",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ACCESSPOLICY__ALLOWCONTEXTS__0": "MyApp.Data.AppDbContext"
      }
    }
  }
}
```

Build the target project first, then ask the agent to list its contexts. Check the install with `dotnet-efcore-mcp version`.

> **`AccessPolicy` is mandatory for every connection.** Without it every tool call fails with a `ConnectionRegistryConfigurationException`-derived error naming the missing section. See [Configuration](docs/configuration.md#configure-connections-server-side-only).

**Requirements:** the .NET 10 runtime (the SDK installs it) for the EF Core 10 build, `DotnetEfCoreMcp.Server`; the .NET 11 runtime for the EF Core 11 build, `DotnetEfCoreMcp.Server.EfCore11`. A machine with both installed can install both packages side by side; the server hands a target of the other EF Core major to the matching build. You also need a target project that has an EF Core `DbContext` and is already built. The EF Core major version of the target must match the server build you run (EF Core 10 or 11; see [Install](docs/install.md#choose-the-build-that-matches-your-ef-core-version)).

**Only need the CLI?** `dotnet tool install --global DotNetEfCore.Cli --prerelease` installs `efcore-cli` (EF Core 11: `DotNetEfCore.Cli.EfCore11`, `efcore-cli-ef11`), the same tool set with the CLI as its default surface and no MCP server; see [Choose MCP or CLI](docs/cli.md#cli-only-package).

## Where next

| I want to... | Go to |
|---|---|
| Use `dnx`, `npx`, an EF Core 11 build, or update the server | [Install](docs/install.md) |
| Set up VS Code without storing the connection string | [Visual Studio Code setup](docs/vscode-setup.md) |
| Configure connections, target discovery, reload and query limits | [Configuration](docs/configuration.md) |
| Call the server from a shell, script or CI instead of an MCP client | [Choose MCP or CLI](docs/cli.md) |
| See every tool, parameter and gate | [MCP tool contract](docs/mcp-tool-contract.md) |
| Install agent hooks and skills | [Onboarding: hooks and skills](docs/onboarding.md) |
| Fix a query that fails on a missing column or table | [Troubleshooting](docs/troubleshooting.md) |
| Run the CLI verbs end to end against a small EF Core model | [Samples](samples/README.md) |
| Build, test or change the server | [Build & test](docs/build-and-test.md) and [DEVELOPMENT.md](./DEVELOPMENT.md) |

## How it works

```
Agent (MCP client)
   │  MCP tools: list_contexts, get_schema, run_query, ...
   ▼
dotnet-efcore-mcp server
   │  1. Loads target assembly (AssemblyLoadContext, isolated/collectible)
   │  2. Locates DbContext type(s), builds/serializes the EF Core model
   │  3. Resolves connection string for the requested context (Connections registry)
   │  4. Builds a DbContext instance, translates the requested query, executes it
   ▼
Target application's database
```

- **The target project is never modified.** The server loads its build output (the `.dll` in `bin/Debug/<tfm>/`), not its source.
- **Connections are configured on the MCP server**, not read from the target project's own configuration, so the server controls what a context is allowed to connect to.
- **Queries run against the real model** (Fluent API configuration, value converters, owned types, and so on) because the actual compiled `DbContext` is used.

## Status

**Preview (1.0-preview), used day to day against real applications; tool and CLI contracts may still change.** From `1.0` stable, tool names and required parameters only change in a new major version ([stability](docs/development/mcp-tools.md#tool-name-stability)). Every planned module has landed and is covered by
tests (`dotnet test`):

| Area | What's in place |
|---|---|
| Assembly loading | Isolated, collectible `AssemblyLoadContext`; automatic reload on rebuild; optional allowed-root restriction; named multi-target registry (`load_assembly targetName`, `list_loaded_assemblies`, `select_target`). |
| `DbContext` discovery | Reflection-based discovery and construction, including split/multiple contexts and ASP.NET Core Identity contexts. |
| Connections | Server-side registry with provider allowlisting, mandatory per-connection `AccessPolicy`, redacted metadata, production guard rails, and opt-in startup-derived connections from the target app's own design-time factory. |
| Schema discovery | Paged/cursored `get_schema`, plus `list_entities`, `get_entity_schema`, and `search_schema` for cheap targeted lookups. |
| Query execution | Roslyn-compiled LINQ over the real model, read-only by default, in-process / out-of-process / pooled host modes, bounded result shaping and row caps, and `preview_query_sql` for SQL inspection without execution. |
| Migrations | Always-on read-only `list_migrations`, `describe_migration`, and `compare_schema`, and gated `generate_migration_script` (preview only, never executed). |
| Mutations | Gated single-entity `insert_entity` / `update_entity` / `delete_entity`, off by default and never available for production or read-only connections. |
| Raw SQL | Gated `run_sql_query`, off by default and never available for production or read-only connections. |
| Observability | Structured logging plus optional OpenTelemetry metrics and tracing (export disabled by default). |
| Distribution | Published to NuGet.org as a .NET tool / `dnx`-runnable MCP server, with an update-notification check and an `onboard` verb that installs agent hooks and skills. |

See [DEVELOPMENT.md](./DEVELOPMENT.md) for the module-by-module breakdown. Open gaps and feature requests
are tracked as [GitHub issues](https://github.com/sommmen/dotnet-efcore-mcp/issues).

See [DEVELOPMENT.md](./DEVELOPMENT.md) for the module-by-module breakdown. Open gaps and feature requests are tracked as [GitHub issues](https://github.com/sommmen/dotnet-efcore-mcp/issues). Related projects that informed the approach are listed in [Prior art](docs/prior-art.md).

## Support policy

Both EF Core 10 (LTS) and EF Core 11 (STS) builds are supported. The default stays EF Core 10. Dropping or demoting a build is a deliberate, announced decision; see [the support policy](docs/development/efcore-major-versions.md#support-policy).

## Security

Because this server can execute queries against a real database on behalf of an agent, security is a first-class concern. See the [Connection management](./docs/development/connections.md) and [Query execution](./docs/development/query-execution.md) module guides for the implemented safeguards (connection string storage, read-only enforcement, result limits). To report a vulnerability, see [SECURITY.md](./SECURITY.md).

## Contributing

Issues and PRs are welcome. See [CONTRIBUTING.md](./CONTRIBUTING.md) for the build and test commands, the Conventional Commit style and review threads, and [DEVELOPMENT.md](./DEVELOPMENT.md) for the module layout.

If something about this server itself is broken or awkward, the [`dotnet-efcore-mcp-feedback`](./skills/dotnet-efcore-mcp-feedback) skill can turn the encounter into a reproducible issue without exposing your code or connection strings.

## License

The source code is licensed under Apache-2.0, see [LICENSE](./LICENSE). The official binaries (the NuGet and npm packages) are covered by the Open Source Maintenance Fee EULA, see [OSMFEULA.txt](./OSMFEULA.txt).
