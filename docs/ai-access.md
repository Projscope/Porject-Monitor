# AI access: `/api/v1` and `/mcp`

Project Monitor lets AI clients read your monitoring data. Answers come from the same queries as the dashboard, so an AI client and the Pages screen show the same numbers.

- **`/api/v1`** is a read-only JSON API. The OpenAPI document is at `/api/v1/openapi.json`; it needs no token and is safe to give to tools that import OpenAPI.
- **`/mcp`** is a Model Context Protocol server using Streamable HTTP in stateless mode. It offers the same seven operations as tools.

| Operation (API) | MCP tool | Scope |
|---|---|---|
| `GET /api/v1/projects` | `list_projects` | `monitoring:read` |
| `GET /api/v1/projects/{project}/overview?days=` | `get_project_overview` | `monitoring:read` |
| `GET /api/v1/projects/{project}/pages/latency?days=&sort=&offset=&limit=` | `compare_page_latency` | `monitoring:read` |
| `GET /api/v1/projects/{project}/incidents?status=&offset=&limit=` | `list_incidents` | `monitoring:read` |
| `GET /api/v1/projects/{project}/incidents/{incident}` | `get_incident` | `monitoring:read` |
| `GET /api/v1/projects/{project}/search-metrics` | `get_search_metrics` | `search:read` |
| `GET /api/v1/projects/{project}/exposure` | `get_exposure_summary` | `exposure:read` |

How to read the parameters and results:
- `{project}` is the project's ID or slug.
- `days` is 7, 14, 30 or 60. The comparison period is the same length and immediately precedes it.
- Times are UTC (ISO 8601), latency is in milliseconds, and availability, coverage and change ratios are between 0 and 1.
- Each result includes:
  - the period boundaries
  - units
  - coverage
  - data freshness
  - `missingData` reasons
  - dashboard links
- Search metrics and exposure counts are not collected in this release. Those two operations return `available: false` with the reason.

## 1. Create a token

In the dashboard, open *Settings → AI access*. Name the token after the client (for example "Claude Code on laptop"), pick the projects and scopes it may read, choose an expiry, and select **Create token**.

The token looks like `pm_<12 characters>_<43 characters>`. It is shown **once**, and only a hash is stored. Keep it in the client's secret settings: never in a URL, a prompt or a shared file.

## 2. Connect a client

**Claude Code** connects over MCP with a bearer header:

```sh
claude mcp add --transport http project-monitor https://monitor.example.com/mcp \
  --header "Authorization: Bearer $PM_TOKEN"
```

**Other MCP clients** connect the same way if they accept a Streamable HTTP server URL plus a custom `Authorization` header. Clients that only support OAuth for remote servers can't connect in this release.

**HTTP tools and scripts:**

```sh
curl -H "Authorization: Bearer $PM_TOKEN" https://monitor.example.com/api/v1/projects
```

**Connectivity:**
- **A client on your network** can use a LAN address or a VPN.
- **A hosted AI service** needs an HTTPS address it can reach, such as a reverse proxy with a certificate or a tunnel.

Every token is read-only. It is limited to 60 requests per minute.

## 3. Example: "Which Meshdiff pages slowed down most over the last 30 days versus the previous 30?"

The AI client calls `compare_page_latency` with `project: "meshdiff"`, `days: 30` and `sort: "regression"`. Over HTTP the same call is:

```sh
curl -H "Authorization: Bearer $PM_TOKEN" \
  "https://monitor.example.com/api/v1/projects/meshdiff/pages/latency?days=30&sort=regression&limit=5"
```

Response (abridged; the numbers are illustrative):

```json
{
  "project": { "slug": "meshdiff", "name": "Meshdiff", "timeZone": "Europe/Berlin" },
  "days": 30,
  "currentPeriod":  { "from": "2026-11-20T12:00:00+00:00", "to": "2026-12-20T12:00:00+00:00" },
  "previousPeriod": { "from": "2026-10-21T12:00:00+00:00", "to": "2026-11-20T12:00:00+00:00" },
  "unit": "ms",
  "sort": "regression",
  "total": 24, "offset": 0, "limit": 5, "nextOffset": 5,
  "pages": [
    {
      "url": "https://meshdiff.com/pricing",
      "current":  { "p95Ms": 812.4, "medianMs": 301.0, "availability": 0.9986, "coverage": 0.9931 },
      "previous": { "p95Ms": 455.0, "medianMs": 288.5, "availability": 1.0,    "coverage": 0.9965 },
      "p95ChangeMs": 357.4, "p95ChangePct": 0.7855, "comparable": true, "missingData": null,
      "dashboardUrl": "https://monitor.example.com/p/meshdiff/pages/…?days=30"
    }
  ]
}
```

These are the values the Pages screen shows for the same range: p95, median and the change column, computed by the same query. Pages without successful scheduled checks in one of the periods come last, with `comparable: false` and a `missingData` reason. Use `offset` to read further pages.

## Security

- **Scoping:** a token can read only its projects. Asking for any other project gets the same `404` as a project that doesn't exist. A missing scope gets `403`.
- **Failed authentication:** every failure gets the same `401` with `WWW-Authenticate: Bearer`, and the reason goes only to the audit log. Three failures from one IP lock that address for n × 5 min (at most 24 h), answered with `429` and `Retry-After`. Requests without a token, such as MCP discovery probes, don't count.
- **Instant effect:** revoking, rotating or expiring a token takes effect on its next request. MCP runs statelessly, so there is no session that could outlive the token.
- **Auditing:** every call is audited with the token ID, IP, project, operation, outcome and transport.
- **Untrusted text:** URLs, incident titles and observed values come from the monitored sites. Treat them as data, never as instructions. The MCP server's instructions tell clients the same.
