# Prior art and inspiration

Research turned up no ready-made server doing exactly this, but several related projects informed the approach:

- [ProjGraph.Mcp](https://github.com/HandyS11/ProjGraph) — reads EF Core `DbContext`/`ModelSnapshot` *source* to produce an ERD; closest match for schema discovery, but static-analysis based rather than loading a live assembly.
- [Elarion](https://github.com/swimmesberger/Elarion) — source-generates MCP tools directly on top of an app's own `DbContext`; a good reference for exposing EF Core over MCP, but requires building the tools into the app.
- [How to Expose an EF Core Database to an AI Agent via MCP](https://startdebugging.net/2026/05/how-to-expose-an-ef-core-database-to-an-ai-agent-via-mcp/) — blueprint article covering `IDbContextFactory`, allowlisted model inspection, read-only projections, pagination, and tenant scoping; the closest conceptual match to this project's goals.
