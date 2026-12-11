# Contributing

Issues and pull requests are welcome. Issues are the tracker for bugs, features and open
work; there is no separate work tracker file.

Start with [DEVELOPMENT.md](./DEVELOPMENT.md) for the module layout, and read
[AGENTS.md](./AGENTS.md) for the repository rules that apply to every change.

## Build and test

Both EF Core builds are built from the same sources. Run these from the repository root
with the .NET SDK pinned in [global.json](./global.json):

```powershell
dotnet build dotnet-efcore-mcp.slnx
dotnet test dotnet-efcore-mcp.slnx
```

The EF Core 11 build uses `-p:EfCoreMajor=11` and the .NET 11 SDK. Run it from `eng/sdk11`,
because the root `global.json` pins SDK 10:

```powershell
cd eng/sdk11
dotnet build ../../dotnet-efcore-mcp.slnx -p:EfCoreMajor=11
```

See [Build & test](./docs/build-and-test.md) for the full commands and the EF Core 11 test
run. After an intentional change to the advertised tool surface, refresh the `tools/list`
snapshot as [DEVELOPMENT.md](./DEVELOPMENT.md#solution-layout) describes, and commit the
updated file.

## Pull requests

- Use a [Conventional Commit](https://www.conventionalcommits.org/en/v1.0.0/) title for the
  pull request, for example `fix(connections): reject empty provider name`. The `pr-title-lint`
  check enforces it, and with squash merges the title becomes the commit on `main`.
- Allowed types: `build`, `chore`, `ci`, `docs`, `feat`, `fix`, `perf`, `refactor`, `revert`,
  `style`, `test`. Mark a breaking change with `!` after the type or scope.
- Keep a pull request to one change. Describe the behaviour change and how you checked it.

## Review threads

When you address a review comment, reply in the thread with the commit that fixes it, or the
reason you did not change it, and only then resolve the thread. A resolved thread without a
reply does not count. The `ci` check fails while a non-outdated thread is unresolved.

## Release notes

There is no `CHANGELOG.md`. The release notes of each stable version are the generated notes
of its GitHub Release, written from the Conventional Commit pull request titles merged since
the previous release. Write the titles so they read well as release notes.
