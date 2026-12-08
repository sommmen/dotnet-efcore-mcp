# dotnet-efcore-mcp intent

- **Scope:** sommmen/dotnet-efcore-mcp
- **Inherits:** [organization](https://github.com/sommmen/stallions/blob/main/intent/organization/INTENT.md)@aa10821c
- **Status:** active

Strategic intent for this repository. The organization intent applies unless an entry
here refines it or an accepted exception bends it. Feature intent lives in
[`intent/features/`](intent/features/). Managed with the `strategic-intent` skill.

## EFM-COMPAT — Current framework support

Support the latest released STS and LTS versions of .NET.

- **Strength:** MUST
- **Refines:** ORG-EVOL-01
- **Rationale:** Remain useful for both current development and long-term supported environments.
- **Details:** [docs/development/efcore-major-versions.md](docs/development/efcore-major-versions.md)

## EFM-EVOL — Avoid legacy maintenance

Avoid compatibility layers for older framework versions outside the supported range.

- **Strength:** SHOULD
- **Refines:** ORG-EVOL, ORG-EVOL-02
- **Rationale:** Compatibility code for framework versions outside the supported range is maintenance cost with no audience.

## EFM-SAFE — Safe against the target database

The server never changes a target database unless an operator has explicitly enabled it for a non-production, read-write connection; queries are read-only by default.

- **Strength:** MUST
- **Rationale:** The server runs agent-authored queries against real application databases, so a mistake must not be able to write or destroy data.
- **Details:** [README.md](README.md#security)

## EFM-SECRET — Connection strings stay server-side

Connection strings are configured on the server, never supplied by the agent, and never returned or logged.

- **Strength:** MUST
- **Refines:** ORG-OBS-05
- **Rationale:** Agent transcripts and logs are widely shared, so a secret that reaches them is effectively leaked.
- **Details:** [docs/development/connections.md](docs/development/connections.md)

## EFM-NOAPP — No change to the target application

The server works from the target's compiled output and never requires app code, edits or a rebuild by this tool.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-01
- **Rationale:** An agent should be able to inspect an existing EF Core application without touching it.