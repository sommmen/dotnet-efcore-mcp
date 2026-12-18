# EF Core major versions

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`eng/EfCoreMajor.props`](../../eng/EfCoreMajor.props),
[`Directory.Packages.EfCore11.props`](../../Directory.Packages.EfCore11.props),
[`eng/sdk11`](../../eng/sdk11) ·
Tests: [`EfCoreMajorTargetTests`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/AssemblyLoading/EfCoreMajorTargetTests.cs) ·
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
../../.a/ef11/bin/DotnetEfCoreMcp.Server.Tests.Unit/debug/DotnetEfCoreMcp.Server.Tests.Unit.exe
dotnet pack ../../src/DotnetEfCoreMcp.Server/DotnetEfCoreMcp.Server.csproj -p:EfCoreMajor=11 -c Release
Pop-Location
```

The repository builds into the artifacts layout (`.a/{bin,obj}/<project>/<config>`, no target framework segment), so a
non-default flavour gets its own artifacts root, `.a/ef<major>/`, set in the root `Directory.Build.props`. Both flavours
can therefore be built side by side without overwriting each other.

Adding a future major (EF Core 12) means one more `Directory.Packages.EfCore12.props`, an
`Import` line in `Directory.Packages.props`, and one more CI/publish step.

### Why the root `global.json` is untouched

[#156](https://github.com/sommmen/dotnet-efcore-mcp/pull/156) (Renovate, "dotnet monorepo to v11") bumped
`global.json` and the default package versions to 11 in one step. That would make EF Core 11 the *default*
flavour and drop EF Core 10, and it fails restore on `net10.0`. The side-by-side design is independent of it:
`renovate.json` pins `Directory.Packages.props` and `global.json` to the 10.x line and
`Directory.Packages.EfCore11.props` to the 11.x line, so each flavour only receives its own major. Making EF Core 11
the default flavour has to be a deliberate decision, not a Renovate side effect.
## What differs between the flavours

- **Microsoft.Data.SqlClient** moves from 6.x (EF Core 10) to 7.x (EF Core 11). 7.x no longer
  depends on `Microsoft.Identity.Client` and adds `Microsoft.Data.SqlClient.Extensions.Abstractions`,
  which `Microsoft.Data.SqlClient`'s public API reaches. Both are in `SharedFrameworkAssemblyNames`,
  marked `Optional` there because each flavour ships only one of them. They also join the SQL Server
  group in `ProviderReferenceGroups`; the all-or-nothing rule treats an absent optional member as
  satisfied instead of dropping the whole SQL Server surface.
- **`compare_schema`** depends on [EfCore.SchemaCompare](https://github.com/ErikEJ/EfCore.SchemaCompare), which reflects over EF Core
  internals, so each release only works with the EF Core major it was built for. The EF Core 10 build references `EfCore.SchemaCompare`
  10.0.0; the EF Core 11 build references `ErikEJ.EfCore.SchemaCompare` 11.0.0 (the same library, published under a new package id, declared in
  `Directory.Packages.EfCore11.props` and selected by `EfCoreMajor` in the Server project). Upstream request:
  ErikEJ/EfCore.SchemaCompare#48 (resolved). `SchemaComparer` still converts a `MissingMethodException` from a mismatched library release into an
  explicit "unavailable" error, and `SchemaCompareSupport` skips the tests that need a real comparison when the referenced library does not match the
  EF Core major, so a future major without a matching release degrades the same way.
- **Package identity at runtime.** `NuGetPackageId` is embedded next to `NuGetPackageVersion`, so the
  update check, `hooks install` (the `dnx <id>@<version>` it pins) and the install-method detector
  all follow the flavour that is actually running.
- **MCP registry / npm.** Each flavour has its own registry entry and npm launcher. The EF Core 10 package keeps
  `.mcp/server.json` and `dotnet-efcore-mcp`; the EF Core 11 package packs `.mcp/server.ef11.json` as its
  `.mcp/server.json` (`io.github.sommmen/dotnet-efcore-mcp-ef11`) and is launched with `npx -y dotnet-efcore-mcp-ef11`.
  The launcher is the same script (`npm/bin/dotnet-efcore-mcp.js`); `eng/npm/ef11.package.json` overrides the package
  name, bin, `mcpName` and the `dotnetTool` block (tool id and command) when `publish.yml` stages `./npm-ef11` at the
  same version as the NuGet packages. `publish.yml` publishes both registry entries, see Versioning.

## Versioning

All flavours are versioned in **lockstep**: one version, whatever the EF Core major. The alternative (10.x for the EF Core 10 build,
11.x for the EF Core 11 build) cannot work because a cross-major hand-off requires the child to report the parent's exact package
version (see below), and the two flavours would never share one.

- `version.json` is the single source (Nerdbank.GitVersioning). It is `1.0` now, so pushes to `main` publish stable `1.0.N` versions; builds from other refs still carry a prerelease suffix.
- Derived from it at build/pack time, never edited by hand: both NuGet package versions, the `0.0.0-placeholder` in `.mcp/server.json`
  (NB.GV replaces it at pack), and the `version` of both npm launchers (stamped by `publish.yml` from the packed nupkg).
  `.mcp/server.ef11.json` is packed under the name `server.json`, but NB.GV only stamps source files named `server.json`, so the packed
  EF Core 11 manifest keeps its placeholders. `eng/mcp-registry/Publish-McpRegistry.ps1` therefore reads the manifest back from each
  packed nupkg, sets both `version` fields (top level and every `packages[]` entry) to the nupkg version, and fails when a placeholder
  survives, a version differs, or the nuget entry does not name the package (`Publish-McpRegistry.Tests.ps1` covers this on the pack output).
  `VersionSchemeTests` checks the source files only: it fails if one carries a hand-written version, a description over the registry's
  100 character limit, or no `mcp-name:` token in `README.md` (the registry reads it from the NuGet README to prove ownership).
- **MCP registry publishing** (`publish.yml`, last step, after the NuGet.org push in the same job). `Publish-McpRegistry.ps1 -Mode Publish` stamps and
  validates (`mcp-publisher validate`) both manifests, then publishes only stable versions (no `-`), so a prerelease build validates and
  does not touch the registry. It logs in with `mcp-publisher login github-oidc` (`id-token: write`, no secret) using a pinned, hash-checked
  `mcp-publisher`. A re-run is a no-op because a version the registry already holds is skipped. A package that does not exist yet is left out
  of the published entry: the npm entry until `NPM_TOKEN` is configured and the launcher is published, while a missing NuGet package fails the
  run. `ci.yml` and `ci-efcore11.yml` run `-Mode Validate` on the packed output of every pull request.
- `hooks install` pins `dnx <id>@<version>` from the embedded `NuGetPackageVersion` (unpinned, it writes `dnx <id> --yes --`, which resolves the latest stable), and the update check
  follows the installed version's channel (a preview is compared against previews, a stable against stable). The generated install, update and hook commands add
  `--prerelease` only where a preview version is the target.
- **First stable release (done in #277).** `-preview` was removed from `version.json`, so `main` publishes `1.0.N` to NuGet.org. The public npm launchers
  (`latest` dist-tag) are only published when the `NPM_TOKEN` repository secret is configured; `publish.yml` silently skips both npm steps
  without it (until then the registry entries list only the NuGet packages). Creating the GitHub release `v1.0.N` for a commit publishes its registry entries from the same `publish.yml` run. Raise the
  minor/major in `version.json` for later lines.

## Which build does a target need?

Pick the build whose EF Core major equals the target's `Microsoft.EntityFrameworkCore` major. A
mismatch is reported, not crashed on: `load_assembly` / `list_contexts` warnings and `run_query`
errors carry `The target was compiled against 'Microsoft.EntityFrameworkCore' 11.0.0.0, but this MCP
server ships 10.0.12.0 ...` followed by the package and command of the build that matches.

The server also needs a **runtime at least as new as the target's**: targets load in-process, so a
`net11.0` target needs the .NET 11 runtime (the EF Core 11 build requires it anyway, and the EF Core
10 build already rolls forward to the newest installed runtime, see #176).

## Mismatched targets are handed to the matching build (#204)

A server only hosts targets on its own EF Core major, and an agent cannot change the build its MCP client configured. Instead of
leaving it at a dead end (where it was reading the stored connection strings and querying the database directly, bypassing the
read-only and production protections), the server delegates:

- `EfCoreMajorProbe` reads the target's EF Core major from its `.deps.json` (falling back to the `Microsoft.EntityFrameworkCore.dll` beside it) without loading it.
- `CrossMajorRouter` (an invocation filter on both the MCP and the CLI surface) forwards every target-bound tool call for such a
  target to the matching build, started as a stdio MCP child, and re-renders the child's JSON in the parent's output format.
  Tools that need no target (`list_connections`, `swap_connection`, ...) stay in the parent.
- The parent keeps the connection registry. Before each forwarded call it makes the child's active connection match its own,
  and a production connection is only passed on with the `allowProduction` acknowledgement the parent already holds. Connection strings never cross
  the boundary: the child reads the same user secrets and environment, plus the parent's in-memory `--config` overrides. `ToolOutput:Format`, update checks and telemetry are fixed for the child, and `CrossMajor:Enabled=false` stops it forwarding again.
- The child is found at `CrossMajor:Ef<major>:Command` (+ `:Arguments`), else in the .NET global tools directory, else fetched with `dnx
  <package>@<exact parent version>` when `CrossMajor:AutoInstall` is true (the default for `dnx` and npm launches). It must report the parent's package version.
- If no child can be used, the error says so, tells the agent to ask the user to configure the matching build, and forbids reading stored connection strings as a workaround.
- A CLI process starts the child on the first forwarded call and stops it when the command ends; `load_assembly` for such a target is remembered in the session like any other.
- Not forwarded: the query host pool and `QueryExecution:OutOfProcessHostPath` stay the child's own, and `AssemblyLoader:Targets` entries for another major are only reachable through the session-recorded target.

## Testing

The suite builds its fixtures for the flavour it runs in, so the same tests prove EF Core 11 support:

- `EfCoreMajorTargetTests` asserts that the `SampleApp` fixture references the server's EF Core major,
  runs from `net<major>.0`, is discovered without load warnings, has a readable model, and returns rows
  through both the in-process and the out-of-process query host.
- `CrossMajorTargetTests` relabel a copy of `SampleApp` as another EF Core major and forward it to this build's own server, over the CLI and a real MCP stdio client, including the refused production swap and the no-bypass error text.
- `NewerEfCoreApp` pins an EF Core 10 *patch* above the server and only applies to the EF Core 10 build
  (its tests skip on the EF Core 11 build, which has no newer patch to pin yet).
- Version-specific assertions (EF Core `ProductVersion`, update-command text, hook package id) are
  derived from the running build instead of hard-coded.

Last verified: EF Core 10 build 1090 tests, 0 failing, 1 skipped (the `compare_schema` fallback message test, which only runs when the library does not match); EF Core 11 build 1090 tests, 0 failing, 11 skipped
(9 `NewerEfCoreApp` tests that only apply to EF Core 10, the fallback message test and 1 shared-copy test).

## Verified on a host with both .NET 10 and .NET 11

The `ci-dual-runtime` workflow (a job of `ci.yml`, so the `ci` rollup needs it) installs the .NET 10 and .NET 11 SDKs and runtimes on one
host, builds both flavours, runs both test suites there, then packs both tool packages and installs them globally side by side.
The same steps were run on a Windows host with both SDKs: both suites pass, both packages install into one tool directory, and each command reports its own version.

- The EF Core 10 build serves the `net10.0` / EF Core 10 `SampleApp`; the EF Core 11 build serves the `net11.0` / EF Core 11 one (`EfCoreMajorTargetTests`).
- `CrossMajorTargetTests` simulate the hand-off by relabelling a copy of `SampleApp` as another EF Core major and forwarding it to the same build's own server, so they prove the routing, not a real hand-off. The real hand-off between the installed packages is a `ci-dual-runtime` step in each direction: the installed EF Core 10 tool (`dotnet-efcore-mcp`) runs `cli run-query` against the EF Core 11 build of `SampleApp` (`net11.0`), and the installed EF Core 11 tool (`dotnet-efcore-mcp-ef11`) against its EF Core 10 build, over a small Sqlite database. Each step fails unless the three seeded rows come back, which only the matching build can serve. `NewerEfCoreApp` cannot serve this: it pins `net10.0` and an EF Core 10 patch, and the EF Core 11 flavour does not build it. Windows x64 is the verified host; the CI steps run on Linux and macOS is not covered.
- The packages do not collide: the ids (`DotnetEfCoreMcp.Server`, `DotnetEfCoreMcp.Server.EfCore11`) and commands (`dotnet-efcore-mcp`, `dotnet-efcore-mcp-ef11`) differ.

### Decision: keep one package per EF Core major

One package multi-targeting `net10.0;net11.0` is rejected. The tool shares one copy of EF Core with the target it loads, and a
multi-targeted tool would still ship one EF Core major per target framework, i.e. two builds in one package, while the `dotnet tool`
runtime picks the `tools/<tfm>` folder by the installed runtime and not by the target's EF Core major. A host that has both runtimes would
then run the `net11.0` build against EF Core 10 targets. Separate packages let the user, and the cross-major hand-off, choose the build by EF Core major.

### Which runtime each package needs

| Package | Command | Needs | Hosts both runtimes |
|---|---|---|---|
| `DotnetEfCoreMcp.Server` (EF Core 10) | `dotnet-efcore-mcp` | .NET 10 runtime or newer (`RollForward=LatestMajor`) | runs on the newest installed runtime |
| `DotnetEfCoreMcp.Server.EfCore11` (EF Core 11) | `dotnet-efcore-mcp-ef11` | .NET 11 runtime | runs on .NET 11 |

A user with both installed can install both packages; the server hands a target of the other major to the matching build.

### Single-runtime hosts (#245)

Checked on Windows x64 with the published builds of both flavours and an isolated `DOTNET_ROOT` holding exactly one runtime (10.0.16, then 11.0.0; `DOTNET_MULTILEVEL_LOOKUP=0`), starting each build with `--version` through both its `dotnet <dll>` and apphost entry points:

| Host | EF Core 10 build | EF Core 11 build |
|---|---|---|
| only .NET 10 runtime | starts | refused by the .NET host before any server code runs: `You must install or update .NET to run this application.` naming `Microsoft.NETCore.App 11.0.0`, the runtimes found, and a download link; exit code `0x80008096` (-2147450730) |
| only .NET 11 runtime | starts (`RollForward=LatestMajor` runs it on 11) | starts |

The refusal is printed by the .NET host, so the server cannot change its wording. What the server side adds:

- The npm launcher now checks `dotnet --list-runtimes` instead of only `dotnet --version`, so a runtime-only host is no longer told the SDK is missing, and a too-old host gets `dotnet-efcore-mcp-ef11 needs the .NET 11 runtime or newer, but this host has only .NET 10 ...` with the download link, on stderr and exit code 1, before any tool install is attempted.
- When a cross-major hand-off cannot start the matching build, the error now also says that build needs the .NET `<major>` runtime or newer, how to check (`dotnet --list-runtimes`) and where to install it (`CrossMajorTargetTests`).

`ci-dual-runtime` also checks the real hand-off on a single-runtime host: with an isolated `DOTNET_ROOT` holding only the .NET 10 runtime, the installed EF Core 10 tool is given an EF Core 11 target, the .NET host refuses to start the EF Core 11 build, and the step fails unless the resulting error contains `needs the .NET 11 runtime or newer`, `dotnet --list-runtimes` and `https://dotnet.microsoft.com/download/dotnet/11.0`. The same check was run on Windows x64 with both installed tools.

Not verified: macOS, and the .NET host's own message and exit code on Linux and macOS (they differ from Windows; the CI assertions only match the server's wording, not the host's). The npm launcher check was simulated by putting the isolated 10-only root first on `PATH`, not on a machine without .NET 11 installed. The only-.NET 11 host is covered by the `--version` check in the table above, not by a hand-off.

## Support policy

Both builds stay supported: EF Core 10 (LTS) and EF Core 11 (the latest, short-term-support line). The default stays EF Core 10 until
the EF Core 11 build has been the common target for a while; dropping or demoting a build is a deliberate later
decision, not a side effect of a dependency bump.

## Why not one build, retargeted to EF Core 11

Recorded on #183 for future reference: a single EF Core 11 server would strand every EF Core 10 target, and a single server
hosting several EF Core copies would reintroduce the type-identity split that the shared-assembly design exists to avoid.

## Open decisions

- When (if ever) EF Core 11 becomes the default flavour (see the #156 note above).
