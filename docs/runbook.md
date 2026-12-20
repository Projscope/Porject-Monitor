# Project Monitor runbook

## What runs

| Container | Role | State |
|---|---|---|
| `app` | Razor Pages dashboard + `MonitoringWorker` (the only component that probes sites) | volume `app-data`: data-protection keys, pre-migration backups |
| `postgres` | PostgreSQL 16, internal network only (no published port) | volume `pg-data` |

**Shared downtime.** The dashboard and the checks run in one process. If the host or the app is down, no checks run and nothing alerts you: missed intervals later show as gaps (lower coverage), never as failures or successes. Use an external dead-man's switch if you need to know about total outages (see *Open decisions* in the spec).

## Start, stop, logs

```sh
docker compose up -d --build
docker compose ps
docker compose logs -f app
docker compose down            # keeps volumes and data
```

## Metric definitions

- **Periods.** A range of N days (7, 14, 30, 60) is `[end − N d, end)`, where end is now truncated to the minute (UTC). The comparison period is the equal-length window just before it.
- **Latency.** Total HTML fetch duration (request start → body read, redirects included) of successful *scheduled* checks. TTFB is time to the final response's headers.
- **Median / p95.** PostgreSQL `percentile_cont` (linear interpolation) over the raw observations of the whole period. Daily values are plotted only, never averaged into period figures.
- **Project trend.** Samples pooled across the comparable cohort (pages with successful samples in both periods); every sample weighs the same.
- **Availability.** Successful scheduled checks ÷ completed scheduled checks. Re-check and manual samples are excluded.
- **Coverage.** Completed scheduled checks ÷ checks expected at the interval in force (from schedule segments). Missed intervals lower coverage.
- **Incidents.** Open after N consecutive failed checks of a page (default 3; scheduled, re-check and manual all count). Network errors to a host share one incident (`unreachable:{host}`); HTTP errors, timeouts and content mismatches are per page.

## Backups

Daily logical backup (cron on the host):

```sh
docker compose exec -T postgres pg_dump -U projectmonitor -Fc projectmonitor > backups/pm-$(date +%F).dump
```

The app also writes `pre-migrate-<time>-<lastMigration>.dump` into the `app-data` volume (`/data/backups`) before applying any pending migration. Startup fails if that backup cannot be written (`Backup__RequirePreMigrationBackup=true` in the image).

### Verify a restore (do this regularly)

```sh
docker run -d --name pm-restore-test -e POSTGRES_PASSWORD=x postgres:16-bookworm
docker cp backups/pm-2026-12-20.dump pm-restore-test:/tmp/pm.dump
docker exec pm-restore-test createdb -U postgres projectmonitor
docker exec pm-restore-test pg_restore -U postgres -d projectmonitor --no-owner /tmp/pm.dump
docker exec pm-restore-test psql -U postgres -d projectmonitor -c "select count(*) from page_monitoring.observations;"
docker rm -f pm-restore-test
```

## Upgrade

1. Take a backup (above).
2. `git pull && docker compose up -d --build`. On start the app writes a pre-migration dump, applies EF Core migrations under EF's migration lock, then serves traffic.
3. Review the schema change beforehand with `dotnet ef migrations script --idempotent --project src/ProjectMonitor`.

Migrations are additive: they never drop history. Never edit an applied migration.

## Roll back

Down-migrations are not run on live data. To roll back a release:

```sh
docker compose stop app
docker compose exec -T postgres dropdb -U projectmonitor projectmonitor
docker compose exec -T postgres createdb -U projectmonitor projectmonitor
docker compose exec -T postgres pg_restore -U projectmonitor -d projectmonitor --no-owner < pre-migrate-....dump
git checkout <previous tag> && docker compose up -d --build app
```

Copy the pre-migration dump out of the volume first: `docker compose cp app:/data/backups ./backups`.

## Security operations

- **Locked out?** 3 failed sign-ins lock the account and the source IP for n × 5 min (n = lockout number, max 24 h). An administrator can unlock under *Security*. If nobody can sign in: `docker compose exec app ./ProjectMonitor unlock <user>`. IP lockouts live in memory and clear on restart.
- **Data-protection keys** persist in `app-data:/data/keys`. They encrypt sign-in cookies **and the stored Telegram/Slack tokens and the Web Push private key**. Back them up with the volume. Losing them signs everyone out, and the channel tokens must be entered again. Web Push keys are then regenerated, so every device must turn push on again.
- **Probes** only contact approved hosts, validate every resolved address and redirect hop, and refuse private/loopback/link-local addresses unless the project enables "private network".
- **Logs** never contain passwords; audit rows record actor, IP, action and outcome.

## Notification channels

All optional; incidents always appear in the dashboard and the inbox. Set `APP_PUBLIC_URL` in `.env` to the address people use, because links in messages point there.

- **Web Push.** No account is needed; the VAPID key pair is created on first start. Browsers allow push only on **HTTPS** (or `localhost`), so put a reverse proxy with a certificate (Caddy, Traefik, nginx) or a tunnel in front of the app. Each person turns it on per device under *Notifications*. On iPhone and iPad, add the dashboard to the home screen first (iOS 16.4 or later). Then route a project to *Web Push* under *Integrations*. Subscriptions the push service reports as expired (404/410) are deleted automatically.
- **Telegram.** Create a bot with @BotFather (`/newbot`) and paste the token under *Settings → Channels*. To alert a group, add the bot to the group. Its chat ID is negative; one way to read it is to forward a group message to @RawDataBot. The app long-polls Telegram, so it needs **no public URL** and no webhook.
- **Slack.** Create an app at api.slack.com. Enable *Socket Mode* (this creates an `xapp-` token with `connections:write`) and *Interactivity*, add the slash command `/status`, give the bot the `chat:write` scope, and install the app. Paste the bot token (`xoxb-`) and the app token under *Settings → Channels*, then invite the app to the channels you route alerts to (`/invite @app`). Socket Mode is outbound only.
- **Who may press buttons.** Chat accounts must be linked to a Project Monitor user under *Settings → Channels*; messages from unlinked accounts are ignored and listed there for linking. Linked users can act only on projects they can see. Chat can do three things: acknowledge, mute for 1 h, and `/status` (answered privately only).
- **Delivery.** Each channel retries on its own: 15 s, 30 s, 1 min … up to 1 h between tries, at most 12 tries. A down or rate-limited channel never delays the others. The *Last delivery* column under *Integrations* shows pending errors.
- **Secrets.** Tokens are write-only in the UI, encrypted at rest, and never written to logs, audit rows or pages. To rotate one, paste the new token (this replaces the old one) or press *Disconnect*.

## AI access

Tokens are created under *Settings → AI access*. Each token is shown once, and only its SHA-256 hash is stored. You can rotate a token (it keeps its ID but gets a new secret) or revoke it there. Connection steps are in [ai-access.md](ai-access.md).

- **Locked out?** Three invalid tokens from one IP block that address for n × 5 min (at most 24 h); the response is 429 with `Retry-After`. Locked addresses are listed under *Settings → AI access* with an *Unlock* button. Requests without any token never count. The counters live in memory, so they also clear on restart.
- **Rate limit:** 60 requests per minute per token (`AI_REQUESTS_PER_MINUTE`).
- **Behind a reverse proxy,** set `REVERSE_PROXY_IP` to the proxy's address. Without it, every request seems to come from the proxy, so one bad client would lock out everyone. `X-Forwarded-For` is trusted only from that address.
- **Audit:** every call records the token ID, client IP, project, operation, outcome and transport (`api` or `mcp`). Failed authentications record the reason; the 401 response itself never says why.

## Resource limits

Compose limits the app to 1 CPU / 512 MB and PostgreSQL to 1 CPU / 1 GB. A project with 25 pages at 5-minute intervals writes about 7,200 observations per day (≈ 870,000 over the 120-day comparable window), which PostgreSQL handles comfortably at these limits.
