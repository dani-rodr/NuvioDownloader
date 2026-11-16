# Agent instructions

## Project scope

- This is a .NET 11 Blazor Web App for manually managing saved **movies only** from Nuvio. Nuvio remains the user's preferred library/client experience.
- Downloads are explicitly user-triggered from authorized cached AIOStreams candidates unless the administrator enables the opt-in Auto-manage feature. When enabled, Auto-manage may queue eligible currently saved and future movies; after two successful snapshots confirm an unsave, it may delete any file in this app's managed-file registry. Storage eviction remains restricted to files marked automatic in the registry.
- Do not add TV/series support, unattended downloads, automatic eviction/reconciliation, Jellyfin API calls, or Home Assistant API calls unless the user explicitly requests that scope.
- Keep integrations behind interfaces and preserve the Core/Application/Infrastructure/Web boundaries. The web app and privileged C# updater are separate processes; never give the web container root or Docker socket access.

## Development and verification

- Follow nearby code style and inspect existing changes before editing. Keep changes scoped to the request.
- In this WSL workspace, invoke .NET with `powershell.exe -NoProfile -Command "dotnet.exe ..."`.
- Run focused tests for changed behavior; run `dotnet.exe test NuvioDownloader.slnx --configuration Release` for broad changes. Run `git diff --check` before finishing.
- Update `TODO.md` when milestones are completed or priorities change. Put setup, architecture, and operational explanations in `README.md`; do not turn this file into a changelog or rollout diary.

## Data, library, and downloads

- SQLite `nuvio.db` under `APP_STATE_DIR` is the authority for nonsecret app state. Never interpret DB errors/corruption, API errors, expired auth, partial pages, or incomplete syncs as an empty library. Apply only complete validated snapshots atomically; a first complete snapshot is a baseline.
- Library refresh detects membership changes only. Removal from Nuvio must not delete managed files, cancel jobs, or trigger downloads. A managed local movie remains accessible if Nuvio membership disappears.
- Never modify Nuvio library/addon settings during integration discovery. A movie's metadata is not a download URL. Source-size lookup must not download media; estimates are not authorization. On user-triggered download, re-resolve and revalidate an authorized cached source.
- Download only named, cached AIOStreams HTTPS candidates; reject local-library/Jellyfin/Nuvio sources. Stage, enforce transfer-size/free-space limits, reject obvious non-media responses, and publish only after a complete transfer. Do not run local video-content validation. Never expose partial media as final output or overwrite existing files.
- Deletion must use the persisted managed-file registry, remain constrained to `MEDIA_ROOT`, and refuse symlink/path/metadata changes. Never delete arbitrary existing library files.
- Jellyfin is read-only for movie files: never delete through Jellyfin's item-delete API. A Jellyfin-visible item may be deleted locally only when its path safely maps to exactly one app-managed registry entry under `MEDIA_ROOT`; present an explicit preview of the registered movie file and any associated sidecars or dedicated-folder contents. Keep storage-marker, path, symlink, metadata-change, maintenance, and active-download guards. Leave unregistered or ambiguously matched Jellyfin items untouched. After local deletion, request a Jellyfin scan and report scan progress/result separately; never unsave a movie in Nuvio as a side effect.
- On production SSD storage, matching host-created identity markers for movies and staging are mandatory. Missing/mismatched markers must block download, publication, and deletion; never create fallback directories. Do not change Proxmox mounts, shared-storage permissions, media ownership recursively, or other LXCs without explicit approval. This single-host layout uses direct bind mounts, not SMB/NFS.
- Persist only minimal nonsecret recovery state for explicitly requested downloads. After update/recovery, re-resolve an authorized source and restart from byte zero; do not persist URLs, credentials, sensitive headers, or claim byte-range continuation.

## Secrets, cache isolation, and authentication

- Never commit, print, or log credentials, access/refresh tokens, API keys, configured addon URLs, signed stream URLs, secret-bearing headers, or raw sensitive request/response data. `.env` is local-only; keep `.env.example` secret-free. Never echo secret values in diagnostics or actionable errors.
- SQLite must not contain credentials, headers, addon/stream URLs, candidates, or raw responses, except explicitly requested integration configuration encrypted with ASP.NET Data Protection. The current exception is Jellyfin server URL/API key only; any expansion requires explicit scope approval. Keep protection keys outside SQLite under `APP_STATE_DIR/keys`, restrict them to the app UID, and back them up separately with private application state. Jellyfin legacy env import is explicit and one-time; after DB save/import/clear, never fall back to legacy values. Keep event logs bounded, structured, and redacted; avoid progress/health-poll spam. Protect SQLite DB and WAL sidecars with app-UID permissions. Never copy just the main DB during active WAL writes.
- Nuvio and AIOStreams caches are isolated by opaque generations, not hashes of secrets. Settings-helper credential submissions rotate relevant scopes. External config edits require changing `NUVIO_LIBRARY_PROFILE_GENERATION` or `AIOSTREAMS_SOURCE_GENERATION`. Ambiguous/corrupt generation state fails closed.
- Credential changes durably fence affected cache scopes until a resolved acknowledgment for the exact request ID is observed. Missing, mismatched, or recovery-required acknowledgments remain fenced; never infer success from restart, request removal, or generic readiness. Credential requests use the explicit integration-key allowlist, bounded no-follow mode-0600 files, and the privileged updater. Never accept admin credentials or persist plaintext backups. Preserve unrelated `.env` values and mode `0600`; interrupted changes require operator recovery.
- Admin credentials are configured only in local `.env` as `ADMIN_USERNAME` and `ADMIN_PASSWORD`. Do not inspect, display, edit, or log them. No default credentials. Require the Administrator role on app pages and operations except minimal static assets, generic health, and login.
- Login and credential submission require verified HTTPS. For a TLS proxy, trust forwarded headers only from exact configured connector IPs with a one-hop limit; never trust an entire LAN or arbitrary forwarded headers. Preserve hostname allowlisting. Cloudflare Access is optional defense in depth, not a replacement for app authentication; the tunnel-to-origin HTTP hop remains trusted-boundary traffic.

## SQLite, backups, and updates

- SQLite is the sole target authority for snapshots/history, safe source-size summaries and initial-check states, settings, managed-file records, download recovery, bounded events, and opaque cache generations/fences. Legacy JSON files are one-time import sources only: validate and import transactionally, then remove after commit; no dual writes or old-binary re-import.
- Use SQLite's online backup API for live backups. Verify restores only in a new isolated state directory. Backup artifacts contain private library metadata; restrict permissions and keep them outside webroot.
- Application image updates are manual-only and separate from movie downloads. Settings opening checks current image availability; a confirmed update request executes the privileged helper immediately and applies only a newer exact verified digest. Do not retain automatic-update or check-interval controls.
- The C# updater is the sole image updater and credential-change handler. The update flow must verify availability before cancelling work, close admission atomically, safely cancel queued downloads/source checks/transfers, count cancellation cleanup plus previews/deletions, and let publication/deletion critical sections finish. An update-cancelled download must not resume after restart. Require a fresh zero-work acknowledgment after replacement and rollback, verify readiness, retain the restricted recovery backup, and preserve credential-change acknowledgment/cache fencing.
- Never deploy feature work to LXC 106 without focused tests, security review, and explicit user approval for a coordinated rollout. Preserve the current LAN-only HTTP restriction until trusted HTTPS is configured. Never kill active movie operations to meet an update deadline.

## Documentation

- Keep this file short and actionable: durable instructions for future coding sessions, not historical state. Put project/setup details in `README.md` and remaining work in `TODO.md`.
- Update this file when project scope, safety boundaries, or durable operational decisions change. Never put credentials or secret values here.

## Management API

- Keep management endpoints under `/api/v1` in the existing authenticated Web process; use the Administrator cookie session, verified HTTPS, and antiforgery validation on every state-changing request. Do not add a second credential store or cross-origin access without an explicit security review.
- Add endpoints to feature-specific attribute-routed MVC controllers; keep reusable workflows in Application and presentation DTOs/mapping in Web.
- Return explicit safe DTOs only. Never serialize source candidates, stream URLs/headers, integration secret values, raw helper responses, environment values, or managed-file absolute paths.
- Keep movie/library semantics and maintenance/storage safety rules shared with existing services. User-triggered APIs must not turn reads into remote work, bypass source revalidation, or relax managed-file deletion constraints.
- Keep image updates and credential changes routed through the restricted updater/helper control channel; never add Docker/socket/shell access to the Web process.
- Application event API/UI reads must remain bounded and redacted; do not expose raw container or infrastructure logs by reading files from the Web process.
- Render UI timestamps in the browser's local timezone, falling back to `Asia/Manila`; keep persisted/API timestamps offset-aware and do not timezone-shift date-only values.
