# Renovate

## Secrets

There are GitHub Actions secrets defined for the self-hosted Renovate run.

- `RENOVATE_TOKEN` — a PAT (not `GITHUB_TOKEN`) so automerge can trigger
  further required workflow runs. The workflow passes it as `token:` to
  `renovatebot/github-action`, with `permissions` limited to `contents: read` and
  `packages: read`; there is no `GITHUB_TOKEN` fallback.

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
