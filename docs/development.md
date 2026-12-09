# Application development

The application lives in `frontend/` and `backend/`. Overview, portfolio/account management, saved Plays, review and activity use the protected API. The disposable design prototype remains separate in `prototype/`.

## Tooling

- Node 24, selected by `.nvmrc`, with the engine constraint in root `package.json`.
- pnpm **12.8.1**, pinned in root `package.json`.
- .NET SDK **10.0.302**, pinned in `global.json` with patch roll-forward.
- Docker with Compose for local PostgreSQL.

Evidence storage keeps the backward-compatible Local default at `data/evidence`
relative to the API content root; no storage configuration or credentials are
needed for local development. To opt into S3 (RustFS recommended), uncomment
`Vessel__Evidence__Storage__Provider=S3` and the server-only endpoint/bucket/credential
settings in the ignored root `.env`, and provision a private bucket first.
`scripts/dev.py` passes these settings to the API, never Vite. Existing images
are **not** moved automatically; see the offline copy-and-verify command in
[storage/cutover](architecture/evidence-storage.md)
and [RustFS deployment](../deploy/README.md).

Always use pnpm for JavaScript/TypeScript work. There is one workspace and one root `pnpm-lock.yaml`, not npm or yarn lockfiles. The npm registry may still be the upstream package source; that does not mean npm is the package manager.

If Corepack is available:

```sh
corepack enable pnpm
corepack install
pnpm --version
pnpm install --frozen-lockfile
```

For a user-writable shim directory, as used on this NixOS host:

```sh
corepack enable pnpm --install-directory "$HOME/.local/bin"
corepack prepare pnpm@12.8.1 --activate
```

The tool was installed locally through Corepack during setup. Use a current Corepack or the official pnpm installation method when the selected Node distribution does not include Corepack; do not silently substitute another package manager. The root `pnpm-workspace.yaml` explicitly allows the already-reviewed pinned packages released within pnpm's default age window; there is no blanket release-age exemption.

## Release images

Releases are published by `.github/workflows/release.yml`. Merge a release pull
request (versions, a dated changelog section, `docs/releases/vX.Y.Z.md` and
the upgrade manifest `docs/releases/vX.Y.Z.upgrade.json` that `deploy/vessel
upgrade` reads from the API image), then push an annotated tag on `main`:

```sh
git tag -a v0.4.4 -m "Vessel v0.4.4" origin/main
git push origin v0.4.4
```

The workflow checks that the tag, packaged versions, the current-release
examples in `README.md`, `deploy/README.md` and this file, and the notes agree,
that the upgrade manifest's migrations exist (`python3 scripts/release.py check
--tag v0.4.4`), and that the version's changelog section names as `#N` every
pull request merged on `main` since the previous tag, so a pull request merged
after release preparation stops the release. It then runs the foundation checks.
It builds both images once (`release.py build`) and passes them, saved with
`docker save`, as the `release-images` workflow artifact; each image's config
digest travels separately as a job output. Both `scripts/verify-release.py`
runs (S3 and local storage) and publication load that artifact
(`release.py load`), refusing an archive whose config digest differs. Publish
pushes `skorcius/vessel:api-0.4.4` and `web-0.4.4`, fails when a pushed config
digest is not the verified one, moves `api-latest` and `web-latest` only after
both are verified (a registry-side copy of each verified versioned manifest), and creates the GitHub Release from the notes plus both
published digests (`release.py notes`). Nothing run-scoped is pushed to Docker
Hub. A later attempt of the same run reuses the artifact (`release.py
identify`) instead of rebuilding; the skill describes recovery after a partial
publication. It never overwrites a version published from another commit or another
build. It needs the `DOCKERHUB_TOKEN` secret on the `docker-hub` environment;
see the [`vessel-release` skill](../.agents/skills/vessel-release/SKILL.md).

Base images in both Dockerfiles are pinned by digest and every action by commit
SHA (version in a trailing comment), with checkouts that keep no token.
`.github/dependabot.yml` proposes updates to both; Dependabot pull requests start
no CI, so run the local checks before merging one. The release check's wallet
signer installs `@noble` from `scripts/wallet-signer/pnpm-lock.yaml`.

CI runs only for release tags to conserve runner minutes. Branch pushes and
pull requests do not run foundation checks, packaging verification or a publish
rehearsal; run the documented local checks before merging. Foundation checks are
reused once by Release. A manual Release rerun must select a `vX.Y.Z` tag;
dispatching from a branch skips all jobs before allocating a runner.

### Publishing from the organization fork

The active release repository is `sloppitty/vessel`; the Docker Hub destination
remains `skorcius/vessel`. A fork needs its own GitHub Actions configuration:

- Enable Actions and the Release/Foundation checks workflows in the fork.
- Grant the Blacksmith GitHub app access to the organization repository. Both
  workflows use `blacksmith-4vcpu-ubuntu-2404` runners.
- Create the `docker-hub` environment with a deployment policy allowing only
  tags matching `v*` (no branch policy). Add its `DOCKERHUB_TOKEN` Actions secret
  privately, with Docker Hub Read & Write access. Set `DOCKERHUB_USERNAME` to
  `skorcius`, or leave it unset to use that default. Secrets from the parent
  repository are not copied to the fork.
- Keep workflow `contents: write` permission on the GitHub Release job; its
  repository-scoped `GITHUB_TOKEN` creates the release without a separate PAT.

To enter the Docker token privately from your own terminal:

```sh
gh secret set DOCKERHUB_TOKEN --repo sloppitty/vessel --env docker-hub
```

After merging the prepared release, push its annotated tag. If a tag was pushed
before Actions was enabled, dispatch Release explicitly **from that tag**. Do
not dispatch an older tag whose packaged version or release notes do not match.
An existing tag is never moved without the owner's explicit direction, and a
published versioned image from another revision is never overwritten. Confirm
the Release run, both image digests and the GitHub Release before calling it
published.

Linux amd64 images can still be built locally from the repository root:

```sh
REVISION=$(git rev-parse HEAD)
docker build --platform linux/amd64 -f backend/Dockerfile \
  --build-arg VERSION=0.4.4 --build-arg REVISION="$REVISION" \
  -t skorcius/vessel:api-0.4.4 .
docker build --platform linux/amd64 -f frontend/Dockerfile \
  --build-arg VERSION=0.4.4 --build-arg REVISION="$REVISION" \
  -t skorcius/vessel:web-0.4.4 .
```

The `api-latest` and `web-latest` tags move with releases; deploy fixed versions
for predictable upgrades. Builds do not need secrets or a live database.
The API image includes `/app/migrate`; applying migrations remains an explicit
one-shot deployment step, never API startup behaviour.
See [deployment setup and verification](../deploy/README.md). Default nginx
ignores incoming forwarded claims; the API trusts only the pinned web peer.
The opt-in Caddy TLS overlay unpublishes web and trusts only Caddy's exact IP.
Host-gateway trust is a weaker explicit alternative: any local process can forge
scheme/client headers. The production credential guard is never disabled.
`python3 scripts/verify-release.py` builds isolated throwaway images, checks both
transport modes and restores synthetic backups into fresh volumes. Its optional
`--browser-module` check verifies the built SPA's CSP without real venue calls.

## PostgreSQL

Copy `.env.example` to the ignored root `.env`, set a private database password and a nonempty owner GUID, and keep the file private. The development runner supports KEY=value entries and optional matching quotes, not shell commands. Then:

```sh
pnpm db:up
```

The development service binds **only `127.0.0.1:55432`**. It uses PostgreSQL 18 and a named volume. These database credentials and privileges are for local development, not a production security configuration.

`pnpm dev`, `pnpm dev:api`, `pnpm dev:worker` and `pnpm db:migrate` start PostgreSQL with `docker compose up --wait` first (set `Vessel_DEV_SKIP_SERVICES=1` to manage it yourself). Nothing else is needed: events and Checks wake the workers through PostgreSQL notifications (issue #99). `pnpm dev` runs the API, two workers built once (the `monitor` module, and the `notifications` module in its own deployment with the heartbeat file `/tmp/vessel-dev-notifications-heartbeat`) and the frontend; `pnpm dev:worker` runs both workers; `pnpm dev:api` runs the API alone, so the monitor and notifications show as offline.

To include the optional standalone paper scheduler, use
`Vessel_DEV_PAPER=1 pnpm dev` (or `pnpm dev:worker` with the same environment
flag), **after explicitly applying the paper schema migration to your chosen
development database**. This creates a separate `paper` worker, never changes
the monitor/notifications module sets, and uses
`/tmp/vessel-dev-paper-heartbeat` by default. Paper remains disabled for each
owner until enabled in Settings; its check interval defaults to 60 minutes.
The standalone paper host reads public Hyperliquid candles and the journal,
not venue credentials or evidence storage.
The paper runner does not apply migrations or access a real venue account.

Set the backend connection in your process environment or secret manager:

```text
ConnectionStrings__Vessel=Host=127.0.0.1;Port=55432;Database=vessel;Username=vessel;Password=YOUR_LOCAL_PASSWORD
```

Do not commit the populated value. Migrations are deliberate:

```sh
pnpm db:migrate
```

Neither API nor worker migrates or provisions at startup. `pnpm db:migrate` starts PostgreSQL if needed, applies the identity and then the journal EF migrations, runs `identity ensure-owner` (the configured owner GUID becomes the operator user), then runs the API binary's explicit `provision-messaging` command: insert-only subscription registrations of every module. The active-Play account/instrument index remains non-unique, with composite owner constraints.

## API and sign-in

Vessel signs in with an Ethereum wallet (an EOA) only; there is no API token. Set `Vessel__Auth__OwnerId` to the same nonempty GUID for API and workers: `pnpm db:migrate` makes it the operator user. `Vessel__Auth__OwnerName` is optional; neither value is a venue credential. Bind the public address of a browser wallet you control to that user once:

```sh
pnpm dev:identity bind-wallet --user <owner GUID> --address <0x public address>
```

Never supply a private key or seed phrase; signing in only signs a message in the wallet. `pnpm dev:identity` runs any offline `identity` command (for example `invite`) with the development configuration. The runner allows sign-in from the Vite page (`http://127.0.0.1:5180` and `http://localhost:5180`, or the LAN page in `pnpm dev:lan`) unless `.env` lists its own `Vessel__Identity__Origins__0…`. Plain-HTTP origins are accepted only in Development; the API and the dev workers run as Development.

Run:

```sh
pnpm dev:api
```

The development launch profile binds `http://127.0.0.1:5080`.

- `GET /health/live` is anonymous liveness and does not prove database readiness.
- `GET /api/auth/config` reports the registration policy; sign-in uses `/api/auth/challenge` and `/api/auth/verify` and sets an `HttpOnly` session cookie.
- `GET /api/system` needs a session and reports foundation metadata, including the API version (compared with the web build's), perps scope and planned/manual venue statuses.
- Requests without a session fail closed; a bearer header authenticates nobody. New unannotated endpoints have an authenticated fallback policy.
- Development OpenAPI is also protected.

Lighter read-only tokens are separate from Vessel sign-in. Configure a server-only encryption key ring before saving them; public account discovery and reads work without one. The default setup uses `scripts/credential_keys.py init` to create a private file without printing its key. Set only `Vessel__Credentials__KeyFile` in `.env`. The optional `fetch-infisical` command can provision the same file through an authenticated Infisical CLI later, without changing the API or existing ciphertext. Neither command runs automatically. See [credential setup, HTTPS and rotation](architecture/venue-credentials.md#operator-setup) and the [implemented import workflow](architecture/lighter-state.md). The Vite development build permits token entry on LAN HTTP when the API also runs in Development, and displays a plaintext-transport warning. Use only a trusted test network; HTTPS is still preferable. Production builds and non-Development APIs retain the HTTPS guard outside loopback.

Metadata and liveness can run without database connectivity. Protected endpoints provide accounts, portfolios, saved Plays, review, snapshots and retained executions. The separate worker checks active Plays and potentially resting linked exits at the configured interval. Manual Refresh and Check share account admission limits. Venue reads remain bounded, not a full-history backfill.

## Frontend

In a second terminal:

```sh
pnpm dev:web
```

Or start API, worker and frontend with `pnpm dev`. The runner reads private server values from root `.env` and does not pass them to the frontend. `pnpm dev:api` and `pnpm dev:worker` start the individual server processes. Setup remains explicit; neither server migrates implicitly. Use Ctrl+C to stop the runner while retaining PostgreSQL.

`pnpm dev:lan` runs the same stack with the frontend on a private LAN address instead of loopback. It requires `Vessel_DEV_HOST`, a private, non-loopback IPv4 address of this host, in the process environment, and allows wallet sign-in from that page. The API and PostgreSQL stay on loopback. It is HTTP development access for a trusted network, not a deployment; opening the firewall port is up to you.

Open `http://127.0.0.1:5180`. The Vite development proxy forwards `/api` and `/health` to the API. `VESSEL_API_TARGET` can override the server-side proxy target; it is not a token or a browser configuration secret.

Sign in with the bound wallet (an EIP-6963 browser wallet). The session lives in an `HttpOnly` cookie the page cannot read; "Keep me signed in on this device" chooses a persistent cookie. Nothing secret is stored in browser storage, a URL or the build. See [the sign-in delivery contract](architecture/multi-user-delivery-contract.md).

The default page uses actual core API records, with honest loading/empty/error states. Manual values may be unavailable. Venue refresh covers supported perpetual state and bounded recent executions. Imported fills carry no invented thesis, FX adjustment or complete-lifetime claim. Plays can be saved with revisions and lifecycle status, link imported orders and fills, render venue candle charts with drawings and indicators, and keep evidence images; unsaved drafts stay in browser memory. The browser reads committed monitor events and stored state rather than polling venues. Monitor notifications appear in the in-app [Notification Hub](architecture/notification-hub-state.md). See [the monitor plan](architecture/play-monitor-plan.md), [the Plays contract](architecture/plays-workspace-contract.md), [Play lifecycle](architecture/play-lifecycle.md) and [portfolio review](architecture/portfolio-review.md).

These HTTP addresses are loopback development endpoints. A real self-hosted deployment needs HTTPS and deliberate proxy/authentication policy.

Outside `Development`, the API refuses to start unless `ConnectionStrings__Vessel` is set, `Vessel__Auth__OwnerId` is a non-default GUID and every `Vessel__Identity__Origins__…` entry is an `https://` origin. A leftover `Vessel__Auth__Token`, or a `Vessel__Auth__Mode` other than `Wallet`, refuses startup in every environment. `/health/live` reports the process; `/health/ready` (anonymous, no details) returns 200 only when the database answers, every migration is applied and, unless registration is `Open`, an active operator has a bound wallet. Sign-in attempts are rate-limited per client and process (see the [deployment guide](../deploy/README.md)). Without forwarded-header settings the API accepts `X-Forwarded-For`/`X-Forwarded-Proto` only from loopback. The Compose deployment instead trusts exactly the pinned web (nginx) address with one hop; in TLS mode nginx in turn trusts only Caddy's pinned address, and `Vessel__ForwardedHeaders__KnownProxies__0`/`KnownNetworks__0` replace the loopback default elsewhere; see [other API deployments](../deploy/README.md#other-api-deployments). API responses carry `nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer` and `Cache-Control: no-store` unless an endpoint sets its own policy. The disposable [prototype](prototype.md) is separate, and nothing here opens firewall ports.

## Checks

```sh
pnpm check
```

That runs the existing prototype tests, locked NuGet restore, backend Release build/tests, frozen pnpm install, TypeScript checks, lint, frontend tests and production build.

Checks require `Vessel_TEST_POSTGRES` and stop before running tests or building
when it is missing or blank. Never use the development or live database.
Start a throwaway PostgreSQL 18 with Docker:

```sh
bash scripts/test-db.sh
```

The helper creates a uniquely named `postgres:18-alpine` container on its own
private Docker bridge network, publishes a random port on `127.0.0.1` only, and
keeps its data in tmpfs. It prints the connection export on stdout and the exact
container/network cleanup command on stderr. Run the printed export in your
shell, then `pnpm check`. Run the cleanup command and
`unset Vessel_TEST_POSTGRES` when finished. A failed startup cleans up its own
resources. The helper never reads `.env`, invokes development Compose, accepts
an existing database target or reuses containers.

The backend tests migrate one uniquely named template database per test process,
copy it into a uniquely named database for each test, and drop only the
databases and schemas they created. The role therefore needs `CREATE DATABASE`;
the helper's role has it.
An invalid supplied connection fails. CI runs only on release tags (D48): the
Release workflow calls `.github/workflows/checks.yml`, which supplies its own
ephemeral PostgreSQL service. Run the local checks before merging.

For a deliberate partial check without database tests:

```sh
pnpm check --no-db
```

`--no-db` removes `Vessel_TEST_POSTGRES` from the check process even if it was
already set. Every backend run reports its skipped count from fresh TRX results,
and a successful check repeats it on the last line. The count includes any other
opt-in tests, such as live venue and S3 tests. This is not a substitute
for the normal database-backed check.

Without the pinned .NET SDK or a full-ICU Node on the host, run the same check in
containers:

```sh
pnpm check:docker          # or: pnpm check:docker --no-db
```

`scripts/check-docker.sh` builds a local `vessel-check:sdk-<version>` image from
`mcr.microsoft.com/dotnet/sdk` at the version in `global.json`, with Node and
Corepack copied from `node:24-bookworm-slim` and python3 added. Unless `--no-db`
is given it starts a throwaway database with `scripts/test-db.sh`, runs
`scripts/check.sh` in the image with the checkout mounted at its own path, and
removes the database and its network on exit, also when the check fails. Caches
(NuGet, Corepack) live under `~/.cache/vessel/check-docker`. It writes build
outputs and `node_modules` into the checkout like `pnpm check` does.

Node must have full ICU locale data. Before any build, the check verifies that
`Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short' })` formats
October 15 as `15 Oct`, not `Oct 15`. Use a full-ICU build, such as
`node:24-bookworm-slim`, with the pinned pnpm version if the host's Node lacks
this data. Merely having the required Node version is not enough.

Useful focused commands:

```sh
pnpm --filter vessel-frontend typecheck
pnpm --filter vessel-frontend lint
pnpm --filter vessel-frontend test
pnpm --filter vessel-frontend build
dotnet test backend/Vessel.slnx --configuration Release
```

### Pre-push hook

The repository ships a pre-push hook. Install it once per clone:

```sh
git config core.hooksPath scripts/hooks
```

This replaces any hooks in `.git/hooks` for the clone. Remove it with
`git config --unset core.hooksPath`.

For each pushed branch the hook lists the files changed against the remote
branch, or against `origin/main` for a new branch, and runs only what they need:

| Changed files | Check |
| --- | --- |
| `scripts/`, `deploy/` | `python3 -m unittest discover -s scripts -p 'test_*.py'` |
| `frontend/`, root `package.json`, `pnpm-lock.yaml`, `pnpm-workspace.yaml` | `pnpm --filter vessel-frontend typecheck` and `lint` |
| `backend/`, root `global.json` | `dotnet build backend/Vessel.slnx --configuration Release` (locked restore) |

The checks run on the working tree, not on an export of the pushed commits. So
when a pushed branch needs checks, the hook refuses the push if that branch is
not the checked-out commit, or if any tracked file has uncommitted changes
(staged or not), because the checks read more than the paths that select them.
Commit or clean those changes and push from the checked-out branch, or use
`git push --no-verify`. Untracked files do not refuse. The hook also clears the
repository variables git exports to hooks (`GIT_DIR`, `GIT_INDEX_FILE` and the
rest of `git rev-parse --local-env-vars`), so checks that create their own
temporary repositories cannot change yours.

Other files (documentation, for example) run nothing. No test suites or
database run, so a one-file change takes well under two minutes (a cold backend
build is the slowest step, about 1.5 minutes). A pushed `v*` tag runs
`python3 scripts/release.py check --tag <tag>` against the tagged commit's files
and this clone's history.

A check that runs and fails refuses the push. When `dotnet` is missing or is not
the SDK pinned in `global.json`, and Docker is available, the backend build runs
in `mcr.microsoft.com/dotnet/sdk:<pinned version>` instead: the checkout (and,
for a worktree, the shared git directory) is mounted at its own path with
`--security-opt label=disable`, HOME and the .NET CLI home point at
`~/.cache/vessel/pre-push` so restores are cached, and rootful Docker runs as
your user. The hook prints that it is doing this. A cold run takes about a
minute; a container build that fails refuses the push like a host build.

Any other missing tool skips its check, and the hook says which and why: no
`node` or `pnpm`, frontend dependencies not installed, or no matching `dotnet`
and no usable Docker. Frontend tests are not run, so the hook does not need a
full-ICU Node and has no container fallback. A skipped check is not a pass; run
it another way (for example `pnpm check:docker`) before merging.

To push without the hook on purpose, use `git push --no-verify`. The selection
logic is `scripts/pre_push.py`, covered by `scripts/test_pre_push.py`.

### Agent guardrails

`.claude/settings.json` denies Claude Code sessions reading or editing `.env`
files, forced pushes, `git push --tags` and `git tag -f`, and runs
`scripts/agent_guard.py` before every tool call. A deny rule wins over the
hook, so it lists only what the guard refuses in every session; Docker pushes,
which the guard allows to a local registry and to an owner-authorized release,
are left to the guard. For Codex, `.codex/hooks.json` runs the same guard
before every tool call (shell commands and `apply_patch` edits), and
`.codex/rules/vessel.rules` forbids the same force-push and tag-move prefixes
as execpolicy rules. The guard refuses, with the reason:

- `.env` files other than templates such as `.env.example`, Docker and GitHub
  credential files, and printing the environment or a secret-looking variable
  (`env`, `printenv`, `echo $..._TOKEN`, `gh auth token`);
- `git push --force` or `-f` or a `+refspec` (use `--force-with-lease` on your
  own branch), any lease push to or deletion of `main`, `--tags`, pushing a
  release tag, moving or deleting one, and `git tag -f`;
- `docker push`, buildx registry pushes, `imagetools create`, `release.py
  publish` and `gh release create`/`edit`/`upload`/`delete`;
- `pnpm db:migrate`, `dotnet ef database update`/`drop` without a throwaway
  `--connection`, any command that names port 55432 or database `vessel`
  together with `migrate`, `database update` or `psql`, and test runs whose
  `Vessel_TEST_POSTGRES` names that database;
- in the Compose project `vessel` (the root `compose.yaml`): `down -v`,
  `exec`/`run`/`cp`, and deleting or pruning its volumes or opening its
  containers;
- `docker compose config` in any project unless it only lists (`--services`,
  `--quiet`, ...) or adds `--no-interpolate`, and always with `--environment`:
  Compose interpolates the `.env` beside the Compose file and the session
  environment whatever `-p` or `--env-file` say.

Commands are checked through wrappers (`sudo`, `env`, `timeout`, `xargs`,
`nice`, `stdbuf`, `time`, `nohup`, `command`, `exec`), `sh -c`/`bash -lc`,
`eval`, and here-documents, here-strings or `echo ...`/`printf ...` piped into a
shell. Values that wrapper options take (`xargs -a`, `time -o`, `sudo -p`) are
checked like any argument. A wrapper option the guard does not know, anything
else piped into a shell, and `echo`/`printf` text with backslash escapes or
`%` directives piped into a shell or interpreter are refused. A quoted
here-document (`<<'EOF'`) for any other command is inert text, so
`git commit -F - <<'EOF'` and `gh pr create --body-file - <<'EOF'` may mention
anything; an unquoted one has its `$(...)` and secret-looking variables checked,
and one for `python3`, `node` and similar may not name a `.env` file even in a
string. To edit text that mentions one, use the Edit tool or `apply_patch`.

Throwaway Compose projects with their own `-p` name, test containers,
`scripts/test-db.sh`, `--force-with-lease` on feature branches, `gh pr` and
`gh issue` stay allowed. For a release the owner authorizes, starting the
session with `VESSEL_AGENT_RELEASE=1` lets it push one new release tag and
publish; moving or deleting a tag stays refused. The guard stops accidents, not
a script written to hide a command. Its rules, and their agreement with the
deny rules and the Codex files, are tested by `scripts/test_agent_guard.py`.

Codex loads project hooks and rules only from a project the owner has marked
trusted, and asks the owner to review each new or changed hook before it runs
(Codex 0.171 lists it as `untrusted` until then). In a Git worktree, Codex 0.171
reads `.codex/hooks.json` from the main checkout rather than the worktree, so
the hook applies to worktree sessions once it is on the main checkout; its
command runs the guard of the worktree it is called from. These were checked
with `codex app-server` (`hooks/list` on a temporary repository, its worktree
and this checkout, with an empty `CODEX_HOME`); no Codex session ran a hook.

Only the owner can set the matching GitHub repository settings:

- a tag ruleset on `refs/tags/v*` that blocks updates (moving) and deletion,
  with no bypass for agents' tokens;
- `.github/CODEOWNERS` naming the owner for `.github/`, `deploy/` and
  `scripts/release.py`, with code-owner review required on `main`.
