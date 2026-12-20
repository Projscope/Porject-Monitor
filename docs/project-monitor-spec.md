# Project Monitor — implementation spec

> **Revision 2 (2026-12-20).** Based on the original handoff prompt, kept unchanged in `handoff-extract/project-monitor-prompt.md`. This revision adds the owner's decisions: .NET 10 LTS, EF Core as the single data access and migration approach, an MCP endpoint for AI clients, and Web Push, Telegram and Slack notifications, with two-way Telegram and Slack. Changed or added text is marked **[Rev 2]**. Items not decided yet are listed under *Open decisions* at the end.
>
> **Implementation status (2026-12-20):** built so far:
> - **Slice 1:** the core monitoring loop.
> - **Slice 2:** notification channels: Web Push, two-way Telegram and Slack, routing and reminders. Acceptance scenarios 11 and 12 are automated with fake services.
> - **Slice 3:** AI access: `/api/v1` with OpenAPI, `/mcp` (stateless Streamable HTTP), scoped tokens, the lockout and rate limits (see `docs/ai-access.md`).
>
> Not built yet: weekly digest content, search metrics, exposure data, and the remaining modules. Until those modules exist, `get_search_metrics` and `get_exposure_summary` return `available: false` with a reason.

Build a durable, self-hosted monitoring product for a developer responsible for multiple projects at home and in the office. Register a project once, discover its pages, monitor changes and latency, and surface evidence that helps its owner decide what to fix. Optimize the entire product for few technologies, few upgrades and low operating effort. These architecture decisions apply to the finished product.

## Architecture and deployment

Use one C# solution targeting a supported .NET LTS, one ASP.NET Core application with Razor Pages, one in-process hosted BackgroundService and one PostgreSQL database. Deploy two always-on containers named app and postgres using Docker Compose on Linux Docker Engine. Use server-rendered HTML, CSS and minimal browser JavaScript for interactive latency charts. Avoid a separate frontend build, Node/npm, React, Blazor, separate worker deployment, message broker or mandatory cloud service. Use built-in hosting, configuration, authentication facilities and logging wherever practical. Use one data access approach and one migration mechanism. Document version choices, licences and how to upgrade and roll back. Core features must work without a paid licence, vendor account or API key.

**[Rev 2] Chosen stack.**
- **Runtime:** .NET 10 (LTS) and ASP.NET Core 10 Razor Pages.
- **Data access:** EF Core 10 with the Npgsql provider is the only data access approach. EF Core migrations are the only migration mechanism. Do not add Dapper or another micro-ORM alongside it.
- **Raw SQL through EF Core:** queries LINQ cannot express run through EF Core `FromSql` or keyless entity types, not a second library. This covers PostgreSQL `percentile_cont` for median and p95, and `FOR UPDATE SKIP LOCKED` for claiming leases.
- **Sign-in:** ASP.NET Core Identity with cookie authentication. Passkeys are supported.
- **Charts:** server-rendered SVG with a few lines of JavaScript for tooltips, or one vendored chart file. No npm.

Keep monitoring modules in the application with independent per-project settings. Use a bounded scheduler backed by PostgreSQL, durable due dates, cancellation, timeouts, leases with expiry, idempotent results and recoverable notification delivery. Save timestamps in UTC and display the selected timezone. Gracefully resume on restart, show missed intervals as gaps, and distinguish stale or never-run checks from healthy ones. An optional isolated Playwright runner is the only additional service required for browser journeys. An optional outbound-only private agent can later report local jobs and services.

**[Rev 2]** Besides MonitoringWorker, the process hosts two outbound-only listeners for chat events: a Telegram long-poll loop and a Slack Socket Mode connection. Each starts only when its channel is configured. They schedule no monitoring work: they turn button presses and commands into Core incident actions. MonitoringWorker remains the one scheduling worker. Neither listener needs a public URL or an extra container.

![Two-container deployment](images/architecture.png)

## Modular .NET implementation

Use a modular monolith. Put the Razor Pages, AI API, MonitoringWorker and all built-in modules in the same deployable ProjectMonitor.csproj. A separate test project is fine. In Program.cs use explicit feature registrations such as AddPageMonitoring() and register MonitoringWorker once with AddHostedService. Use ordinary .NET dependency injection. Keep Pages/ and Api/ thin and feature services under Features/. Core/ owns project identity, access, schedule coordination, incident lifecycle and notification delivery.

**[Rev 2]** Core/ also owns:
- **Notification channels** (`Core/Notifications/`): Web Push, Telegram, Slack and the outbox.
- **AI access:** tokens and scopes shared by `/api/v1` and `/mcp`.

`Mcp/` sits beside `Api/` as a thin layer that calls the same feature query services. Use one `ApplicationDbContext`. Each module contributes its own `IEntityTypeConfiguration` classes and maps its tables to its own PostgreSQL schema (for example `page_monitoring`, `dns`, `integrity`), so module ownership is visible in the database.

![One project and its shared services](images/module-boundaries.png)

Implement feature folders for PageMonitoring, DnsCertificates, PageIntegrity, DependencyHealth, CredentialExposure, SearchVisibility and JobMonitoring. Keep optional browser journeys under a feature boundary as well. Each owns its settings, queries, rules, observations and applicable job handlers or ingestion endpoints. Use the common PostgreSQL connection and migration process. Render feature-specific views under Pages/, and invoke the same project-authorized queries from the corresponding AI endpoints. Keep external provider integrations with their owning feature.

![Page Monitoring entry points and ownership](images/page-monitoring.png)

A module registered in code is available for configuration. Persist enablement, thresholds, schedules and connector choices per monitored project. A due job identifies its project, module and check type. Check enablement before dispatch and resolve one handler in a DI scope. Disabling a feature stops future work for that project, preserves history and leaves other projects and checks running. Re-enabling resumes from a new due time. Apply the same project and scope rules to historical reads.

![Project-specific scheduler dispatch](images/worker-dispatch.png)

### Data compatibility when adding a module

Treat each new module as an additive upgrade to a live installation. Prefer module-owned tables keyed to stable project or resource IDs. Preserve existing rows, identifiers, relationships, settings, credentials, historical observations, incident timelines and query semantics. Older rows must remain readable. Display missing new measurements as unavailable. Existing installations must continue operating before the owner configures or enables the new feature.

Use ordered, versioned migrations with one migration runner. Never edit an applied migration, recreate the database on startup, or cascade-delete historical data when disabling a module. Use optional fields or compatible defaults for shared schema extensions. If a data shape must change, first introduce the new shape alongside the old, backfill in resumable batches, verify completeness and switch reads in a compatible release. Destructive cleanup is outside a module-addition migration. Document the supported rollback path and test backups before any irreversible transition.

**[Rev 2] EF Core migrations.**
- **Location:** migrations live in the application project. Every new module adds its own migration and never edits an applied one.
- **When they apply:** on startup the app applies pending migrations through `Database.MigrateAsync()`, which holds EF Core's migration lock. Never use `EnsureCreated`.
- **Backup first:** before applying any pending migration, the app writes a `pg_dump` backup to the backup volume and logs its path. That backup is the rollback artifact.
- **Deployable scripts:** generate idempotent SQL scripts (`dotnet ef migrations script --idempotent`) for every release, so an operator can review the schema change before upgrading.
- **Rollback:** restore the pre-migration backup and run the previous image. Do not run down-migrations on live data.

## User workflow and interface

Use these four supplied mockups as visual references: dark project sidebar, indigo selection, accessible status labels, light content panels and a compact evidence-first layout. Preserve the project context, date selection and filters during navigation. Adapt tables, navigation and detail panes for phones. Render real data, empty states, partial coverage and disconnected integrations. Mockup domains, numbers and incidents are illustrative. Keep any seeded demo explicitly labelled and separate from production.

### Overview
![Overview reference](images/overview.png)

Project switcher, monitored page count, open incidents, availability with a documented denominator, selected-page or explicitly labelled project latency trend, deployment markers, optional search visibility and a link to the active incident. If a project-wide metric aggregates pages, document weighting and use a comparable page cohort across periods.

### Pages
![Pages reference](images/pages.png)

Register a project with its domain, environment, approved hosts and default schedule. Discover URLs from sitemaps and internal links, retain referring page or sitemap, deduplicate normalized URLs, and permit manual additions, exclusions, scheduled rediscovery and per-page overrides. Bound crawl depth, page count, request rate and response sizes. Respect site crawling rules. Keep history when pages disappear from discovery and let the owner archive them. Distinguish critical workflows from low-priority pages.

Record HTTP status, redirect destination, time to first byte, total HTML fetch duration, probe identity, check outcome and sample time. Offer optional expected-content checks and configurable limits. Support exactly the requested quick ranges of 7, 14, 30 and 60 days and an equal-length preceding comparison. Retain at least 120 days of comparable data. Show median, p95, previous p95, absolute and percentage change, sample count, failures/timeouts and actual coverage. Define metric boundaries and percentile calculation. Compute percentiles from observations or a valid mergeable distribution. Never average daily percentiles. Handle missing baselines and zero denominators. Overlay deployments as temporal context. The page table supports sorting by regression and, when connected, Google impressions and clicks.

**[Rev 2] Check interval defaults.**

Each page has a priority, and the priority sets its default interval:

| Priority | Default interval | Time to alert (3 consecutive failures, with fast re-check) | Samples per page per day |
|---|---|---|---|
| **Critical** (homepage, sign-in, checkout, key workflows) | 1 min | about 1–2 min | 1,440 |
| **Normal** (default for discovered pages) | 5 min | about 1–6 min | 288 |
| **Low** (blog posts, archive pages) | 30 min | about 1–31 min | 48 |
| **Rediscovery** (sitemaps and link crawl, per project) | 24 h | — | — |

Time to alert is measured from the start of an outage. It is one 60-second re-check sequence (two re-checks 30 seconds apart) plus the wait for the next scheduled check. That wait is close to zero if the outage starts just before a scheduled check, and close to a full interval if it starts just after one.

**Where intervals are set:**
- The project's settings set each priority's interval, its timeout (default 10 seconds, always shorter than the interval) and the rediscovery interval.
- A page can override its own priority or interval.
- Pages found by discovery start as **Normal**. The owner promotes critical workflows or demotes low-value pages.

**Allowed values:**
- Intervals range from 1 minute to 24 hours.
- A project's combined schedule must stay within its request-rate limit. Settings reject a change that would exceed it and show the resulting requests per minute.

**Applying changes:** a changed interval takes effect from the page's next due time, without a restart. Already-recorded observations keep their original interval, and coverage for a range is computed against the interval that applied at each moment.

**Jitter:** each page's first due time is offset by a stable random amount within its interval, derived from the page ID. This spreads checks evenly, so pages are not all probed in the same second and charts don't show artificial spikes on the minute.

**Fast re-check:**
- After a failed scheduled check, the next check runs after 30 seconds (configurable) instead of the full interval. It repeats until the incident policy's consecutive-failure count is reached or a check succeeds.
- Re-checks are tagged `trigger = recheck`. Like manual checks, they count toward incident state but are excluded from latency percentiles and the availability denominator.
- After a success, or once the incident opens, the page returns to its regular interval. An open incident keeps the regular interval, which is enough to detect recovery.

**Availability and coverage:**
- Availability is calculated from scheduled checks only: successful scheduled checks ÷ completed scheduled checks.
- Coverage is completed scheduled checks ÷ checks expected for the period at the configured interval.
- Missed intervals (app down, or the probe offline) reduce coverage and appear as gaps. They are never counted as failures or successes.

**[Rev 2] Who runs checks: the worker writes, pages read.**
- **Only the worker probes:** MonitoringWorker is the only component that probes sites, runs discovery and syncs, and writes their observations, findings and incident changes. Razor Pages, `/api/v1` and `/mcp` never probe a site or write observations. They read stored results through the feature query services.
- **Check now:** a user can ask for an immediate refresh from the dashboard. These actions only request work; the worker still does it.
  - **Check now** on a page.
  - **Check all** on a project, for its active pages.
  - **Rediscover now** on a project.
- **How a request works:**
  - The button sends a CSRF-protected POST, authorized for that project.
  - The POST only sets the job's due time to now and marks it `manual`, with who asked and when. It doesn't wait for the probe.
  - It then wakes the in-process worker so the job starts within seconds instead of at the next poll. PostgreSQL stays the source of truth, so a request made just before a restart still runs after it.
- **Limits:**
  - If the job is already due, queued or running, the request is merged into it and no duplicate job is created.
  - Manual requests are limited to once every 30 seconds per page and once every 5 minutes per project for Check all and Rediscover now. Check all still respects the project's request-rate limit.
  - A disabled module or archived page can't be triggered.
  - After a manual check, the page's regular schedule continues from its normal next due time.
- **Effect on statistics:** manual results are stored as normal observations tagged `trigger = manual`. They appear in history, update the page's current status and can open or recover incidents. Latency percentiles and the availability denominator exclude them, so clicking repeatedly can't skew median, p95 or availability. Automatic fast re-checks are excluded the same way.
- **Feedback in the UI:** the button shows *Queued*, then *Running*, then the new result. A few lines of JavaScript poll a read-only status endpoint every 2 seconds until the job finishes, then refresh that row. Without JavaScript, the page reloads and shows the queued state. The Pages screen shows when each page was last checked and when it is next due.
- **Audit:** every manual request is recorded with user, project, page, time and outcome (queued, merged, rate-limited or refused).

### Incidents
![Incident inbox reference](images/incidents.png)

Separate check observations from incidents. Apply configurable consecutive-failure or rolling-window policies. Display the evaluation window and sample count for a p95 rule. Deduplicate repeat failures, group related page failures when a shared cause is observed, and preserve all affected pages. Show observed/expected values, timestamps, affected resources, evidence, last success and deployment events. Support acknowledgment, automatic recovery, urgent notifications and a weekly maintenance digest. Acknowledgment keeps monitoring active. Avoid repeated alerts across process restarts.

### [Rev 2] Notification channels

Core delivers notifications through three channels. Every channel is optional and configured per project. When no channel is configured, incidents are still recorded and shown in the dashboard.

| Channel | Mechanism | Direction | Network |
|---|---|---|---|
| **Web Push** | The app is an installable PWA (manifest and service worker, no build step). Delivery uses standard Web Push with VAPID keys the app generates on first run. No vendor account | Outbound alerts | Requires the app to be served over HTTPS. Works on Android and desktop browsers, and on iOS/iPadOS once the app is added to the home screen |
| **Telegram** | A bot the owner creates with BotFather. Messages are sent through the Bot API | Two-way | Outbound only: button presses and commands are received by long polling (`getUpdates`), with no webhook or public URL |
| **Slack** | A Slack app in Socket Mode with a bot token and an app-level token | Two-way | Outbound only: interactions arrive over the Socket Mode WebSocket, with no public request URL |

**Routing.**
- Each project chooses which channels receive **urgent** alerts and which receive the **weekly maintenance digest**.
- Each person subscribes to Web Push per browser or device.
- Telegram and Slack destinations are chat or channel IDs.

**Delivery guarantees.**
- Every notification becomes one outbox row per destination, written in the same transaction as the incident change that caused it.
- A delivery loop inside MonitoringWorker sends rows and retries them with backoff.
- Each row has a deduplication key (incident, transition, destination), so restarts, retries and duplicate events never send the same alert twice.
- When a channel is down, its rows wait in the outbox and other channels are unaffected.
- Web Push subscriptions that the push service reports as expired (HTTP 404 or 410) are removed.

**Two-way actions (Telegram and Slack).**
- **Buttons on alerts:**
  - **Acknowledge:** marks the incident acknowledged. Monitoring and recovery detection continue, and repeat alerts for that incident stop.
  - **Mute 1h:** suppresses alerts for that incident for one hour, then resumes them automatically. Checks keep running.
- **`/status` command:** replies with open incidents, stale or never-run checks and a dashboard link, for each project the sender may see.
- **Message updates:** when an incident is acknowledged or recovers, the bot edits its original message to show the new state, who acted and when, instead of posting a new message.

**Chat security.**
- **Allow-listing:** commands and button presses are accepted only from Telegram user or chat IDs, or Slack user IDs, that an administrator has linked to a Project Monitor user. Everything else is ignored and audited.
- **Permissions:** each action goes through the same Core incident service and project authorization as the web UI.
- **Audit trail:** the incident timeline records the actor and channel (`web`, `telegram` or `slack`).
- **Allowed actions:** chat actions are limited to acknowledge, mute and status. No settings changes, deletes or credential access.
- **Message content:** messages contain only redacted evidence and dashboard links, never secrets, tokens, raw page content or breach data.
- **Secrets at rest:** bot tokens, Slack app tokens and VAPID private keys are encrypted with ASP.NET Core Data Protection. Its key ring persists on the app volume.

### Credential exposure
![Credential exposure reference](images/exposure.png)

Keep findings scoped to an authorized project. Support opt-in verified-domain breach reporting through an established provider such as Have I Been Pwned, subject to account entitlements. Accept redacted repository secret-scan findings from CI. Separate email exposure, breach-level reported password data and confirmed repository secret exposure. Label the evidence scope and source. A breach listing cannot establish that a current password is exposed. If implementing a password-choice check, use the established Pwned Passwords privacy-preserving service separately. Never ingest breach dumps, raw passwords, tokens or full password hashes into this dashboard. Track review and remediation separately, including key rotation, with redacted evidence and access controls.

## Other modules and integrations

- DNS, TLS and integrity: compare normalized selected DNS record sets, track TLS expiry, and store approved page headings, link destinations or script origins. Show previous and observed values, ignore DNS ordering, redact sensitive content, and require explicit baseline approval. Track domain renewal separately when reliable data exists.
- Dependency health: ingest resolved package inventories from CI for NuGet, npm and Gradle/Maven. Distinguish newer releases from known vulnerabilities. Use registries and an established advisory feed such as OSV. Include deployed version, advisory and available fix. Represent unavailable or incomplete data accurately.
- Jobs and deployments: accept scoped success heartbeats, deployment events and restore-test reports. Track deadline, last backup, last verified restore and stale reporting independently.
- Integrations page: configure project-level credentials, read-only scopes where available, sync frequency, last successful sync, failure state and disconnect. Google Search Console is the first connector: join search performance by page/date and offer quota-aware URL Inspection for priority pages. Keep local discovery, indexed status and search impressions distinct. Missing API rows are unknown. Optional GA4 supplies traffic metrics and CrUX supplies real-user performance with its native reporting window and page/origin scope clearly labelled. Handle quotas, retries, delayed data, canonical URL matching and duplicate imports. Core checks continue independently.
- Browser journeys: an opt-in packaged Playwright scenario for Meshdiff loads two synthetic STL fixtures with known geometry, compares them and asserts a positive expected volume delta within a documented tolerance. Record failed step and sanitized evidence. Run automated acceptance against fixtures under your control.

## Credentialed access for AI tools

Expose a versioned read-only JSON API at /api/v1 in the existing ASP.NET Core app. Publish an OpenAPI document with stable operation IDs, bearer authentication, request limits and examples suitable for configuring an AI client that supports authenticated HTTP tools. The AI client interprets natural-language questions. Reuse the dashboard's authorized query services and percentile calculations. No model, separate gateway or database credentials are required. **[Rev 2]** The same app also exposes an MCP endpoint (see below), which needs no separate process.

Add Settings → AI access. A project administrator can issue a named, expiring, revocable credential for a specific AI client, restricted to selected projects and read scopes. Show the generated random secret once, store only a verifier, support rotation and record last use. Use HTTPS and the Authorization: Bearer header. Put credentials in the client's secret settings. Keep secrets out of query strings, prompts, logs and responses. Separate these tokens from heartbeat, CI and interactive admin credentials. Enforce project and scope on every item, list, aggregate and drill-down. Deny write actions. Exposure summaries need a separate opt-in scope and contain redacted aggregates by default.

Provide operations to list permitted projects, get project overview, compare page latency for 7/14/30/60 days, list and fetch incidents, read available search metrics, and retrieve scoped exposure counts. Support bounded pagination and deterministic sorting (including latency regression). Include project ID, observation time or reporting period, units, coverage, metric source, data freshness, missing-data reasons and dashboard links as appropriate. Treat retrieved external text as untrusted data; prefer structured findings over raw HTML or breach records. Rate-limit by credential and audit client, project, operation, time and outcome.

Document connection steps, a working request with a placeholder credential, and an end-to-end example answering “Which Meshdiff pages slowed down most over the last 30 days versus the previous 30?” using the same values as the Pages screen. A local AI client can use a LAN or VPN route. A hosted client needs an approved reachable HTTPS route. State the client authentication and connectivity requirements; generic HTTP support does not imply native compatibility with every AI product.

### [Rev 2] MCP endpoint

Expose a Model Context Protocol server at `/mcp`, so MCP-capable AI clients can connect natively (for example Claude Code, Claude Desktop and other MCP clients).

**Hosting.** Use the official C# SDK (`ModelContextProtocol.AspNetCore`) with the Streamable HTTP transport, mapped inside the existing ASP.NET Core app. Add no extra process, container or stdio bridge.

**Tools.** The tools are read-only and mirror the `/api/v1` operations one to one:
- `list_projects`
- `get_project_overview`
- `compare_page_latency` (7/14/30/60 days against the equal preceding period, sortable by regression)
- `list_incidents` and `get_incident`
- `get_search_metrics`
- `get_exposure_summary` (requires the separate exposure scope)

**Tool rules.**
- Each tool calls the same authorized feature query service as its `/api/v1` operation and the dashboard. MCP and API results for the same question must be identical.
- Tool descriptions state units, period boundaries, coverage and missing-data semantics.
- Results return structured content with project ID, period, units, coverage, freshness, missing-data reasons and dashboard links.

**Authentication.**
- MCP uses the same AI-access credentials as `/api/v1`: named, expiring, revocable, limited to selected projects and scopes, and sent as `Authorization: Bearer`.
- Clients configure the token as a header in their secret settings.
- Enforce scope on every tool call. Expose no write tools.
- Rate limiting and auditing match `/api/v1` and record the transport (`api` or `mcp`).
- Hosted MCP clients that accept only OAuth for remote servers are not supported in this revision. Document which clients accept a static bearer header.

**[Rev 2] Token format and verification.**
- **Format:** `pm_<tokenId>_<secret>`. `tokenId` is a public 12-character identifier. `secret` is 32 random bytes from a cryptographic RNG, Base64Url-encoded.
- **Storage:** only `SHA-256(secret)` is stored, with the token ID, name, client, projects, scopes, expiry, revocation time and last use. A fast hash is enough because the secret has 256 bits of entropy. Compare in constant time (`CryptographicOperations.FixedTimeEquals`).
- **Handler:** one ASP.NET Core authentication handler (scheme `AiToken`) serves both `/api/v1` and `/mcp`. It parses the header, looks up `tokenId`, verifies the hash, checks expiry and revocation, then issues claims for the token ID, the allowed project IDs and the scopes. `/mcp` is mapped with `RequireAuthorization`, and every tool re-checks project and scope through Core's project-access service.
- **401 responses:** every authentication failure returns the same `401` with `WWW-Authenticate: Bearer`, whatever the reason (malformed, unknown, wrong secret, expired or revoked). The specific reason goes to the audit log only.

**[Rev 2] Brute-force lockout.**
- **What counts:** a failed attempt is a request that presents a bearer token that fails verification. A request with no `Authorization` header gets `401` but does not count, because MCP clients send unauthenticated discovery probes.
- **When it locks:** failures are counted per client IP address. The 3rd consecutive failure within the counting window (default 15 minutes) locks that IP out.
- **How long it lasts:** the lockout lasts `n × BaseLockout`, where `n` is the lockout number for that IP and `BaseLockout` defaults to 5 minutes. The first lockout is 5 minutes, the second 10, the third 15, and so on, up to `MaxLockout` (default 24 hours). All three values are configurable under `AiAccess:Lockout`.
- **Response while locked:** the server sends `429 Too Many Requests` with `Retry-After` and does no token lookup or hashing.
- **Disconnect:** `/mcp` runs in stateless mode, so there are no long-lived sessions to keep open. The 2026-07-28 MCP protocol revision removed sessions from Streamable HTTP. Every request is authenticated on its own. A locked IP, a revoked token or an expired token is therefore refused on its next request; tool calls are short reads.
- **Reset:** a successful authentication resets the failure count for that IP. The lockout number `n` resets after 24 hours without failures.
- **Why per IP, not per token:** the token ID is not secret. Locking by token ID would let anyone who saw it lock out the legitimate client.
- **Client IP behind a proxy:** when a reverse proxy is used, the client IP comes from forwarded headers trusted only from the configured proxy address.
- **Where state lives:** lockout state is held in memory, since there is a single app process. Every failure, lockout and unlock is written to the audit log with IP, token ID if parsable, reason, time and transport, never the secret.
- **Settings page:** Settings → AI access lists currently locked IPs, and an administrator can unlock them.
- **Interactive sign-in:** dashboard sign-in follows the same escalating rule (see *Dashboard sign-in lockout* below).

**[Rev 2] Dashboard sign-in lockout.**

Dashboard sign-in uses the same 3-failure, `n × BaseLockout` rule. Configure it separately under `Identity:Lockout`, with the same defaults: base 5 minutes, cap 24 hours, 15-minute counting window, multiplier reset after 24 hours without failures. It is enforced at two levels at once:
- **Per IP:** the shared in-memory lockout service used by AI tokens, kept as a separate counter so sign-in and token failures don't add up. This stops one source guessing many accounts.
- **Per account:** ASP.NET Core Identity's own lockout, with `MaxFailedAccessAttempts = 3` and `lockoutOnFailure: true`. The fixed duration is replaced by an escalating one:
  - On each lockout, the app increments a `LockoutCount` column on the user and sets `LockoutEnd = now + min(LockoutCount × Base, Max)` through `UserManager.SetLockoutEndDateAsync`.
  - Successful sign-in resets the failure count. `LockoutCount` resets after 24 hours without failures.
  - Because it is stored in PostgreSQL, the account lockout survives restarts. This stops attempts against one account spread across many IPs.

**What counts as a failure:**
- a wrong password for an existing account
- a sign-in attempt for a username that doesn't exist (counted per IP only)
- a wrong two-factor or recovery code

Passkey sign-in is not blocked by password lockout. A passkey can't be guessed, so the owner always has a way in even while someone is hammering the password form.

**Responses:**
- The sign-in page shows the same generic message for an unknown user, a wrong password and a locked account: "Sign-in failed. If this continues, try again later or use your passkey." It never reveals whether an account exists.
- Requests from a locked IP get `429` with `Retry-After`, and the password is not checked.

**When a lockout starts:**
- Existing dashboard sessions for that account stay valid, so a legitimate session is not kicked out by someone else's guessing.
- An urgent notification is sent to the owner's configured channels.

**Audit and recovery:**
- Every failure, lockout and unlock is audited with IP, username as entered, reason and time, never the password.
- An administrator can unlock accounts and IPs under Settings → Security.
- A command-line recovery command (`docker compose exec app ProjectMonitor unlock <user>`) works when no administrator can sign in.

**Untrusted data.** Page titles, headings and provider text inside tool results are labelled as untrusted external data. Return structured findings, never raw HTML.

**Connectivity.** Local clients reach `/mcp` over the LAN or VPN. A hosted client needs an approved reachable HTTPS route (see *Open decisions*).

**Documentation.**
- Document an MCP client configuration example with a placeholder token.
- Repeat the Meshdiff question ("Which Meshdiff pages slowed down most over the last 30 days versus the previous 30?") through MCP, showing it returns the same values as the Pages screen and `/api/v1`.

## Operations and verification

Provide authenticated setup, project-scoped access and endpoint credentials, CSRF protection for state changes, bounded evidence retention and redacted logs. Restrict probes to approved hosts, validate resolved addresses and redirects, isolate private agents, and protect integration secrets and persistent encryption keys. Keep PostgreSQL internal. Document volume backups, restore verification, version upgrades, resource limits and the consequence of shared app/check downtime. Supply a realistic local demonstration with no live customer data.

Inspect the repository first. Implement in runnable vertical slices using this same architecture throughout. Start with registration → discovery → checks → history → incident → recovery. Then complete remaining modules and optional integrations. Include reproducible Compose startup, migrations, configuration examples, a runbook and focused tests. Demonstrate these acceptance scenarios:

1. One domain yields a deduplicated page inventory. A broken link identifies its referring page.
2. A changed primary link on an HTTP 200 page raises an integrity finding while availability remains healthy.
3. All four history ranges compare against the correct prior period. A known test dataset validates median, p95, timeouts, partial coverage and the 60-versus-60 comparison.
4. Repeated failures open one incident, acknowledgment preserves monitoring, and recovery closes it. Restarting the app creates a visible measurement gap without duplicating notifications.
5. Equivalent reordered DNS responses leave the baseline intact. A real record change shows a reviewable diff.
6. Unconfigured or quota-limited connectors leave local monitoring operational. Re-importing provider data creates no duplicates. Exposure findings disclose only redacted evidence.
7. The core runs as two containers, data survives container recreation, and a backup restores to a fresh instance. All four reference screens are usable on desktop and phone.

8. A test client with a Meshdiff latency-read token can rank regressions and match the dashboard. Requests without a valid token, with an expired or revoked token, for another project, for an ungranted exposure scope, or attempting a write are denied. Fixtures confirm the audit trail omits credentials and redacted responses omit sensitive values.

9. Enable Page Monitoring and Search Visibility for project A and only Page Monitoring for project B. Disable Search Visibility on A while a sync is queued. Verify the queued sync is skipped, history is retained, both projects continue page checks, and re-enabling resumes without duplicate work. Verify one deployable application project and one hosted scheduling worker in the core deployment.

10. Exercise a real version upgrade on a populated PostgreSQL fixture from the previous release. Seed projects, settings, checks, dated latency samples, incidents and AI credential scopes. Capture IDs, relationships and representative API results. Apply the new-module migration and restart twice. Verify existing records, access boundaries and historical comparisons are unchanged; enable the module for one project, collect new observations, and confirm that its data extends that project independently. Simulate an interrupted backfill when applicable and verify safe resumption without loss or duplication.

**[Rev 2] Additional scenarios and extensions:**

- **Scenario 4 extension:** the restart check also covers every configured channel. After a restart mid-delivery, each pending outbox row is delivered exactly once to Web Push, Telegram and Slack.

- **Scenario 3 scheduling extension:** check scheduling with an adjustable test clock.
  - Critical, Normal and Low pages run at 1, 5 and 30 minutes.
  - Pages with the same interval are spread across it, not checked in the same second.
  - A failure triggers re-checks after 30 seconds and opens an incident after 3 consecutive failures. The page then returns to its regular interval.
  - Re-check and manual samples don't change p95 or availability.
  - Changing an interval takes effect from the next due time without a restart, and coverage for earlier periods still uses the old interval.
  - Settings reject a schedule that would exceed the project's request-rate limit.
  - Stopping the app for 20 minutes lowers coverage and shows a gap, without recording failures.

- **Scenario 4 manual-trigger extension:**
  - **Check now** on a failing page queues one manual job, the worker runs it within seconds, and the row shows the new result.
  - A second click within 30 seconds is rate-limited. A click while the job is already queued merges into it, leaving exactly one job and one observation.
  - A Check now requested just before an app restart still runs after the restart.
  - Manual observations are excluded from median, p95 and availability, yet a successful manual check can recover an open incident.
  - A user without access to the project gets `403`, and a disabled module can't be triggered.
  - No Razor Page, `/api/v1` or `/mcp` handler makes an outbound probe request. Verify this with a test HTTP handler that fails if any code path other than the worker makes a request.

- **Scenario 8 extension:** repeat the token, scope, project and write-denial checks against `/mcp` tool calls. Ranking Meshdiff regressions through MCP must return the same values as `/api/v1` and the Pages screen. The audit trail records the transport and omits credentials.

- **Scenario 8 lockout extension:** check the brute-force lockout with an adjustable test clock.
  - The first two bad tokens from one IP return `401`. The third causes a `429` with `Retry-After` of 5 minutes, and that IP's open MCP session is terminated.
  - A valid token from that IP is still refused until the lockout expires.
  - The next lockout lasts 10 minutes, and the one after 15, until the configured cap.
  - A different IP using a valid token is unaffected.
  - Requests without an `Authorization` header never cause a lockout.
  - Audit rows contain the token ID but never the secret.

- **Scenario 8 sign-in extension:** check the dashboard sign-in lockout with an adjustable test clock.
  - Three wrong passwords lock the account for 5 minutes, and the correct password is then refused with the generic message.
  - The second lockout lasts 10 minutes. The account lockout survives an app restart.
  - Three attempts with unknown usernames from one IP lock that IP, and the response doesn't reveal that the accounts don't exist.
  - Failures spread across several IPs against one account still lock the account.
  - Passkey sign-in succeeds while the password is locked.
  - An existing signed-in session keeps working, and the owner receives one urgent notification per lockout.
  - The CLI unlock command clears the lockout.
  - Audit rows never contain the password.

11. **Two-way chat.** Use a fake Telegram Bot API and a fake Slack Socket Mode endpoint in tests; the live services need operator tokens.
    - Opening an incident sends one alert to each configured destination.
    - Pressing **Acknowledge** from an allow-listed user marks the incident acknowledged, keeps checks running and edits the original message.
    - **Mute 1h** suppresses repeat alerts and expires on schedule.
    - `/status` lists only projects that user may see.
    - Presses or commands from an unlisted ID, or for a project the linked user cannot access, change nothing and are audited.
    - Recovery edits the message to show recovery.
    - The incident timeline shows the actor and channel for each action.

12. **Channel failure isolation.**
    - While Telegram or Slack is unreachable or rate-limited, page checks, incident evaluation and Web Push continue. Undelivered rows retry with backoff and are sent once the channel is back, without duplicates.
    - An expired Web Push subscription is removed after the push service returns HTTP 404 or 410.
    - Bot tokens and VAPID private keys never appear in logs, API or MCP responses, or exported settings.

13. **Migration safety.** Starting a new release with pending EF Core migrations writes a `pg_dump` backup before migrating. Restoring that backup and starting the previous image returns a working installation with unchanged data.

## [Rev 2] Open decisions

These were raised in the 2026-12-20 design review and are not yet decided:

- **Remote access route:** a private route only, using Tailscale or WireGuard on the host (recommended), or a public HTTPS route through a reverse proxy. The proxy would be a third container, but it is required for hosted AI clients and for Web Push outside the VPN.
- **Who watches the monitor:** an external dead-man's switch that the app pings regularly (a cron job on another machine, or an optional service such as healthchecks.io), so a total app or host outage is noticed.
- **Probe-side failure detection:** a reference "canary" check that marks a measurement gap instead of opening site incidents when the probe's own network is down.
- **First-release scope:** ship PageMonitoring, incidents and notifications, JobMonitoring, DnsCertificates and PageIntegrity first. Add SearchVisibility, DependencyHealth, CredentialExposure and browser journeys as later additive modules.
- **Email:** whether to add SMTP as a fourth channel, mainly for the weekly digest.
- **Local Docker:** the development machine runs Docker 20.10 and Compose v2.6. Upgrade before using Testcontainers-based PostgreSQL tests.

Report delivered features, commands and tests actually run, screenshots of implemented screens, and any remaining work or connector that needs operator credentials. Identify simulated results explicitly.
