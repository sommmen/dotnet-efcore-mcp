# Visual Studio Code setup

VS Code reads workspace MCP servers from `.vscode/mcp.json`. This example launches the server
from a sibling clone, passes the open workspace to automatic assembly discovery, and prompts for
the connection string without committing it:

```jsonc
{
  "servers": {
    "dotnet-efcore": {
      "type": "stdio",
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "C:\\repos\\dotnet-efcore-mcp\\src\\DotnetEfCoreMcp.Server"
      ],
      "cwd": "${workspaceFolder}",
      "env": {
        "DOTNETEFCOREMCP_WORKSPACEPATH": "${workspaceFolder}",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__PROVIDER": "SqlServer",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__CONNECTIONSTRING": "${input:efcore-connection-string}",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ACCESSMODE": "ReadOnly",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ENVIRONMENT": "Development",
        "DOTNETEFCOREMCP_CONNECTIONS__Workspace__ACCESSPOLICY__ALLOWCONTEXTS__0": "MyApp.Data.AppDbContext"
      }
    }
  },
  "inputs": [
    {
      "id": "efcore-connection-string",
      "type": "promptString",
      "description": "EF Core database connection string",
      "password": true
    }
  ]
}
```

`ACCESSPOLICY__ALLOWCONTEXTS__0` (replace `MyApp.Data.AppDbContext` with the full CLR name of your
`DbContext`) is required — every connection must declare an explicit `AccessPolicy`, and the
server throws `ConnectionRegistryConfigurationException` on startup for any connection without
one (see [Per-connection access policy](development/connections.md) for the full
`AllowContexts`/`DenyContexts`/`AllowEntities`/`DenyEntities` shape).

Change `PROVIDER` to `Sqlite` or `PostgreSql` when appropriate. On first start VS Code prompts
for the input and stores it securely; it is passed directly to the server process as configuration,
not through an MCP tool call. Use **MCP: List Servers** from the Command Palette to start, stop,
or restart this workspace server. See the official [VS Code MCP server configuration](https://code.visualstudio.com/docs/agent-customization/mcp-servers)
and [sensitive input variable reference](https://code.visualstudio.com/docs/agents/reference/mcp-configuration#_input-variables-for-sensitive-data).

When `WorkspacePath` is configured and `TargetAssemblyPath` is not, startup scans the workspace's
C# projects and automatically loads the best existing output. Assemblies whose metadata suggests
they contain a `DbContext`-derived type are preferred first; Debug builds are then preferred, with
the newest output and higher target framework breaking remaining ties. Dependency and `ref`
assemblies are excluded. If nothing has been built yet, the server still starts—build the target
project and restart the server, or use `list_assembly_candidates` followed by `load_assembly`.
Without `TargetAssemblyPath`, `WorkspacePath` or `AssemblyLoader:Targets`, the first MCP tool call that needs a target and
finds none loaded loads one itself and then continues. It searches the client's workspace roots
(`roots/list`, when the client advertises roots) or else the server's working directory. Only a
repository or solution root (a `.git`, `*.sln` or `*.slnx` at its top) is searched. It loads the
first ranked candidate that really contains a DbContext (at most 10 are tried), never one outside
`AssemblyLoader:AllowedRoots`. When the call passes `contextName`, a candidate declaring that
DbContext is tried first. If nothing qualifies, the tool says that no target is loaded and names
`list_assembly_candidates` and `load_assembly`, plus the recommended candidate's `assemblyPath`
when there is one.
By default, the candidate tool returns one preferred output per project, noting other available
builds in `otherBuildsOfThisProject`; pass `includeAllBuilds: true` to inspect every
configuration/TFM output or `pathFilter` to narrow a monorepo to projects whose path contains a
specific project or folder name.

> The VS Code Agent Host does not forward servers requiring interactive inputs to remote agents.
> This prompted configuration is intended for local VS Code chat; configure secrets in the remote
> environment separately for remote Agent Host use.
