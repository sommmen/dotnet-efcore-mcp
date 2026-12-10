# Repository guidance

## Overview

`dotnet-efcore-mcp` is an [MCP](https://modelcontextprotocol.io/) (Model
Context Protocol) server that lets an AI agent query an existing Entity
Framework Core application's database without writing app code. It loads a
compiled project's assembly, reflects over its `DbContext`(s) to discover the
EF Core model (entities, properties, keys, relationships), and exposes
schema discovery and LINQ-style querying (read-only by default) to an MCP
client. See [DEVELOPMENT.md](./DEVELOPMENT.md) for current feature status and
module guides.

## Project structure

- `src/DotnetEfCoreMcp.Server/` — the MCP server and plain CLI, packed as the
  `dotnet-efcore-mcp` .NET tool; one folder per module (`AssemblyLoading`,
  `DbContextDiscovery`, `Schema`, `Querying`, `Migrations`, `Mutations`,
  `Connections`, `Hooks`, `Onboarding`, `Updates`, `Telemetry`, `Tools`, `Cli`).
- `src/DotnetEfCoreMcp.QueryHost/` — out-of-process query execution companion,
  bundled inside the server package.
- `tests/DotnetEfCoreMcp.Server.Tests.Unit/` — xUnit tests mirroring the server's
  module folders; `tests/Fixtures/` holds small EF Core apps that tests load as
  compiled DLLs.
- `npm/` — thin `npx` launcher that installs the matching .NET tool version.
- `skills/` — agent skills shipped with the tool.
- `docs/development/` — per-module design notes; `docs/Renovate/` — dependency
  update automation.
- `.a/` — git-ignored build output (artifacts layout); delete it for a clean
  build.
## Related repositories

- **dotnet-agent-surface** — this repository **consumes** it as the `DotNetAgentSurface.*` NuGet packages: a library that exposes an application's operations through an MCP server, a CLI and generated agent skills from one catalog, so its source is where the behaviour behind those abstractions lives. sibling: `../dotnet-agent-surface`; fallback: <https://github.com/sommmen/dotnet-agent-surface>.

## Review threads

Resolve a pull request review thread only after replying with the commit that fixes it, or the reason it was declined; resolving silently does not count. The `review-threads` job rolls into the `ci` check and fails while a non-outdated thread is unresolved.

## Commit conventions

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title: `<type>[optional scope]: <description>`.
Types: `build`, `chore`, `ci`, `docs`, `feat`, `fix`, `perf`, `refactor`,
`revert`, `style`, `test`. Mark a breaking change with `!` after the type or
scope, or a `BREAKING CHANGE:` footer.

Examples:

- `feat(auth): add refresh token rotation`
- `fix(api): handle null response from upstream service`
- `chore(deps): bump dependency versions`
<!-- comment-policy:begin - managed by the comment-policy skill, edit it there -->

## Code comments

Default to writing no comment. A comment has to earn its place; most of the
time its absence is the correct outcome. Well-named identifiers and small
functions already carry the *what*, so a comment is only worth its maintenance
cost when it carries a *why* that the code genuinely cannot.

Write a comment only when the reason behind the code is non-obvious and a
competent reader could otherwise break it:

- A hidden external constraint, such as an API that rejects a correctly-cased
  header.
- A subtle ordering requirement or invariant that nothing in the signature
  implies.
- A deliberate workaround for a specific bug, platform quirk, or spec defect.
  Name the thing being worked around.
- Behaviour that would read as a mistake to someone who does not know the
  constraint.

Keep it to one line, two at the absolute most. Never a paragraph, never a
multi-line banner.

Do not write:

- Restatements of what the code already says (`// increment the counter`).
- Change narration or history (`// added for bug 123`, `// was previously
  Foo`). That belongs in the commit message and rots in the source.
- Section headers inside a function body (`// --- validation ---`). A function
  that needs signposting needs splitting.
- Restatements of a type annotation or signature.
- `TODO` or `FIXME` markers with no tracked issue and no owner. Fix it or file
  it.
- Commented-out code. Delete it; version control remembers.

Doc comments on public API surfaces (XML docs, JSDoc, docstrings) are a
separate concern, and this rule does not suppress them where the language or
project convention expects them. The same discipline applies to their bodies.

When editing existing code, redundant comments adjacent to the change are fair
game to delete. Do not turn that into a comment-stripping sweep of files the
change does not touch.

An explicit request for more comments overrides all of the above.

<!-- comment-policy:end -->
