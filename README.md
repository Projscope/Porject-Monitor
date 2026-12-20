# Project Monitor

A self-hosted monitor for the web projects you run: register a project once, it discovers the pages, checks them on a schedule, keeps latency history, and opens incidents with evidence when something breaks.

One ASP.NET Core 10 app (Razor Pages + one background worker) and one PostgreSQL 16 database, deployed as two Docker Compose containers. No Node, no message broker, no cloud account. The full specification is in [docs/project-monitor-spec.md](docs/project-monitor-spec.md); operations are in [docs/runbook.md](docs/runbook.md).

## Status: slices 1–3

- **Slice 1:** registration → discovery → checks → history → incidents → recovery, the Overview / Pages / Incidents screens, sign-in with escalating lockout, and "Check now".
- **Slice 2:** notification channels. Web Push to installed phones and desktops (PWA, VAPID keys generated on first start), two-way Telegram (long polling) and Slack (Socket Mode) with Acknowledge / Mute 1h buttons, `/status`, messages edited in place, a chat allow-list, per-project routes, and reminders for unacknowledged incidents. Set up under *Settings → Channels* and each project's *Integrations*.
- **Slice 3:** AI access. A read-only JSON API at `/api/v1` (OpenAPI at `/api/v1/openapi.json`) and an MCP server at `/mcp`. They share the same seven operations and return identical results, which match the dashboard. Named, expiring, revocable tokens are limited to chosen projects and scopes (*Settings → AI access*). Requests are rate-limited and audited, and invalid tokens trigger an escalating lockout. See [docs/ai-access.md](docs/ai-access.md).
- **Not yet:** the weekly digest content (the flag is stored) and the other modules (DNS/TLS, integrity, jobs and deployments, search metrics, dependencies, exposure, browser journeys).

## Quick start (Docker)

```sh
cp .env.example .env            # set POSTGRES_PASSWORD
docker compose up -d --build
# open http://localhost:8080 and create the administrator
```

Local demonstration with a fixture site to monitor and a labelled demo project:

```sh
DEMO_SEED=true docker compose --profile fixture up -d --build
# register a project with base URL http://fixture/ and tick "private network"
```

## Development (no Docker)

Requires the .NET 10 SDK and a PostgreSQL 16 server. `appsettings.Development.json` points at `localhost:55432`:

```sh
dotnet tool restore
dotnet run --project src/ProjectMonitor --launch-profile http     # http://localhost:5249
dotnet test                                                       # unit tests; PostgreSQL tests need PM_TEST_PG or Docker
```

New migration: `dotnet ef migrations add <Name> --project src/ProjectMonitor --output-dir Core/Data/Migrations`.

## Layout

```
src/ProjectMonitor/
  Core/            projects, access, scheduling (MonitoringWorker), incidents, notifications, security, data
  Features/
    PageMonitoring/  discovery, probing, stats queries, page lifecycle (owns schema page_monitoring)
  Pages/           Razor Pages (thin; call feature services)
  Web/             layout helpers, SVG chart, small JSON endpoints
  Demo/            labelled demo seeder
tests/ProjectMonitor.Tests/
deploy/fixture-site/   static site used by tests and the demo
```

## Versions and licences

| Component | Version | Licence |
|---|---|---|
| .NET / ASP.NET Core | 10.0 (LTS, supported to Nov 2028) | MIT |
| EF Core + Npgsql provider | 10.0.16 / 10.0.4 | MIT / PostgreSQL |
| PostgreSQL | 16 (supported to Nov 2028) | PostgreSQL |
| MCP C# SDK (ModelContextProtocol.AspNetCore) | 2.5.0 | Apache-2.0 |
| Microsoft.AspNetCore.OpenApi | 10.0.16 | MIT |
| Tests: xUnit, Testcontainers | 2.9 / 4.17 | Apache-2.0 / MIT |

No paid licence or vendor account is needed. Telegram and Slack are optional and use free bot or app tokens that you create; Web Push needs no account but does need HTTPS (see the runbook).
