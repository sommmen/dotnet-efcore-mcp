# Choose MCP or CLI

One tool, two equal surfaces, both built on [dotnet-agent-surface](https://github.com/sommmen/dotnet-agent-surface)
and backed by the same tool implementations (same gates, same redaction, same output):

| | MCP server | CLI |
|---|---|---|
| Start it | `dotnet-efcore-mcp` (no arguments) | `dotnet-efcore-mcp cli <operation> ...` |
| For | MCP clients (VS Code, Claude Code, Copilot, Codex, ...) | Agents that run shell commands, skills, scripts, CI |
| State | One long-lived process | One process per call; `load_assembly`, `select_target` and `swap_connection` are remembered in a session file |

The MCP server is the default and behaves exactly as before. Every [install path](install.md) gives you both.

## CLI-only package

If you never run an MCP server, install the CLI-only tool instead. It is the same build with the CLI as its default surface, so the
`cli` verb is not needed, no arguments print the operation list instead of starting a server, and it ships no MCP server package type,
npm launcher or MCP registry entry. It bundles the same query host and skills, so `run-query` and `onboard install` work the same way.

| EF Core of your target | Package | Command | Needs |
|---|---|---|---|
| 10 (`net10.0`) | `DotNetEfCore.Cli` | `efcore-cli` | .NET 10 runtime |
| 11 (`net11.0`) | `DotNetEfCore.Cli.EfCore11` | `efcore-cli-ef11` | .NET 11 runtime |

```powershell
dotnet tool install --global DotNetEfCore.Cli --prerelease
efcore-cli list-contexts --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll
efcore-cli run-query --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll --connection Dev `
  --context-name AppDbContext --query "Orders.Where(o => o.Total > 10).Take(5)"

# or without installing
dnx DotNetEfCore.Cli --prerelease --yes -- list-contexts --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll
```

`efcore-cli <operation> ...` and `dotnet-efcore-mcp cli <operation> ...` take the same flags, share the same session files and print the
same output; the host verbs (`version`, `hooks`, `onboard`, `session`, `skill`) are the same too, and name `efcore-cli` in their help, hooks and
update notices. As with the MCP packages, a target built for the other EF Core major is handed to the matching CLI-only package when it is
installed (or fetched with `dnx` when `CrossMajor:AutoInstall` is on); it never asks for the MCP packages. Both CLI-only packages install side by
side, and next to the MCP packages. Use the MCP packages when an MCP client should call the tools.

```powershell
# MCP: point your client at the command with no arguments (see [VS Code setup](vscode-setup.md))
dotnet-efcore-mcp

# CLI: operations use the MCP tool names; snake_case and kebab-case both work
dotnet-efcore-mcp cli --help
dotnet-efcore-mcp cli list-contexts --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll
dotnet-efcore-mcp cli run-query --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll --connection Dev `
  --context-name AppDbContext --query "Orders.Where(o => o.Total > 10).Take(5)"
```

How to run the CLI per install method:

| Installed via | CLI command |
|---|---|
| `dotnet tool install --global` | `dotnet-efcore-mcp cli <operation> ...` |
| `dotnet tool install --local` | `dotnet tool run dotnet-efcore-mcp cli <operation> ...` |
| `dnx` | `dnx DotnetEfCoreMcp.Server --prerelease --yes -- cli <operation> ...` |
| `npx` | `npx -y dotnet-efcore-mcp cli <operation> ...` |
| [CLI-only package](#cli-only-package) | `efcore-cli <operation> ...` (no `cli` verb) |

**Global options** (before or after the operation): `--assembly <dll>` (loads the target; exit 1 if it
cannot be loaded), `--workspace <dir>` (discover the target there; defaults to the current directory when
nothing else names a target, and loads the first assembly that actually contains a DbContext; also the default `workspace-path` of `list-assembly-candidates`), `--target <name>`, `--connection <name>`, `--config Key=Value` (any
configuration key, e.g. `--config ToolOutput:Format=json`), `--session <id>`, and the adapter flags
`--output toon|json`, `--fields`, `--full`. Operation parameters are kebab-case flags (`--context-name`);
long values can come from a file (`--query @query.linq`) or stdin (`--query -`).

**Output and exit codes.** A tool's result goes to stdout byte-for-byte (the same text the MCP tool
returns, untruncated), and nothing else does: logs go to stderr at `Warning`. Exit codes: `0` success,
`1` operation error (the same message the MCP tool would return), `2` usage error, `130` cancelled.

**Sessions.** Every CLI call is a new process, so `load_assembly`, `select_target` and `swap_connection`
record their intent (names and paths only, never connection strings) in a per-user session file, and the
next call restores it:

```powershell
dotnet-efcore-mcp cli load-assembly --assembly-path .\MyApp\bin\Debug\net10.0\MyApp.dll
dotnet-efcore-mcp cli swap-connection --connection-name Dev
dotnet-efcore-mcp cli run-query --context-name AppDbContext --query "Orders.Take(5)"
dotnet-efcore-mcp cli session show     # where the state lives; `session clear` forgets it
```

The session defaults to one per working directory; override it with `--session <id>` or
`DOTNET_EFCORE_MCP_SESSION`. `run_query` cursors also work across calls (the session keeps a stable
signing key unless you configure `QueryExecution:CursorSigningKey`). Each call reloads the
assembly, so per-call latency is higher than a warm MCP server; the opt-in [daemon](#daemon) removes that.

**CLI-mode differences.** No background services run (no reload watcher, update check or telemetry
export; use `dotnet-efcore-mcp version --check-updates`). `QueryExecution:Mode=Pooled` runs as `Auto`.
`dotnet-efcore-mcp cli skill generate --out-dir <dir>` writes an agent skill that documents the CLI.
Connections, access policies and every gate (`RawSqlExecution:Enabled`, `EntityMutations:Enabled`,
`Migrations:Enabled`) are configured exactly as for MCP.

## Daemon

A plain `cli` call is a short-lived process that reloads the target assembly and warms Roslyn and EF Core every time. The opt-in
daemon keeps one warm background process per user, and a `cli` call becomes a thin client that sends it the operation and prints the
result. Nothing changes unless you opt in.

```powershell
dotnet-efcore-mcp cli daemon start          # optional: the first --daemon call starts it anyway
dotnet-efcore-mcp cli --daemon run-query --assembly .\MyApp\bin\Debug\net10.0\MyApp.dll --connection Dev `
  --context-name AppDbContext --query "Orders.Take(5)"
dotnet-efcore-mcp cli daemon status         # running or stopped, pid, reload count; never starts it
dotnet-efcore-mcp cli daemon stop
```

- **Opt in** with `--daemon` on one call (before or after the operation), or `--config Cli:Daemon=auto` / `DOTNETEFCOREMCP_Cli__Daemon=auto` for every
  call. `Cli:Daemon` is `off` (the default) or `auto`; anything else is a usage error (exit 2). `efcore-cli` works the same way.
- **Same result.** The daemon runs the same pipeline as a plain call, so stdout, stderr and the exit code are identical (`0`, `1`, `2`, `130`).
  Plain and daemon calls share the one session file, so `load-assembly`, `select-target`, `swap-connection` and cursors carry over between them.
- **Lifecycle.** A `--daemon` call starts the daemon when none is running and recovers when it was killed. The daemon exits after
  `Cli:DaemonIdleMinutes` without a call (default `15`, from `0.02` to one week) and on `daemon stop`. A daemon from a different package
  version or flavour is replaced by the next `start` or `--daemon` call.
- **Warm build.** Before each call the daemon compares the target assembly's path, size and last-write time with the last load; a rebuilt target is
  reloaded and its pooled query workers retired before the call runs.
- **Security.** The only transport is a named pipe restricted to the current user (`PipeOptions.CurrentUserOnly`); there is no TCP listener and no
  token. The pipe name is derived from the user and the session state directory (`DOTNETEFCOREMCP_SESSION_STATE_DIR`, else the default per-user
  location), so another state directory gets its own daemon. A request carries only the operation's arguments, the working directory and
  stdin when the call reads it; connection strings never leave the daemon's side.
- **Connections come from the daemon's environment.** The daemon inherits user secrets and `DOTNETEFCOREMCP_` environment variables from the process that
  started it, so change them and run `daemon stop` before the next call. A `--config` override that would carry a secret (a key under `Connections:`, or
  containing `ConnectionString`, `Password`, `Secret` or `Key`) is rejected with exit 2 before anything is sent; configure it server-side or run without `--daemon`.
- **Query execution.** Inside the daemon `QueryExecution:Mode=Auto` resolves to `Pooled`, so query workers stay warm between calls.