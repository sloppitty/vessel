# LAN development preview (October 2026)

Archived from `docs/development.md` in December 2026. This is a dated record of
one host's preview service, firewall rule and checks; nothing here is current
setup guidance. For running Vessel on a LAN today use `pnpm dev:lan` (see
[Application development](../development.md)).


October 1, 2026: the owner requested the actual frontend/backend preview on the LAN and explicitly requested a development-only authentication token.

October 25, 2026: Token sign-in was removed. The preview now needs a wallet bound to its owner (`pnpm dev:identity bind-wallet …` with the preview's environment), and `pnpm dev:lan` allows sign-in from `http://10.1.0.219:5180`. `.env.lan-preview` must not set `Vessel__Auth__Token`; the API refuses to start while it is set.

- Application URL: **http://10.1.0.219:5180/**
- Frontend listener: `10.1.0.219:5180`, not all interfaces.
- API listener remains `127.0.0.1:5080`; the frontend's same-origin `/api` and `/health` proxy reaches it.
- PostgreSQL remains loopback-only at `127.0.0.1:55432`.
- User service: `vessel-lan-preview.service`.
- A subnet-specific NixOS firewall rule allows TCP 5180 on `ens18` from `10.1.0.0/24` to `10.1.0.219`.

The preview's private settings live in ignored `.env.lan-preview`, mode 600. They are used only by the server processes, not compiled into the frontend or copied into documentation. The development token the owner received on October 1 no longer signs anyone in, and that exception never authorized further secret disclosure.

The preview is HTTP development access, not a production deployment. Whoever controls the bound wallet can use this development workspace. Do not reuse the preview's settings for production or expose this service to the internet.

```sh
systemctl --user status vessel-lan-preview.service
systemctl --user restart vessel-lan-preview.service
systemctl --user stop vessel-lan-preview.service
```

The service is transient and is not configured to return after a host reboot. The firewall rule also disappears after a firewall reload/reboot. Stopping the service does not delete the database volume.

To recreate the service on this machine after it is unloaded, retain the private preview environment file containing `Vessel_DEV_HOST=10.1.0.219`, and a `PATH` containing the user-installed pnpm shim:

```sh
systemd-run --user --unit=vessel-lan-preview \
  --description='Vessel actual app LAN development preview' \
  --property=WorkingDirectory=/home/ops/projects/vessel \
  --property=EnvironmentFile=/home/ops/projects/vessel/.env.lan-preview \
  --property=Restart=on-failure --property=RestartSec=3 \
  --property=TimeoutStopSec=35 \
  -- "$(command -v python3)" /home/ops/projects/vessel/scripts/dev.py lan
```

`pnpm dev:lan` uses the same runner but requires an explicit private `Vessel_DEV_HOST` in its process environment. The default `pnpm dev` remains loopback-only. A systemd user manager may not inherit the interactive shell's `~/.local/bin`; without the preview file's explicit `PATH`, pnpm is not found.

Check or add only this rule:

```sh
sudo iptables -C nixos-fw \
  -i ens18 -s 10.1.0.0/24 -d 10.1.0.219/32 -p tcp --dport 5180 \
  -m comment --comment vessel-app-lan-preview -j nixos-fw-accept ||
sudo iptables -I nixos-fw 1 \
  -i ens18 -s 10.1.0.0/24 -d 10.1.0.219/32 -p tcp --dport 5180 \
  -m comment --comment vessel-app-lan-preview -j nixos-fw-accept
```

To remove it, use the same match with `iptables -D nixos-fw`. This does not change the separate prototype rule on port 5173.

Verification included actual LAN page/liveness HTTP 200, missing/wrong bearer API 401, authenticated system/overview with mounted database 200, and a real T3 browser login into the Overview without synthetic responses. No wallet refresh or order request was made.

## October 5 SL/TP frontend comparison preview

The original `10.1.0.219:5180` frontend still served an October 4 revision when checked on October 5. The current agent host (`10.1.0.230`) has no authorized SSH access to update that service.

An additional transient user service, `vessel-sl-tp-preview.service`, serves the latest-main frontend plus the SL/TP display correction at **`http://10.1.0.230:5180/`** from the `t3code-dcce987b` worktree. Its server-only `VESSEL_API_TARGET=http://10.1.0.219:5180` forwards protected API requests through the existing preview. It was used with the API token, which no longer exists, and has not been checked with wallet sign-in; no token, database configuration or private environment was copied. Stop it with `systemctl --user stop vessel-sl-tp-preview.service`.

This is a frontend comparison preview, **not an upgrade of the original backend**. Newer API capabilities such as sizing suggestions still require updating and migrating the original backend with authorized access. The database, original service and firewall were left unchanged. SL/TP controls were browser-verified separately with a disposable, clearly labeled fixture that made no account/API requests.
