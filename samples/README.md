# DotnetEfCoreMcp.Server samples

Runnable documentation of the `dotnet-efcore-mcp` CLI: the read-only `cli` verbs, shown end to end against
one small EF Core model (a `Customer` and an `Order`) that the sample owns. The sample seeds a SQLite file in a
temp folder, calls `EfCoreSurface.RunAsync(["cli", ...])` from the Server project in-process, prints each verb's
output and deletes the temp folder when it ends. It passes its own DLL as `--assembly` and never touches the
test fixtures. Mutations, migrations, hooks, `onboard` and the daemon are out of scope.

## Prerequisites

- The .NET SDK from [`global.json`](../global.json) (the .NET 11 SDK for the EF Core 11 flavour, see
  [Build & test](../docs/build-and-test.md)).
- A checkout of this repository: the `discover` scenario searches the repository for the sample's own build output.
- No database server or credentials: the data lives in a SQLite file under the temp folder.

## Quick start

```shell
dotnet run --project samples/DotnetEfCoreMcp.Server.Sample -- query
```

```text
$ dotnet-efcore-mcp cli preview-query-sql --assembly <sample dll> --context-name ShopContext --query "Orders.Where(...)..."
Entity: "C#"
Sql: ".param set @p 3 ... SELECT \"o0\".\"Reference\", \"c\".\"Name\" AS \"Customer\", \"o0\".\"TotalInCents\" ..."(exit 0)

$ dotnet-efcore-mcp cli run-query --assembly <sample dll> --context-name ShopContext --query "Orders.Where(...)..."
Entity: Orders
RowCount: 3
EffectiveTake: 3
HasMoreRows: false
IsScalar: false
Rows[3]{Reference,Customer,TotalInCents}:
  ORD-1003,Grace Hopper,9900
  ORD-1001,Ada Lovelace,4500
  ORD-1004,Grace Hopper,2500(exit 0)
```

Run the sample without arguments to list its commands, or `<command> --help` for one command's usage. A command
exits `0` when every verb it ran exited `0`, otherwise with the first failing verb's exit code; an unknown command exits `2`.

The EF Core 11 flavour builds and runs the same way from `eng/sdk11`:

```shell
cd eng/sdk11
dotnet run --project ../../samples/DotnetEfCoreMcp.Server.Sample -p:EfCoreMajor=11 -- query
```

## Samples

| Sample | Command | Shows | Needs |
| --- | --- | --- | --- |
| `DotnetEfCoreMcp.Server.Sample` | `discover` | `list-assembly-candidates` and `list-contexts` against the sample's own build output | A built sample under the checkout |
| `DotnetEfCoreMcp.Server.Sample` | `inspect` | `list-entities`, `get-entity-schema` and `search-schema` on the `Customer`/`Order` model | Nothing |
| `DotnetEfCoreMcp.Server.Sample` | `query` | `run-query` (a projection, a filter and a limit) and `preview-query-sql` for the SQL without executing it | Nothing |
| `DotnetEfCoreMcp.Server.Sample` | `sessions` | `load-assembly` then `select-target`, each its own invocation, then `list-contexts` and `run-query` with no target flag: the session carries the target | Nothing |

The same verbs are described in [Choose MCP or CLI](../docs/cli.md) and the [CLI surface](../docs/development/cli-surface.md).

## Where next

- [Development guide](../DEVELOPMENT.md): build, test and contribute.