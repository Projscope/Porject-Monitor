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
- **Data-protection keys** (cookie encryption) persist in `app-data:/data/keys`. Back them up with the volume; losing them signs everyone out.
- **Probes** only contact approved hosts, validate every resolved address and redirect hop, and refuse private/loopback/link-local addresses unless the project enables "private network".
- **Logs** never contain passwords; audit rows record actor, IP, action and outcome.

## Resource limits

Compose limits the app to 1 CPU / 512 MB and PostgreSQL to 1 CPU / 1 GB. A project with 25 pages at 5-minute intervals writes about 7,200 observations per day (≈ 870,000 over the 120-day comparable window), which PostgreSQL handles comfortably at these limits.
