# Nuvio Downloader

A .NET 11 Blazor Web App for manually viewing saved Nuvio movies, downloading an explicitly selected cached AIOStreams result, and deleting only files registered as managed by this app.

Automatic sync is intentionally not enabled. The same application operations are designed to support a future sync worker, Jellyfin refresh, and Home Assistant notification integration.

## Requirements

- .NET 11 SDK
- `ffprobe` (from FFmpeg), required to verify a video stream before publishing downloads
- Nuvio email/password and the Nuvio API client key in local `.env`
- AIOStreams manifest URL, configuration UUID, and configuration password in local `.env`
- Optional Jellyfin and Home Assistant settings in local `.env` (not used by the app yet)

## Local run

1. Copy `.env.example` to `.env` and fill the Nuvio/AIOStreams credentials. `.env` is ignored by Git. Leave optional Jellyfin/Home Assistant values blank until those integrations are implemented.
2. Keep the default local destination for initial testing:

   ```dotenv
   MEDIA_ROOT=./data/media/movies
   DOWNLOAD_STAGING_ROOT=./data/staging
   APP_STATE_DIR=./data/state
   MAX_DOWNLOAD_BYTES=107374182400
   FFPROBE_PATH=ffprobe
   ```

3. Run the app from the repository root:

   ```sh
   dotnet run --project src/NuvioDownloader.Web
   ```

The app loads `.env` only when a process environment variable with the same name is not already set. Use a shell or deployment environment variable to override local settings. `ADMIN_USERNAME` and `ADMIN_PASSWORD` protect the entire application; protect `.env` with restrictive permissions. These values must never be shown in the UI or logs, and there is no default administrator account. Direct HTTP login is rejected.

### Cloudflared HTTPS proxy

The app can recognize HTTPS terminated by the Home Assistant Cloudflared add-on only when `TRUSTED_PROXY_IPS` contains the **exact source IP address observed by the app** for that connector. Do not use the whole LAN as a trusted proxy network. Forwarded headers are limited to one hop and ignored from all other peers. The tunnel origin is `http://192.168.0.169:80`; its final hop to the app remains HTTP. Cloudflare Access is optional defense in depth; the app itself requires administrator sign-in for Movies, Settings, Logs, and all interactive operations. Direct HTTP login continues to return 426. Verify the HTTPS hostname and administrator login before sending credentials.

## Run with Docker

Docker Compose is the recommended way to try the app. Docker builds the .NET 11 image and installs `ffprobe` in the runtime container. Your local `.env` is passed to the container but is excluded from the Docker build context and image.

1. Copy `.env.example` to `.env` and fill in the Nuvio and AIOStreams settings.
2. If your host user/group IDs are not `1000`, set `LOCAL_UID` and `LOCAL_GID` in `.env` to the output of `id -u` and `id -g`. This keeps files created in the mounted data directory owned by your user.
3. Build and start the container:

   ```sh
   mkdir -p data/media/movies data/staging data/state
   docker compose up --build -d
   ```

4. The Compose endpoint is HTTP-only and direct login is rejected. For interactive local use, configure non-default `ADMIN_USERNAME` and `ADMIN_PASSWORD` in `.env`, then run `dotnet run --project src/NuvioDownloader.Web --launch-profile https` and open <https://localhost:7071>. Trust the local .NET development certificate as prompted. Never enable credentials over the HTTP endpoint.

Movies, staging files, application state, and the managed-file registry are persisted under `./data`, mounted at `/app/data` inside the container. Compose overrides the media paths to container paths; the host media directory remains `./data/media/movies`.

To see container logs, run `docker compose logs -f`. Stop the app with `docker compose down`; your data remains under `./data`.

## Proxmox Docker LXC deployment

The `compose.lxc.yaml` file is for the unprivileged Docker LXC only. It uses an image published to the private GHCR package and assumes the Proxmox host already bind-mounts the SSD media directory at `/media` inside the LXC:

```text
Proxmox: /mnt/pve/ssd-kingston/media/movies      → LXC: /media/movies
Proxmox: /mnt/pve/ssd-kingston/media/.nuvio-staging → LXC: /media/.nuvio-staging
LXC:     /opt/nuvio-downloader/state             → app: /app/data/state
```

The container receives only the `movies` and `.nuvio-staging` folders, not the sibling `tv` directory. The media identity guard is enabled in this Compose file and fails closed if either expected marker is missing or has a different ID. Keep the registry and data-protection keys in local LXC state.

### Prepare the Proxmox SSD markers

Run once on the Proxmox host **only after confirming the SSD is mounted**. This writes two small marker files on the SSD and prints the ID to copy into the LXC `.env`:

```sh
mountpoint -q /mnt/pve/ssd-kingston || { echo "Kingston SSD is not mounted"; exit 1; }
test -d /mnt/pve/ssd-kingston/media/movies || exit 1
test -d /mnt/pve/ssd-kingston/media/.nuvio-staging || exit 1
MEDIA_STORAGE_ID="$(openssl rand -hex 16)"
printf '%s\n' "$MEDIA_STORAGE_ID" | tee \
  /mnt/pve/ssd-kingston/media/movies/.nuvio-storage-id \
  /mnt/pve/ssd-kingston/media/.nuvio-staging/.nuvio-storage-id
printf 'Set MEDIA_STORAGE_ID=%s in the LXC .env\n' "$MEDIA_STORAGE_ID"
```

Do not generate a new marker ID on every restart. If the SSD is absent at LXC startup, the mounted paths should not contain these markers; app operations and `/health/ready` then fail closed instead of creating local fallback directories.

### Publish and deploy an image

The GitHub Actions workflow `.github/workflows/publish-container.yml` runs the test suite on pull requests. Pushes to `master` publish tested images only when application, test, or image-build inputs change; documentation and deployment-only changes do not publish a new image. Version-tag pushes publish tested images to `ghcr.io/dani-rodr/nuviodownloader`, including a `sha-<full-commit>` tag and `latest`. Use the full-SHA tag for deployment; treat it as a stable reference for that source revision, not as a registry-enforced immutable tag. The package should remain private. GitHub Actions receives no Nuvio or AIOStreams credentials. Publishing an image does not replace the running container immediately; the enabled LXC timer detects and safely applies a new image digest after its configured interval and maintenance-idle checks.

For the first deployment, copy `compose.lxc.yaml` and `.env.example` to `/opt/nuvio-downloader` in the LXC (for example, with `scp` from the development machine). Create local state owned by UID/GID 1000:

```sh
install -d -o 1000 -g 1000 -m 0750 /opt/nuvio-downloader/state
cd /opt/nuvio-downloader
cp .env.example .env
chmod 600 .env
```

Edit `.env` locally and set the integration credentials, `ADMIN_USERNAME` and `ADMIN_PASSWORD` to non-default values, `IMAGE_TAG` to the full SHA tag from the successful Actions run, and `MEDIA_STORAGE_ID` to the exact ID printed on Proxmox. Configure `TRUSTED_PROXY_IPS` to the exact Cloudflared connector source IP (`192.168.0.134` for the current plan) only after confirming that IP. `LXC_HOST_PORT=80` publishes the app on the default HTTP origin port; the app trusts forwarded HTTPS only from the configured connector. All application pages require administrator authentication. Never replace an existing deployment `.env` with `.env.example`; preserve unrelated values and mode `0600`.

Create a GitHub classic personal access token with **read:packages** permission. Enter it at the prompt (do not put it in shell history or `.env`) and authenticate the LXC’s Docker client:

```sh
read -rsp 'GHCR read:packages token: ' GHCR_TOKEN; printf '\n'
printf '%s' "$GHCR_TOKEN" | docker login ghcr.io --username dani-rodr --password-stdin
unset GHCR_TOKEN
```

Then validate the Compose settings and start the service:

```sh
cd /opt/nuvio-downloader
docker compose --file compose.lxc.yaml config --quiet
docker compose --file compose.lxc.yaml pull
docker compose --file compose.lxc.yaml up -d
docker compose --file compose.lxc.yaml ps
```

Open `http://<LXC-IP>`. Check `docker compose --file compose.lxc.yaml logs -f` and `curl -fsS http://127.0.0.1/health/ready` from the LXC. Readiness is HTTP 200 only when the app can read both expected SSD markers; otherwise it returns 503 without exposing path details.

### Manual update and rollback

The initial workflow intentionally does **not** replace running containers automatically. Wait until no job is queued, searching, downloading, or validating, then edit `.env` to set `IMAGE_TAG` to the new full-SHA tag and run:

```sh
docker compose --file compose.lxc.yaml pull
docker compose --file compose.lxc.yaml up -d
docker compose --file compose.lxc.yaml ps
```

If the new image fails, restore the previous `IMAGE_TAG` and repeat those commands. Keep the previous image tag and local state; do not prune images until the update is verified. Production now runs Release B with durable recovery for explicitly requested downloads.

### Restricted update helper and credential changes

The repository contains an LXC-side helper (`ops/lxc/nuvio-downloader-update.py`) and systemd timer. In production LXC 106, the helper and timer are installed and enabled, and the app exposes the four restricted control mounts. The 2026-11-14 rollout deployed commit `0cbb5b2b32498d961b9663cc4cd495ef66c47365` at image digest `sha256:9124d7eb24990ca3fff300261517ddc60b11854d86b4961df9dea0fe5f2eb4927`. The controlled helper apply passed readiness; post-restart verification confirmed SQLite schema version 2 and `quick_check=ok`, an empty download queue, and a fresh `Released` idle acknowledgment with zero active operations. The updater timer was restored and verified active. A restricted online database backup and the previous updater helper were retained before rollout.

When approved, copy the helper, `ops/lxc/systemd/nuvio-downloader-update.service`, `ops/lxc/systemd/nuvio-downloader-update.timer`, and `ops/lxc/install-update-helper.sh` into the LXC, then run the installer as root from the directory containing those files. It creates only the dedicated control directories and installs the fixed-path helper/service without enabling the timer. Provision a separate GitHub credential with **read:packages only** using `ops/lxc/provision-ghcr-read-credential.sh`; the token is entered without terminal echo and stored root-only under `/opt/nuvio-downloader/control`. Do not reuse or expose the web app's permissions to Docker or the Docker socket.

Settings can save nonsecret update preferences and request a manual check. Updates default ON only when settings are absent; an explicit opt-out is preserved, while corrupt, incomplete, or unsupported settings fail closed to OFF in both app and helper. Production currently has an explicit ON preference. The root helper pins the discovered image digest, validates the SSD identity markers, closes admission through the app's expiring maintenance request, waits for a fresh idle acknowledgment, replaces the container, and verifies health plus a new-container idle acknowledgment. Failed readiness attempts roll back to the previous image digest. The enabled timer checks every five minutes but honors the configured 15-minute, hourly, six-hour, or daily interval; it does not use webhooks. A GitHub push publishes an image but does not directly replace the container; the LXC timer detects and safely applies the published image.

The repository is developing a separate C# updater executable. CI now produces a versioned, self-contained Linux x64 binary artifact and checksum on non-PR runs. `ops/lxc/install-updater-binary.sh` can verify and stage that binary with a retained rollback copy, but it does not install or enable a service. The production timer still runs the Python helper; no C# updater handoff or push-triggered updater deployment is active. Do not run the binary installer or switch services until the updater parity, compatibility, and coordinated rollout gates in `TODO.md` are complete.

Integration credentials in Settings are write-only. Blank fields preserve existing values, and removal requires selecting the matching **Clear** box. The browser/app submits only allowlisted fields to the restricted helper; `ADMIN_USERNAME` and `ADMIN_PASSWORD` are never accepted by this path. Credential application drains work, preserves unrelated `.env` lines and mode `0600`, restarts the app, and verifies readiness. An interrupted credential transaction does not persist a plaintext backup; it fails closed for operator recovery, and the maintenance request expires rather than being renewed indefinitely.

Release B's coordinated replacement succeeded: the app was healthy at the pinned digest, a fresh post-start idle acknowledgment was verified, all four control mounts and UID 1000 access were checked, and the helper reported `UpToDate` with automatic updates on. The subsequent rollout and its verification are recorded below. User-requested jobs restart from byte zero after cached-source re-resolution following an update or rollback; no byte-range continuation is implemented or promised.

The initial source-size scan was deployed from commit `fe505d3b2139d5cfa76d318137555a41fb49af15` at image digest `sha256:67518fde414b8a861f0e943504a7eda6fd24bffbe8cc090577525f3c65b8c37e`. The previous revision's initializer was tested against an isolated database carrying the additive migration-history row before rollout. A restricted online backup of the production SQLite cache was verified before migration; post-deployment readiness, migration version, scan outcomes, fresh idle acknowledgment, and updater-timer restoration were confirmed. The subsequent 2026-11-14 rollout is recorded above.

Do not start deployments until the current SSD mount, markers, and ACLs have been verified from inside LXC 106. No Proxmox mount or firewall settings are changed by this repository.

### VS Code tasks and Ctrl+B

The default VS Code build task **Docker: Build and run Nuvio Downloader** creates the local data directories, then runs `docker compose up --build -d`. Run it with **Ctrl+Shift+B**, or use the command palette and choose **Tasks: Run Build Task**. The **Docker: Stop Nuvio Downloader** task runs `docker compose down`.

This workspace task also sets **Ctrl+B** as your personal VS Code shortcut for **Tasks: Run Build Task**. It overrides VS Code's default Ctrl+B sidebar toggle; change or remove that shortcut in Keyboard Shortcuts if you prefer the sidebar behavior.

## Current behavior and safety

- The Movies page reads the last complete Nuvio movie snapshot from SQLite, so page navigation does not wait for Nuvio. A single background checker runs at startup and every `LIBRARY_CHECK_INTERVAL_MINUTES` (default 15, valid 5–1440); **Check Nuvio now** requests an immediate refresh. Failed or incomplete checks retain the prior snapshot. The first complete check establishes a baseline; later additions/removals appear under Changes. Removal from Nuvio never deletes local files or cancels downloads.
- The web UI uses a dark-only responsive layout. Movies can be selected individually or as a visible group; bulk download queues eligible selections through the existing coordinator, while bulk deletion confirms only registered app-managed files. Nuvio library entries are never deleted.
- The storage overview shows actual disk use, active-download estimates, and how many remaining saved movies with known sizes fit, considering newest saved movies first, skipping items that do not fit, and preserving `MIN_FREE_SPACE_BYTES`. Expired size estimates remain usable for rough planning but are called out as stale; unknown sizes are excluded. This projection never queues downloads or reserves disk space, and actual source sizes/staging requirements may differ. After a complete cached library snapshot is available, the app performs an initial background estimate pass with at most two source searches at once; it also checks newly saved movies once. It persists safe terminal status separately from the five-minute size estimate, so expiry and restart do not automatically repeat completed checks. Failed checks are retried only when explicitly requested. Individual/selected manual checks remain available. Library-check requests do not search sources. Downloads still re-resolve and authorize a source, independent of estimates.
- Settings keeps integration secrets write-only and Jellyfin/Home Assistant are configuration-only placeholders. Logs display the existing bounded redacted event data. Sign-out requires confirmation; login retains the HTTPS, antiforgery, rate-limit, and administrator protections.
- Download is manual. Only AIOStreams results marked cached, associated with a named source, and containing an HTTPS URL are eligible; source names indicating Jellyfin, a local library, or Nuvio are skipped.
- Downloads run in a hosted worker, enforce a maximum size and storage reserve on staging and destination, validate a video stream with `ffprobe`, and publish through a destination-filesystem partial file without overwriting an existing file.
- `nuvio.db` and its WAL files store the movie snapshot, check/change history, five-minute source-size summaries, context-scoped initial-check status/size/timestamp, and versioned application update preferences. `app-settings.json` remains a revisioned rollback projection for the existing helper and older binaries. `cache-generations.json` still stores opaque account/source generation IDs. Credentials, tokens, addon URLs, candidate/stream URLs, and headers are not stored in SQLite. The first library snapshot is not treated as a mass-add event.
- Relevant credential submissions through Settings first persist a pending cache fence. Library/source cache reads and new source checks stay blocked until the app observes a durable helper acknowledgment with the exact request ID and a resolved outcome; recovery-required and mismatched/missing acknowledgments remain fenced. Nuvio changes invalidate the library and source scopes; AIOStreams changes invalidate source estimates. Another credential submission is rejected while one is pending. This local helper protocol change is not deployed. If integration configuration is edited outside Settings, operators must also change the corresponding nonsecret generation label in `.env` (`NUVIO_LIBRARY_PROFILE_GENERATION` or `AIOSTREAMS_SOURCE_GENERATION`) and restart; labels trigger fresh opaque random scopes and are not cache IDs.
- Use `SqliteOnlineBackup.CreateAsync` in `NuvioDownloader.Infrastructure.Library.SqliteOnlineBackup` to make a consistent SQLite online backup in a restricted directory; use `RestoreAndValidateAsync` only with a new isolated target to verify restore and integrity. No production restore action or UI is provided. Never copy only `nuvio.db` while the app is running; backup artifacts contain private library metadata and must be protected and kept outside webroot.
- Settings, the managed-file registry, and requested-download recovery are mirrored to SQLite with rollback-readable JSON projections. These bridges were deployed in the 2026-11-14 rollout and the production database passed integrity/schema checks afterward. Missing/corrupt registry or queue projections are repaired only from consistent recorded SQLite state; legacy JSON edits are imported. Old-binary writes, crash/power-loss behavior, and rollback restore compatibility still require isolated production-copy validation; JSON projections remain in place and must not be removed until those checks and a separately approved cutover are complete.
- Delete-local is available only for files in the managed registry; it does not unsave items from Nuvio.
- The app persists minimal user-requested job/checkpoint metadata and restarts interrupted or maintenance-paused downloads from byte zero after re-resolving an authorized cached source. Signed URLs, credentials, and sensitive headers are not persisted. Managed-file records persist locally as JSON.
- No Nuvio library modifications, automatic deletion, eviction, Jellyfin API request, or Home Assistant API request is performed.
- Movies, Settings, Logs, Blazor interactive endpoints, and their operations require the env-configured Administrator login. Generic health checks and nonsecret static assets are anonymous. Login and credential entry require HTTPS recognized from the actual connection or exact trusted proxy; direct HTTP and spoofed forwarded headers are rejected.

## Folder structure

```text
src/
  NuvioDownloader.Core/           Domain models and integration contracts
  NuvioDownloader.Application/    Library use cases
  NuvioDownloader.Infrastructure/ Nuvio, AIOStreams, storage, download worker
  NuvioDownloader.Web/            Blazor UI and host
tests/
  NuvioDownloader.Tests/
```

`MEDIA_ROOT` is intentionally a local test path now. SMB/NFS setup and the Proxmox mount should be handled separately later; the application should receive only the mounted media directory, never Proxmox root credentials.
