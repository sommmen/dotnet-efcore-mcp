# EF Core major versions

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`eng/EfCoreMajor.props`](../../eng/EfCoreMajor.props),
[`Directory.Packages.EfCore11.props`](../../Directory.Packages.EfCore11.props),
[`eng/sdk11`](../../eng/sdk11) ·
Tests: [`EfCoreMajorTargetTests`](../../tests/DotnetEfCoreMcp.Server.Tests/AssemblyLoading/EfCoreMajorTargetTests.cs) ·
CI: [`ci-efcore11.yml`](../../.github/workflows/ci-efcore11.yml), [`publish.yml`](../../.github/workflows/publish.yml)

Tracking issue: [#183](https://github.com/sommmen/dotnet-efcore-mcp/issues/183). The diagnostic half
(naming the major-version gap instead of "General Exception (0x80131500)") is documented under
[Assembly loading](./assembly-loading.md); this page covers actually supporting an EF Core major.

## Problem

The server loads a target's compiled output into its own process and shares **one copy** of EF Core
with it, so `DbContext`, `DbContextOptions<T>` and the model types stay comparable across the load
boundary (see [Assembly loading](./assembly-loading.md)). EF Core only promises binary compatibility
within one major version, so the server can only host targets on **its own** EF Core major.
`SharedAssemblyResolver` therefore refuses a major-version gap, and a `net11.0` + EF Core 11 target
failed against the EF Core 10 server.

## Decision: one source tree, one build per EF Core major

| Option | Verdict |
|---|---|
| Retarget the server to EF Core 11 only | Rejected: it would strand every EF Core 10 target, which is most of them today. |
| One server that loads several EF Core copies | Rejected: it needs a separate load context per EF Core major for the *server's own* EF Core types, which is exactly the type-identity split the shared-assembly design exists to avoid. |
| **A server build per EF Core major, from the same sources** | Chosen. |

`EfCoreMajor` (default `10`) is an MSBuild property that selects the whole flavour at once:

- the target framework (`net$(EfCoreMajor).0`) of the server, the query host, the tests and every fixture;
- the central package versions (`Directory.Packages.EfCore11.props` overrides the EF Core family,
  `Microsoft.Extensions.*` and the Npgsql provider with their 11.x versions);
- the NuGet identity. The EF Core 10 build keeps `DotnetEfCoreMcp.Server` / `dotnet-efcore-mcp`
  (nothing changes for existing users, the MCP registry entry and the npm wrapper). Every other major
  ships as a side-by-side tool, `DotnetEfCoreMcp.Server.EfCore<major>` with the command
  `dotnet-efcore-mcp-ef<major>`, so both can be installed at once.

```powershell
# EF Core 10 (default)
dotnet build dotnet-efcore-mcp.slnx

# EF Core 11: needs the .NET 11 SDK. Run it from eng/sdk11, whose global.json selects SDK 11,
# because the repository's root global.json pins the SDK 10 line, which cannot build net11.0.
Push-Location eng/sdk11
dotnet build ../../dotnet-efcore-mcp.slnx -p:EfCoreMajor=11
../../.a/ef11/bin/DotnetEfCoreMcp.Server.Tests/debug/DotnetEfCoreMcp.Server.Tests.exe
dotnet pack ../../src/DotnetEfCoreMcp.Server/DotnetEfCoreMcp.Server.csproj -p:EfCoreMajor=11 -c Release
Pop-Location
```

The repository builds into the artifacts layout (`.a/{bin,obj}/<project>/<config>`, no target framework segment), so a
non-default flavour gets its own artifacts root, `.a/ef<major>/`, set in the root `Directory.Build.props`. Both flavours
can therefore be built side by side without overwriting each other.

Adding a future major (EF Core 12) means one more `Directory.Packages.EfCore12.props`, an
`Import` line in `Directory.Packages.props`, and one more CI/publish step.

### Why the root `global.json` is untouched

[#156](https://github.com/sommmen/dotnet-efcore-mcp/pull/156) (Renovate, "dotnet monorepo to v11")
bumps `global.json` and the default package versions to 11 in one step. That would make EF Core 11
the *default* flavour and drop EF Core 10. The side-by-side design is independent of it: this change
works against the current pins and does not edit what that PR edits, except `Directory.Packages.props`
(one `Import` at the top and one at the bottom) and the `publish.yml` setup step. If #156 lands first,
the EF Core 10 flavour has to move to an `EfCoreMajor=10` override file and the default flips; that is
a mechanical follow-up and should be a deliberate decision, not a Renovate side effect.

## What differs between the flavours

- **Microsoft.Data.SqlClient** moves from 6.x (EF Core 10) to 7.x (EF Core 11). 7.x no longer
  depends on `Microsoft.Identity.Client` and adds `Microsoft.Data.SqlClient.Extensions.Abstractions`,
  which `Microsoft.Data.SqlClient`'s public API reaches. Both are in `SharedFrameworkAssemblyNames`,
  marked `Optional` there because each flavour ships only one of them. They also join the SQL Server
  group in `ProviderReferenceGroups`; the all-or-nothing rule treats an absent optional member as
  satisfied instead of dropping the whole SQL Server surface.
- **`compare_schema`** depends on [EfCore.SchemaCompare](https://github.com/JonPSmith/EfCore.SchemaCompare),
  which reflects over EF Core internals and whose latest release (10.0.0) is built for EF Core 10.
  On the EF Core 11 build it throws `MissingMethodException`; `SchemaComparer` converts that into a
  clear "not available in this EF Core build, use `list_migrations` / `describe_migration` or the
  EF Core 10 build" error. The nine tests that need a real comparison are skipped on that build
  (`SchemaCompareSupport`) and run as soon as a matching package is referenced. Every other tool
  works. **This is a known limitation of the EF Core 11 build.**
- **Package identity at runtime.** `NuGetPackageId` is embedded next to `NuGetPackageVersion`, so the
  update check, `hooks install` (the `dnx <id>@<version>` it pins) and the install-method detector
  all follow the flavour that is actually running.
- **MCP registry / npm.** `.mcp/server.json` and the npm wrapper describe the EF Core 10 package only.
  The EF Core 11 flavour is a plain .NET tool for now (install with `dnx DotnetEfCoreMcp.Server.EfCore11`
  or `dotnet tool install`); registry and npm entries for it are a product decision, see below.

## Which build does a target need?

Pick the build whose EF Core major equals the target's `Microsoft.EntityFrameworkCore` major. A
mismatch is reported, not crashed on: `load_assembly` / `list_contexts` warnings and `run_query`
errors carry `The target was compiled against 'Microsoft.EntityFrameworkCore' 11.0.0.0, but this MCP
server ships 10.0.12.0 ...` followed by the package and command of the build that matches.

The server also needs a **runtime at least as new as the target's**: targets load in-process, so a
`net11.0` target needs the .NET 11 runtime (the EF Core 11 build requires it anyway, and the EF Core
10 build already rolls forward to the newest installed runtime, see #176).

## Testing

The suite builds its fixtures for the flavour it runs in, so the same tests prove EF Core 11 support:

- `EfCoreMajorTargetTests` asserts that the `SampleApp` fixture references the server's EF Core major,
  runs from `net<major>.0`, is discovered without load warnings, has a readable model, and returns rows
  through both the in-process and the out-of-process query host.
- `NewerEfCoreApp` pins an EF Core 10 *patch* above the server and only applies to the EF Core 10 build
  (its tests skip on the EF Core 11 build, which has no newer patch to pin yet).
- Version-specific assertions (EF Core `ProductVersion`, update-command text, hook package id) are
  derived from the running build instead of hard-coded.

Last verified: EF Core 10 build 1038 tests, 0 failing, 1 skipped (the EF Core 11-only `compare_schema` message test); EF Core 11 build 1038 tests, 0 failing, 18 skipped
(9 `compare_schema` tests that need a compatible EfCore.SchemaCompare, 9 `NewerEfCoreApp` tests that only
apply to EF Core 10).

## Open decisions

- Registering `DotnetEfCoreMcp.Server.EfCore11` in the MCP registry and as an npm wrapper variant
  (the wrapper currently installs the EF Core 10 package for a given version).
- Whether to make EF Core 11 the default once it is the common target, and how long to keep shipping
  EF Core 10 (see the #156 note above).
- `compare_schema` on EF Core 11 once EfCore.SchemaCompare publishes a compatible release; until then
  the alternative is vendoring or forking the comparison logic.
