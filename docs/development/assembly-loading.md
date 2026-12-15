# Assembly loading

[← Back to Development Guide](../../DEVELOPMENT.md)

Code: [`src/DotnetEfCoreMcp.Server/AssemblyLoading`](../../src/DotnetEfCoreMcp.Server/AssemblyLoading) ·
Tests: [`tests/DotnetEfCoreMcp.Server.Tests.Unit/AssemblyLoading`](../../tests/DotnetEfCoreMcp.Server.Tests.Unit/AssemblyLoading)

- [x] Load a target project's compiled output (`bin/Debug/<tfm>/*.dll`) given a file path
- [x] Load the assembly in an isolated, **collectible** `AssemblyLoadContext` so it can be unloaded/reloaded (e.g. after a rebuild) without restarting the server
- [x] Resolve the target assembly's dependencies (its own `.deps.json` / referenced DLLs alongside it), so it doesn't fail to load due to missing EF Core / provider assemblies
  - Resolution in `TargetAssemblyLoadContext` is two-stage. `AssemblyDependencyResolver` is
    tried first because it applies the host's own asset-selection rules, then
    `TargetDependencyProbe` handles what it cannot see.
  - `AssemblyDependencyResolver` alone is **not** sufficient for the common case. It reads the
    target's `.deps.json` for package-relative paths but needs *probing roots* to resolve them
    against, and those only exist when the build emits a `*.runtimeconfig.dev.json` or bakes in
    `additionalProbingPaths`. A plain `dotnet build` of a **class library** emits neither, and
    the SDK does not copy NuGet DLLs into `bin/` without `CopyLocalLockFileAssemblies=true`. So
    for a typical DAL library every `"type": "package"` entry resolves to `null` and only
    adjacent project outputs are found — which previously surfaced as mass type-load failures
    and zero discovered `DbContext`s.
  - `TargetDependencyProbe` closes that gap the way the host would, without requiring the target
    project to be rebuilt or modified:
    - **Probing roots**, in order: `*.runtimeconfig.dev.json` `additionalProbingPaths`, then
      `packageFolders` from the target's `obj/project.assets.json` (found by walking up from the
      output folder), then `NUGET_PACKAGES`, then `%USERPROFILE%/.nuget/packages`. Reading
      `packageFolders` is the same trick `dotnet-ef` uses — it respects custom package folders
      without re-implementing NuGet config resolution.
    - **Asset selection** from `.deps.json`: `runtime`, `native` and RID-specific
      `runtimeTargets` groups, skipping the `_._` placeholder. The output folder is always
      tried first so a fresh build wins over a stale cache copy.
    - **Shared frameworks**: the target's `runtimeconfig.json` frameworks (or, for a class
      library that has none, `frameworkReferences` from the assets file) are mapped onto
      installed shared frameworks with roll-forward, so a target built against
      `Microsoft.AspNetCore.App 10.0.0` binds to an installed `10.0.11`.
      `Microsoft.NETCore.App` is deliberately **excluded** — the process already chose its
      runtime, and loading a second copy of `System.*` would break type identity rather than
      fix anything.
  - Anything neither stage resolves returns `null` and falls back to the default context, which
    is the correct home for genuinely shared framework types.
  - **Shared type identity:** assemblies referenced by the server and target whose types cross a
    public API boundary must resolve to the server's default context, not a second target-local
    copy. `SharedFrameworkAssemblyNames.Value` (shared by `TargetAssemblyLoadContext` and
    `CompiledQueryLoadContext`) includes EF Core and its required companion assemblies, including
    `Microsoft.Extensions.Logging`/`Microsoft.Extensions.Logging.Abstractions` and, since a live
    SQL Server integration test surfaced the gap, `Microsoft.Data.SqlClient` and its own
    dependency closure (`Microsoft.Extensions.DependencyInjection.Abstractions`,
    `Microsoft.Extensions.Caching.Abstractions`, `Microsoft.Extensions.Options`,
    `Microsoft.Extensions.Primitives`, `Microsoft.Identity.Client`,
    `Microsoft.IdentityModel.Abstractions`). Omitting one can create incompatible copies of
    types used by shared EF Core diagnostics and surface as runtime member-resolution failures
    such as `MissingFieldException` for `RelationalEventId.CommandExecuting`. When adding a shared
    assembly, also share every assembly that defines a type exposed by its public
    fields, parameters, or return values.
  - **Version-agnostic sharing:** both contexts resolve those names through
    `SharedAssemblyResolver`, which binds to the default context's copy by *simple name* rather
    than returning `null` to delegate there. Delegating forwards the target's own version-bearing
    reference, and the CLR binder satisfies a reference only with an equal-or-**higher** version —
    so a target one EF Core patch ahead of the server (the normal state for any target that
    updated first) failed the bind, dropped every type whose base chain reached `DbContext` from
    `Assembly.GetTypes()`, and made discovery report "no DbContext found" for an assembly that
    plainly had some (#115). Simple-name resolution ignores the version entirely, which is exactly
    the unification the shared list asks for; the gap is still reported as a
    `DependencyDiagnostics` warning naming both versions so a later `MissingMethodException` is
    attributable. When the server ships no copy at all (e.g. an ASP.NET Core shared-framework
    assembly this console host does not reference), resolution falls back to the target's own copy,
    which costs type identity for that one assembly but keeps the rest of the type graph loadable.
  - Because that "reachable from a shared assembly's public API" rule is easy to violate silently
    (a new provider or an EF Core upgrade can add a public member that reaches an assembly not yet
    listed), `SharedFrameworkAssemblyClosureTests` walks the full public API closure of every
    entry in `SharedFrameworkAssemblyNames.Value` with a `MetadataLoadContext` and fails if it
    reaches any non-BCL assembly outside that list. Treat a failure there as "add the missing
    assembly name", not as a test to suppress.
  - Non-fatal problems (e.g. a required shared framework that is not installed) are collected as
    `LoadedAssemblyHandle.DependencyDiagnostics` and surfaced ahead of type-load warnings in the
    `load_assembly` result, so the cause is reported above its symptoms.
  - The runtime rewraps anything thrown from `AssemblyLoadContext.Load` (such as the
    `AssemblyLoadFailedException` for an EF Core major-version gap) in a `FileLoadException` whose
    own text is generic. `DbContextScanner` appends the inner exception to each `Type load error:`
    warning, and `run_query`'s "No DbContexts were found" error carries the recorded
    `AssemblyLoadFailedException` message as its `Cause:` (#183).
  - **Runtime libraries across majors (#202):** the server rolls forward to the newest installed runtime, so
    its default context can hold a higher major of a `Microsoft.Extensions.*` assembly (for example
    `Microsoft.Extensions.Logging.Abstractions` 11.0.0.0 from the .NET 11 shared framework) than a target
    compiled a release earlier references. Those libraries are forward compatible, so
    `SharedAssemblyResolver` shares the higher copy instead of throwing the major-gap error, which the
    runtime surfaced as a bare `FileLoadException` when the in-process schema tools constructed the
    `DbContext`. A target
    *ahead* of the server and the EF Core family keep the strict major check. Tool errors now show the inner
    `AssemblyLoadFailedException` message as the `Cause:` instead of `General Exception (0x80131500)`.
  - **EF Core major versions (#183):** the shared copy only unifies targets on the server's own EF Core
    major, so the server is built once per major (`-p:EfCoreMajor=11` gives the `net11.0` / EF Core 11
    build, shipped as `DotnetEfCoreMcp.Server.EfCore11`). A major-version gap still throws
    `AssemblyLoadFailedException`, now naming the build that matches the target. Tool calls for such a target are handed to that build out of process (#204). Design, packaging and the
    `compare_schema` limitation: [EF Core major versions](./efcore-major-versions.md).
  - **Dependencies compiled against an older EF Core major (#274):** a library in the target's closure can record
    `Microsoft.EntityFrameworkCore` 10.0.x while the target itself restores EF Core 11. The host binds that reference to
    the target's own higher copy, so the major-gap check judges the version the target's `.deps.json` resolves for that
    name (`TargetAssemblyLoadContext.ResolveTargetVersion`), not the version recorded in the referencing assembly. It only
    applies when that version is at least the recorded one; a reference the target cannot roll forward (the target resolves
    it lower, or does not describe it) and a closure that resolves a different major than the server ships still throw
    `AssemblyLoadFailedException`. The `RollForwardApp` fixture (`net11.0`, EF Core 11, around `RollForwardLib` compiled
    against EF Core 10) covers it and only builds in the EF Core 11 flavour.
- [x] Handle assembly load failures gracefully (missing file, wrong TFM/runtime mismatch, missing dependencies) with clear error messages surfaced to the MCP client
- [x] Detect and handle stale/locked DLLs (e.g. project was rebuilt while the server was running)
  - `AssemblyLoaderService` exposes a staleness check based on the DLL's last-write time
    vs. what was loaded; `load_assembly` can always be called again to force a reload
    (old collectible `AssemblyLoadContext` is unloaded first).
- [x] Automatically reload the loaded assembly when its DLL changes on disk (e.g. MSBuild finishes a rebuild), so the server stays up to date without a manual `load_assembly` call
  - `AssemblyReloadWatcher` (a hosted service) watches the currently loaded assembly's
    file with a `FileSystemWatcher`, debounces rapid successive write events (MSBuild
    writes the DLL more than once per build), and re-invokes `AssemblyLoaderService.Load()`
    — reusing its existing file-lock probing so a DLL still being written mid-build is
    retried (bounded attempts) rather than treated as a hard failure. Only active once
    an assembly has been loaded (manually or via startup auto-discovery); failures
    during a watched reload log a warning and keep serving the previously loaded
    assembly rather than crash. Opt out with `AssemblyLoader:AutoReloadEnabled=false`.

## Proposed open work — P2 #15: named multi-target assembly registry

Today the server holds exactly one loaded target (`AssemblyLoaderService.Current`); loading a
new assembly always unloads and replaces it. See [Multi-target assembly
registry](./assembly-registry.md) for the proposed named registry that lets several targets
stay loaded at once, each with its own isolated `AssemblyLoadContext` and reload watcher,
while preserving today's single-target behavior for callers that never pass a `targetName`.
