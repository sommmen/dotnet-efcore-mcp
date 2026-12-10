# Renovate

## GitHub App

The self-hosted Renovate run authenticates as a GitHub App, so automerge can trigger further required workflow runs.

- `RENOVATE_APP_CLIENT_ID` — Actions **variable** holding the App's client ID.
- `RENOVATE_APP_PRIVATE_KEY` — Actions **secret** holding the App's private key.

The workflow mints an installation token with `actions/create-github-app-token` and passes it as `token:` to
`renovatebot/github-action`, with `permissions` limited to `contents: read` and `packages: read`; there is no
`GITHUB_TOKEN` fallback. `ignorePrAuthor` in `renovate-config.json` lets the App adopt PRs opened by other authors.

### Validating the config

Run this command in the repo root, naming both files so the runner config is checked too:

```powershell
npx --yes --package renovate -- renovate-config-validator renovate.json renovate-config.json
```

### Automerging

For automerge to actually merge PRs, GitHub's auto-merge feature must be
enabled on the repository, and any protected branch must allow it.

- <https://docs.renovatebot.com/key-concepts/automerge/>
- <https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/configuring-pull-request-merges/managing-auto-merge-for-pull-requests-in-your-repository#managing-auto-merge>

### EF Core 10 and EF Core 11 builds

The repository builds against two EF Core majors (see
[EF Core major versions](../development/efcore-major-versions.md)), so `renovate.json` keeps them apart:

- `Directory.Packages.props` and the root `global.json` stay on the 10.x line (`allowedVersions`), because an 11.x
  package does not restore for `net10.0` (NU1202) and Npgsql 10.x refuses EF Core 11 (NU1608).
- `Directory.Packages.EfCore11.props` stays on the 11.x line.
- `tests/Fixtures/NewerEfCoreApp` is excluded: it pins EF Core one patch above the server on purpose and is raised by hand.
- Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4+ needs `Microsoft.EntityFrameworkCore` >= 10.0.15, the newest 10.0 patch, so
  the EF Core 10 provider is held at 10.0.3 until the server and the fixture can move to 10.0.15 and 10.0.16.
- GHSA-47j5-f64q-w7xc (NU1902, Identity 10.0.14 and 11.0.0) is fixed in 10.0.16 and 11.0.1, but the fixture cannot sit above
  10.0.16 while it is the newest 10.x. The EF Core 11 pins are bumped to 11.0.1; the EF Core 10 build suppresses exactly that
  advisory in `Directory.Packages.props` until 10.0.17 ships, when the pins and the fixture move up one patch and the
  suppression is deleted.
