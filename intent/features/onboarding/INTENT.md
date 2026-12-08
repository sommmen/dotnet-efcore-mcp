# onboarding intent

- **Scope:** onboarding (`src/DotnetEfCoreMcp.Server/Hooks`, `Onboarding`, `skills/`, `docs/onboarding.md`, `docs/development/agent-*.md`)
- **Inherits:** organization, dotnet-efcore-mcp
- **Status:** active

## EFM-ONB-01 — Opt-in and never clobber

Onboarding is read-only by default, installs only what was asked for, and never replaces a file this tool did not write.

- **Strength:** MUST
- **Refines:** ORG-OOB
- **Rationale:** Hooks and skills edit the user's own configuration, so trust depends on never overwriting it.
- **Details:** [docs/onboarding.md](../../../docs/onboarding.md)

## EFM-ONB-02 — Hooks advise, never block

A hook reminds the agent to validate LINQ and can never fail or deny the tool call that triggered it.

- **Strength:** MUST
- **Refines:** ORG-OOB
- **Rationale:** A reminder that can block a user's work costs more than it saves.
- **Details:** [docs/development/agent-hooks.md](../../../docs/development/agent-hooks.md)

## EFM-ONB-03 — Skills ship with the tool

Agent skills are packaged inside the tool so the version that runs is the version that teaches the agent.

- **Strength:** SHOULD
- **Refines:** ORG-OOB
- **Rationale:** A separately versioned skill drifts from the tool it describes.
- **Details:** [docs/development/agent-skills.md](../../../docs/development/agent-skills.md)