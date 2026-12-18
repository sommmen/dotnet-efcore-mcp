# Agent hooks (LINQ validation reminders)

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`src/DotnetEfCoreMcp.Server/Hooks`](../../src/DotnetEfCoreMcp.Server/Hooks) ·
Tests: [`tests/DotnetEfCoreMcp.Server.Tests.Unit/Hooks`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/Hooks)

See also the [Onboarding: hooks and skills](../onboarding.md)
section for user-facing setup instructions, and
[Agent onboarding](./agent-onboarding.md) for the `onboard` verb that installs these alongside the
skills, the workspace/user scope split, and the `SessionStart` activation hook.

## Why hooks exist

The server sets `ServerInstructions` (in [`Program.cs`](../../src/DotnetEfCoreMcp.Server/Program.cs))
telling the agent to validate LINQ with this server. That text only reaches the agent when the
client actually loads the MCP server, and with dynamic tool loading, clients frequently load a
server late or not at all. The instructions are also easy to forget over a long session — a
failure mode commonly called agent drift.

The cost of that drift is specific and recurring: an agent writes LINQ that compiles and reads
correctly but throws at runtime because EF Core cannot translate it to SQL. The query looks fine
until it is executed against the real provider.

Hooks close that gap by re-delivering the guidance at the moment it matters — right after the
agent writes a LINQ query — instead of once at session start. This mirrors the approach
[Serena](https://oraios.github.io/serena/02-usage/030_clients.html) adopted for the same problem.

## Client support

All three supported clients expose lifecycle hooks with a near-identical schema, so one
implementation serves all of them; only the Copilot event spelling differs (see below).

| | Claude Code | Copilot CLI | Codex CLI |
|---|---|---|---|
| Repo-local file | `.claude/settings.json` | `.github/hooks/dotnet-efcore-mcp.json` | `.codex/hooks.json` |
| Event names | PascalCase | camelCase (native) | PascalCase |
| Handler shape | matcher group wrapping handlers | flat handler list | matcher group wrapping handlers |
| Invocation | `command` (shell) | `exec` + `args` (no shell) | `command` (shell) |
| Context field | `hookSpecificOutput.additionalContext` | `additionalContext` | `hookSpecificOutput.additionalContext` |
| Timeout field | `timeout` (seconds) | `timeoutSec` (seconds) | `timeout` (seconds) |

Reference documentation: [Claude Code hooks](https://code.claude.com/docs/en/hooks),
[Copilot hooks](https://docs.github.com/en/copilot/reference/hooks-reference),
[Codex hooks](https://developers.openai.com/codex/hooks).

## Design decisions

- **`PostToolUse`, not `PreToolUse`.** Serena uses `PreToolUse` with a deny because it wants to
  *stop* a redundant search. The goal here is the opposite: let the write succeed, then nudge.
  Decisively, Copilot CLI's `preToolUse` command hooks are **fail-closed** — a crash, a non-zero
  exit, or any error denies the tool call. A reminder must never be able to block a user's file
  edit, and `PostToolUse` is fail-open on every client.
- **Native event names per client.** Claude Code and Codex are written with PascalCase events
  (`SessionStart`, `PostToolUse`, `SessionEnd`). Copilot is written with its native camelCase events
  (`sessionStart`, `postToolUse`, `sessionEnd`) and `"version": 1`. Copilot selects the payload
  format from the event spelling: camelCase gives `sessionId`/`toolName`/`toolArgs` and a plain
  regex `matcher` against runtime tool names, whereas PascalCase is a compatibility layer
  (snake_case payloads, Claude matcher semantics, Claude tool names) that VS Code's Copilot
  harness and the CLI do not guarantee to treat identically. The runtime parses both spellings, so
  a hook installed in either dialect keeps working.
- **Upgrades migrate PascalCase Copilot files.** Earlier builds wrote PascalCase events for
  Copilot. Ownership is detected from the command text (the package id), not the event key, so
  `hooks install` removes those entries and writes the camelCase ones without duplicating, and
  `hooks uninstall`/`status` still recognize them. A user's own hooks under any key are untouched.
- **Both output envelopes are always emitted.** The response carries the reminder in a top-level
  `additionalContext` (Copilot) *and* in `hookSpecificOutput.additionalContext` (Claude, Codex).
  Each client ignores fields it does not recognize, so one response shape is correct everywhere.
- **Always exit 0.** `hooks remind` swallows every exception and falls back to `{}`. The reminder
  is advisory, so it must never fail the tool call that triggered it.
- **Pin the package version at install time.** The installed command resolves
  `DotnetEfCoreMcp.Server@<version>` so a running session cannot pick up a different reminder
  implementation mid-flight. The version comes from a `NuGetPackageVersion` assembly-metadata
  attribute embedded by the `.csproj`, because `AssemblyInformationalVersion` does not reproduce
  Nerdbank.GitVersioning's package suffix (`0.1.32-preview.g842ad5eb9d`) verbatim and an
  approximate version would not resolve. When that metadata is absent (a local build), the command
  is written unpinned without `--prerelease`, because `dnx` resolves the latest stable release, which is what the 1.0 line publishes. A pinned preview version
  resolves by its exact version, so neither form needs the flag.

- **`dotnet dnx` on Windows.** There `dnx` is only the `dnx.cmd` batch wrapper in the SDK folder.
  Copilot CLI spawns `exec` through Node without a shell, where `"dnx"` fails with
  `spawn dnx ENOENT` and `"dnx.cmd"` with `spawn EINVAL`; Git Bash (Claude/Codex `command`
  hooks) does not resolve it either. The installer therefore writes `dotnet dnx <package> ...`
  on Windows (`dotnet.exe` is a real executable, and `dotnet dnx` is what `dnx.cmd` runs), and
  plain `dnx` elsewhere. Re-running `hooks install` replaces hooks written by earlier builds.
  No install-time spawn check is done: it would run a package restore, which can hang or fail
  an install for reasons unrelated to the hook file.

## Installed events

`install` writes three entries per client, each invoking a `hooks` sub-command. The first spelling in each row is Claude Code/Codex, the second is Copilot:

| Event | Verb | Purpose |
|---|---|---|
| `SessionStart` / `sessionStart` | `activate` | Announce the server and its tools before the agent has a reason to look for them. See [Agent onboarding](./agent-onboarding.md). |
| `PostToolUse` / `postToolUse` | `remind` | Re-deliver the LINQ-validation guidance right after the agent writes a query. |
| `SessionEnd` / `sessionEnd` | `cleanup` | Drop the on-disk reminder state for the session. |

`SessionStart` is the discoverability half and `PostToolUse` the correction half: a reminder can
only redirect an agent that already started writing LINQ by hand, by which point it has usually
read half the entity source. Both are needed — Serena ships the same pairing for the same reason.

A user-scope install fires in every repository on the machine, so both ctivate and emind first check
that the workspace looks like an EF Core one (EfCoreWorkspaceProbe) and answer {} otherwise. emind
caches the probe result in the per-session state, so the tree is scanned once per session rather than on
every tool call. Workspace-scope installs are an explicit opt-in and skip the check.

## Detection heuristics

Precision matters more than recall. A reminder that fires on every `List<T>.Where()` would train
both the agent and the user to ignore it, so
[`ToolCallClassifier`](../../src/DotnetEfCoreMcp.Server/Hooks/ToolCallClassifier.cs) requires
**two** independent signals before treating a write as EF Core LINQ:

1. A **LINQ query operator** — `.Where(`, `.Select(`, `.Include(`, `from x in …`, and similar.
2. An **EF Core signal** — `DbSet<`, `IQueryable`, `.Include(`, an `…Async` materializer, or a
   query rooted on a context-like member such as `_context.Orders`.

In-memory LINQ over a `List<T>` satisfies only the first, so it does not trigger a reminder.
Writes are further ignored when they are not C#, or when the path is a migration, a designer file,
or build output.

Shell calls are matched separately: `dotnet run`/`test`/`build`/`ef` are the commands where an
untranslatable query actually surfaces.

## Reminder rate limiting

Each hook invocation is a separate short-lived process, so the counters live on disk, keyed by the
client's session id (see
[`HookSessionStore`](../../src/DotnetEfCoreMcp.Server/Hooks/HookSessionStore.cs)). State is stored
under `%LOCALAPPDATA%/dotnet-efcore-mcp/hook-data/` by default, overridable with
`DOTNETEFCOREMCP_HOOKDATADIR`, and deleted by the `SessionEnd` cleanup hook.

- A LINQ write reminds immediately (threshold 1).
- Entity-source reads remind only after 3 reads, keeping the secondary nudge quiet.
- A 10-minute per-session cooldown prevents nagging during a long editing burst.
- **Calling any dotnet-efcore-mcp tool resets the counters and clears the cooldown** — the agent
  did the thing the reminder exists to produce, so the next query starts from a clean slate.

## Implementation checklist

- [x] `hooks` CLI verb dispatched before the host is built, leaving MCP server and CLI startup unchanged
- [x] CLI use counts like MCP use: a shell command running `dotnet-efcore-mcp cli <query-operation>` (snake_case or kebab-case, through `dotnet-efcore-mcp`, `dnx`, `npx` or `dotnet <dll>`) is classified as `EfCoreCliToolUse`, clears the nudge, and switches that session's reminders to CLI wording
- [x] `hooks install` / `uninstall` / `status`, with `--client`, `--path`, and `--force`
- [x] Payload parsing across all three client dialects, including tool input sent as a JSON string
- [x] EF Core LINQ detection requiring both a query operator and an EF signal
- [x] Entity-read detection for the secondary schema-discovery nudge
- [x] Per-session counters with cooldown, reset by dotnet-efcore-mcp tool use
- [x] Dual-envelope `additionalContext` response, fail-open on every error path
- [x] Installers that merge with existing config and preserve unrelated hooks
- [x] Tests covering parsing, detection false positives, rate limiting, and installer merging

## Possible follow-ups

- User-level (global) installation, in addition to today's repo-local files.
- A `SessionStart` hook that prompts the agent to load the server up front, as Serena's
  `activate` hook does.
- Feeding the reminder the specific entity names found in the query, so it can point at the exact
  `get_entity_schema` call to make.
