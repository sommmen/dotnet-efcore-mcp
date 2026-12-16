# Install

Everything about getting the server onto your machine and keeping it current. The default path is the .NET tool; the other methods are alternatives.

## Prerequisites

- .NET SDK 10 (`net10.0`) for the default build; the [EF Core 11 build](#choose-the-build-that-matches-your-ef-core-version)
  needs the .NET 11 runtime. With both installed, install both packages; the server hands a
  target of the other EF Core major to the matching build.
- A target .NET project that has an EF Core `DbContext` and has already been built (e.g.
  `dotnet build` producing `bin/Debug/net8.0/MyApp.dll` or similar). The server hosts the target
  in-process and shares one copy of EF Core with it, so the **EF Core major version of the target must
  match the server build you run** (see below); the target's own TFM only has to run on the server's runtime.

## Install as a .NET tool

The server is published to NuGet.org as a .NET tool (a NuGet package with
`PackageType=McpServer`). It bundles its out-of-process query-execution companion
(`DotnetEfCoreMcp.QueryHost`) internally, so no extra build step is required after installing —
`QueryExecution:Mode=Auto` (the default) finds it automatically.

```powershell
dotnet tool install --global DotnetEfCoreMcp.Server
```

If a repository-local `NuGet.config`
or private feed prevents the tool from resolving, explicitly add NuGet.org for this command:

```powershell
dotnet tool install --global DotnetEfCoreMcp.Server --add-source https://api.nuget.org/v3/index.json
```

This installs the `dotnet-efcore-mcp` command. Point an MCP client at it directly (see the
[Visual Studio Code setup](vscode-setup.md) example for the `.vscode/mcp.json`
shape — swap the `dotnet run --project ...` command/args for `dotnet-efcore-mcp` with no
arguments once installed as a tool).

Alternatively, run it without a persistent install via [`dnx`](https://learn.microsoft.com/en-us/nuget/consume-packages/dnx-overview):

```powershell
dnx DotnetEfCoreMcp.Server --yes
```

## Choose the build that matches your EF Core version

EF Core only guarantees binary compatibility within one major version, so the server ships one build per
EF Core major from the same sources:

| Your target uses | Install | Command |
|---|---|---|
| EF Core 10 (`net10.0` and older) | `DotnetEfCoreMcp.Server` | `dotnet-efcore-mcp` |
| EF Core 11 (`net11.0`) | `DotnetEfCoreMcp.Server.EfCore11` | `dotnet-efcore-mcp-ef11` |

Both are also listed as separate MCP registry entries (`io.github.sommmen/dotnet-efcore-mcp` and `io.github.sommmen/dotnet-efcore-mcp-ef11`).
The npm launchers (`dotnet-efcore-mcp` and `dotnet-efcore-mcp-ef11`) are not published yet; NuGet and `dnx` are the supported install path. Both builds are
kept supported: EF Core 10 is the LTS line and EF Core 11 the current one, so use whichever matches the target.

```powershell
dotnet tool install --global DotnetEfCoreMcp.Server.EfCore11
dnx DotnetEfCoreMcp.Server.EfCore11 --yes
```

Pointing a build at a target on a different EF Core major does not strand the agent: the server detects the target's major and
hands the call to the matching build (started as a child process, found next to the installed tools, or fetched with `dnx` at the same version
when run through `dnx`), so the connection registry, read-only and production protections stay in force and connection strings never leave the server.
If the matching build cannot be started, the error names its package and command and tells the agent to ask you to configure it rather than reading
the stored connection strings (`CrossMajor:Enabled=false` turns the hand-off off). Details:
[EF Core major versions](development/efcore-major-versions.md).

## Install via npm

A thin npm wrapper (in [`npm/`](../npm)) is packaged as `dotnet-efcore-mcp` so MCP clients/skill
managers that expect an `npx`-launchable server (e.g.
[vercel-labs/skills](https://github.com/vercel-labs/skills)) can install it without a user
running `dotnet tool install` by hand:

```powershell
npx -y dotnet-efcore-mcp
```

The wrapper still requires the .NET SDK to be installed locally: on first run it installs (and
on later runs updates) the matching `DotnetEfCoreMcp.Server` .NET tool version from NuGet.org,
then execs straight into it. See [`npm/README.md`](../npm/README.md) for full details and
troubleshooting.

> **Note:** the npm launchers are not published to the public npm registry yet, so `npx -y dotnet-efcore-mcp` does not resolve
> today. NuGet and `dnx` (the install above) are the supported path. CI packs and stamps the launchers on every release, but the
> publish step stays skipped until an `NPM_TOKEN` secret (or npm Trusted Publishing) is configured — see
> [`.github/workflows/publish.yml`](../.github/workflows/publish.yml). The rest of this section describes the launcher for when it
> is published; the GitHub Packages preview below works in the meantime.

### Testing the npm wrapper from GitHub Packages

Every push to `main` also publishes the wrapper to the
[GitHub Packages npm registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-npm-registry)
as `@sommmen/dotnet-efcore-mcp` (GitHub Packages only accepts scoped names), using the `preview`
dist-tag for prerelease versions. GitHub Packages requires authentication even for public
packages, so add a personal access token (classic) with `read:packages` to your user `~/.npmrc`:

```ini
@sommmen:registry=https://npm.pkg.github.com
//npm.pkg.github.com/:_authToken=YOUR_TOKEN
```

Then run it with:

```powershell
npx -y @sommmen/dotnet-efcore-mcp@preview
```

Every push to `main` publishes both packages to NuGet.org and GitHub Packages;
stable releases are published from GitHub Releases (see
[`.github/workflows/publish.yml`](../.github/workflows/publish.yml)).

## Updating

Whether you need to do anything depends on how you installed the server:

| Installed via | Stays current? | To update |
|---|---|---|
| `npx -y dotnet-efcore-mcp` (not published yet) | Yes | Nothing — the wrapper updates the .NET tool on every launch. |
| `dnx DotnetEfCoreMcp.Server` | Yes | Nothing — `dnx` fetches the newest matching version per run. |
| `dotnet tool install --global` | **No** | `dotnet tool update --global DotnetEfCoreMcp.Server` |
| `dotnet tool install --local` | No, by design | `dotnet tool update --local DotnetEfCoreMcp.Server` |

To see what you are running and whether anything newer exists:

```powershell
dotnet-efcore-mcp version --check-updates
```

Because new versions ship frequently, a global install can fall behind without any sign of it.
The server therefore checks nuget.org once a day for a newer version and reports the result
through the read-only `onboard` tool, so your agent can tell you. **It only ever tells you — it
never installs or updates anything by itself.** No notice is shown for install methods that
already update themselves, or when the install method cannot be determined.

To turn the check off, use any of:

| | |
|---|---|
| `DOTNETEFCOREMCP_NO_UPDATE_CHECK=1` | Environment variable; any value disables it. |
| `UpdateCheck:Enabled=false` | Server configuration. |
| `DOTNET_CLI_TELEMETRY_OPTOUT=1` | Honored as an opt-out here too. |
| Running in CI | Detected automatically; set `CI=false` to override. |

The check is a plain unauthenticated `GET` to nuget.org for this package's published version list.
It sends no identifying information, runs in the background so it cannot delay startup, times out
after three seconds, and stays silent on any failure. It queries nuget.org directly and does **not**
honor `NuGet.Config`, so on a private mirror either point it elsewhere with `UpdateCheck:Source` or
disable it.
