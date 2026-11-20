# Nuvio Downloader

A .NET 11 Blazor Web App for managing saved **movies only** from a Nuvio library. It displays the last complete library snapshot and local storage state, lets an administrator request downloads from eligible cached AIOStreams sources, and can delete only files registered as managed by this application.

Nuvio remains the preferred library/client. Library refresh is detection-only: it does not edit Nuvio. An optional, off-by-default **Auto-manage** control can queue eligible currently saved and future movies, delete any app-managed movie file after two successful checks confirm it was unsaved, and reclaim space by evicting the oldest automatically managed movies. Unregistered files are never deleted. Optional Jellyfin integration adds its filesystem movie items to the local movie view; Home Assistant integration is not included.

## Requirements

- .NET 11 SDK for local development, or Docker for container use
- Docker Compose for local/container workflows
- Nuvio and AIOStreams credentials in a private local `.env`; Jellyfin credentials are managed separately in Settings and encrypted in SQLite; see [Configuration](#configuration)
- A non-default `ADMIN_USERNAME` and `ADMIN_PASSWORD`; there are no default admin credentials

## Quick start: local development

1. Copy `.env.example` to `.env`; fill in the required Nuvio/AIOStreams and administrator settings. Jellyfin is optional. Keep `.env` private (mode `0600` is appropriate); it is ignored by Git. Never paste its values into logs, issues, or chat.
2. Run the HTTPS launch profile from the repository root:

   ```sh
   dotnet run --project src/NuvioDownloader.Web --launch-profile https
   ```

3. Open <https://localhost:7071> and trust the local ASP.NET Core development certificate if prompted. The profile also opens an HTTP listener, but login and credential entry reject untrusted HTTP; use HTTPS for interactive access.

The app reads `.env` only when a same-named process environment variable is not already set. Environment variables therefore override local values. For this WSL workspace, use `dotnet.exe` via PowerShell, for example:

```powershell
dotnet.exe run --project src/NuvioDownloader.Web --launch-profile https
```

## Run with Docker Compose

The default `compose.yaml` builds the .NET image, runs as the configured numeric UID/GID, and persists app data under `./data`.

```sh
cp .env.example .env
mkdir -p data/media/movies data/staging data/state
docker compose up --build -d
docker compose ps
docker compose logs -f
```

Set `LOCAL_UID` and `LOCAL_GID` in `.env` to `id -u` and `id -g` if your local account is not 1000:1000. Compose publishes HTTP on loopback by default (`127.0.0.1:5082`); direct HTTP is not a trusted login transport. For browser sign-in, use the local HTTPS launch profile above or configure a verified HTTPS proxy. Stop the container with `docker compose down`; data remains under `./data`.

## Configuration

`.env.example` documents the available variables. The main groups are:

- **Nuvio:** account credentials, API client key, an initial optional profile ID from `.env`, API base URL, library-check interval, and opaque profile-generation label. After startup, the selected profile is stored in the SQLite application settings row. When the account has multiple profiles, use Settings → Nuvio profile → **Load profiles** and save the desired profile; this invalidates the old library scope and immediately refreshes without changing `.env` or restarting the app.
- **AIOStreams:** manifest URL, configuration UUID/password, and opaque source-generation label.
- **Jellyfin (optional):** server root URL and API key are stored encrypted in SQLite through ASP.NET Data Protection. Settings offers an explicit one-time import from legacy `JELLYFIN_BASE_URL` / `JELLYFIN_API_KEY` environment settings; import leaves `.env` unchanged. Saving or clearing Jellyfin settings permanently marks the import complete, so legacy values cannot reappear. Back up `APP_STATE_DIR/keys` separately from SQLite: without the matching Data Protection key ring, encrypted settings cannot be recovered. Keep that directory restricted to the app UID and include it in a protected backup/recovery plan. Other integrations are not migrated by this feature. Jellyfin-visible movie path and cache-generation label remain deployment settings; the visible path must map to the same host media directory as `MEDIA_ROOT`. Syncs are cached and periodic/manual; connection checks and sync controls are on Settings. Jellyfin is never asked to delete media: a Jellyfin-only item can be locally deleted only when its path maps unambiguously to a managed-file registry entry.
- **Administrator:** `ADMIN_USERNAME` and `ADMIN_PASSWORD`, configured locally only.
- **Storage:** `MEDIA_ROOT`, `DOWNLOAD_STAGING_ROOT`, `APP_STATE_DIR`, free-space reserve, maximum download size, and `FFPROBE_PATH`.
- **Deployment:** local Compose UID/GID and port; LXC image tag, media identity, bind address/port, and exact trusted proxy IPs.

Treat addon URLs as secrets because they may embed private configuration tokens. Do not put credentials in source, command-line arguments, or diagnostic output. If Nuvio/AIOStreams configuration is changed outside the Settings helper, also change its corresponding nonsecret generation label (`NUVIO_LIBRARY_PROFILE_GENERATION` or `AIOSTREAMS_SOURCE_GENERATION`) so old-account cache data cannot be reused. Jellyfin server credentials are managed from Settings; its visible-path and cache-generation labels remain deployment configuration. The labels are not secrets or cache keys.

The restricted integration credential editor covers Nuvio and AIOStreams. Jellyfin has its own Settings workflow backed by encrypted SQLite. Existing unrelated `.env` entries are left untouched and are not read or exposed by the application; the explicit Jellyfin legacy import is the sole exception and reads only the two named Jellyfin values server-side.

## Architecture

```text
src/
  NuvioDownloader.Core/           Domain models and integration contracts
  NuvioDownloader.Application/    Shared movie operations and storage projections
  NuvioDownloader.Infrastructure/ Integration clients, SQLite, storage, and workers
  NuvioDownloader.Web/            Blazor UI, authenticated MVC controllers, and web host
  NuvioDownloader.Updater/        Separate privileged updater and credential handler
tests/
  NuvioDownloader.Tests/
```

The Web App uses Blazor Interactive Server rendering, Razor Pages for login/logout, and feature-specific ASP.NET Core MVC controllers for its JSON API. All presentation timestamps are converted in the browser using its local timezone, with `Asia/Manila` as the fallback; stored values remain offset-aware and date-only display does not shift dates. `nuvio.db` in `APP_STATE_DIR` is the authority for complete movie snapshots, nonsecret estimates/settings, managed-file records, requested-download recovery, bounded events, and opaque cache generations/fences. Auto-manage ownership, saved-date eviction order, and removal confirmations are persisted with managed-file records. The Jellyfin URL and API key are the sole secret-configuration exception: they are encrypted with ASP.NET Data Protection before storage. Protection keys are held outside SQLite under `APP_STATE_DIR/keys` and require a separately protected backup. Legacy JSON files are validated one-time import sources, not ongoing stores. Credentials for other integrations, stream candidates/URLs, headers, and raw API responses are not persisted in SQLite. The removed Changes UI no longer writes membership history.

The app authenticates every application page and interactive operation with the configured Administrator role; only minimal static assets, generic health checks, and login are anonymous. Login and credential submission require verified HTTPS. Behind a TLS proxy, forwarded headers are trusted only from exact `TRUSTED_PROXY_IPS` values and one hop; never trust the whole LAN. Cloudflare Access is optional defense in depth, not a substitute for app authentication.

### Management API

The administrator-only, versioned JSON API is hosted by the same Web process at `/api/v1`; `/movies` is the canonical library page and `/` redirects there. API requests use the same HTTPS administrator login cookie as the UI. Obtain a request-verification token from `GET /api/v1/session/csrf` and send it in the returned header for every POST, PUT, or DELETE. API authentication failures return 401/403 responses rather than redirecting API clients to the HTML login page. Responses are marked `no-store`; cross-origin access is not enabled.

The controller-based API exposes these route groups:

| Group | Routes |
|---|---|
| System | `GET /system/status`, `GET /storage` |
| Movies | `GET /movies`, `GET /movies/{contentId}`, `GET /movies/{contentId}/source-estimate`, `POST /movies/{contentId}/source-checks`, `POST /movies/{contentId}/downloads`, `POST /movies/{contentId}/download-cancellation`, `DELETE /movies/{contentId}/managed-file`, `POST /movie-batches` (`download`, `check-sources`, or `delete-managed`) |
| Library | `GET /library/status`, `POST /library/checks` |
| Jobs | `GET /downloads` |
| Settings | `GET /settings`, `PUT /settings/library`, `PUT /settings/updates`, `PUT /settings/auto-manage`, `PUT /settings/integrations`; Jellyfin status/configuration/check/sync at `/api/v1/jellyfin/*` |
| Updates | `GET /updates/status`, `POST /updates/checks`, `POST /updates/update-now` |
| Logs | `GET /logs` with bounded limit and severity/code/content-ID filters; `afterId` supports incremental reads |

Integration-setting reads reveal only safe configuration status. Nuvio/AIOStreams credential submissions are write-only and retain the restricted helper path; Jellyfin uses dedicated write-only encrypted-configuration endpoints. Administrator credentials, secret values, environment dumps, stream URLs, headers, candidate objects, and managed-file absolute paths are never returned. Movie batches are capped at 50 IDs and report per-item outcomes. Updates remain digest-pinned and are applied only by the separate privileged updater. The API intentionally does not expose Docker, shell, filesystem, or raw infrastructure-log access. It does not offer OpenAPI/Swagger or general-purpose operation history.

## Current behavior and safety

- Movies render from the last complete SQLite snapshot. A hosted checker runs at startup and on the configured interval (default 1 minute); manual refresh is available. Failed/incomplete reads preserve the prior snapshot. The first successful read is a baseline.
- Source-size estimates never download media. An initial scanner can search saved movies with at most two concurrent source searches; terminal checks are not automatically repeated on estimate expiry. Users can explicitly retry. Starting a download re-resolves and revalidates its source.
- Downloads are user-initiated unless Auto-manage is explicitly enabled. When enabled, Auto-manage queues eligible movies already saved and future saves, excluding movies already local, active, or whose latest initial source check is `NoSources`; an unknown estimate or failed source check is not treated as proof that no source exists. All downloads use eligible cached HTTPS AIOStreams candidates with a named non-local source. They are staged, size/free-space constrained, reject obvious non-media responses, and are published only after successful transfer. The app does not run local video-content validation; it reports transfer and staging-to-library copy progress separately. Partial files are not treated as completed media.
- Downloaded status is based on a file verified present on configured storage, not Jellyfin membership. A safely mapped Jellyfin path can establish present or missing; unsafe/unmapped paths remain unknown. The “Not downloaded” view includes only Nuvio-saved movies confirmed missing from storage and excludes queued/downloading or unknown-availability items.
- Delete-local is limited to app-managed registry entries under `MEDIA_ROOT`; it does not unsave a Nuvio movie. A Jellyfin-visible movie whose ID differs from the download's ID can be matched by its stored path relative to the configured Jellyfin root, but only an unambiguous exact match to one registered app-managed path is deletable. Confirmation previews filename-matched sidecars or all contents of a dedicated movie folder; shared-root unrelated files are left alone. Missing or mismatched storage markers, symlink paths, changed file metadata, active downloads, and unregistered/ambiguous files block deletion. After local deletion the app requests a Jellyfin scan and shows that refresh as a separate operation. Auto-manage may delete any app-managed file, including manual downloads, only after two successful Nuvio snapshots confirm it is unsaved; it never deletes unregistered files.
- SQLite DB and WAL files must remain persistent and protected by app-UID filesystem permissions. Do not copy only the main DB while it is in use. Live backups use SQLite's online backup API and restore verification must use a new isolated state directory. Backups contain private library metadata.
- Auto-manage storage eviction is restricted to files marked as automatically managed in the SQLite managed-file registry, ordered by Nuvio saved date. It requires a known response Content-Length and preflights enough eligible managed bytes before deletion; unknown-size candidates and independent staging-space shortages do not trigger eviction. A movie evicted to make space is suppressed from automatic re-download while it remains saved; a later observed unsave clears that suppression. A known `NoSources` result is similarly skipped until unsave/resave; manual download remains available. Jellyfin membership is read-only and never authorizes deletion by itself; only the app's managed-file registry can authorize a local delete.

## Production: Proxmox Docker LXC

`compose.lxc.yaml` is for the unprivileged Docker LXC deployment. It expects the Proxmox SSD to be mounted into the LXC at `/media`, with separate movies and staging bind mounts; app state remains local and persistent under `/opt/nuvio-downloader/state`.

```text
Proxmox SSD movies      -> LXC /media/movies      -> app /app/data/media/movies
Proxmox SSD staging    -> LXC /media/.nuvio-staging -> app /app/data/staging
LXC local state        -> app /app/data/state
```

Only the movies and staging directories are exposed to the app, not neighboring media folders. Production requires matching host-created `.nuvio-storage-id` markers in both movies and staging. Missing/mismatched markers fail closed; the app must not create fallback storage. Do not change mounts, permissions recursively, or media ownership as a troubleshooting shortcut.

Create the marker files on the Proxmox host only after verifying the SSD is mounted. Run once, retain the printed ID, and set that same value in the LXC `.env` as `MEDIA_STORAGE_ID`:

```sh
mountpoint -q /mnt/pve/ssd-kingston || { echo "SSD is not mounted"; exit 1; }
test -d /mnt/pve/ssd-kingston/media/movies || exit 1
test -d /mnt/pve/ssd-kingston/media/.nuvio-staging || exit 1
MEDIA_STORAGE_ID="$(openssl rand -hex 16)"
printf '%s\n' "$MEDIA_STORAGE_ID" | tee \
  /mnt/pve/ssd-kingston/media/movies/.nuvio-storage-id \
  /mnt/pve/ssd-kingston/media/.nuvio-staging/.nuvio-storage-id
printf 'Set MEDIA_STORAGE_ID=%s in the LXC .env\n' "$MEDIA_STORAGE_ID"
```

Do not regenerate the ID on restart. If the SSD is absent, the markers must not be recreated on the LXC root filesystem; readiness and media operations should fail closed.

### Initial deployment prerequisites

Initial LXC provisioning is an operator task; do not run these steps against an existing deployment without a reviewed maintenance window.

1. Verify the SSD mount and create matching identity markers as described above.
2. Create `/opt/nuvio-downloader/state` owned by UID/GID 1000. Place `compose.lxc.yaml` and a locally configured `.env` there; set `.env` mode `0600`. Copy `.env.example` only for a genuinely new install. Never overwrite an existing `.env`.
3. Configure non-default administrator and integration credentials locally, plus `IMAGE_TAG` as the full commit SHA reference and `MEDIA_STORAGE_ID`. Configure `TRUSTED_PROXY_IPS` only with the exact verified Cloudflared connector source IP; do not use a LAN subnet. Keep the external hostname allowlist and app-wide authentication.
4. For a new install, validate Compose configuration and start the container with the full-SHA image reference. Verify `/health/ready`, marker enforcement, and administrator login over the configured HTTPS route before exposing it for normal use.
5. Install the C# updater using the verified versioned CI artifact, checksum, and a restricted SQLite recovery backup. Provision the updater's separate root-only read:packages registry credential with `ops/lxc/provision-ghcr-read-credential.sh`; verify the app, updater service, and fresh zero-work acknowledgment. Do not give the web container Docker or socket access.

The current origin is LAN HTTP behind the configured trusted HTTPS connector. The final connector-to-origin hop is HTTP and remains part of the trust boundary. Preserve the LAN-only firewall restriction until trusted HTTPS is configured and verified.

### CI, image publishing, and updates

`.github/workflows/publish-container.yml` tests pull requests. Code-changing pushes to `master` run tests, assign the next patch tag (`vMAJOR.MINOR.PATCH`), and publish the versioned image, `sha-<full-commit>`, and `latest` to the private `ghcr.io/dani-rodr/nuviodownloader` package. Documentation-only pushes do not release. Explicit version-tag builds remain supported. Stable releases are serialized and repeated runs for the same commit reuse its existing version tag. `latest` is the updater's release channel. The Settings page displays the OCI release version when present and falls back to the commit ID for development images. Use a full commit SHA reference; a tag is not registry-enforced immutable. CI receives no Nuvio/AIOStreams credentials.

The deployed update path is the self-contained C# updater installed by `ops/lxc/install-csharp-updater.sh`. Settings exposes **Check latest** and, when a newer image exists, an administrator-confirmed **Update now** action. Opening Settings checks availability. **Check latest** authenticates to the registry and inspects the current platform's manifest metadata; it does not pull image layers and is bounded to 25 seconds. The helper is triggered immediately through the restricted file control channel/systemd path unit, not a timer. Applying an update rechecks that the verified digest is still current, then pulls that exact image before cancelling queued work, closes admission, safely cancels downloads and source checks, waits for cleanup and critical file operations, and installs only the verified digest. Update-cancelled downloads are removed from recovery state and do not resume. The flow retains the restricted SQLite recovery backup, digest-pinned previous image, readiness checks, fresh zero-work acknowledgment, and rollback. Settings also offers **Restart application** only when the installed updater reports restart support; it uses the same restricted helper channel, cancels queued and active downloads/source checks, waits for cleanup and critical file operations, and verifies readiness plus a fresh zero-work acknowledgment without changing the image or configuration. A busy app defers the restart rather than being force-stopped. Install the current verified updater artifact to enable this action. Status communicates preparation, cancellation, download, installation, restart, completion, and failure. The systemd service uses `DOTNET_BUNDLE_EXTRACT_BASE_DIR` for its bundled native SQLite library. Do not replace the container with direct `docker compose up` as a routine update: that bypasses the maintenance and acknowledgment protocol. The updater remains the credential-change handler; its acknowledgment and cache-fencing protocol is unchanged.

The installer requires an exact verified updater checksum and a verified restricted pre-cutover SQLite backup. The root updater and web app communicate through a narrow file-based control channel. For manual operator actions, use the updater's documented request protocol and preserve its digest/acknowledgment checks; do not invent an alternate deployment path. Never prune rollback images or delete the restricted recovery backup as routine cleanup. Rollback and interrupted-transaction recovery have automated test coverage but should not be described as production-exercised unless separately verified.

For a live SQLite backup, use `SqliteOnlineBackup.CreateAsync` in `NuvioDownloader.Infrastructure.Library.SqliteOnlineBackup`. Verify a restore only with `RestoreAndValidateAsync` into a new isolated target; no production restore UI/command is provided.

## Development checks

From the repository root:

```sh
dotnet test NuvioDownloader.slnx --configuration Release
python tests/test_web_authentication.py
sh -n ops/lxc/install-csharp-updater.sh ops/lxc/provision-ghcr-read-credential.sh
git diff --check
```

In this WSL workspace, use `dotnet.exe` and Windows Python through PowerShell when required by the environment:

```powershell
dotnet.exe test NuvioDownloader.slnx --configuration Release
python.exe tests/test_web_authentication.py
```

See `TODO.md` for remaining product, testing, and operational work. See `AGENTS.md` for durable coding and safety requirements.
