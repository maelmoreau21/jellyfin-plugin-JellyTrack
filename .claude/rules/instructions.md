#+ NOTE: Single reference file for AI agents working on the plugin.

![JellyTrack Plugin Logo](../../assets/banner.png)

# JellyTrack Plugin - AI Agent Instructions (v2.2.x)

IMPORTANT (for AI agents) - read this document before proposing changes.

- Do not hallucinate payload formats, event fields, or i18n keys.
  - Canonical sources: `JellyTrack.Plugin/Models/*.cs`, `JellyTrack.Plugin/Notifiers/*`, `JellyTrack.Plugin/Services/*`.
- Do not invent the server contract.
  - Canonical app source: `JellyTrack/internal/plugin/events.go` (Go).
- Respect endpoint conventions, event schema, and plugin key contract from the parent project.
- Recommended install method for end users: Jellyfin catalog via `manifest.json`.
- Do not commit, push, create branches, or merge without an explicit user request.

## 1. Overview

The JellyTrack plugin (C#) emits Jellyfin events to the JellyTrack app (Go).

Main pipeline:

1. Capture local events (start/progress/state/stop/library + heartbeat).
2. Standard JSON serialization (`System.Text.Json`).
3. HTTP POST to the configured endpoint (default `/api/plugin/events`).
4. Local retry with a bounded in-memory queue.

Goal: reliable, idempotent, low-noise telemetry.

## 2. Canonical stack

- Language: C# (`net10.0`, enforced by the `.csproj`)
- Patterns: `IEventConsumer<T>`, `IScheduledTask`, `IHostedService`
- Serialization: `System.Text.Json`
- Networking: `HttpClient` via `IHttpClientFactory`
- Jellyfin API: `Jellyfin.Controller` + `Jellyfin.Model` (`JellyfinPackageVersion=12.0.0`, `targetAbi` 12.0.0.0; tests use 12.4.0). Never compile against a version newer than `targetAbi`: Jellyfin then disables the plugin

## 3. Compatibility contract with JellyTrack app

Server reference: `JellyTrack/internal/plugin/events.go` (`allowedEvents`)

### 3.1 Event types emitted by the plugin

Source: `JellyTrack.Plugin/Models/*.cs`

- `Heartbeat`
- `PlaybackStart`
- `PlaybackProgress`
- `PlaybackStateChanged`
- `PlaybackStop`
- `SessionEnded`
- `LibraryChanged`

The server also accepts `MediaDownloaded` (aliases `ItemDownloaded`, `DownloadCompleted`).

Note: the server route must accept all emitted event types. Verify the app contract before changing payloads.

### 3.2 Required schema version

- `eventSchemaVersion` must be present on all payloads.
- Current plugin schema version: `3` (see `JellyTrack.Plugin/Models/PluginEvent.cs`).
- If the server contract changes, update both app and plugin docs.

### 3.3 Plugin key auth (hash-at-rest on app side)

- The plugin sends the raw key (never a hash) in a request header. Prefer an `https://` endpoint: see section 5.1.
- Supported and recommended headers:
  - `Authorization: Bearer <pluginKey>`
  - `X-Api-Key: <pluginKey>`
- Plugin source: `JellyTrack.Plugin/Services/JellyTrackApiClient.cs`.
- App side compares against the stored scrypt hash (`pluginApiKey`, peppered with `PLUGIN_KEY_PEPPER`) via timing-safe compare.

Important:
- Never attempt to reproduce the scrypt hash in the plugin.
- Never store the key outside the Jellyfin plugin configuration.

### 3.4 Multi-server scoped keys

- App format: `jts4.<jellyfinServerIdBase64url>.<HMAC-SHA256 signature base64url>` (`internal/api/settings_servers.go`).
- The plugin must pass this token as-is (no parsing).
- The server verifies the HMAC for that server ID (`verifyScoped` in `internal/plugin/events.go`) and checks it against the payload `serverId`.

## 4. Heartbeat policy (network performance)

Source: `JellyTrack.Plugin/Services/HeartbeatService.cs` + `JellyTrack.Plugin/PluginConfiguration.cs`

- First heartbeat is sent immediately on startup.
- Default interval: `600` seconds (10 minutes).
- Minimum interval: `300` seconds (5 minutes).
- Invalid or <=0 values fall back to 600 seconds.

Goal: reduce network noise while keeping a periodic health signal.

## 5. Robustness and resilience

Source: `JellyTrack.Plugin/Services/JellyTrackApiClient.cs`

- Background delivery (30s timeout); Jellyfin callbacks only enqueue.
- An event is delivered only when JellyTrack answers `{"success":true}`. Any other 200 is an error.
- Capture playback through `IEventConsumer<T>` only. Do not also subscribe to `ISessionManager` (duplicates, reordering).
- Retry queue is bounded by `RetryQueueSize` (default 500, min 10).
- Flush queued events before sending a new event.
- On failure the event stays first in the queue and is retried every 10s. HTTP 400/413/415/422 are discarded at once, HTTP 500 after 30 attempts.
- `GET /JellyTrack/Status` gives the last success and last error shown on the settings page.
- `PlaybackProgress` retries can be coalesced; see `JellyTrackApiClient`.

### 5.1 Transport security (post-quantum)

- `CreateSafeHttpClient` allows TLS 1.3 only (`SslOptions.EnabledSslProtocols = Tls13`), no redirects.
- .NET has no API to choose TLS key exchange groups. ML-KEM (`X25519MLKEM768`) comes from the host stack (OpenSSL 3.5+ or recent SChannel).
- The JellyTrack server enforces it: with `PQ_STRICT=true` (default) and native HTTPS, a classical handshake is refused.
- The server records the transport of each heartbeat (`details.transport`) and shows it in Admin > Plugin health.
- Do not add certificate-validation bypasses (`ServerCertificateCustomValidationCallback`).

## 6. Working structure (useful map)

- `JellyTrack.Plugin/Plugin.cs`: plugin definition + config page
- `JellyTrack.Plugin/PluginConfiguration.cs`: persisted options
- `JellyTrack.Plugin/PluginServiceRegistrator.cs`: DI/service registration
- `JellyTrack.Plugin/Api/JellyTrackController.cs`: admin plugin endpoints
- `JellyTrack.Plugin/Configuration/configPage.html`: configuration UI
- `JellyTrack.Plugin/Models/*.cs`: event contract
- `JellyTrack.Plugin/Notifiers/*.cs`: playback notifiers
- `JellyTrack.Plugin/Services/JellyTrackApiClient.cs`: HTTP client to app
- `JellyTrack.Plugin/Services/HeartbeatService.cs`: periodic heartbeat
- `JellyTrack.Plugin/Services/LibraryChangeNotifier.cs`: debounce/batch library changes

## 7. Plugin internationalization

- Files: `Localization/*.json`.
- `configPage.html` loads translations via the plugin endpoint.
- Any new UI key must be added in all plugin locales.

## 8. Zero technical-debt quality rules

Before finalization:

1. Verify contract compatibility with `JellyTrack/internal/plugin/events.go`.
2. Verify `eventSchemaVersion` for any new event.
3. Verify auth headers remain compatible (`Authorization` + `X-Api-Key`).
4. Run `dotnet build` and `dotnet test` on `plugin-jellytrack.sln`.
5. If the contract changes, update in parallel:
   - `JellyTrack/.claude/rules/instructions.md`
   - `jellyfin-plugin-JellyTrack/.claude/rules/instructions.md`
6. Ensure no real secrets are added to the repo (manifest/config/doc).

## 9. Reference commands

- Build plugin: `dotnet build JellyTrack.Plugin/JellyTrack.Plugin.csproj`
- Build and test solution: `dotnet test plugin-jellytrack.sln`
- Update manifest: `python scripts/update_manifest.py`

## 10. Anti-hallucination checklist

Always verify before proposing:

- `JellyTrack.Plugin/Models/*.cs`
- `JellyTrack.Plugin/Services/JellyTrackApiClient.cs`
- `JellyTrack.Plugin/Services/HeartbeatService.cs`
- `JellyTrack.Plugin/Configuration/configPage.html`
- `JellyTrack/internal/plugin/events.go`
- `JellyTrack/internal/settings/settings.go` (key generation)
- `JellyTrack/internal/api/settings_servers.go` (scoped `jts4` keys)

If in doubt: read the file, do not guess.

---

This document is the reference for JellyTrack Plugin v2.2.x.
Any contract change (payload, auth, schema version) must update this document in the same PR.