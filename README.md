# Wiring Registry

Central configuration manager that wires AIPC apps to each other. Every store app
registers a standardized **wiring manifest** (what it needs, what it offers); the
registry resolves values across installed apps and pushes changes as soon as a
provider appears, rotates a key, or is uninstalled.

The registry is the non-UI half of the platform: the Center (Python/ops) will only
read/write configuration **through this API** in the future (see
[Target state](#target-state-center-ui--registry)).

- .NET 10 (LTS), ASP.NET Core Minimal API
- EF Core + SQLite (single file, container volume)
- No external dependencies — deployable as one container

## Concepts

| Concept | Meaning |
|---|---|
| **App manifest** | Standardized JSON per store app: `requires` (slots of services the app needs) + `provides` (offerings/endpoints the app exposes). |
| **Installation** | One installed app instance (`app_id` + optional `instance` label). Holds manifest, baseline overrides, API token, webhook URL, revision, heartbeat status. |
| **Resolution** | Computed view of an installation's required values: provider values → static overrides → baseline → defaults. Includes a flattened `env` map ready to write into the app's `.env`/compose. |
| **Subscription** | Created automatically at registration from `requires`. |
| **Event + webhook/poll** | When a provider's resolved values change for a subscriber, a `provider.updated` event is queued and pushed to the subscriber's webhook; apps can also poll. |
| **Heartbeat** | Apps mark themselves `connected`; installations without a fresh heartbeat go `stale`. |

## Manifest schema (JSON)

 snake_case on the wire; PascalCase/camelCase is also accepted on input.

```jsonc
{
  "id": "cyberverse",                 // store catalog id, [a-z0-9_-]
  "display_name": "CyberVerse",
  "format": "wiring-app/1",

  // Services the app NEEDS.
  "requires": [
    {
      "app": "livekit",               // provider app id (store catalog id)
      "service": null,                // optional named offering of the provider
      "optional": true,               // app keeps running (placeholders) if provider absent
      "description": "Voice/video rooms; placeholder until livekit is installed",
      "slots": [
        { "name": "url",        "type": "url",  "required": true,  "default": "wss://unset.example.com" },
        { "name": "api_key",    "secret": true, "required": true,  "default": "unset" },
        { "name": "api_secret", "secret": true, "required": true,  "default": "unset" }
      ]
    },
    {
      "app": "model-manager",
      "slots": [
        { "name": "base_url", "default": "http://aipc-model-manager:8010/v1" }
      ]
    }
  ],

  // What the app OFFERS to other apps (provider-only apps may omit `requires`).
  "provides": [
    {
      "name": "default",              // offerings are named; consumers select via requires[].service
      "values": {                     // published values (non-secret)
        "url": "wss://lk.prod.example.com",
        "api_key": "APIxxxxKEY"       // secrets normally come from the provider's install-time config, not the manifest
      },
      "env": { "LIVEKIT_ADDITIONAL": "x" },   // verbatim env pairs for consumers
      "endpoints": [
        { "name": "ws", "host": "aipc-livekit", "port": 7880, "auth": "none" }
      ]
    }
  ]
}
```

### Slot fields

| Field | Type | Meaning |
|---|---|---|
| `name` | string | Slot name; becomes part of the env key. |
| `type` | `string` (default), `number`, `bool`, `url` | Value type hint. |
| `required` | bool | App cannot start without it **and** the requirement is non-optional. |
| `default` | string | Placeholder used when the provider is absent or does not publish the slot. |
| `secret` | bool | Credential — never listed in admin listings, only returned via the authenticated resolve endpoint. |
| `static` | string | Hard override supplied at registration; wins over everything. |
| `source` | string | Read a *renamed* provider value/endpoint (e.g. slot `ws_url` with `source: "ws"` reads the provider's endpoint named `ws`). |

### Resolution order (per slot)

1. `static` (registration-time override)
2. Consumer **baseline** value (env key, see below)
3. Provider value: offering `values[source ?? name]` → endpoint URL of endpoint named `source ?? name` → provider baseline
4. `default` (marked `is_default: true`)
5. Nothing: `missing` (provider installed, slot unpublished) or `provider_missing` (provider not installed)

### Env key naming

`{APP}_{SERVICE}_{SLOT}` uppercased, dashes → underscores. Examples:

- `livekit` + slot `url` → `LIVEKIT_URL`
- `livekit` service `main` + slot `api_key` → `LIVEKIT_MAIN_API_KEY`
- `model-manager` + slot `base_url` → `MODEL_MANAGER_BASE_URL`

The `env` map in a resolution is exactly what an app writes into its `.env` /
compose environment — no name translation needed on the app side.

## REST API (v1)

Base path `/api/v1`. Swagger UI at `/swagger`.

### App-facing (auth: `Authorization: Bearer <api_token>` — the token issued at registration)

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/resolve` | Current resolved values + flat `env` map + revision. |
| `POST` | `/heartbeat` | Mark `connected`, ack current revision. |
| `GET` | `/events` | Poll: undelivered events + fresh resolution (marks them delivered/acked). |
| `POST` | `/ack` | Acknowledge a revision (`{"revision": N}`) after applying new values. |

### Admin (auth: `X-Wiring-Admin: <Wiring:AdminKey>` header)

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/register` | Register/re-register an installation. Body: `{manifest, baseline?, instance?, webhook_url?}`. Returns `installation_id`, `api_token` (once, on first registration), `revision`, and the initial `resolution`. |
| `DELETE` | `/apps/{app_id}?instance=` | Uninstall; queues `provider.uninstalled` for subscribers. |
| `GET` | `/apps` | List installations (status, revision, requires/provides summary). |
| `GET` | `/apps/{app_id}/manifest` | Fetch a stored manifest (not secret). |
| `GET` | `/health` | Liveness. |

### Events

Queued per subscriber installation, delivered via webhook (POST with Bearer token,
retry up to 5 attempts) or polling:

| Event | Meaning |
|---|---|
| `provider.updated` | A required provider (re)appeared or its resolved values changed. |
| `provider.uninstalled` | Provider removed — fall back to defaults. |
| `secret.rotated` | (reserved for explicit rotation notices) |
| `manifest.updated` | The consumer's own manifest was re-registered. |

Fan-out is diff-based: an event is only queued when the subscriber's resolved `env`
actually changes (a provider whose resolved value equals the consumer's default is a
no-op).

## Example: livekit → cyberverse (the first use case)

```
t=0  CyberVerse installs. LiveKit is NOT installed.
     POST /register {manifest: cyberverse, ...}
     → resolution.env = { LIVEKIT_URL: "wss://unset.example.com",
                          LIVEKIT_API_KEY: "unset", ... }   (placeholders)
     CyberVerse writes these into its .env and starts degraded.

t=1  LiveKit is installed later (store install → registry).
     POST /register {manifest: livekit, provides: {values: {url, api_key, api_secret}}}
     → registry fans out: subscriber cyberverse's env changes
     → event provider.updated queued; webhook POSTed / pollable via GET /events.

t=2  CyberVerse receives the event, calls GET /resolve (or uses the resolution in
     the event poll), rewrites its .env, restarts, heartbeats.
```

## Deployment interface for apps (what a store app must implement)

1. **Register** at install: `POST /api/v1/register` with the app's manifest
   (+ any install-time baseline values, + a webhook URL if the app can receive one).
   Store the returned `api_token` and write the returned `env` into the app's env.
2. **React to changes**: either receive the webhook (Bearer-authenticated POST) or
   poll `GET /api/v1/events` on an interval; on `provider.updated` /
   `provider.uninstalled` re-resolve and rewrite `.env`/compose, then restart;
   `POST /ack` with the revision once applied.
3. **Heartbeat**: `POST /api/v1/heartbeat` periodically (recommended: every 30 s);
   the registry marks the installation `stale` after 90 s of silence.

## Migration path from store_catalog.json

Store manifests live in `stacks/ops/src/store_catalog.json` (format `aipc-app/2`).
A store-adapter (follow-up work) translates each entry into a wiring manifest:

| store_catalog.json | wiring manifest |
|---|---|
| `id` | `id` |
| `name` | `display_name` |
| `integration.llm.base_url = "OPENAI_COMPATIBLE_BASE_URL"` | `requires: [{app: "model-manager", slots: [{name: "base_url", default: "http://aipc-model-manager:8010/v1"}]}]` |
| `integration.search.base_url = "SEARXNG_API_URL"` | `requires: [{app: "searxng", slots: [{name: "api_url", default: "http://aipc-searxng:8080"}]}]` |
| cyberverse LiveKit settings (currently hand-wired in the app settings UI) | `requires: [{app: "livekit", optional: true, slots: [url/api_key/api_secret with placeholder defaults]}]` |
| `url` / `port` / `container` | `provides: [{name: "default", endpoints: [...]}]` |
| `env` (static values) | baseline values at registration, or `provides[].env` when they are offered to consumers |

## Target state: Center (UI) + Registry

Today the Center (Python/ops) owns app configuration. Target state:

- **Center = UI only.** The app settings pages (e.g. CyberVerse inference service
  credentials) read and write configuration exclusively through the registry API:
  the Center renders the registry's manifests/resolutions and forwards user edits
  as `POST /register` (baseline) calls.
- **Registry = state + wiring.** Installations, manifests, resolved values,
  subscriptions, events. Every app writes its own `.env`/compose from resolutions;
  the Center never touches app configs directly anymore.
- **Deployment stays in ops.** Store installs still run compose; they additionally
  call `POST /register` (the deployment interface above) as the last install step.

No Center integration is part of this repository/issue yet — that is follow-up work.

## Run

```bash
# dev
Wiring__AdminKey=dev dotnet run --project src/Wiring.Registry

# container
docker build -t wiring-registry .
docker run -d -p 127.0.0.1:8787:8080 \
  -e Wiring__AdminKey=$WIRING_ADMIN_KEY \
  -v wiring-data:/data wiring-registry
```

Configuration (section `Wiring` in `appsettings.json` or `Wiring__*` env vars):

| Key | Default | Meaning |
|---|---|---|
| `Database` | `Data Source=/data/wiring-registry.db` | SQLite path. |
| `AdminKey` | *(empty = admin endpoints disabled)* | Shared admin key. |
| `HeartbeatTimeoutSeconds` | `90` | After this, installations go `stale`. |
| `WebhooksEnabled` | `true` | Disable to run poll-only. |
| `PublicHost` | — | Substituted into `{PUBLIC_HOST}` URL templates of store manifests. |

## Tests

```bash
dotnet test
```

Covers manifest validation (ids, slots, duplicates, types, endpoints), the
resolution engine (static/baseline/provider/default precedence, renamed sources,
named services, env-key naming), and the full registration → provider-appears →
fan-out → rotate → uninstall flow against an in-memory SQLite store.
