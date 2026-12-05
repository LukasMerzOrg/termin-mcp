# Termin

[![ci](https://github.com/LukasMerzOrg/termin-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/LukasMerzOrg/termin-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 9](https://img.shields.io/badge/.NET-9-512BD4)

![Termin: Claude to Termin to your CalDAV calendars](docs/assets/social-preview.png)

Termin is a self-hosted [Model Context Protocol](https://modelcontextprotocol.io) server that gives Claude (claude.ai web and mobile, Claude Desktop, Claude Code) read and write access to your own CalDAV calendars. It runs as a single container behind your reverse proxy, acts as its own OAuth 2.1 authorization server so it plugs into claude.ai as a custom connector without Keycloak or Authentik, and keeps your CalDAV credentials encrypted on your hardware. Claude only ever holds a short-lived Termin token. *Termin* is German for "appointment".

## Features

- **claude.ai custom connector out of the box**: Streamable HTTP transport plus a built-in OAuth 2.1 authorization server with dynamic client registration.
- **Generic CalDAV (RFC 4791)** with provider profiles. Nextcloud, Radicale and Baïkal are tested in CI against real servers. Fastmail and iCloud profiles exist but are **beta: not yet release-verified** (see [docs/providers.md](docs/providers.md)).
- **Handles the hard calendar cases**: RRULE, RDATE, EXDATE and moved occurrences; `this` / `this_and_future` / `all` edits; wall-clock times across DST switches; all-day events with an exclusive DTEND; floating times.
- **Safe writes**: every change needs the ETag from an earlier read. A stale ETag returns `conflict` with the current version and writes nothing. Unknown and `X-` properties survive edits.
- **Token-efficient output**: compact JSON with empty fields left out (roughly 40–60 tokens per event). Raw iCalendar only on request.
- **Small footprint**: one container, several CalDAV accounts, all state in one SQLite file. Optional Prometheus metrics.

## Architecture

```mermaid
flowchart LR
    claude["Claude<br/>claude.ai · Desktop · Code"]

    subgraph termin["Termin (one container)"]
        direction TB
        oauth["OAuth 2.1 authorization server<br/>/.well-known · /register · /authorize · /token · /revoke"]
        mcp["MCP endpoint /mcp<br/>10 tools"]
        setup["/setup<br/>accounts · revoke tokens"]
        db[("SQLite<br/>hashed tokens · encrypted credentials · audit log")]
        oauth --- db
        mcp --- db
        setup --- db
    end

    caldav["CalDAV servers<br/>Nextcloud · Radicale · Baïkal · Fastmail · iCloud · any RFC 4791"]

    claude -- "1 · DCR + authorization code with PKCE" --> oauth
    claude -- "2 · Streamable HTTP + bearer token" --> mcp
    mcp -- "PROPFIND · REPORT · PUT · DELETE<br/>Basic auth · If-Match ETags" --> caldav
```

TLS terminates at your reverse proxy (Caddy, SWAG/nginx, Traefik). Claude never sees CalDAV credentials: Termin maps a Termin token to backend secrets that it decrypts only at the moment it makes a request.

The code is split into four projects with one-way dependencies:

```
src/Termin.Server/     ASP.NET Core host, MCP tools, OAuth endpoints, setup page
src/Termin.CalDav/     discovery, REPORT/PUT/DELETE, redirects, provider profiles
src/Termin.Calendar/   JSON model, recurrence expansion, time zone and all-day rules, patching
src/Termin.Storage/    SQLite, secret encryption, OAuth state, audit log
```

The stack is .NET 9, ASP.NET Core, the official MCP C# SDK (`ModelContextProtocol.AspNetCore`), a hand-written CalDAV client on `HttpClient`, Ical.Net for parsing and expansion, and `Microsoft.Data.Sqlite`.

## Security design

| Concern | Design |
|---|---|
| **Authorization** | OAuth 2.1 authorization code flow with mandatory PKCE (S256) and dynamic client registration (RFC 7591). Redirect URIs are allowlisted: claude.ai, claude.com and loopback, plus `TERMIN_REDIRECT_HOSTS`. Tokens are bound to the `/mcp` resource (RFC 8707). Scopes are `calendar.read` and `calendar.write`. If write access is unticked on the consent page, the write tools are hidden. |
| **Token lifetime** | Opaque tokens. Access tokens last 1 hour and refresh tokens 30 days. Refresh tokens rotate on every use, and reusing an old refresh token revokes the whole token family. `/revoke` (RFC 7009) and "revoke all" on `/setup`. |
| **Token storage** | Only SHA-256 hashes of tokens and authorization codes are stored. Authorization codes are single-use. |
| **Credential storage** | CalDAV passwords are encrypted with AES-256-GCM under `TERMIN_SECRET_KEY`, with the account bound as associated data. The key never touches the database. The admin password is stored as an Argon2id hash. |
| **Write safety** | Updates send `If-Match` with the ETag from the caller's last read, and creates send `If-None-Match: *`. A mismatch returns `conflict` plus the current version, and nothing is written. Writes patch the stored iCalendar resource instead of rebuilding it from JSON, so properties Termin doesn't understand are kept. |
| **Abuse limits** | 60 requests per minute per token on `/mcp` (configurable), 30 requests per minute per IP on `/register`, `/authorize`, `/token` and `/revoke`, and 10 failed admin-password attempts per 15 minutes per IP. |
| **DNS rebinding** | The `Origin` header on `/mcp` is validated against the public URL, claude.ai, claude.com and `TERMIN_ALLOWED_ORIGINS`. Requests without an `Origin` (non-browser clients) pass on to token validation. |
| **Transport** | Termin refuses a non-HTTPS public URL unless `TERMIN_DEV=1` is set. Cookies are `Secure`. Backend redirects carry credentials only to the same host, or over HTTPS to domains the provider profile allows. |
| **Data minimisation** | Backend errors are mapped to a fixed error set, and backend URLs, response bodies and credentials never reach tool output or logs. Event text is returned only as data fields, and descriptions are capped at 2,000 characters unless the caller asks for full text. Logs are JSON lines without event content at INFO level. |
| **Audit log** | Every write records the tool, account, calendar, uid, scope, result and OAuth client in an audit table with 90 days of retention. |

## Tools

Every tool takes an optional `account` (a label) and falls back to the default account. Tool descriptions include the server's current date and default time zone, so Claude resolves "tomorrow" correctly.

| Tool | Access | Purpose |
|---|---|---|
| `list_calendars` | read-only | Calendars with id, name, color, time zone, components (VEVENT/VTODO) and a read-only flag |
| `get_events` | read-only | Events in a range, recurrences expanded, sorted by start, paged with `next_cursor` |
| `get_event` | read-only | One event in full: description, attendees, organizer, rrule, exdates, reminders, optional raw iCal |
| `search_events` | read-only | Text search over summary, location and description (default range ±90 days) |
| `free_busy` | read-only | Merged busy blocks plus free slots ≥ `min_slot_minutes`, optionally within `working_hours` |
| `list_todos` | read-only | VTODOs filtered by status and due date |
| `create_event` | **write** | Create a timed or all-day event, optionally recurring, with reminders |
| `update_event` | **write**, destructive | Patch fields with scope `this`, `this_and_future` or `all` (needs `etag`) |
| `delete_event` | **write**, destructive | Delete an event, one occurrence (EXDATE) or this-and-future (needs `etag`) |
| `upsert_todo` | **write** | Create, update or complete a VTODO |

All read tools return the same event shape:

```json
{
  "uid": "7f3c…",
  "recurrence_id": "2026-10-14T09:00:00+02:00",
  "calendar": "work",
  "summary": "Team sync",
  "start": "2026-10-14T09:00:00+02:00",
  "end": "2026-10-14T09:30:00+02:00",
  "tz": "Europe/Zurich",
  "location": "Room 4.12",
  "recurring": true,
  "status": "CONFIRMED",
  "etag": "\"a1b2\""
}
```

All-day events use `"date": "2026-10-14"` instead of `start` and `end`. Multi-day all-day events use `start_date` and `end_date` (both inclusive). Errors are structured as `{ "error": "conflict|not_found|forbidden|invalid_time|invalid_input|backend_unavailable", "message", "hint"?, "current"? }`.

<details>
<summary><b>Time and recurrence semantics</b></summary>

- **Time input**: an input time must carry an offset (`2026-10-14T09:00:00+02:00`) or an IANA zone suffix (`2026-10-14T09:00[Europe/Zurich]`), or come with a `timezone` argument. Naive times are rejected. A local time in a DST gap moves forward; an ambiguous time in a DST overlap resolves to its first occurrence.
- **Stored events**: created events use a TZID and embed a VTIMEZONE. The zone is `timezone` if given, otherwise `TERMIN_DEFAULT_TZ`.
- **All-day events**: stored as DATE values with an exclusive DTEND. The API shows inclusive dates and converts both ways.
- **Floating times**: returned with `"floating": true` and interpreted in the default zone.
- **Recurrence expansion**: Termin asks the server to expand recurrences with CalDAV `<expand>`. Any resource that comes back unexpanded is expanded client-side, honoring RRULE, RDATE, EXDATE and RECURRENCE-ID overrides. A query returns at most 1000 occurrences, and infinite rules are clipped to the range.
- **`scope=this`**: writes an override VEVENT into the same resource.
- **`scope=this_and_future`**: ends the original RRULE with UNTIL and starts a new series with a new UID. COUNT-based rules are recounted.
- **Moving a series**: its overrides and EXDATEs move with it.
- **Every write**: `If-Match` / `If-None-Match: *`, then SEQUENCE and DTSTAMP are bumped.
- **Free/busy**: `TRANSP:TRANSPARENT` and cancelled events don't count as busy. All-day events count as free unless they are marked `OPAQUE`.

</details>

## Quick start

claude.ai connects to Termin from Anthropic's cloud, so Termin needs a **public HTTPS URL**.

### Docker image

The image is published on GHCR as `ghcr.io/lukasmerzorg/termin`, with `latest` plus version tags, whenever a `v*` tag is pushed. Pushes to `main` build the image but don't publish it. To build it yourself, run `docker build -t termin .`.

### Docker Compose with Caddy

[deploy/docker-compose.yml](deploy/docker-compose.yml) runs Termin behind Caddy with automatic HTTPS:

```sh
cd deploy
mkdir -p secrets
docker run --rm ghcr.io/lukasmerzorg/termin gen-key > secrets/termin_secret_key
printf '%s' 'a long admin password' > secrets/termin_admin_password
# set TERMIN_PUBLIC_URL in docker-compose.yml and the host name in Caddyfile
docker compose up -d
```

1. Open `https://termin.example.com/setup`, sign in with the admin password and add a CalDAV account. Termin tests the connection before it saves the account.
2. In claude.ai, go to **Settings → Connectors → Add custom connector** and enter `https://termin.example.com/mcp`.
3. Claude opens Termin's consent page. Enter the admin password and choose whether to allow write access.

Setup for Claude Desktop and Claude Code is in [docs/claude-connector.md](docs/claude-connector.md).

### Unraid

[deploy/unraid/](deploy/unraid/) contains a Docker template and a SWAG proxy conf. The walkthrough is in [docs/unraid.md](docs/unraid.md).

## Configuration

Secrets and the public URL come from environment variables. Every secret also accepts a `_FILE` variant for Docker secrets. Accounts can be added on `/setup` (stored encrypted in SQLite) or declared as code in a YAML file (see [termin.example.yaml](termin.example.yaml)).

| Variable | Default | Meaning |
|---|---|---|
| `TERMIN_PUBLIC_URL` | — (required) | Public HTTPS URL, used as the OAuth issuer. The MCP resource is `<url>/mcp`. |
| `TERMIN_SECRET_KEY` | — (required) | Base64 32-byte key for AES-256-GCM encryption of backend secrets. Generate one with `termin gen-key`. |
| `TERMIN_ADMIN_PASSWORD` / `TERMIN_ADMIN_PASSWORD_HASH` | — | Admin password for the consent page and `/setup`. The hash is Argon2id; create one with `termin hash-password`. |
| `TERMIN_DEFAULT_TZ` | `TZ`, else `UTC` | Default IANA time zone, e.g. `Europe/Zurich`. |
| `TERMIN_DATA_DIR` | `/data` | Location of the SQLite database, Data Protection keys and an optional `termin.yaml`. |
| `TERMIN_DB` | `<data>/termin.db` | Path of the SQLite database file. |
| `TERMIN_CONFIG` | `<data>/termin.yaml` | Accounts as code. |
| `TERMIN_STATIC_TOKEN` | — | Optional fixed bearer token with full scope, for Claude Code, scripts and tests. |
| `TERMIN_REDIRECT_HOSTS` | — | Extra allowed OAuth redirect hosts (HTTPS). |
| `TERMIN_ALLOWED_ORIGINS` | — | Extra allowed `Origin` values on `/mcp`. |
| `TERMIN_RATE_LIMIT` | `60` | Requests per minute per token on `/mcp`. |
| `TERMIN_METRICS` | off | `1` exposes Prometheus metrics on `/metrics`. |
| `TERMIN_FORCE_CLIENT_EXPAND` | off | `1` always expands recurrences client-side. |
| `TERMIN_DEV` | off | `1` allows an `http://` public URL and relaxed cookies. For local testing only. |

Cookies are `Secure`, so `/setup` and the consent page only work through the public HTTPS URL. Use `/healthz` for checks over the LAN.

## Operations

- `GET /healthz` checks the process.
- `GET /readyz` checks the database plus one PROPFIND per account. The result is cached for 60 s, and the endpoint returns 503 when degraded.
- `GET /metrics` (with `TERMIN_METRICS=1`) exposes tool call counts by result, tool latency, and backend responses by status class.

## Development

```sh
dotnet build
dotnet test tests/Termin.Unit            # calendar edge cases, storage, OAuth + MCP contract tests
dotnet test tests/Termin.Integration     # Radicale, Baïkal, Nextcloud via Testcontainers (needs Docker)
dotnet format --verify-no-changes
```

CI runs all of the above on every push and pull request. The integration suite starts real CalDAV servers in Docker and runs every tool through both expansion paths: server-side `<expand>` and forced client-side expansion. To use a server that is already running instead, set `TERMIN_IT_RADICALE_URL` (plus `_USER` and `_PASSWORD`). To pull from a mirror, set `TERMIN_IT_NEXTCLOUD_IMAGE=…`. To skip a server, set `TERMIN_IT_BAIKAL_SKIP=1`.

`tests/fixtures/` holds anonymized real-world `.ics` files, one provider quirk each.

## Roadmap

| Milestone | State |
|---|---|
| Read-only tools, discovery, static bearer token; Radicale, Baïkal and Nextcloud in CI | done |
| Writes with ETags, recurrence scopes, VTODO tools | done |
| Built-in OAuth 2.1 + DCR; works as a claude.ai custom connector | done |
| Setup page, multi-account, metrics, Docker image on GHCR, Unraid template | done |
| Release verification of the Fastmail and iCloud profiles against real accounts | open |
| Listing in the MCP server registry | open |
| Google Calendar (CalDAV access needs OAuth, not a password) | planned |
| Optional OIDC login delegation instead of the admin password | planned |

## License

[MIT](LICENSE)
