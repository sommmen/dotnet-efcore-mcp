# The standalone rule

Every issue this skill files must be workable by someone who has **only a clone
of `sommmen/dotnet-efcore-mcp` and the issue text**: no access to the reporter's
machine, repositories, database, session stores, chats, or trackers. The point
of the issue is that someone can start work on it immediately, months later,
from any machine. Anything that depends on a resource the reader may or may not
have fails that test, even when the reader happens to be the same person.

This rule overrides the reporter. If the user's own description names their
repository, links a private ticket, or says "see session X", do not carry that
into the issue; translate it.

## Never reference

| Do not reference | Why | Write instead |
|---|---|---|
| Any repository other than this one: the reporter's project, a sibling repo, a fork, "our monorepo" | The reader may not have it, may not know it exists, and cannot run it | The structural shape that triggered the failure: "a `DbContext` in one project and its entities in a referenced one", "a TPH hierarchy with a string discriminator" |
| Issues or pull requests in another repository | Same; and cross-repo links rot or are private | Restate the relevant fact inline |
| Local paths: `C:\Repos\…`, `/home/<user>/…`, a worktree folder, the path passed to `load_assembly` | Exists on one machine only | `<repo-root>`, `<user-profile>`, or a path inside this repository such as `tests/Fixtures/SampleApp/bin/Debug/<tfm>/SampleApp.dll` |
| Session ids, session-store paths, transcript or `events.jsonl` locations | The store lives on the machine that ran the session; nobody else can open it | Quote the facts that matter (tool, arguments, error text, counts) inline |
| Private trackers and chat: Linear, Jira, Sentry, Slack, Teams links or ids | Access-controlled and outside this repository | The facts those threads established, stated directly |
| Connection strings, server or database names, uncommitted or local-only files | Private, and not in the reader's clone | A neutral provider description, or commit the minimal content through a repro PR |
| "As discussed", "see my earlier run", "the usual setup" | Context the reader does not have | Spell it out |

## What may be referenced

- Files, symbols, MCP tools, CLI commands, flags, configuration keys, and error
  strings that exist in **this repository's default branch**. Prefer a path plus
  a quoted line over a permalink.
- Issues and pull requests **in this repository**, written as `#123`.
- Public specifications and vendor documentation the fix depends on (an EF Core
  or .NET docs page), when the issue genuinely needs them.

## Enforce it mechanically

Write the draft outside every git working tree, in the OS temp directory
(`New-TemporaryFile`, or a name under `[IO.Path]::GetTempPath()`) or the agent's
session workspace, never the current directory or a repository. Delete it once
filing ends, including when filing fails or is abandoned. Then run:

```powershell
pwsh -NoProfile -File <skill-dir>/scripts/Test-FeedbackIssueBody.ps1 `
  -Path <draft-path> -Repository sommmen/dotnet-efcore-mcp `
  -Forbidden '<every private name from the conversation, comma-separated>'
```

Pass the names as one quoted, comma-separated argument; `pwsh -File` splits an
unquoted `a, b` list on the space.

`-Forbidden` takes the reporter's repository names, project and product names,
`DbContext`, type and property names, host and database names, and branch
names: everything you renamed during generalization. The script flags local
paths, session ids, other repositories, private-tracker links,
credential-shaped strings, and each forbidden term, and exits non-zero while any
remain. Rewrite each finding and rerun until it reports `0 findings`.

The script is a backstop, not a proof. After it passes, reread the draft once as
a stranger with only a clone of this repository and ask: *could I start work on
this right now, and what would I learn about where it came from?* The answers
should be "yes" and "nothing".
