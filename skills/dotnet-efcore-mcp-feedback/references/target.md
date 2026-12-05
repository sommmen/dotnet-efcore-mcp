# Target: sommmen/dotnet-efcore-mcp

The target profile of the [feedback-skill standard](https://github.com/sommmen/stallions/blob/main/docs/guides/feedback-skills/README.md).
A public repository: an issue is indexed the moment it exists, so the
[standalone](standalone.md) and [sanitization](sanitization.md) rules matter
doubly here.

## Components

| Component | Looks like |
|---|---|
| MCP tools | `run_query`, `preview_query_sql`, `load_assembly`, `list_contexts`, `get_schema`, `list_assembly_candidates`, `list_migrations`, `swap_connection`, … |
| CLI commands | `dotnet-efcore-mcp onboard`, `hooks install`, `--version` |
| Configuration | `QueryExecution:Mode`, `QueryCompilation:*`, connections and `AccessPolicy` |
| Install | .NET global tool, `dnx`, npm wrapper, `dotnet run --project` from source |
| Documentation | `README.md`, `docs/**` |

## Environment

```powershell
pwsh -NoProfile -File <skill-dir>/scripts/Get-DotnetEfCoreMcpEnvironment.ps1 [-ProjectPath <target .csproj>]
```

On a POSIX shell without PowerShell, run `scripts/collect_environment.sh`
instead. Both report the installed server version, install method,
`QueryExecution:Mode` where they can find it, EF Core version and target
framework of the project, SDK, and OS. Fill provider and MCP client by hand.
The `-ProjectPath` is read only for versions; never put it in the issue.

## Gathering evidence

The evidence is the exact tool call (tool name plus argument values as sent),
the verbatim response, and the shape of the model it ran against. Report the
error strings and counts inline, never session ids or paths.

## Repro fixture

`tests/Fixtures/SampleApp` is a real EF Core app the maintainer builds on every
test run. Express the repro against it whenever the shape fits; when the
configuration takes more than a paragraph to describe, open a draft repro PR
under `tests/Fixtures/Repro<ShortName>/` (see [repro-pr.md](repro-pr.md)).

## Already fixed?

```bash
gh release list --repo sommmen/dotnet-efcore-mcp --limit 5
```

If a newer release exists, check whether its notes or merged PRs touch the
area and recommend upgrading before filing. Grep `docs/` for the feature: the
repository is candid about unsupported cases, and those are `enhancement`s.

## Title and labels

The standard's `<type>(<component>): <finding>` style, with the type one of
`bug`, `perf`, `docs`, `enhancement`, `feat`, `test` (see
[SKILL.md](../SKILL.md#title-conventions)):

```text
bug(run_query): provider command timeouts surface as "failed unexpectedly" instead of "Query timed out"
enhancement(AccessPolicy): first-run error reads like a broken install rather than unfinished setup
```

Labels: `bug`, `enhancement`, `documentation`, `question`, `accessibility`,
`good first issue`, `help wanted`. Do not invent new ones.
