# Security policy

## Supported versions

Security fixes go to the latest stable release and the latest preview of each EF Core build:

| Build | Package | Supported |
|---|---|---|
| EF Core 10 (LTS) | `DotnetEfCoreMcp.Server` | latest stable and latest preview |
| EF Core 11 (STS) | `DotnetEfCoreMcp.Server.EfCore11` | latest stable and latest preview |

Older versions are not patched; upgrade to the latest release of your build.

## Reporting a vulnerability

Do not open a public issue with exploit details.

- If private vulnerability reporting is enabled on the repository, use the
  [Report a vulnerability](https://github.com/sommmen/dotnet-efcore-mcp/security/advisories/new)
  button under the Security tab. That opens a private security advisory.
- If it is not enabled, open an issue titled `Security contact request`, without any
  details of the problem. The maintainer replies on that issue with a private channel to
  send the report through.

Include the server version (`dotnet-efcore-mcp version`), the EF Core build, the database
provider, and the steps to reproduce. Do not include real connection strings, credentials,
or personal data; a placeholder or a reduced example is enough.

The maintainer aims to acknowledge a report within 7 days and to say what happens next
within 14 days.

## Scope

The security-relevant behaviour this server is designed around, and what counts as a
vulnerability against it:

- **Read-only by default.** Queries run read-only unless an operator enabled writes or raw
  SQL for a non-production, read-write connection. A way to change a target database
  outside those gates is in scope (see [INTENT.md](./INTENT.md), EFM-SAFE).
- **Connection strings stay on the server.** They are configured on the MCP server, never
  supplied by the agent, and never returned or logged. A way to read or leak one through a
  tool response, log, or error message is in scope (see [INTENT.md](./INTENT.md), EFM-SECRET).
- **Gates for writes and raw SQL.** Mutation tools and `run_sql_query` are off by default and
  unavailable on production or read-only connections. Bypassing those gates is in scope.
- **Access policy.** Each connection names the `DbContext`s it may use; reaching a context
  the policy hides is in scope.

Problems in your own application, its database, or a provider's own software are out of
scope unless this server makes them worse. The design details are in the
[Connection management](./docs/development/connections.md) and
[Query execution](./docs/development/query-execution.md) module guides.
