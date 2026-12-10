# Deploy with Docker

Vessel is a self-hosted trading diary. These examples use the
API and web images in one Docker Hub repository:

- `skorcius/vessel:api-0.4.4` and `skorcius/vessel:api-latest`
- `skorcius/vessel:web-0.4.4` and `skorcius/vessel:web-latest`

Use versioned tags for deployments. The `latest` tags move with each release.
This release targets Linux amd64.

Releases are published by the repository's Release workflow when an annotated
`vX.Y.Z` tag is pushed on `main`; see the
[`vessel-release` skill](../.agents/skills/vessel-release/SKILL.md) and the
[release notes](../docs/releases/). Publishing never upgrades an installation.

Each release run builds both images once, verifies those exact images and
pushes them. The GitHub Release lists both image digests; to deploy exactly the
verified bytes, pin them, for example `skorcius/vessel@sha256:<digest>`.

If publication stops part-way (for example one latest tag moved and the other
did not), recover in the same workflow run while its `release-images` artifact
exists (30 days). "Re-run failed jobs" publishes again from that artifact and
reuses the versioned tags already pushed. "Re-run all jobs" also reuses the
artifact: its build job recomputes the digests from the saved images instead of
rebuilding. A new run, or any run after the artifact expired, rebuilds, and
publication then refuses to replace a versioned tag that is already published;
release a new patch version instead. See the
[`vessel-release` skill](../.agents/skills/vessel-release/SKILL.md).

## Sign-in

**Vessel uses Ethereum wallets for sign-in.** A signed-in computer can also
connect a phone without a wallet on it through Settings → Sessions → Connect
a phone. The computer signs a wallet approval, then confirms the phone's
six-digit code. The phone gets its own full-access, revocable session.
Both devices need access to the same HTTPS origin.

The API token (Token mode) was removed on October 25, 2026: images from that
change refuse to start while
`Vessel__Auth__Token` is set or `Vessel__Auth__Mode` is anything but `Wallet`.
An installation that still uses the token must follow
[Moving from the API token to wallet sign-in](#moving-from-the-api-token-to-wallet-sign-in)
before upgrading. Sign-in needs HTTPS: use the bundled Caddy overlay or your
own HTTPS proxy.
The implementation and automated acceptance evidence are in
[`multi-user-state.md`](../docs/architecture/multi-user-state.md). Complete its
§10 checklist before enabling registration for real users: the real-wallet,
non-mainnet EOA check is **owner-pending**; unavailable browser checks must not
be treated as passed. Start with `Closed` until that acceptance is complete,
unless the installation is on a trusted private network and you choose `Open`
(see [Registration policies](#registration-policies)).
The D1–D12 defaults are adopted, not additional owner answers; the owner can
change them deliberately through settings or a small reviewed code change.

Vessel signs in an externally owned Ethereum account (EOA), creates a
separate journal per user and supports multiple linked wallets. A signature is
not a transaction, approval or venue action. The signed message fixes **Chain
ID 1**; no network switch is needed, including when the wallet is connected to
a non-mainnet network. WalletConnect and smart-contract wallets are not supported.
Operators cannot read other users' journals through the application; host and
database administrators still control the underlying data. There is no user or
journal deletion and no password/email recovery.

### Identity settings

API, both workers (`worker` and `worker-notifications`), migration/provisioning
and offline hosts must read the same authentication settings.
Invalid settings refuse startup; validation names keys, never secret values.
Environment variable spelling replaces `:` with `__`; arrays use `__0`, `__1`,
etc. Lists below are configuration arrays, not comma-separated strings.
Keys not mapped by the supplied Compose files must be added to `environment:`
on each host in an operator overlay; adding an arbitrary key to `.env` alone
does not pass it into a container.

| Key | Values and default | Rules |
| --- | --- | --- |
| `Vessel:Auth:Mode` | absent | Retired. Absent or `Wallet` (from an earlier opt-in) is accepted; any other value refuses startup |
| `Vessel:Auth:Token` | — | Retired. Must be absent or empty; otherwise every host refuses to start |
| `Vessel:Auth:OwnerId` | GUID | Required outside Development; used by `ensure-owner` and legacy-preference adoption. The well-known default GUID is refused outside Development unless `Vessel:Identity:AllowLegacyDefaultOwner=true` (logged at startup as a warning) |
| `Vessel:Auth:OwnerName` | `Owner` | Display name given by `ensure-owner` |
| `Vessel:Identity:Origins` | list | Required, at least one entry. Each entry is normalized to `scheme://host[:port]` (lower-case host, no path, no default port, no trailing slash). **Outside Development every origin must be `https://`.** In Development `http://` origins are allowed |
| `Vessel:Identity:Registration` | `Invitation` (Compose: `Closed`) | `Closed`, `Invitation`, `AllowList`, and `Open` on a trusted private network only (no per-user quotas; see [Registration policies](#registration-policies)). `check-config` warns on `Open` |
| `Vessel:Identity:AllowList` | empty | `0x` addresses, normalized to lower case: indexed entries, or one comma-separated value (Compose: `VESSEL_IDENTITY_ALLOWLIST`). Used only by the `AllowList` policy: these new wallets may register |
| `Vessel:Identity:Session:IdleHours` / `AbsoluteHours` | 12 / 24 | 1–720; idle ≤ absolute |
| `Vessel:Identity:Session:RememberIdleDays` / `RememberAbsoluteDays` | 10 / 30 | 1–365; idle ≤ absolute |
| `Vessel:Identity:MaxSessionsPerUser` | 20 | 1–200. Issuing a session above the cap atomically revokes the oldest live sessions |
| `Vessel:Identity:MaxPendingRegistrations` | 10000 | At the cap, the oldest are evicted |
| `Vessel:Identity:CookieName` | `__Host-vessel-session` | Must start with `__Host-` |
| `Vessel:Identity:SignInCookieName` | `__Host-vessel-signin` | Must start with `__Host-` |
| `Vessel:Identity:AllowLegacyDefaultOwner` | false | See `OwnerId` |
| `Vessel:Identity:Schema` | `identity` | Lower-case `[a-z_][a-z0-9_]{0,62}`. Only tests change it |
| `Vessel:Monitor:WorkerConcurrency` | 2 | 1–64. Replaces the constant in `MonitorScheduler` (B2) |
| `Vessel:Monitor:VenueReadConcurrency` | 4 | 1–64, server-wide per venue (B2) |
| `Vessel:VenueBudget:WeightPerMinute:<venue>` | `hyperliquid` 780, `risex` 720, `lighter` and `lighter-rh` 38 | 1–1,000,000. Request weight per minute Vessel spends on the venue, shared by every API and worker process (see [Shared limits](#shared-limits)). Set the same value on the API and every worker |
| `Vessel:VenueBudget:MonitorReservePercent` | 50 | 0–90. Share of each venue's budget only monitor reads (Check, Refresh, scheduled funding and backfill) may spend |
| `Vessel:Events:MaxStreams` | 64 | 1–1024 event streams per API process, beside 4 per owner (A1) |

Outside Development, origins must be HTTPS. Origins identify the exact public
scheme/hostname/port, never a path. Preserve the request's public origin through
the trusted proxy; do not weaken forwarded-header trust to make authentication
work. Cookies use `__Host-`, `Secure`, `HttpOnly`, `SameSite=Strict`, `Path=/` and
no Domain. **Every installation needs its own hostname: different ports do not
isolate cookies.** Only Development with an explicitly allowed HTTP origin drops
`__Host-`/`Secure` (names `vessel-session` and `vessel-signin`). Never use that
exception for an internet installation. Every host refuses a nonempty
`Vessel:Auth:Token`.

### Set up sign-in

Retain the installation's existing owner GUID: credential encryption binds it.
A new installation must generate a fresh GUID; do not copy the well-known legacy
default. With a legacy default GUID, migrating to a new GUID is **not** safe;
use the explicit `AllowLegacyDefaultOwner` override only after reviewing the
startup warning. The database role needs `CREATE` on the database for identity's
`CREATE SCHEMA`, in addition to journal migration privileges.

Set in the **private operator** `.env`, not the source checkout or Vite:

```dotenv
# Use a separate hostname for each installation.
# Keep the complete overlay list here, including any storage/credential overlays:
COMPOSE_FILE=compose.yaml:compose.tls.yaml
VESSEL_IDENTITY_ORIGIN=https://diary.example.com
VESSEL_IDENTITY_REGISTRATION=Closed
# After completing the acceptance checklist, you may switch to Invitation (the
# API default). On a trusted private network only, Open admits any wallet and
# needs no bind-wallet step below. AllowList admits only the addresses listed
# in VESSEL_IDENTITY_ALLOWLIST, for example:
# VESSEL_IDENTITY_REGISTRATION=AllowList
# VESSEL_IDENTITY_ALLOWLIST=0x1111111111111111111111111111111111111111,0x2222222222222222222222222222222222222222
# VESSEL_ALLOW_LEGACY_DEFAULT_OWNER=true
```

Persist `COMPOSE_FILE` in the mode-600 private `.env` so bare `docker compose`
commands (including backup/upgrade/recovery) keep the HTTPS, storage and
credential overlays. Append e.g. `:compose.credentials.yaml` and the selected
storage overlay to `COMPOSE_FILE` when needed. Explicit `-f` flags **replace**
that file list: include every required overlay if using them. Compose refuses
to start any host without `VESSEL_IDENTITY_ORIGIN`.
With Caddy, `VESSEL_IDENTITY_ORIGIN` must equal `https://$VESSEL_TLS_HOST`,
including the public HTTPS port if it is not 443 (e.g. `:8443`); do not use
the proxy's internal port. The example uses the bundled Caddy overlay;
an existing trusted HTTPS proxy is also valid. Substitute the actual owner GUID
and public wallet address below. **Never supply a private key or seed phrase.**

```sh
docker compose config --quiet
docker compose up -d --wait postgres
docker compose run --rm migrate
# migrate runs check-config → identity bundle → journal bundle → identity ensure-owner → provision-messaging.
# With Closed or Invitation, readiness is 503, reason no-operator-wallet, until this
# explicit binding. With Open, skip it:
docker compose run --rm --no-deps \
  --entrypoint dotnet migrate /app/Vessel.Api.dll identity bind-wallet \
  --user <owner-guid> --address <0x-public-address> --label Operator
docker compose up -d
```

`ensure-owner` is idempotent and seeds no journal facts. `migrate` never binds
a wallet automatically.

### Registration policies

| Policy | Who can sign in | Operator wallet needed before the API is ready |
| --- | --- | --- |
| `Closed` | Wallets already linked to a user | Yes (`identity bind-wallet`) |
| `Invitation` | Linked wallets, and a new wallet with a usable invite | Yes |
| `Open` | Any supported EOA: a new wallet signs, chooses a display name and gets its own empty journal | No |
| `AllowList` | Linked wallets, and new wallets whose address is in `Vessel:Identity:AllowList`; each gets its own empty journal | Yes |

Every user has a separate journal, and the operator role grants no access to
anyone else's: it only matters to the offline `identity` commands. Under
`Open` every new wallet becomes a `member` user with a new ID. **No wallet takes
over the configured owner (`Vessel:Auth:OwnerId`)** or the journal stored under
it. On a new installation that owner's journal is empty and can stay unused; if
the installation already holds data under that owner, bind the owner's wallet
with `identity bind-wallet` as above to reach it.

**`Open` has no per-user quotas** (delivery contract §13): anyone who can reach
the origin can create users, add venue accounts and upload evidence until the
disk fills. Use it only where the origin is reachable from a trusted private
network (a LAN or a tailnet), never from the internet. `check-config` prints a
warning whenever it is set. The owner chose this on December 4, 2026
([D62](../docs/decisions.md)).

### Configuration check

`deploy/migrate` first runs `dotnet /app/Vessel.Api.dll check-config`, which
applies the API's startup validation (owner GUID, connection string present,
and the identity settings both workers also read: refusal of the removed Token
settings, owner rules, origins including the HTTPS-only rule outside Development, registration
policy, allow-list addresses, session/stream limits, cookie names, schema and the
legacy-owner flag) **without opening a database connection**, so it
works on a first install before the identity schema exists. A rejected setting
stops `migrate` before either bundle. Run it alone with the same overlay set:

```sh
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll check-config
```

Exit codes: **0** valid (warnings, such as the `Open`
registration policy or `AllowLegacyDefaultOwner`, are printed but do not fail), **1** invalid
configuration, **2** usage error. Messages name the setting, never its value.

### Offline identity commands

Use the same overlay set and `run --rm --no-deps --entrypoint dotnet migrate
/app/Vessel.Api.dll` prefix as above. Commands never start the API. Exit codes:
**0** success, **1** operational/configuration error, **2** usage error,
**3** refused precondition. Identity values are write-only where appropriate;
only `invite` prints a secret, once. Do not capture its output in shared logs.
Keep a private, access-restricted operator log of **every** `identity` command
and its output, with date, actor and target; protect invitation output as a
secret and never include it in shared logs or acceptance evidence.

| `identity` arguments | Effect / safeguard |
| --- | --- |
| `ensure-owner` | Create the configured operator if absent. |
| `bind-wallet --user <guid> --address 0x… [--label <label>]` | Idempotent for the same owner; refuses an unknown user, foreign address or a 21st wallet, exit 3. |
| `invite [--note <note>] [--expires 7d] [--max-uses 1]` | Prints a code **once**; expiry is a positive integer number of days, max uses a positive integer. Give it privately to the intended user. |
| `unbind-wallet --wallet <guid>` | Refuses last wallet; revokes that wallet's sessions. |
| `suspend --user <guid>` / `restore --user <guid>` | Suspend revokes all user sessions and stops new subscriber/monitor work; restore resumes eligibility. |
| `promote --user <guid>` / `demote --user <guid>` | Change operator/member role. No application journal access is granted by operator role. |
| `revoke-sessions --user <guid>` or `--all` | Revoke live sessions; open streams revalidate within 15 s. |
| `reset-after-restore [--keep-active <guid> …]` | Mandatory reset and review table before any host starts after restore; unknown `--keep-active` user exits 3 with no change; see below. |
| `verify` | Read-only report of orphan journal owner IDs and users without wallets. |

Suspending/demoting/removing a wallet from an **active operator with a linked
wallet** may not leave zero such operators. This guard does not block suspending
members or wallet-less operators. `reset-after-restore` only warns, so recovery
can suspend everyone. Wallet removal checks `last-wallet` before step-up. User
wallet linking/removal requires a fresh, action-bound step-up from a linked
wallet, with a single-use five-minute grant; at most 20 wallets are linked.

### Shared limits

The API enforces these **per API process**, in memory: four market
streams per user (eight total); four event streams per user (`MaxStreams` total,
64 default); one candle `refresh=true` per user/series/60 s; 30 candle venue reads
(cache misses, refreshes included) per user/minute; account discovery
10/user/minute; credential verification 30/user/minute. Refusal is 429 with
`Retry-After`. A server-wide venue deadline refusal consumes no user budget.
Refresh keys are bounded to 256/user with a fair 8,192-key backstop. Sign-in
also limits challenge 10/client/minute (300/process), verify/register
20/client/minute (600/process), invitation attempts 10/client/hour, and separate
step-up/link buckets of 10/session/10 minutes each. IPv6 clients share a /64.

Every venue request, from any API or worker process, first takes its weight
from one **shared request budget per venue** in PostgreSQL
(`server_venue_budgets`): monitor checks, Refresh, funding, backfill, orders,
candles, market context, catalogues, market sources, discovery, credential
verification and Paper candle reads alike. The budget is a token bucket that
refills at `Vessel:VenueBudget:WeightPerMinute:<venue>` and holds half a minute
of it, so the weight taken before requests in any rolling minute is at most 1.5
times that value; the defaults keep this below each venue's documented limit
(Hyperliquid 1,200 weight per minute per IP, RISEx 500 requests per 10 seconds,
Lighter 60 requests per minute on a standard account). Each adapter declares the
weight of every endpoint it calls. Hyperliquid's history and candle responses
add size weight (up to 100 for a 2,000-fill page) that is known only once they
arrive; it is taken from the shared bucket at once, which can leave the bucket
below zero, so a minute with several large pages can briefly exceed 1,170 until
the following requests have waited it back. Lower
`WeightPerMinute:hyperliquid` if other software shares the IP. Only monitor
reads may spend the last `MonitorReservePercent` (default 50) of the bucket, so
chart browsing cannot starve protection checks. A chart or other interactive
read waits at most 2 seconds for budget in all, over every request it makes,
and then gets the usual wait notice (429 with `Retry-After`), so it still
answers within the browser's 25-second timeout; a monitor request waits at most
15 seconds, and the wait never counts against the venue's 20-second read
deadline. A refusal by this budget is never stored as a venue deadline. When it
refuses a monitor read, the scheduled check is postponed until the bucket has
refilled, with no failure counted and no state change, and the scheduler starts
no other run on that venue until then (`server_venue_budgets.busy_until`).
Buckets refill on the database's clock, so replicas with skewed clocks share one
timeline. Lighter's per-process read gate is gone; the
budget replaces it, also across replicas. To change a budget, set for example
`Vessel__VenueBudget__WeightPerMinute__lighter=30` on the API and every worker
service in an overlay; a lower value is the safe direction when other software
reads the same venue from the same IP.

Monitor and account Refresh also share PostgreSQL-backed, server-wide venue
capacity (`VenueReadConcurrency`, default 4) and venue deadlines across all
users and processes. That caps leased account runs; discovery and credential
verification honour deadlines but do not occupy those leases. Manual Check
queues even at capacity; the claim waits for capacity. `WorkerConcurrency`
(default 2) bounds the worker process, not a deployment-wide venue total.

Heartbeats are per deployment (`Vessel__Worker__Deployment`), not per user, and
each module writes its own: any deployment that runs the monitor makes monitor
health green, and any that runs notifications makes notification health green.
`retry-event-receipts` requires `--owner <guid>` **or** `--all-owners`; with
`--all-owners`, `--limit` is **per owner**, not a global work bound. Registration
and deregistration of a subscriber are server-wide; handling/progress/receipts
remain owner-scoped. See the [worker reference](../docs/architecture/messaging-and-workers.md).

### Database timeouts

Each API and worker process opens two PostgreSQL connection pools, each
bounded by the connection string's `Maximum Pool Size` (100 unless set): the
journal pool for Plays, accounts and events, and the directory pool for identity
and server-wide state. A journal transaction may read the directory pool, never
the other way round, so a full pool cannot wait for itself. The Paper worker
also holds one unpooled connection for its scheduler lock, and every worker that
runs the monitor, notifications or verification module holds one unpooled
listening connection (`vessel-listen-<deployment>`; see [Event
delivery](#event-delivery-postgresql-notifications)). Size PostgreSQL's
`max_connections` for every process's pools.
Every API and worker connection carries two session limits, sent as startup
options:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Vessel__Database__LockTimeout` | `00:00:10` | `lock_timeout`: the longest a statement waits for a row, table or advisory lock. |
| `Vessel__Database__StatementTimeout` | `00:00:25` | `statement_timeout`: the longest one statement runs. |

Both accept 1 second to 1 hour. The lock limit may not be longer than the
statement limit, and the statement limit must stay shorter than the connection
string's `Command Timeout` (30 seconds unless set), so PostgreSQL reports the
timeout before the client gives up. `check-config` (and so `migrate`) refuses
other values by setting name. Connect directly to PostgreSQL or through a pooler
that passes the `options` startup parameter. PgBouncer refuses it unless
`ignore_startup_parameters` lists `options`, and then discards it, so the limits
do not apply behind PgBouncer. Live event delivery uses `LISTEN/NOTIFY`, which
does not pass through a transaction-pooling proxy such as PgBouncer in
`transaction` mode either: a worker behind one hears nothing and delivers only
through its 30-second catch-up. Connect the workers directly or through session
pooling. The Compose deployment has no pooler.

A request that waits too long, including its session check, answers 503 with
"The database is busy. Try again in a moment." and `Retry-After: 1`; the server
log names the request. A worker
treats the same error as a retryable failure: a monitor run releases its lease
without recording a venue failure and runs again later, and an event delivery
counts the attempt and retries with its usual delay.

Work that is long on purpose is exempt. The migration bundles and the offline
commands (`play-search-rebuild`, `provision-messaging`, `retry-event-receipts`,
`deregister-event-subscription`, `rotate-event-epoch`, the `identity` commands,
the evidence copies) connect without these limits. Inside the API and workers,
exports, history backfill pages, account deletion and the event and
notification retention sweeps lift the statement limit for their own
transaction or session; the client's command timeout still bounds each
statement, as before. The identity sweep instead deletes in batches of 1,000
rows, each in its own transaction, so a sign-in waits for one batch at most.
Waits that block by design lift only the lock limit: the monitor's owner and
venue capacity keys (the Paper worker holds the venue key over one candle read),
the event retention key that floor publication, dispatch, catch-up and receipt
retries share, and live delivery waiting for another dispatcher of the same
subscription, from first-time initialization to the receipt lock.

## Requirements

Install Docker Engine with Docker Compose 2.24.4 or newer on a Linux amd64 host, OpenSSL,
`uuidgen` and Python 3. Provide persistent disk space for PostgreSQL and evidence
images in private RustFS S3-compatible storage, plus a DNS
name for remote TLS use. RustFS 1.0.1 is the default; local folders and external S3
remain configurable. This Compose example deliberately sets `Provider=S3`. The API
itself remains backward-compatible: no storage settings means `Local`, not an
automatic S3 choice. The worker never reads evidence storage. The optional TLS
overlay supplies Caddy.
The optional credential-key helper needs a source checkout.

Copy this `deploy/` directory to a private operator directory outside the source
checkout. Do not reuse the development `.env`, database or LAN preview services.
In default HTTP mode only web publishes a port. In the TLS overlay Caddy replaces
that web port. PostgreSQL, API, worker and RustFS have no host ports; the
RustFS console is disabled. **Existing folder installations must select the local
overlay or complete the storage cutover below before switching to the new default.**

### Container hardening, logs and restarts

Every service in `compose.yaml` and its overlays (TLS, paper, storage, credentials)
runs with:

- **Capped logs**: the `json-file` driver with `max-size` `VESSEL_LOG_MAX_SIZE`
  (default `10m`) and `max-file` `VESSEL_LOG_MAX_FILE` (default `5`), so each
  container keeps at most about 50 MB of logs. This overrides the daemon's default
  log driver for these services. RustFS writes its log to standard output, so the
  same cap applies; it no longer writes a log file inside its container.
- **No privilege gain and no capabilities**: `no-new-privileges` and `cap_drop: ALL`.
  Only PostgreSQL adds back `CHOWN`, `DAC_OVERRIDE`, `SETUID` and `SETGID`: its
  entrypoint starts as root, fixes the ownership of its data volume and switches to
  its own user. Caddy, nginx, RustFS, the AWS CLI and the API image need none.
- **A read-only root file system**: writes go only to the named volumes, to small
  in-memory `/tmp` mounts (also `/var/run/postgresql` for PostgreSQL and
  `/etc/nginx/conf.d`, owned by nginx's UID 101, for web), and for the API to the
  `api-tmp` volume at `/tmp`, on disk because Play exports and uploads are staged
  there. `api-tmp` holds only temporary files and needs no backup. With
  `VESSEL_TLS_DIRECTIVE=tls internal`, Caddy logs `failed to install root
  certificate`: it cannot add its local CA to the read-only container's own trust
  store, which nothing in that container uses.
- **Health checks** on every long-running service. New: web fetches its own
  `index.html`, and the TLS proxy asks Caddy's local admin endpoint.

Compose's `restart: unless-stopped` restarts a container whose process **exits**; it
never restarts one that is only unhealthy. So the workers exit by themselves when
their loop stalls (see [Start and connect](#start-and-connect)), and the API and
workers exit at start when they cannot start. An unhealthy web, API or proxy is
reported by `docker compose ps` but not restarted; check its logs.

One-off maintenance commands inherit these settings. A command that runs as root
(`--user 0`) to restore an archive into a volume another user owns must add back
`--cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER`, as the restore examples
below do. Commands that run as the image's own user need nothing extra.

## Configure an installation

From the operator directory:

```sh
umask 077
cp .env.example .env
chmod 600 .env
```

Generate the database password, the owner GUID and the storage keys
directly into that private file. This example runs `openssl rand` and `uuidgen` with captured output rather
than printing secrets to the terminal or shared logs. Do not enable shell tracing
or record environment dumps.

```sh
python3 - <<'PY'
import os
import pathlib
import subprocess

path = pathlib.Path(".env")
text = path.read_text()
replacements = {
    "REPLACE_WITH_GENERATED_HEX_PASSWORD":
        subprocess.check_output(["openssl", "rand", "-hex", "32"], text=True).strip(),
    "REPLACE_WITH_GENERATED_GUID":
        subprocess.check_output(["uuidgen"], text=True).strip(),
    "REPLACE_WITH_GENERATED_S3_ACCESS_KEY":
        subprocess.check_output(["openssl", "rand", "-hex", "16"], text=True).strip(),
    "REPLACE_WITH_GENERATED_S3_SECRET_KEY":
        subprocess.check_output(["openssl", "rand", "-hex", "32"], text=True).strip(),
}
for placeholder, value in replacements.items():
    if text.count(placeholder) != 1:
        raise SystemExit("Expected an unconfigured .env.example copy; nothing written.")
    text = text.replace(placeholder, value)
path.write_text(text)
os.chmod(path, 0o600)
PY
```

Keep the password hexadecimal. Compose inserts it into an Npgsql connection
string, so a custom password must not contain connection-string delimiters.
Set `Vessel__Auth__OwnerName` if desired. Keep the generated owner GUID for the
life of this installation. Changing it hides existing owner-scoped records.
Then replace `VESSEL_IDENTITY_ORIGIN` with the installation's public HTTPS
origin and keep `COMPOSE_FILE` with your HTTPS overlay; see [Sign-in](#sign-in).

`VESSEL_WEB_BIND` defaults to `127.0.0.1:8080`. Keep it loopback-only, or restrict
it to a private interface reachable only by your TLS proxy. Never expose plain
HTTP to the internet. Choose another port if 8080 is already used.

The Compose network is pinned to `172.30.86.0/24` with gateway `172.30.86.1`.
Web is pinned to `172.30.86.10`; optional Caddy is pinned to `172.30.86.20`.
If these overlap a host, VPN or Docker network, change `VESSEL_NETWORK_SUBNET`,
`VESSEL_NETWORK_GATEWAY`, `VESSEL_WEB_IP` and `VESSEL_TLS_PROXY_IP` together.
Keep both service IPs inside the subnet and distinct from its gateway.

## Event delivery: PostgreSQL notifications

Vessel needs no message broker (issue #99; RabbitMQ was removed in 0.4.4).
PostgreSQL is the record: each event is written once in the transaction of the
change it describes, together with a `pg_notify` on the channel
`vessel.events:<schema>`, which PostgreSQL delivers only if that transaction
commits. Each worker that runs a subscription or consumes a command keeps one
dedicated listening connection (application name `vessel-listen-<deployment>`)
and hands every notification to the same dispatcher that catch-up uses, so an
event usually reaches its subscriber within a second. The receipt in PostgreSQL
is the subscriber's record: delivery is at least once, a repeated notification
changes nothing, and failed attempts are retried by catch-up with the receipt's
attempt limit. A Check works the same way: the API writes the pending request to
`monitor_accounts` and notifies `vessel.monitor.wake:<schema>`; the monitor
worker wakes its scheduler.

A notification is only a hint. When a listening connection is lost, the worker
logs one warning with the error type, reconnects after 1 second (doubling to 30
seconds) and loses nothing: catch-up finds every event that has no settled receipt
within about a minute (a 30-second pass after a 30-second grace), and the scheduler
claims a pending Check on its next 30-second tick. The API listens to nothing.
Notifications do not pass through a transaction-pooling proxy; see [Database
timeouts](#database-timeouts).

The one-shot `migrate` service applies the EF migrations and then runs
`provision-messaging`, which now only inserts the subscription registrations of
every compiled-in module (insert-only; existing registrations and their progress
are kept). Neither the API nor a worker provisions anything at startup.
Administrator commands run in the API image with the server configuration:

```sh
# Mandatory step of every database restore, before provisioning and starting hosts.
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll rotate-event-epoch
# Return a subscription's failed receipts to pending with a bounded extra budget.
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll \
  retry-event-receipts <name> --owner <guid> --limit 100 --attempts 3
# Remove a subscription's registration, progress and receipts.
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll \
  deregister-event-subscription <name>
```

Retry requires exactly one of `--owner <guid>` or `--all-owners`. With
`--all-owners`, `--limit` applies per owner, not to the command's total.
Terminal failures, unknown owners and unknown events are logged by event ID at
Warning; there are no dead-letter queues. Inspect `failed` receipts with the SQL in
the [worker reference](../docs/architecture/messaging-and-workers.md#inspect-subscriptions-receipts-and-monitor-rows).

A release check can set `Vessel__Messaging__Verification=true` on `migrate` to
register the `verification` subscription, prove delivery from its receipts and
then deregister it.

## Image storage: RustFS by default

The default Compose file starts private RustFS, waits for its health check and
runs `storage-init` once to create `VESSEL_S3_BUCKET` (default `vessel-evidence`).
API startup waits for successful initialization as well as migrations. Re-running
initialization does not erase the bucket. Original images live in the `objects`
volume; notes, markup and ownership stay in PostgreSQL. All image access passes
through the authenticated Vessel API; do not enable public bucket policies or CORS.

Generate the S3 credentials above, keep `.env` private and retain the same pair
across restarts/restores. The bundled, installation-dedicated RustFS uses that
pair for both administration and API access. For a shared object store, use a
separate private bucket and bucket-scoped runtime credentials with the external
option below; do not reuse an administrator key from another installation.
Vessel's venue credential ring stays on its separate secret mount, never in S3.

### Existing/external S3-compatible service

Provision a private bucket separately and set `VESSEL_S3_ENDPOINT` (an HTTPS
origin, without path/query/credentials), `VESSEL_S3_BUCKET`, `VESSEL_S3_REGION`,
`VESSEL_S3_ACCESS_KEY_ID` and `VESSEL_S3_SECRET_ACCESS_KEY`. Set
`VESSEL_S3_FORCE_PATH_STYLE=false` if the provider requires virtual-host addressing.
Grant the API only `s3:GetObject`, `s3:PutObject` and `s3:DeleteObject` on that
bucket's objects. Keep list/create/backup privileges with the operator.
For offline **destination-copy** credentials on AWS S3, additionally grant
`s3:ListBucket` on that destination bucket (not its object ARN). The helper
does not list objects, but needs AWS to return 404 for an absent key rather
than an indistinguishable 403 access failure. Use this separate operator role
for copy commands; do not broaden the running API role.

```sh
docker compose -f compose.yaml -f compose.storage-external.yaml up -d
```

This omits the bundled RustFS and initializer. API startup validates configuration
but does not provision or probe an external bucket. The provider must support
atomic conditional PUT (`If-None-Match: *`); never weaken this to allow overwrites.
Use the provider's backup/restore process, not the RustFS volume commands below.

### Local folder / preserving an existing installation

```sh
docker compose -f compose.yaml -f compose.storage-local.yaml up -d
```

This selects `Local`, omits RustFS/initialization and retains the original
`evidence:/var/lib/vessel/evidence` volume. S3 credentials are not needed. Keep the
same Compose project name to reuse existing data. Outside Docker, no provider
setting is needed for Local; optionally set
`Vessel__Evidence__Storage__Local__RootPath`.

Include your selected storage overlay on **every** Compose command, together
with TLS/credential overlays when used. Do not enable the internal
`unused-storage` profile. Local and external overlays are alternatives.

Changing provider does **not** move existing files. Stop writers, copy every
original with its existing `owner/play/image.ext` key and verify sizes/SHA-256
before switching; see [the cutover checklist](../docs/architecture/evidence-storage.md).
No database migration is needed. These changes require a newly built/published
API image containing the S3 adapter; API images without this adapter support
only local storage. Do not apply the new Compose default to an old image.

### Copy existing local images to S3

This is an explicit offline file copy, **not a schema migration or automatic
startup task**. Keep the same Compose project name, take coordinated backups and
select a newly built API image containing the copy command. Stop all web/API
writers; PostgreSQL must remain available. Add your usual TLS/key overlays to the
commands as appropriate.

For the bundled RustFS destination, provision it without starting API/web:

```sh
docker compose -f compose.yaml -f compose.storage-local.yaml stop web api
docker compose -f compose.yaml up -d --wait rustfs
docker compose -f compose.yaml run --rm --no-deps storage-init
```

For external S3, provision the private bucket separately and configure its
`VESSEL_S3_*` settings instead of starting RustFS. Then run against the **original
local volume**, which the local overlay mounts at the unchanged path:

```sh
# Dry run: checks every database-referenced original; does not upload.
docker compose -f compose.yaml -f compose.storage-local.yaml run --rm --no-deps \
  api evidence-copy-to-s3 --source /var/lib/vessel/evidence

# Only after a successful dry run and reviewing the reported count/byte total:
docker compose -f compose.yaml -f compose.storage-local.yaml run --rm --no-deps \
  api evidence-copy-to-s3 --source /var/lib/vessel/evidence --apply
```

`--no-deps` prevents this operation from running the schema migrator or starting
other services. The command temporarily targets S3 while the local overlay keeps
the normal API on Local. It verifies each source against database size/SHA-256,
uses create-only uploads, downloads/verifies the result and skips matching
objects on reruns. It never deletes originals, changes notes/markup/database
records or saves a provider switch. Different destination contents stop the run.
After any failure, resolve it and rerun; do not cut over on partial success.

Rerun the dry run to verify all objects already match. Then explicitly remove the
local overlay (use the external overlay for external S3) and restart API/web.
Keep the original volume and backups until authenticated image reads, notes/markup
and a new upload are verified. See the [complete cutover and rollback checklist](../docs/architecture/evidence-storage.md#existing-local-folder-installation-explicit-cutover).

### Export S3 to Local or switch S3 providers

Use an API image containing `evidence-copy-to-local`; older published images do
not gain this command from a Compose update. Stop web/API writers and take
coordinated backups, but leave PostgreSQL and the source S3 running. Preserve
the project name and installation overlays on every command below (add
`-f compose.storage-external.yaml` when the source is external S3).

Prepare a dedicated private host folder writable by the container's app user.
For rootful Docker without user-namespace remapping:

```sh
sudo install -d -m 700 -o 1654 -g 1654 /private/evidence-export
docker compose -f compose.yaml run --rm --no-deps \
  --volume /private/evidence-export:/var/lib/vessel/export \
  api evidence-copy-to-local --destination /var/lib/vessel/export
docker compose -f compose.yaml run --rm --no-deps \
  --volume /private/evidence-export:/var/lib/vessel/export \
  api evidence-copy-to-local --destination /var/lib/vessel/export --apply
```

Use the mapped host UID with rootless Docker/user namespaces instead. The S3
settings still identify the **old/source** bucket. Rerun without `--apply` and
confirm every image already verifies. Local conflicts are never overwritten.
`--no-deps` prevents a schema migration or any dependent service startup.
The host bind mount, not the container's ephemeral filesystem, retains the copy.

For another S3 provider, make a separate mode-600 `.env.copy-destination` from
the installation's `.env`, retaining the same database/owner/auth values and
changing only the S3 endpoint, bucket, region, addressing and credentials.
Provision that private bucket first; keep the running installation unchanged.
Upload the export through a **read-only** mount:

```sh
docker compose --env-file .env.copy-destination \
  -f compose.yaml -f compose.storage-external.yaml run --rm --no-deps \
  --volume /private/evidence-export:/var/lib/vessel/export:ro \
  api evidence-copy-to-s3 --source /var/lib/vessel/export
docker compose --env-file .env.copy-destination \
  -f compose.yaml -f compose.storage-external.yaml run --rm --no-deps \
  --volume /private/evidence-export:/var/lib/vessel/export:ro \
  api evidence-copy-to-s3 --source /var/lib/vessel/export --apply
```

Keep writers stopped through export/import/cutover. After a successful
verification rerun, explicitly update the installation's S3 settings, restart
API/web and verify authenticated image reads and a new upload. Keep the old
bucket, local copy and coordinated backups until verified. To switch to Local
instead, persistently mount this export at the configured Local root and select
`Provider=Local` before restarting. Neither command changes configuration,
deletes originals or copies database notes/markup; this is not a complete
application/bucket backup. See the
[portable-copy guarantees](../docs/architecture/evidence-storage.md#s3-to-local-or-another-s3-provider).

## Optional Lighter credential storage

Public venue reads do not require a key ring. Saving a verified Lighter `ro:`
token does. Keep the ring outside the database and outside all repositories.
For a new installation only, use the existing helper from the source checkout:

```sh
install -d -m 700 "$HOME/.config/vessel-secrets"
python3 /absolute/path/to/vessel/scripts/credential_keys.py init \
  --key-file "$HOME/.config/vessel-secrets/credential-keys.json" \
  --new-installation
sudo chown 1654:1654 "$HOME/.config/vessel-secrets/credential-keys.json"
sudo chmod 600 "$HOME/.config/vessel-secrets/credential-keys.json"
```

Set `VESSEL_CREDENTIAL_KEYS_FILE` in the operator `.env` to that expanded absolute
host path, then include the optional override on **every** Compose command:

```sh
docker compose -f compose.yaml -f compose.credentials.yaml up -d
```

The override mounts the file read-only at
`/run/secrets/vessel-credential-keys.json` and sets
`Vessel__Credentials__KeyFile`. The API runs as `app`, UID 1654. Its loader
requires a regular, non-symlink file with exactly mode `0600`, readable by that
user. The loader checks mode and readability, not ownership separately. On
rootful Docker without user namespace remapping, host UID 1654 is required to
make a `0600` bind mount readable. With rootless Docker or user namespace
remapping, use the corresponding mapped host UID.

Local Compose file-backed secrets do not reliably implement their `uid`, `gid`
and `mode` declarations. This example uses a bind mount with
`create_host_path: false`, not a default `0444` Compose secret. Do not loosen the
loader's permission check. For another deployment system's secret, make sure the
mounted file is `0600` and readable by UID 1654.

The helper initially owns the file as the invoking host user; after changing
ownership, future helper operations must run as the file's host owner in an
owned mode-700 directory. Provision a replacement securely and remount it for
rotation rather than modifying the read-only container file.
Restore existing key IDs and bytes if encrypted credentials already exist.
Never generate a replacement for a lost existing ring. See
[credential setup and rotation](../docs/architecture/venue-credentials.md).

## Optional venue hosts

The API and the worker read each venue's host from `Vessel:Venues`. The
defaults are the production hosts, so most installations set nothing. To point
a venue at a different host, for example an egress proxy, add the matching
variable to both the `api` and the `worker` services' `environment` in your own
Compose override file and include it on every Compose command. The worker makes
all monitor reads, so setting it only on the API leaves monitoring on the
default hosts. The example `compose.yaml` does not forward these
from `.env`, and an empty value is invalid rather than a default.

| Variable | Default |
| --- | --- |
| `Vessel__Venues__Hyperliquid__BaseUrl` | `https://api.hyperliquid.xyz/` |
| `Vessel__Venues__Hyperliquid__StreamUrl` | `wss://api.hyperliquid.xyz/ws` |
| `Vessel__Venues__Risex__BaseUrl` | `https://api.rise.trade/` |
| `Vessel__Venues__Lighter__BaseUrl` | `https://mainnet.zklighter.elliot.ai/` |
| `Vessel__Venues__LighterRh__BaseUrl` | `https://api.rh.lighter.xyz/` |

Base URLs must be `https://` origins with no path. Stream URLs must be `wss://`.
Neither may contain user info, a query or a fragment. The API refuses to start
with an invalid value, and so does the worker; both name only the key, never the value. A host receives
the venue's read-only tokens, so configure only hosts you trust as much as the
venue itself.

## Start and connect

With `COMPOSE_FILE` and `VESSEL_IDENTITY_ORIGIN` set as in [Sign-in](#sign-in),
migrate first, bind the operator's wallet once (not needed with `Open`
registration), then start everything. Substitute the owner GUID from `.env` and
the public address of a wallet you control; **never supply a private key or seed
phrase**:

```sh
docker compose config --quiet
docker compose up -d --wait postgres
docker compose run --rm migrate
docker compose run --rm --no-deps \
  --entrypoint dotnet migrate /app/Vessel.Api.dll identity bind-wallet \
  --user <owner-guid> --address <0x-public-address> --label Operator
docker compose up -d
docker compose ps -a
```

`run --rm migrate` is the only step that migrates. `migrate` sits behind the
`migrate` Compose profile and no service depends on it, so `up` never runs it
(issue #180); naming it in `run` enables its profile, so no `--profile` option is
needed. Never add `migrate` to `COMPOSE_PROFILES`: `preflight` warns and the changing commands refuse when it is enabled. Installations started before this change may still list an exited `migrate` container from an older `up` in `docker compose ps -a` and `./vessel status`; it is harmless, and `docker compose rm -f migrate` removes it. The `/app/migrate` wrapper
validates the configuration, runs the identity and journal EF bundles, ensures
the operator user, then runs messaging provisioning (insert-only subscription
registrations). `up` then starts API and both workers once PostgreSQL is healthy
and waits for API readiness before starting web. With `Closed` or `Invitation`, readiness stays 503
(`no-operator-wallet`) until an active operator has a bound wallet, so a first
`up` without the binding never finishes. With `Open` it does not wait for a
wallet: the first person to sign in registers.
The EF bundle reads `ConnectionStrings__Vessel` from its environment through the
design-time factory. The password is not an argument and the bundle does not
print it. Neither API nor worker migrates or provisions at startup. A missing
migration is a setup error, not permission to migrate a live database: until
`migrate` has applied every migration of the image, the API stays unready (503)
and every worker refuses to start (exit code 1, `Vessel worker refused to
start.`), so web does not start either.

The worker uses `/app/worker` in the same versioned API image and has no HTTP
ingress or host port. It runs the modules in `Vessel__Worker__Modules` (Compose:
`monitor`) in the logical deployment `Vessel__Worker__Deployment` (default: the
first module), which names its heartbeat and its listening connection
(`vessel-listen-monitor`). An unknown module stops startup. Replicas of one
deployment each listen and share its heartbeat.
Every worker also runs subscription catch-up for the subscriptions it hosts and
the hourly event retention sweep; both are claimed in PostgreSQL and safe with
replicas. Journal operations resolve in fresh assigned owner scopes, and each
message is validated through the identity directory. Unknown owners are logged and
dropped, suspended owners' commands are dropped/logged and their events left for
later catch-up; new work starts only for active users. Logs contain IDs, never
payloads.

`RunAccountMonitor` commands are only a hand-off: the pending request lives in
PostgreSQL (`monitor_accounts`), its notification wakes the scheduler once the
listener has validated it, and a lost notification is found on the next
30-second tick. After each productive scheduling pass (discovery and claims), the worker
writes its **deployment** database heartbeat and a local heartbeat file holding the time and the
configured timeout; `/app/worker-health` rejects a missing, malformed or older
file. If the file cannot be written, the database heartbeat is not recorded
either, so API monitor responses report the worker offline.

Compose never restarts a container only because it is unhealthy. Each worker
(`worker`, `worker-notifications`, `worker-paper`) therefore watches its own
heartbeat: when its module has made no progress for
`Vessel__Worker__StaleExitAfter` (default `00:10:00`, at least the module's
heartbeat timeout), it logs `The monitor loop made no progress for … Stopping the
worker with exit code 3 so that its restart policy starts a new one.` (or
`notifications`/`paper`) and exits with code 3, and `restart: unless-stopped`
starts it again. This also happens while the database is unreachable; the new
process then exits at start (code 1) until the database answers, and Compose keeps
restarting it with a growing delay. Ten minutes is far above any legitimate pause:
the loops beat every 30 seconds, a venue read ends within 20 seconds, and monitor
runs, history backfills and funding reads run outside the scheduler's loop. See
[stale worker exit](../docs/architecture/messaging-and-workers.md#stale-worker-exit-issue-105)
for the arithmetic.

The Notification Hub runs as `worker-notifications`: the same image and entrypoint
with `Vessel__Worker__Modules__0: notifications` in its own deployment
(`notifications`, listening as `vessel-listen-notifications`). It hosts the `notifications` subscription to every
event type, writes in-app notifications in the receipt's own transaction, and
deletes notifications older than `Vessel__Notifications__RetentionDays` (default
90) hourly. It never opens venue tokens, so it gets no credential key ring. After
each maintenance pass in which every catch-up succeeded it writes its own heartbeat
row in `server_notification_heartbeats` (one per configured deployment, through
`NotificationWorkerState`, not an owner journal) and the file `Vessel__Notifications__HeartbeatFile` (default
`/tmp/vessel-notifications-heartbeat`); `/app/worker-health` reads that file when
the worker's first module is `notifications`. The API reports it as
`workerOnline` in `GET /api/notifications/head`, separately from the monitor.

`worker-notifications` receives the same identity settings as `worker` (the
`x-identity-environment` block of `compose.yaml`). `WorkerHost.Configure` calls
`AddVesselIdentityDirectory` for **every** module, so each uses
`IdentityOwnerDirectory`. The Hub discovers active/new owners
without re-provisioning: registration is server-wide, but receipts/progress,
notifications, preferences, feed cursors, unread counts, popup claims and API
reads/writes are owner-scoped. Operator role never reads another journal.
Suspended owners' live deliveries are skipped **without** producing
notifications; active-owner handling resumes through retained catch-up after
restore/unsuspension. Retention runs per retained owner, including suspended
owners, without a request scope.

`POST /api/notifications/test` has a **6 requests/minute/user/API-process** budget
in addition to the stored per-owner test cooldown (default 10 seconds). A 429
includes `Retry-After`; this is not a deployment-wide quota or a venue call.

Provisioning registers the `notifications` subscription whichever services run.
An installation that never starts `worker-notifications` keeps working without
notifications: the subscription holds no receipts and becomes `lagging` once events
age past `Vessel__Events__RetentionDays`. A notifications worker that ran and then
stopped can leave pending receipts, which hold event retention until they settle;
start it again, or stop it for good with
`docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll deregister-event-subscription notifications`
(the next provisioning registers it again while the module is compiled in).

### Optional paper worker

The paper playground requires a **paper-capable API/web build and its explicit
journal migration**. No published older image gains this feature by adding an
overlay. Set `VESSEL_VERSION` explicitly to the matching build, keep the
same database/project, and include `compose.paper.yaml` plus `--profile paper`
alongside your existing storage, TLS and credential overlays. For
example, adding `-f compose.paper.yaml --profile paper` to your established
Compose command enables the private `worker-paper` service.

It runs the same `/app/worker` binary with only the `paper` module and deployment
`paper`. This standalone scheduler listens for no notification and hosts no
event subscription; it needs no paper messaging provisioning, HTTP
session, credential key ring, evidence mount or exposed port. Existing
monitor/notifications deployments and their immutable module sets stay unchanged.
Their normal migrations/provisioning requirements still apply to the full app.

Paper is off by default per owner. Settings enables it and sets a paper-only
check interval (default 60 minutes). The worker reads bounded closed minute
candles for the unevaluated period and shares instrument reads; it does not
stream prices or refresh a real account. Both modes retain their own results.
The scheduler's productive-pass file is
`Vessel:Paper:HeartbeatFile` (default `/tmp/vessel-paper-heartbeat`);
`/app/worker-health` selects it for the `paper` module. A configured paper check
is not a promise of real-time execution or a venue fill.

Evaluation waits ten seconds after a minute closes. Explicit native zero-trade
minutes carry coverage but do not simulate a touch; unknown missing minutes are
not invented. An account-local arithmetic/validation failure is retained for
retry without stopping other owners, while shared database/schema failures still
fail worker health.

This first version cannot manually resolve a candle gap/ambiguity or manually
close a simulated position. Affected reservations may remain held indefinitely
and unresolved results stay unscored; normal closes use planned exits. Virtual
equity stays unknown while open/unresolved rather than using stale candle marks.
Changing the shared sizing risk preference remains a Real-only action.
Owner suspension is different from a genuine source gap: enabling monitoring
again resumes previously active Plays at a fresh minute boundary, skips
disabled-period touches and retains unscored history. Owner-paused Plays stay
paused. A declined capital admission does not stop protective exits on already
open tranches.

**Include `worker-paper` when stopping all writers for any migration, backup,
restore, identity reconciliation or event-epoch operation.** In paper-enabled
installs, run `docker compose stop worker-paper` using the complete overlay/profile
command before the stop/backup examples below. Do not leave another paper
replica running. The paper worker still needs the same identity settings and
identity directory as the API; retain your complete TLS/storage overlays on
every command.

### Monitor settings

`VESSEL_MONITOR_INTERVAL`, `VESSEL_MONITOR_PROTECTION_GRACE` and
`VESSEL_MONITOR_MANUAL_COOLDOWN` are TimeSpan strings, such as `00:10:00`.
They map to `Vessel:Monitor:Interval`, `ProtectionGrace` and `ManualCooldown`.
The defaults are ten minutes, ten minutes and sixty seconds. Interval is
validated from one through sixty minutes and scheduling adds ten-percent
jitter. The cooldown may not exceed the interval and gates manual Check and
Refresh only, never scheduled or confirmation runs; failed checks also start
it. Account Refresh and claimed Checks share the fixed two-account read limit
per owner plus the server-wide per-venue capacity (default four). A manual Check
queues even when full; the claim enforces capacity. The worker process uses
`WorkerConcurrency` (default two).
A Refresh never changes check backoff, monitor state or the scheduled check, and
a refused or abandoned Refresh is never replayed by the worker.
`Vessel:Monitor:WatchLifetime` (default `7.00:00:00`) bounds how long the linked
exits and entries of a closed or cancelled Play are watched; after it, a watch
without proof ends as a persistent `unverifiable`, never as resolved.
`Vessel:Monitor:UnobservableLifetime` (default `7.00:00:00`) bounds how long a
discrepancy's subject may stay unobservable before the record becomes
`unverifiable` and stops holding the account in monitoring. Both accept one hour
to ninety days.
`Vessel:Monitor:FillReadOverlap` (default `00:10:00`, from ten minutes to thirty
days) is how far before the newest stored fill a Check or Refresh starts its
incremental fill read, to catch fills a venue publishes late. It is not in
`compose.yaml`; set `Vessel__Monitor__FillReadOverlap` on the worker and API in an
overlay to change it. First imports, open history gaps and a window read that does
not return the newest stored fill still read the venue's full newest window.
`Vessel:Monitor:OmissionRereadPeriod` (default `3.00:00:00`, from one hour to
thirty days) is how long after an omitted execution is first recorded the monitor
keeps reading the full window, so a row the venue fixes later is still imported.
Venue HTTP 429 `Retry-After` deadlines are retained in PostgreSQL **per venue,
server-wide across owners** (`server_venue_deadlines`). Every port stores the
deadline of a 429 it meets, a chart read's included, and every venue request
from any API or worker instance waits for the longest deadline; a shorter later
response cannot shorten it. A missing
or invalid `Retry-After` uses a sixty-second delay, and any deadline is clamped to
at most one hour. The API exposes the effective
manual deadline and returns it as `Retry-After` when admission is throttled.

`Vessel:Monitor:HeartbeatTimeout` defaults to `00:01:30`, with a minimum
`00:00:30`. `Vessel:Monitor:HeartbeatFile` defaults to
`/tmp/vessel-worker-heartbeat`. The packaged health script reads the timeout the
worker wrote into that file. `Vessel:Events:RetentionDays` defaults to 90.
Pruning leaves pending delivery work and deduplication history intact.

PostgreSQL is the record and carries the wake-ups too. Subscribers recover
unsettled retained events from PostgreSQL through catch-up, and pending manual
requests are recovered from `monitor_accounts` with their original request ID.
A lost notification or listening connection costs latency, not data.

Open your HTTPS URL and sign in with the bound wallet. Signing only proves the
address: it is not a transaction or approval and needs no network switch. The
session lives in an HttpOnly, `Secure`, host-only cookie.

## HTTPS and proxy trust

### Default HTTP mode

Sign-in needs HTTPS: in this mode put your own HTTPS proxy in front of web (see
[Host-local TLS proxy](#host-local-tls-proxy-weaker-alternative) or
[Other API deployments](#other-api-deployments)) and set `VESSEL_IDENTITY_ORIGIN`
to its public origin. Browsing to the plain HTTP address cannot sign in.

Pass web's response headers through unchanged. In particular, a proxy that sets
its own `Permissions-Policy` (Traefik's `permissionsPolicy`, for example) must
allow `camera=(self)`, or phones cannot use the in-app scanner when pairing and
must fall back to the system camera app or the typed code.

Web overwrites `X-Forwarded-For` with its observed client address and
`X-Forwarded-Proto` with its own HTTP scheme. It clears `X-Forwarded-Host` and
`Forwarded`. `VESSEL_TRUSTED_PROXY` is empty, so no caller can claim HTTPS or
choose another rate-limiter address by supplying these headers. Docker NAT may
make different clients share the gateway address and therefore the failure
limiter. This is conservative, not an identity guarantee.

The API trusts only the pinned `VESSEL_WEB_IP`, with `ForwardLimit=1`, not the
bridge subnet or gateway. PostgreSQL and API are unpublished. Plain HTTP remains
unsuitable for sessions and credentials beyond a secured local host. The
production Lighter credential guard stays enabled.

### Preferred TLS mode, Caddy in Compose

Set these in the private operator `.env`:

```text
VESSEL_TLS_HOST=vessel.example.com
VESSEL_TLS_HTTP_BIND=0.0.0.0:80
VESSEL_TLS_HTTPS_BIND=0.0.0.0:443
VESSEL_TLS_DIRECTIVE=
```

Point DNS to the host and permit inbound 80/443 for Caddy's public certificates.
Use the overlay on every command, and include the credential override when needed:

```sh
docker compose -f compose.yaml -f compose.tls.yaml up -d
docker compose -f compose.yaml -f compose.tls.yaml ps -a
# With optional credential storage:
docker compose -f compose.yaml -f compose.tls.yaml -f compose.credentials.yaml up -d
```

The overlay resets web's published ports to an empty list. Only Caddy publishes
HTTP/HTTPS. Caddy replaces untrusted forwarded headers and terminates TLS. Nginx
trusts exactly Caddy's pinned IPv4 address through `set_real_ip_from`,
`real_ip_header X-Forwarded-For` and `real_ip_recursive off`. A `geo`/`map` checks
`$realip_remote_addr`, the **immediate** peer before real-IP replacement, before
accepting its scheme. Other peers get their observed address and `$scheme`, even
when they can reach web on the private network. Nginx sends one sanitized hop to
the API, preserving Caddy's observed client IP and HTTPS. The unprivileged nginx
image must include `--with-http_realip_module`; the local verification checks it.
Do not attach untrusted containers or publish web/API in this mode. A container
controlling Caddy's exact IP is a trusted proxy and can impersonate clients.

For an isolated local test, use `VESSEL_TLS_HOST=localhost`, loopback-only free
ports and `VESSEL_TLS_DIRECTIVE=tls internal`. Test with `curl -k`, or install the
local CA in your test browser. Never use `-k` for production credentials. The
`caddy_data` volume contains certificates and private keys; protect it.

### Host-local TLS proxy, weaker alternative

Keep `VESSEL_WEB_BIND=127.0.0.1:8080`, omit the TLS overlay, and explicitly set
`VESSEL_TRUSTED_PROXY=172.30.86.1`, or the actual gateway seen by nginx. Configure
the host proxy with trusted certificates, the same upload limit and unbuffered
SSE. For example:

```nginx
server {
    listen 443 ssl;
    server_name vessel.example.com;
    ssl_certificate /etc/ssl/vessel/fullchain.pem;
    ssl_certificate_key /etc/ssl/vessel/privkey.pem;
    client_max_body_size 10551296;
    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host "";
        proxy_set_header Forwarded "";
        proxy_set_header Connection "";
        proxy_buffering off;
        proxy_read_timeout 1h;
    }
}
```

**This explicitly trusts every host-local process that can reach the web port.**
Docker NAT gives those processes the same gateway peer as the host TLS proxy.
They can forge HTTPS and client addresses. Loopback binding does not distinguish
processes or encrypt that hop. Use this only on a host where all local processes
are trusted; prefer the unpublished-web overlay. Never combine gateway trust
with a public web binding.

### Other API deployments

Outside this Compose example the API defaults to loopback trust. Nonempty
indexed `Vessel__ForwardedHeaders__KnownNetworks__0` and/or
`Vessel__ForwardedHeaders__KnownProxies__0` settings **replace** loopback defaults.
The API rejects malformed CIDRs, `/0`, unspecified proxies and limits outside
1 to 5. Prefer exact peers and a one-hop chain that sanitizes headers. Every peer
in a configured network can impersonate clients. Never trust a whole bridge
just to make TLS work.

## Web response policy

Static documents, deep-link fallbacks, assets and nginx errors carry `nosniff`,
`DENY`, `no-referrer` and this Content-Security-Policy:

```text
default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'
```

Style attributes are needed for theme variables and chart positioning. Scripts
have no inline/eval exception. Blob/data images support captures, uploads and
markup; fonts and API/SSE connections stay same-origin. API responses use their
own security headers, without duplicate nginx headers. Nginx gzip is disabled
for `/api` and `/health`; it passes backend-selected market-data compression
unchanged and compresses static assets only.

## Journal search index

October 22, 2026 (Phase 2, item 13). Journal-wide search and the Plays list's
exit time, result and estimated R read a search projection: the tables
`play_search` and `play_search_texts`, added by the journal migration
`JournalSearch`. Every change to a Play writes its projection in the same
transaction, but Plays that existed before the upgrade have none until it is
filled once. Until then search counts them as "not indexed yet" and the list
shows "Result not indexed yet"; nothing is guessed.

Run the offline command once, after `migrate` has applied the migration. It
dry-runs by default:

```sh
# Counts each owner's Plays that are not indexed yet; writes nothing.
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll play-search-rebuild
# Indexes them in batches of 100 Plays per transaction (--batch 1-500).
docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll play-search-rebuild --apply
```

- It reads only `ConnectionStrings__Vessel`. It starts no HTTP listener and
  applies no schema migration. It never changes Plays, plans, reviews,
  executions or any other journal fact.
- It takes the same per-Play locks as the API and workers, so hosts may keep
  running. Batches already committed stay indexed after a failure or Ctrl+C.
- Running it again finds nothing left to do. `--all` rebuilds every Play's
  projection, for example after a later release changes what it holds.
- Use the same overlay set as `migrate`. Backups need nothing new: the
  projection is derived data and can always be rebuilt from the journal.

The search reads a trigram index (`IX_play_search_texts_Folded`), which needs
PostgreSQL's `pg_trgm` extension in the `public` schema. The journal migration
`DatabaseHygieneIndexes` runs `CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA
public`. `pg_trgm` is a trusted extension, so the database owner (the Compose
example's `POSTGRES_USER`) or any role with `CREATE` on the database may create
it. If `migrate` connects as a role without that right, ask a superuser to run
this once in the Vessel database before `migrate`:

```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public;
```

An existing `pg_trgm` installed in another schema makes the migration fail; move
it with `ALTER EXTENSION pg_trgm SET SCHEMA public` first. Rolling the
migration back drops both new indexes and leaves the extension in place.

## Chart drawings table

Issue #110. A Play's chart drawings (up to 1 MB each) move from the `plays`
row into their own owner-scoped table, `play_drawings`, so the Plays list,
Review, Sizing and exports no longer read them. The journal migration
`PlayDrawingsTable` creates the table and copies every Play's drawings into it
unchanged, with the Play's owner, in the same transaction:

- Stop web, every API and every worker, including `worker-notifications` and
  any optional Paper worker, and back up both schemas before `migrate`, as for
  any journal migration. The copy reads every `plays` row once, so on a large
  journal it takes as long as reading the drawings it holds.
- Nothing else changes for the owner: the Play editor and the chart read and
  save drawings as before. A save larger than 2 MiB (the 1 MB of drawings plus
  plan notes, review and answers) is now refused before it is parsed, with
  "Play request is too large."
- The old `plays."Drawings"` column stays in place, with its `{}` default. The
  application no longer reads or writes it, so after the upgrade it keeps the
  drawings as they were at the upgrade. A later release drops it in a separate
  migration.
- Rolling back: restore the pre-upgrade backup with the previous images, as
  for any upgrade. The down migration is also safe until that later release:
  it writes each Play's current drawings back into `plays."Drawings"` and then
  drops `play_drawings`, so edits made after the upgrade are kept.

## Activity read model

Issue #108. Activity pages, filters and counts are served in SQL from stored
operations instead of recomputing every retained fill in memory. The journal
migration `ActivityReadModelTables` adds four derived tables
(`activity_account_revisions`, `activity_projection_accounts`,
`activity_operations`, `activity_operation_rows`), a sequence and commit
triggers on the imported-fact tables; it copies nothing and existing data is
unchanged.

- Stop every writer and back up both schemas before `migrate`, as for any
  journal migration. The migration itself is quick.
- The tables start empty. Activity builds each account's stored part on its
  first read after the upgrade, which on a large journal is as slow as a read
  was before the upgrade. To build them ahead, run once, after `migrate`
  (hosts may keep running; dry run without `--apply`):

  ```sh
  docker compose run --rm --no-deps --entrypoint dotnet migrate /app/Vessel.Api.dll activity-rebuild --apply
  ```

- To check the stored operations against the in-memory computation on your own
  data, run `activity-verify` the same way. It is read-only and exits 0 only when
  every stored operation, account part, version and coverage notice matches and
  nothing is out of date (run `activity-rebuild --apply` first, or again, if
  accounts changed in between). It prints account and operation IDs, never
  amounts.
- Since issue #182 the monitor worker keeps the stored parts current ahead of
  page loads: it rebuilds an account after its history or positions change,
  every `Vessel:Activity:RebuildInterval` (Compose: `VESSEL_ACTIVITY_REBUILD_INTERVAL`,
  default `00:00:15`, 1 second to 10 minutes) and as soon as a page load finds
  an out-of-date account. A page load that finds an out-of-date account tries
  to rebuild it once without waiting, so your own changes (a linked order, a
  new Play) show at once. Only while the worker is building that account, or
  when its rebuild fails, does the page show its last build with the notice
  "Activity for this account is being updated …"; reload a moment later. A
  page load never waits for the worker. An account whose rebuild keeps failing
  is logged by the worker on every sweep and does not stop the other accounts.
- `Vessel:Activity:ReadModel` (Compose: `VESSEL_ACTIVITY_READ_MODEL`, passed to
  the API and the monitor worker) is `Projection` by default; the worker
  rebuilds only under `Projection`, so keep both on the same value. `Memory`
  serves Activity pages from the in-memory aggregate as before, for example if
  `activity-verify` reports a difference; the tables are then left as they are.
- Backups need nothing new: the tables are derived and can always be rebuilt.
  Rolling back: restore the pre-upgrade backup with the previous images; the
  down migration also simply drops the tables and triggers.
- Since issue #183 the Overview totals, Review's imported positions, the sizing
  fallback and an expanded Activity row read the stored operations too. The
  migration `ActivityOperationResults` adds the columns they read and marks
  every stored part out of date; it changes no fact. After `migrate`, the
  monitor worker rebuilds each account on its first sweep. Until an account is
  rebuilt these reads try to rebuild it once without waiting; if the worker
  holds it they compute the figures in memory, as before the upgrade, so the
  first loads after the upgrade can be as slow as before it. To rebuild ahead,
  run `activity-rebuild --apply` as above. With
  `Vessel:Activity:ReadModel=Memory` they keep the in-memory aggregate.

## Upgrade

Upgrade with `./vessel upgrade --to X.Y.Z --yes` (see
[Upgrade procedure](#upgrade-procedure)), after reading the release notes of
every release you cross. From v0.4.3 on, each release has an upgrade manifest,
`docs/releases/vX.Y.Z.upgrade.json`, listing its migrations, post-upgrade steps
and configuration notes. The API image carries every manifest; `upgrade` prints
those of each release after the running one up to the target and runs their
post-steps after `migrate`, before any host starts. The sections below keep
what the script cannot do for earlier releases. Stopping every writer, the
backup, `VESSEL_VERSION`, `migrate` and the restart are what `upgrade` does.
Each section's requirements also apply to every later upgrade that crosses it.

### Duplicate imported fills

From the release after v0.4.4, an imported fill is unique on its venue trade ID
on the venue's own market within the account (issue #186), no longer on the
trade ID and Vessel's derived contract name. Earlier versions could store one
trade twice when a contract's mapping changed. The journal migration
`FillSourceIdentity` checks for that first. If it finds any, `migrate` stops
with `Fill identity upgrade stopped: N imported trade IDs are stored more than
once on the same venue market of an account under different contracts. Nothing
was changed.` The migration deletes, merges and rewrites nothing, and the old
index stays. The hosts stay stopped; run the `rollback` that `upgrade` prints to
return to the previous version. Without duplicates, the migration adds a stored
generated column to `imported_fills`, which rewrites that table once.

To see the duplicates (read-only; it lists identities and contracts only):

```sh
docker compose exec -T postgres psql -U vessel -d vessel -v ON_ERROR_STOP=1 -c \
  'SELECT "OwnerId", "AccountId", COALESCE("VenueContractId", "ContractId") AS market, "SourceFillId",
     array_agg("ContractId" ORDER BY "Id") AS contracts
   FROM imported_fills GROUP BY 1, 2, 3, 4 HAVING count(*) > 1 ORDER BY 1, 2, 3, 4;'
```

Vessel has no automatic repair. Each pair is the same venue trade under an old
and a new contract name, and which copy to keep decides what the journal's
Plays, orders and review read, so it is the owner's decision. Keep the
pre-upgrade backup, and change nothing until that decision is made.

### From v0.4.2 to v0.4.4

Read the [release notes](../docs/releases/v0.4.4.md). 0.4.4 removes RabbitMQ (issue #99): events and Checks wake the workers through
PostgreSQL notifications, and the API and workers need only PostgreSQL. The
manifest `docs/releases/v0.4.4.upgrade.json` lists the release's migrations and
post-step; none of them concerns messaging, and no migration drops anything of
the broker's.

v0.4.3 was tagged but never published (no images, no GitHub Release): upgrade
from 0.4.2 straight to 0.4.4.

1. **Keep a copy of the 0.4.2 deploy files** (`compose.yaml` and its overlays)
   and of the `.env` lines `RABBITMQ_*`: a rollback to 0.4.2 needs them.
2. Replace the deploy files with 0.4.4's, `vessel` included. Leave `.env` as it
   is; Compose ignores the old `RABBITMQ_*` lines.
3. `./vessel upgrade --to 0.4.4 --yes`. It stops every writer as usual and
   leaves the running `rabbitmq` container alone: no 0.4.4 host uses it, it is
   not a writer and it is not started again. `preflight` and `upgrade` print a
   `warn` line about it. Undelivered Wolverine envelopes need no drain: catch-up
   delivers every event without a settled receipt from PostgreSQL, and the
   scheduler finds pending Checks in `monitor_accounts`.
4. Check the upgraded hosts (`./vessel status`, `docker compose ps -a`). The API
   reports the workers online and a test notification arrives within seconds.

0.4.4 also supports `Open` registration on a trusted private network (see
[Registration policies](#registration-policies)). A 0.4.2 installation whose
first start never finished because readiness waited for `no-operator-wallet`
can set `VESSEL_IDENTITY_REGISTRATION=Open` instead of running
`identity bind-wallet`; the first person to sign in then registers. Nothing
else in the configuration changes for it.

Once no rollback to 0.4.2 is needed, remove what the broker left. These steps
change nothing Vessel reads; take a `./vessel backup --yes` first:

```sh
# The retired broker container and its volume (the project name is in .env or `docker compose ls`).
docker rm -f "$(docker ps -aq --filter label=com.docker.compose.project=<project> --filter label=com.docker.compose.service=rabbitmq)"
docker volume rm <project>_rabbitmq
# Delete the RABBITMQ_* and VESSEL_RABBITMQ_MANAGEMENT_BIND lines from .env.
# Wolverine's envelope schemas, in one transaction:
docker compose exec -T postgres psql -U vessel -d vessel -v ON_ERROR_STOP=1 -c \
  'BEGIN; DROP SCHEMA IF EXISTS wolverine_api CASCADE; DROP SCHEMA IF EXISTS wolverine_monitor CASCADE;
   DROP SCHEMA IF EXISTS wolverine_notifications CASCADE; DROP SCHEMA IF EXISTS wolverine_verification CASCADE;
   COMMIT;'
```

List the schemas first (`\dn wolverine*`): an installation with a custom
`Vessel__Messaging__StorageSchemas__<deployment>` or other deployments has other
names. The `messaging_deployments` table stays: it belongs to the journal's
migrations, is no longer read or written, and a later release drops it.

**Rollback to 0.4.2** restores the pre-upgrade backup, which still holds the
Wolverine schemas, so put the broker back first: restore the 0.4.2 deploy files
and the `RABBITMQ_*` lines, start it (`docker compose up -d --wait rabbitmq`, with
its old volume if you kept it, or an empty one), then `./vessel rollback --yes`.
`rollback` refuses a 0.4.2 target while the configuration has no `rabbitmq`
service. With an empty broker volume, the `migrate` that `rollback --start` (or
your next `migrate`) runs declares the topology again; events of the rolled-back
period are delivered by catch-up.

### From v0.4.1 to v0.4.2

Read the [release notes](../docs/releases/v0.4.2.md). No new migrations and no
configuration changes. Upgrade API and web together.

### From v0.4.0 to v0.4.1

Read the [release notes](../docs/releases/v0.4.1.md). No new migrations and no
configuration changes. Upgrade API and web together.

### From v0.3.5 to v0.4.0

Read the [release notes](../docs/releases/v0.4.0.md). `migrate` applies thirteen
journal migrations, from `20261021144248_RiskSettings` to
`20261102123723_MarketSources`; there is no new identity migration and no
required setting. After `migrate`, run `play-search-rebuild --apply` once (see
[Journal search index](#journal-search-index)) so existing Plays are
searchable; an upgrade to v0.4.4 or later rebuilds every Play through its
manifest. Every new limit and history-retention setting starts off or blank;
the monitor's funding read runs about every 6 hours by default
(`Vessel:Funding:Interval`). Roll back only from the pre-upgrade backup with the
previous images: the down migrations of `FillAllocations` and
`UnresolvedStatus` refuse to run once allocations or Unresolved history exist.

### From v0.3.4 to v0.3.5

Read the [release notes](../docs/releases/v0.3.5.md). `migrate` applies identity
migration `20261027213124_DevicePairing`; there are no new journal migrations or
required settings. Upgrade API and web together for phone pairing and the
Activity unrealized P&L fields. Pairing needs an HTTPS origin the phone can
reach, not a desktop loopback address. Remembered sessions now default to 10
days idle instead of 14; an explicit `Vessel:Identity:Session:RememberIdleDays`
keeps its value.

### From v0.3.3 to v0.3.4

Read the [release notes](../docs/releases/v0.3.4.md). Wallet sign-in is now the
only sign-in, and it requires HTTPS. Follow the token-to-wallet procedure below
before starting the new images; it also lists the deploy-file cleanup for
installations that already use wallets. Preserve the owner GUID. There are no
new identity or journal migrations from v0.3.3. Keep registration `Closed`
until the outstanding real-wallet/non-mainnet acceptance is recorded.

### Moving from the API token to wallet sign-in

Starting with v0.3.4 (October 25, 2026), images have no API token: they refuse
to start while `Vessel__Auth__Token` is set or `Vessel__Auth__Mode` is anything but
`Wallet`, and readiness waits for an operator wallet. A Token installation
moves over **before** starting such images, by hand: the script cannot edit
these settings. No journal migration is involved: the owner GUID maps the
existing journal to the operator user, and the identity schema has been
migrated since v0.3.0.

1. Choose the installation's own public HTTPS hostname and decide between the
   bundled Caddy overlay and your own HTTPS proxy (see
   [HTTPS and proxy trust](#https-and-proxy-trust)). Sign-in cannot work over
   plain HTTP.
2. Stop every writer and keep it stopped until the final `up` of step 5:
   `docker compose stop web tls api worker worker-notifications worker-paper`
   (name only the services you run), plus every API and worker replica on
   other hosts. Then back up with `./vessel backup --yes`; it restarts only
   what it stopped itself, so the writers stay stopped through the
   configuration change, `migrate` and the wallet binding below.
3. Replace the deploy files with this release's versions, and delete any
   `compose.wallet.yaml`: its settings are now part of `compose.yaml`.
4. In the private `.env`, delete `Vessel__Auth__Token` and `VESSEL_AUTH_MODE`.
   Add `VESSEL_IDENTITY_ORIGIN`, `VESSEL_IDENTITY_REGISTRATION=Closed` and a
   `COMPOSE_FILE` with your HTTPS/storage/credential overlays but without
   `compose.wallet.yaml`. **Keep `Vessel__Auth__OwnerId` unchanged:** it owns
   the journal and binds credential encryption. If it is the well-known
   default `11111111-1111-1111-1111-111111111111`, set
   `VESSEL_ALLOW_LEGACY_DEFAULT_OWNER=true` instead of changing it.
5. Set `VESSEL_VERSION` and run the [start sequence](#start-and-connect):
   `docker compose config --quiet`, `migrate`, then `identity bind-wallet` for
   the owner GUID and the public address of the operator's wallet, then `up`,
   the first command that starts a writer again.
6. Sign in with that wallet and check that portfolios, accounts and Plays are
   all there. The browser's existing appearance and chart preferences move to
   the operator on first sign-in.

Installations that already opted into Wallet mode only need step 3 and the
`COMPOSE_FILE`/`VESSEL_AUTH_MODE` clean-up of step 4; a leftover blank
`Vessel__Auth__Token=` or `VESSEL_AUTH_MODE=Wallet` is harmless. Rolling back
means the previous images **and** the previous deploy files and `.env`.

### From v0.3.2 to v0.3.3

Read the [release notes](../docs/releases/v0.3.3.md). Preserve the owner GUID,
Compose project and every storage, credential, authentication and TLS overlay.
This is not a rolling upgrade: stop replicas on other hosts yourself. There
are no new identity migrations; the journal migrations after v0.3.2 are:

| Journal migration | Effect |
| --- | --- |
| `20261019132931_MonitorCoverage` | Records stop coverage after subsequent account checks; starts empty. |
| `20261020085301_PlanPreflight` | Stores the nonblocking planning checklist; older revisions remain without one. |
| `20261020093407_ReviewCompletion` | Adds explicit completion and append-only log notes; preserves previously Reviewed Plays. |
| `20261020102320_UnresolvedStatus` | Retains owner-declared unresolved reasons and execution-facts snapshots. |
| `20261020112132_ManualCorrectionBatch` | Groups atomic manual-execution corrections in their audit history. |
| `20261020155750_PaperTradingFoundation` | Adds isolated paper accounts, capital and simulated facts with database guards; existing records remain Real. |

Paper remains off by default. Opt in through Settings only after migrating;
its scheduler additionally requires the optional `compose.paper.yaml` overlay
and `--profile paper` (see [Optional paper worker](#optional-paper-worker)).

Sizing now orders results by actual exit time and requires consecutive recovery
wins, so historical ladder levels can change. Review preserves the scored
result basis; Play-local results are shown separately. Existing Reviewed Plays
stay reviewed; in-trade log notes do not complete a review.

Rollback requires the pre-upgrade backup and matching previous images.
Down migrations refuse retained Unresolved history or paper data. Earlier
versions must also follow the v0.3.0 order-identity restriction below.

### From v0.3.1 to v0.3.2

Read the [release notes](../docs/releases/v0.3.2.md). This patch restores the
Review account selector styling and adds no database migrations or configuration
changes.

### From v0.3.0 to v0.3.1

Read the [release notes](../docs/releases/v0.3.1.md). Preserve the owner GUID
and all selected storage, credential, authentication and TLS overlays. `migrate`
applies these journal migrations in order; there are no new identity migrations:

| Journal migration | Effect |
| --- | --- |
| `20261018180202_LeverageObservations` | Retains observed position leverage and adds nullable leverage to imported fills. Copies current leveraged snapshot positions; historical fills stay unknown. |
| `20261019100000_ActivityFactsRevision` | Adds per-owner activity revision counters and commit-deferred invalidation triggers for the bounded in-process aggregation cache. Existing owners start at revision 1. |

Current snapshot leverage is backfilled; past leverage is not reconstructed.
The cache holds Activity aggregates only and never caches authorization.
Rollback requires the pre-upgrade backup and matching previous images. Recreate
disposable databases that used the unshipped
`20261018130000_ActivityFactsRevision` ID; never rename migration-history rows.
When upgrading from v0.2.0 or earlier, the v0.3.0 order-identity restriction
below still applies.

### From v0.2.0 to v0.3.0

Read the [release notes](../docs/releases/v0.3.0.md) first. This release includes
settled funding, order identity, the Notification Hub and the multi-user stack.
**There is no retained-data upgrade path if imported orders, fills or Play
order links exist.** The order-identity guard below refuses the migration;
do not bypass it or clear individual tables to force an upgrade.
Keep a verified backup and the old installation before deliberately creating
a fresh database and evidence store.

Preserve the chosen storage/credential/TLS overlays and keep Token mode unless
explicitly opting into Wallet mode. The full migration and provisioning
sequence is below; rollback requires the old images and pre-upgrade backup,
not down migrations. Publishing the release does not perform any of these
installation steps.

### After v0.2.0: order identity (breaking, no upgrade path)

The v0.3.0 `OrderIdentity` migration changes how orders, fills and
Play order links are keyed and has **no backfill**. It refuses to run when
the database holds imported orders, fills or links. There is no retained-data
upgrade path: an installation with v0.2.0 data must be recreated (fresh
database and evidence store) before applying it. See
`docs/architecture/order-identity.md`.

### After v0.2.0: the Notification Hub

- Migration `20261017180000_NotificationHub` adds the notification tables and an
  index on the events' run identity. `migrate` applies it, then provisions the
  `notifications` deployment, queue, dead-letter queue and subscription.
- Compose gains the `worker-notifications` service. Add it to any Compose override
  that pins images.
- Optional settings: `Vessel__Notifications__RetentionDays` (90), `MaxEventAge`
  (7 days), `PopupWindow` (24 hours), `TestCooldown` (10 seconds),
  `HeartbeatTimeout` and `HeartbeatFile`.

### Multi-user wallet sign-in (this delivery)

Keep the private `.env` mode and complete `COMPOSE_FILE` overlay list from
Sign-in mode; verify with `docker compose config --quiet` before migrating.
The Token interpolation changed from `:?` to `:-` to permit Wallet installs.
Without a preflight, a token-less Token install could migrate (including
irreversible `ServerMonitorState`) before the API refuses to start.
The packaged `deploy/migrate` now refuses an empty/whitespace Token, a mode
other than exactly `Token` or `Wallet`, Wallet mode with a token or missing
origin, and anything else the API rejects at startup ([`check-config`](#configuration-check))
**before either EF bundle**.
Do not bypass that wrapper when upgrading.

**Stop every API and worker process on every host/replica and take a private,
verified backup first.** This is not a rolling upgrade. This rebased delivery
also includes the breaking OrderIdentity change above: a v0.2.0 database with
imported orders/fills/links must be recreated; these identity migrations do not
supply an order backfill.

Identity's `20261017155708_InitialIdentity` uses its own schema/history. The
journal bundle applies `20261016174509_FundingPayments`,
`20261017091636_OrderIdentity` and `20261017180000_NotificationHub` after
v0.2.0's migrations, followed in order by:

| Journal migration | Effect |
| --- | --- |
| `20261018100000_ServerEventSubscriptions` | Server-wide subscription registrations, separate per-owner progress. Renamed from the unshipped `20261017120000_ServerEventSubscriptions`. |
| `20261018110000_ServerMonitorState` | Copies MAX venue deadlines, creates empty per-deployment monitor heartbeats, drops `monitor_heartbeats` and `monitor_venue_budgets`. Renamed from the unshipped `20261017193000_ServerMonitorState`. |
| `20261018120000_ServerNotificationState` | Creates **empty** `server_notification_heartbeats` keyed by deployment and **drops/replaces** `notification_heartbeats`. Owner liveness is not copied; the notifications worker must complete a productive pass. |

Do not rename applied migration-history rows or run old and new hosts together.
Recreate disposable databases that applied the old development IDs. Rolling back
to an older image requires **restoring the pre-upgrade backup**, not down
migrations. The database role needs database `CREATE` privilege.

Use the explicit `migrate` service: `check-config`, then **identity bundle, then journal bundle**, then
`identity ensure-owner`, then messaging provisioning. No application host
migrates. Token installs continue unchanged without identity configuration
(`ensure-owner` is a no-op); the identity schema is still migrated. Wallet opt-in
also needs the existing owner GUID, allowed HTTPS origin and explicit operator
wallet binding above. Back up both schemas together with the evidence and key
ring. Publishing v0.3.0 does not deploy or migrate any installation.

### From v0.1.3 to v0.2.0 (the account monitor)

This upgrade adds two services and new required settings. Its migrations sort
after v0.1.3's `PlayDirection`, so an older installation applies both in one
migration run. Before it:

- Add `RABBITMQ_USER` and `RABBITMQ_PASSWORD` (URL-safe) to `.env`, and keep
  `Vessel__Auth__OwnerId` set: Token mode uses it for the fixed journal; Wallet mode validates
  message owners through the identity directory. Optional: `VESSEL_RABBITMQ_MANAGEMENT_BIND`,
  `VESSEL_MONITOR_*`, `RABBITMQ_APP_USER`/`RABBITMQ_APP_PASSWORD`.
- Messaging settings are `Vessel__Messaging__*` (for example
  `Vessel__Messaging__RabbitMqUri`, which Compose builds for you).
- Migrations `20261016110000_VesselEvents`, `20261016110100_AccountMonitor`,
  `20261016110200_MessagingDeployments`, `20261016110300_PlayDiscrepancies` and
  `20261016110400_PlayDiscrepancyUnverifiable` add the event log, subscriptions
  and receipts, monitor state, the deployment registrations and discrepancies.
- `migrate` now also runs `provision-messaging` against the new `rabbitmq`
  service, which must be healthy first; then `api` and the new `worker` start.
- The restore procedure gains the mandatory `rotate-event-epoch` step below.

A worker stopped during a run loses nothing: runs are idempotent and the next
run repeats the work.

### From v0.1.2 to v0.1.3

This upgrade includes migration `20261016104756_PlayDirection`, which adds a
`Direction` column to saved Plays, fills it from each Play's plan and adds two
list indexes. After the migration, older API images can no longer save new
Plays, because they do not write the new column; roll back by restoring the
backup, not by starting an older image. Storage, credentials and Compose files
are unchanged.

### From v0.1.1 to v0.1.2

There is no migration. With no storage settings the API keeps its original
local evidence folder, but the example `compose.yaml` now selects private
RustFS. If you take the new file and keep images locally, add
`-f compose.storage-local.yaml` to every Compose command; without it the stack
uses RustFS, where your existing images are not present. To move them to S3,
follow [Copy existing local images to S3](#copy-existing-local-images-to-s3)
first. Do not use the S3 default with an API image older than v0.1.2. The
PostgreSQL health check now probes TCP, so first-time starts no longer let the
migration service connect before the database is ready.

### From v0.1.0 to v0.1.1

This upgrade includes migration `20261013190344_DiaryCompletion`, which adds
manual-execution records and correction history, retrospective Play provenance,
and structured review with amendment history.

Venue and architecture changes introduce no additional migration. The new
Lighter · Robinhood venue uses its own accounts and read-only tokens; existing
Lighter accounts and tokens remain separate. Cross-venue supported-stablecoin
totals use nominal 1:1 values, with no FX or depeg valuation.

### Upgrade procedure

The operator command `deploy/vessel` (copy it into the operator directory with
the other deploy files; Python 3, standard library only) reads the same Compose
configuration as bare `docker compose` commands, including `COMPOSE_FILE` and
`COMPOSE_PROFILES` from `.env`; repeat `-f`/`--profile` options after the
subcommand only if you pass them to Compose too. It reads the `migrate` service
through its profile by itself, so never pass `--profile migrate`. Use this release's deploy
files, including `vessel`, with the target version. Its read-only commands
change nothing and print no `.env` values:

```sh
./vessel status                 # versions, every service incl. paper/notifications workers, migrations, disk, last backup
./vessel preflight --to 0.4.4   # checks for a backup and an upgrade; exits non-zero when one fails
```

Its changing commands print their plan and change nothing without `--yes`.
Each first stops every writer, which is every running container of the project
except PostgreSQL and RustFS (and a RabbitMQ left by 0.4.2): API, `worker`, `worker-notifications`,
`worker-paper`, any other worker service, web and TLS. It cannot see replicas on
other Docker hosts; stop those yourself. This is never a rolling upgrade.

```sh
./vessel upgrade --to 0.4.4 --yes   # backup, VESSEL_VERSION in .env, explicit migrate, post-steps, start what ran
./vessel rollback --yes --keep-active <operator-guid>   # pre-upgrade backup and previous version, in place
```

`upgrade` always takes a new pre-upgrade backup (see [Backups](#backups)) and
stops, restarting the old version, if that fails. It changes only the
`VESSEL_VERSION` line of `.env`, runs the `migrate` service and the release
manifests' post-steps, then starts what was running and waits for health.
`--manifest FILE` uses that manifest instead of the image's. From v0.4.3 on,
a target image whose manifests cannot be read, or that has none for the target
itself, stops the upgrade before any writer stops. A target before v0.4.3 has
no manifests and runs none, so run that release's steps from its section
above. If a step fails, the hosts stay stopped and the command
prints the `rollback` to run. `rollback` first backs up the current state,
then restores the pre-upgrade backup and the previous `VESSEL_VERSION` as in
[Isolated restore](#isolated-restore), including identity reset and
`rotate-event-epoch`. Images a digest pins, not `VESSEL_VERSION`, are refused.
The plan a command prints without `--yes` is also its manual procedure.

Never use `docker compose restart` to upgrade or apply migrations: migrations run
only through the explicit `migrate` service, never at API startup, and failed
migrations block API startup; inspect the migration logs before proceeding.

A plain `docker compose pull && docker compose up -d` after changing
`VESSEL_VERSION` by hand does not migrate either: since issue #180 `up` never
runs `migrate`, so nothing touches the database without the backup `upgrade`
takes first. The new API then stays unready, its workers refuse to start (the
schema is behind the image) and web does not start. To recover, put the
previous `VESSEL_VERSION` back in `.env`, run `docker compose up -d` (the old
image matches the unchanged schema), then `./vessel upgrade --to X.Y.Z`.
An application downgrade does not roll back the database: restore the
pre-upgrade backup (`rollback`). An older API or worker image refuses a schema
that has migrations it does not know: the API stays unready and each worker
exits at start, both logging the unknown migration IDs (see
[Logs and troubleshooting](#logs-and-troubleshooting)).

## Backups

`./vessel backup --yes` stops every writer, writes a new
`backups/vessel-<UTC time>/` directory (mode 700, never overwritten) with
`vessel.dump` (both schemas), the RustFS or local evidence archive, SHA-256
sums in `manifest.json`, and starts again what was running. Keep backups
private and test restores in an isolated installation.

What it does not include, back up separately:

- The credential ring, with restricted permissions and a separate protected
  destination. Do not put the keys inside the database or evidence archive.
- The owner GUID, `.env` and operator settings, privately.
- An external S3 bucket (`compose.storage-external.yaml`): use the provider's
  backup.

PostgreSQL 18 stores its data below the named volume mounted at
`/var/lib/postgresql`. Do not copy a live data directory as a substitute for
`pg_dump`. RustFS uses the named `objects` volume at `/data`, owned by UID
10001; the backup archives the **entire** stopped volume, including RustFS
metadata, so initially restore it with the same RustFS version. It is not a
directory of original images; use the S3 API for cross-provider copies. Restore
it, the database and the same key ring into a disposable deployment before
relying on the procedure. The local release verification exercises the restore
below with synthetic records and evidence, and an upgrade from the previous
release through `./vessel upgrade`.

## Isolated restore

Use a new private operator directory, a unique project name and **fresh** named
volumes, not an existing installation. Copy the deploy files and create a private
`.env` with a new database password, the **same** `Vessel__Auth__OwnerId`, and the
saved operator settings. Select the image
version that produced the backup first. Bind web to an unused loopback port and
choose an unused subnet and pinned service IPs. Do not start web, API or worker yet.
Subscribers recover unsettled retained events from PostgreSQL through catch-up.

With a backup made by `./vessel backup` or `upgrade`, run
`./vessel restore --from /private/backups/vessel-<time> --yes [--keep-active <guid>]`
in that new directory. It refuses a project that has any container or volume,
another image version or another storage mode, then restores the database and
evidence, runs `identity reset-after-restore` and `rotate-event-epoch`, and
leaves every host stopped for the reconciliation below. `--start` also runs
`migrate` and starts the hosts, for when nothing needs reconciling. The manual
steps follow, for a backup the script did not make.

The examples use the default mode; add every applicable `-f` overlay to each
command. `-p vessel-restore-check` must never name the live project.

```sh
umask 077
# Verify this project does not already exist before creating any volumes.
docker compose -p vessel-restore-check ps -a
docker compose -p vessel-restore-check up -d --wait postgres
# The fresh database is empty. -Fc dumps require pg_restore, not psql.
docker compose -p vessel-restore-check exec -T postgres \
  pg_restore -U vessel -d vessel --no-owner --no-privileges --exit-on-error \
  < /private/backups/vessel.dump
# For a plain SQL dump instead, use:
# docker compose -p vessel-restore-check exec -T postgres \
#   psql -U vessel -d vessel -v ON_ERROR_STOP=1 < /private/backups/vessel.sql

# Extract only your trusted RustFS archive before RustFS/API start.
docker compose -p vessel-restore-check run --rm --no-deps -T \
  --user 0 --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER \
  --entrypoint sh rustfs -c \
  'tar -xzf - -C /data && chown -R 10001:10001 /data' \
  < /private/backups/objects.tar.gz
```

For a local-folder backup, include `compose.storage-local.yaml`, restore
`evidence.tar.gz` using service `api`, path `/var/lib/vessel/evidence` and UID/GID
`1654:1654` instead, with the same `--user 0` and `--cap-add` options. Never extract a
RustFS archive into the API's evidence root.

Place the original credential ring in a separate mode-700 secret directory,
not the operator directory, database or evidence archive. Preserve every original
key ID and byte, including retired keys needed by retained credentials. On rootful
Docker set the file owner to `1654:1654` and mode to `0600`; apply the mapped UID
for rootless/user-namespace deployments. Use a regular, non-symlink file. Set
`VESSEL_CREDENTIAL_KEYS_FILE` to that absolute path and include
`compose.credentials.yaml` on subsequent commands. Generating a new ring cannot
decrypt the restored credentials.

```sh
# Mandatory BEFORE any API/worker/provisioning host starts.
# Keep ONLY an independently confirmed reconciliation operator active (optional).
# All commands need the same TLS/storage overlays (COMPOSE_FILE).
docker compose \
  -p vessel-restore-check run --rm --no-deps --entrypoint dotnet migrate \
  /app/Vessel.Api.dll identity reset-after-restore --keep-active <confirmed-operator-guid>
# Without --keep-active, every user is suspended. Reset revokes all sessions,
# challenges, pending registrations and usable invitations, and prints a review table.
# Compare it against trusted POST-backup records; reapply unbind-wallet, suspend,
# demote, then identity restore --user ONLY for confirmed current users.
# Users/wallets that cannot be confirmed remain suspended. Never blindly restore all.
# Mandatory after every restore and before any host starts: browser cursors from
# before the restore must reset, even once the restored stream reaches their sequence.
docker compose -p vessel-restore-check run --rm --no-deps --entrypoint dotnet migrate \
  /app/Vessel.Api.dll rotate-event-epoch
# This is the explicit migration and provisioning step after restoring, not API startup.
docker compose -p vessel-restore-check run --rm migrate
docker compose -p vessel-restore-check up -d
docker compose -p vessel-restore-check ps -a
curl --fail http://127.0.0.1:YOUR_UNUSED_PORT/health/live
curl --fail http://127.0.0.1:YOUR_UNUSED_PORT/health/ready
```

With TLS, use the restored installation's **own hostname** and HTTPS health
URLs instead of the default loopback HTTP probes above. Before provision/start,
compare every reset-table user/role/status/wallet against independently trusted
post-backup records. Reapply removals (`identity unbind-wallet --wallet <guid>`),
suspensions and demotions; only then `identity restore --user <guid>` for confirmed
current users. If a removed address is the last wallet, keep the user suspended
until a trusted replacement can be bound before removal. `--keep-active` never
reactivates an already suspended user. Do not restore all users to bypass the
readiness warning; unconfirmed users stay suspended. Rotate the event epoch
before any hosts start, even when identity reset has already revoked sessions.

**Trusted post-backup records** are independently retained, dated evidence of
changes after the backup, not facts recovered from that same old database:
the private operator command/output log, plus out-of-band confirmation of
self-service wallet links/removals and other identity changes from the affected
person through a previously trusted channel. Do not trust a restored session
or an unverified message from the wallet being checked. The operator using
`--keep-active` must check **their own wallets and role first**, before relying
on that exception. Wallets linked after the backup are absent from the restore
and must be re-linked after confirmed recovery. Keep uncertain users suspended.

Sign in through the UI with a confirmed EOA. Check
that portfolios/accounts and saved Plays are visible under the unchanged owner,
that an original evidence image and its markup open, and that credential metadata
reports configured storage. Readiness confirms database connectivity/migrations,
not decryption or venue access. To test decryption without exposing tokens, use
an isolated stub venue or the approved read-only refresh against the real venue;
do not print ciphertext, keys or plaintext. The local release check tests ring
placement/startup and exact backup bytes, not a real Lighter token refresh.

After the check, remove **only the disposable project** and its volumes:

```sh
docker compose -p vessel-restore-check down -v
```

## Local release verification

From a source checkout, the scripted check builds throwaway amd64 images and
uses its own temp operator directory, unique project/unused subnet, free loopback ports
and a synthetic owner with a publicly known synthetic EOA that must never hold funds.
It never reads the repository `.env`, uses the owner's database, pushes images or
calls a registry login. Public image pulls are needed. Its signer needs
`@noble/curves` and `@noble/hashes` in an external directory, never the app's
packages (the Release workflow installs them the same way):

```sh
# Once, outside any repository:
pnpm --dir /absolute/tools add @noble/curves@2.4.0 @noble/hashes@2.4.0
export NOBLE_MODULE_DIR=/absolute/tools/node_modules
python3 scripts/verify-release.py
# Retained local-folder deployment and restore:
python3 scripts/verify-release.py --storage local
# Isolated RustFS/PostgreSQL protocol and CLI check (no app image build):
python3 scripts/verify-evidence-storage.py
# Optional production browser CSP check, using an already available Playwright:
python3 scripts/verify-release.py --browser-module /absolute/path/to/playwright
# When Playwright's default browser is unavailable, set CHROMIUM_PATH to a
# compatible installed Chromium executable before invoking the same check.
```

It binds the operator wallet, signs in through the API and checks strict host
cookies, guarded writes and that no bearer value authenticates. It checks the
internal-CA TLS mode and the default plain-HTTP web (behind an operator's own
HTTPS proxy, with the same public origin and session), spoofed scheme/address handling,
compression, headers, unbuffered SSE via a local fixture, upload limits, unpublished
web in TLS mode and a fresh-volume restore. First, in a separate project with the
paper worker, it runs the previous published release (pulled from Docker Hub),
seeds synthetic data and upgrades it with `./vessel upgrade --to` the images
under check, which must back up first, stop and restart every host, apply
exactly the migrations the upgrade manifests list, run their post-steps and keep
the data. It checks that every running service has
capped logs, `no-new-privileges`, no capabilities beyond those listed above and a
read-only root, and that web and the TLS proxy are healthy; that a journal schema
with a migration the image does not know makes the API unready (with the reason in
its log only) and a worker refuse to start; and that a worker whose heartbeat cannot
advance exits with code 3 after its two-minute test limit (about three minutes of
the run). For delivery it sets
`Vessel__Messaging__Verification=true` on `migrate` and runs the `verification`
subscription in a separate `verifier` worker (deployment `verification`), leaving
the monitor worker's configuration as shipped: receipts prove live delivery through
PostgreSQL notifications at under 2 seconds at the 95th percentile (measured over 20
events from detection to settled receipt), delivery after the verifier's listening
connection is killed, catch-up after the Notification Hub and the verifier were
stopped, and delivery after a restore; the subscription is deregistered at the end.
The stack runs no broker, and each worker holds one listening connection. The
upgrade check starts the previous release from its own deploy files (RabbitMQ
included up to 0.4.2), switches to this release's files, checks that `./vessel
upgrade` leaves the retired broker running, removes it and its volume, and then
proves broker-free delivery on the upgraded hosts. The fixture replaces only the upstream
for its nginx transport test, not production code. Cleanup runs on success/failure.
The browser check uses synthetic API data and intercepts chart market reads, with
no real venue call. Run frontend/.NET checks separately as in `docs/development.md`.

### Wallet acceptance checks

Wallet sign-in is the only sign-in, but §10 is **not signed off**. Keep
registration `Closed` until both-browser writes and the owner real-wallet/
non-mainnet EOA check pass and are recorded in `multi-user-state.md`.
The Release workflow runs the packaged wallet check without browsers. The
browser check is a **manual pre-release step**, not a CI guarantee.

Synthetic packaged HTTPS check (external signer dependencies, never app packages):

```sh
# In an external tools directory; never use a real key or venue credential.
pnpm --dir /absolute/tools add playwright@1.58.2 @noble/curves@2.4.0 @noble/hashes@2.4.0
PLAYWRIGHT_SKIP_BROWSER_GC=1 pnpm --dir /absolute/tools exec playwright install chromium firefox
NOBLE_MODULE_DIR=/absolute/tools/node_modules \
  python3 scripts/verify-release.py \
  --browser-module /absolute/tools/node_modules/playwright
```

On this rootless host, Firefox runs through the official matching Playwright
server image on the disposable project's network; only its server port is
published on loopback. Pull once, then run this exact manual pre-release check:

```sh
docker pull mcr.microsoft.com/playwright:v1.58.2-noble
export NOBLE_MODULE_DIR=/tmp/vessel-pw/node_modules
export CHROMIUM_PATH=$HOME/.cache/ms-playwright/chromium_headless_shell-1243/chrome-headless-shell-linux64/chrome-headless-shell
python3 scripts/verify-release.py \
  --browser-module /tmp/vessel-pw/node_modules/playwright \
  --wallet-browsers chromium,firefox \
  --wallet-browser-image mcr.microsoft.com/playwright:v1.58.2-noble
```

`--wallet-browser-image` requires `--browser-module` and a
pre-pulled image (`docker image inspect` runs before builds). The external
client and image must both use Playwright 1.58.2. The read-only tools mount and
single public forwarder file never expose `.env` or credential keys.
Firefox connects to `https://localhost:<isolated-port>` via the in-container
loopback forwarder to `tls:443`, preserving the Origin and `__Host-` cookie
host. Only Firefox receives the random-path loopback `ws:` endpoint; caller
endpoints are stripped. `ignoreHTTPSErrors` permits Caddy's isolated internal
CA, but Secure/host-only binding and session cookie assertions stay mandatory.
The browser server is removed even on failure and before Compose teardown;
the pre-pulled image is retained for reuse.

The check uses its isolated TLS overlay, both EF bundles, `ensure-owner`,
synthetic EOA binding, readiness (503 `no-operator-wallet` until bound), real API sign-in,
strict host cookies, guarded writes, sign-out and an older-database restore
whose backup **precedes session revocation**. The reset must prevent that session
from authenticating again. With `--browser-module`, it runs
`release-browser-smoke.cjs` (CSP, signed in as the operator), then seeds an
invitation and runs `wallet-browser-smoke.cjs` in Chromium and Firefox, using an EIP-6963
provider bridged to a Node noble signer. `--wallet-browsers chromium` selects a
partial check explicitly; it never counts Firefox as passed. A browser launch
failure fails the command and still cleans up the isolated Compose stack.
The smoke covers invitation registration, shell, POST/PATCH/bodyless DELETE,
multipart evidence, step-up linking, independent users and owner-only notification
delivery/popups (with a foreign-owner read denied), server-side stream
revocation (15 s + 5 s margin) and frontend sign-out. It blocks external calls.

The remaining **human compatibility check** is not replaceable by synthetic
signatures: on an isolated HTTPS installation, use a real browser-wallet EOA
with no funds required, switch the wallet to a non-mainnet network, choose it
in Vessel and inspect the displayed message (correct origin/URI, Chain ID 1,
nonce and expiry), sign without a network switch, redeem a private invitation
if needed and reach the shell. Repeat sign-out/sign-in and link a recovery EOA
through step-up. Confirm there is no transaction, approval, gas or private-key
request. Record wallet/version, browser/version, connected network, date and
outcome in the state checklist. Never put the signature, invitation or session
cookie in that record.

### Full-stack end-to-end test

```sh
python3 scripts/e2e-full-stack.py               # build images, run, clean up
python3 scripts/e2e-full-stack.py --skip-build  # reuse vessel-e2e:api/web from a --keep run
python3 scripts/e2e-full-stack.py --keep        # leave the stack, temp directory and images for inspection
```

It builds the API and web images as `vessel-e2e:api`/`vessel-e2e:web` and runs the
real Compose stack (PostgreSQL, RustFS, migrate, API, monitor and notifications workers, a `verifier` worker for the `verification`
subscription and web behind the Caddy TLS overlay with `tls internal`) on its own
project, unused subnet and loopback ports, with generated secrets and a synthetic
owner. The owner signs in with a publicly known synthetic EOA (signer index 1,
never funded) bound by `identity bind-wallet`; the signer runs in the pinned
Playwright image with `@noble` from `NOBLE_MODULE_DIR` or a run-owned install.
Only Docker and Python are needed on the
host: the fake venue's certificates are generated inside its pinned Python image. `scripts/e2e/fake_venue.py` is a
deterministic Hyperliquid info-API fake on the Compose network. It serves TLS from
a throwaway CA that only the API and worker containers trust (`SSL_CERT_FILE`), so
the production `https`/`wss` host rules stay unchanged, and a loopback-only control
port lets the harness place, fill and cancel orders, list markets and gate or fail
reads between steps. The scenario drives the public API, the SSE stream through
nginx and a Playwright browser that runs in the pinned
`mcr.microsoft.com/playwright:v1.63.0-noble` image. `playwright-core` 1.63 is
installed there with the repository's pinned pnpm (Corepack) into a temporary
Docker volume, so only Docker and Python are needed; `--playwright-module` can
point at an existing host package instead. The scenario covers
explicit provisioning and insert-only registration for both subscriptions,
notification topology and per-deployment health, Refresh, automatic linking by a Check,
fills opening and closing Plays, confirmed and dismissed discrepancies, closed-Play
watches, orphaned entries, omitted executions, killed listening connections and a
stopped subscriber recovered by catch-up, a worker killed mid-read with a second replica recovering after the lease,
a disabled account with a pending Check, admin receipt retry, retention, and
backup/restore with an epoch rotation that resets an old SSE cursor. It sets the
shortest allowed interval, protection grace, lifetimes and retention (one minute,
zero, one hour and one day) and a 15-second manual cooldown (zero is allowed, but a
nonzero cooldown is needed to exercise the countdown and 429 responses) and
shifts three timestamps in the synthetic database instead of waiting an hour or
a day; the fixed five-minute lease is waited out. A run takes about twenty minutes
and prints a pass/fail table; it exits non-zero on any failure. Screenshots and
redacted logs go to a new temp artifacts directory (`--artifacts` to choose).
It never reads the repository `.env`, uses the owner's database or pushes images.

## Logs and troubleshooting

```sh
docker compose ps -a
docker compose logs --tail=100 api web
curl --fail http://127.0.0.1:8080/health/ready
```

`migrate` runs only through `run --rm` (or `./vessel`), which prints its output
in that terminal and removes the container, so its output is not in `logs`.

- A worker that `docker compose ps` shows restarting, with exit code 3 and the log
  line `The monitor loop made no progress for …` (or `notifications`/`paper`), was
  stopped by its own watchdog and restarted. Look at the lines before it, and at
  database reachability. Exit code 1 with `Vessel worker refused to start.` is the
  schema check below; exit code 1 with `could not start (…)` is configuration or
  migrations.
- `The notification listener lost its PostgreSQL connection (…); reconnecting in …`
  at Warning: a worker's listening connection dropped. It reconnects by itself;
  delivery meanwhile falls back to catch-up (about a minute). Repeated lines mean
  PostgreSQL is unreachable or a transaction-pooling proxy sits between them.

Do not publish operator `.env`, `docker inspect`, `docker compose config`, request
bodies or full environment dumps; they can contain secrets. The API logs safe
failure categories, not raw dependency details.

- `/health/live` only proves the API process responds.
- `/health/ready` returns 200 when PostgreSQL is reachable and the journal and
  identity schemas hold exactly the migrations of this image: none pending and none
  unknown to it. A 503 reveals no database details; the API log says why, once per
  change: `Not ready: The journal schema is behind this image: … Run the explicit
  migrate step.` (warning) or `Not ready: The journal schema is newer than this
  image: it has applied migration(s) this image does not know (…)` (error). The
  second means an older image was started on a database that a newer image
  migrated, such as an image rollback without a restore: start the newer image
  again or restore the pre-upgrade backup. Every worker runs the same check once
  at start and refuses to start with `Vessel worker refused to start. …` and the
  same reason, exit code 1. It does not verify venue or object-store access.
  Right after start it answers 503 `warming-up` while a read-only warm-up prepares the
  sign-in and first-page reads, for at most `Vessel__Startup__Warmup__Timeout`
  (default `00:00:30`, at most `00:01:00` so it ends inside the healthcheck
  budget); a failed or slow warm-up never stops the API.
  `Vessel__Startup__Warmup__Enabled=false` turns it off.
- If API does not start, check `VESSEL_IDENTITY_ORIGIN` (HTTPS), the owner GUID, a leftover `Vessel__Auth__Token`, migration
  exit status, database health and optional key-file mode/readability.
- If Lighter reports insecure transport, check HTTPS and trusted proxy addresses.
  Do not switch production to Development to bypass the guard.
- If web returns 502, check API health and `VESSEL_API_UPSTREAM`.
- Uploads allow a 10 MiB image plus 64 KiB multipart overhead. Match this limit in
  the external proxy. API independently validates image size, type and ownership.
- If a different non-Docker deployment mounts an existing evidence directory,
  ensure UID 1654 can write it. Docker initializes a fresh named volume with the
  image directory's ownership.
- For S3 failures, check `storage-init` exit status, RustFS health, bucket name
  and server-only credentials without printing them. Confirm an authenticated
  upload/read, not just API readiness. Missing bucket/access/outage errors do not
  fall back to local files.

## Build locally from source

From the repository root, with no populated secret files in the build context:

```sh
REVISION=$(git rev-parse HEAD)
docker build --platform linux/amd64 -f backend/Dockerfile \
  --build-arg VERSION=0.4.4 --build-arg REVISION="$REVISION" \
  -t skorcius/vessel:api-0.4.4 .
docker build --platform linux/amd64 -f frontend/Dockerfile \
  --build-arg VERSION=0.4.4 --build-arg REVISION="$REVISION" \
  -t skorcius/vessel:web-0.4.4 .
```

The API build pins SDK `10.0.302` to match the repository's `global.json`. The
moving `sdk:10.0` tag can contain a different feature band that the SDK pin rejects.
It uses locked NuGet
restore and local EF tool manifest. It includes the migration bundle in the same
runtime image. The web build uses Node 24, Corepack, the pinned pnpm and frozen
workspace lockfile. Neither build needs the database, sign-in settings or key ring.
The root `.dockerignore` applies to both builds. Hashed assets are immutable for
one year; `index.html` and SPA fallbacks use `no-cache`. API data remains
`no-store`, and SSE proxy buffering is off.
