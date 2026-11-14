# TODO

## Discovery and contracts

- [x] Verify Nuvio email/password authentication, one-profile selection, saved movie IDs, timestamps, and pagination.
- [x] Verify the authenticated AIOStreams Search API; the newest saved movie currently returns no results and no source errors, while a control movie has candidates.
- [x] Verify a cached AIOStreams candidate redirects to a range-capable HTTPS media response using metadata-only requests; no media bytes were downloaded during discovery.
- [x] Select only cached HTTPS URL results with a named source; filter local-library/Jellyfin/Nuvio source names.
- [ ] Observe normal library polling after a user removes a saved item; do not programmatically modify Nuvio data.
- [ ] Verify Nuvio token refresh/expiry behavior before long-running automatic reconciliation.

## Manual Blazor MVP

- [x] Scaffold .NET 11 Core, Application, Infrastructure, Web, and test projects.
- [x] Build the default Blazor Interactive Server app with a saved-movies page.
- [x] Load Nuvio saved movies, sorted newest first, and show local storage usage/status.
- [x] Add manual AIOStreams search and accept only cached HTTPS URL candidates from a named non-local source.
- [x] Add a single background download worker with progress, cancellation, bounded queue, size limits, staging/destination free-space reserves, and safe HTTPS redirect handling.
- [x] Validate a video stream with `ffprobe` before publishing; reject obvious non-media content types.
- [x] Persist the managed-file registry and constrain delete-local to registered paths under `MEDIA_ROOT`, refusing symlink paths and changed file metadata.
- [ ] Persist download job state so status/recovery survives a process restart.
- [ ] Add focused tests for Nuvio response parsing/pagination, download size limits/cancellation, and redirect safety.
- [x] Add a local run guide and smoke-test the Blazor page against the configured Nuvio account.
- [x] Complete a manual movie download in the local test environment and verify the managed copy.

## Movies, Settings, Logs, and safe updates

- [x] Reserve optional Jellyfin/Home Assistant credentials and env-only administrator login settings; no new integrations enabled.
- [x] Add bounded redacted structured application events and Logs view.
- [x] Rename the library page to Movies and add Settings/Logs navigation.
- [x] Add env-only administrator login credentials and reject login over untrusted HTTP.
- [x] Require administrator authentication for Movies, Settings, Logs, and interactive endpoints; add logout, expiry revalidation, and local return-path checks.
- [x] Add exact-IP, one-hop forwarded-header trust for the Cloudflared HTTPS origin; ignore spoofed headers from untrusted peers.
- [x] Add versioned persistent update preferences with automatic updates defaulting off and fail-closed handling of corrupt settings.
- [ ] Set `TRUSTED_PROXY_IPS=192.168.0.134` in the deployment `.env` and verify the HTTPS administrator-login route (Cloudflare Access is optional defense in depth).
- [x] Add the HTTPS-only write-only integration credential editor and protected, allowlisted credential-to-env helper path; admin credentials remain excluded.
- [x] Add scheduled/manual image update checks, configurable frequency, opt-in idle-only application, and rollback in the uninstalled LXC helper.
- [x] Add in-process maintenance admission gate covering queued/in-flight downloads, source previews, and managed-file deletion.
- [x] Add app-side atomic maintenance request/acknowledgment protocol and bounded expiry handling.
- [x] Add the LXC root-helper control loop, env credential updates, bounded recovery, and fake-runner update/rollback tests.
- [x] Add explicit source preview and estimated download-size column.
- [x] Add maintenance/drain protocol and least-privilege scheduled LXC updater; keep automatic updates off by default.
- [ ] Complete a security review, validate helper behavior in the target LXC, and do one coordinated rollout after trusted HTTPS/admin bootstrap is available.

## Proxmox Docker LXC deployment

- [x] Add production Compose configuration using full-commit GHCR image tags, non-root UID/GID 1000, separate SSD movies/staging bind mounts, and local registry/Data Protection state.
- [x] Add required per-directory storage identity markers; fail closed when markers are absent or mismatched.
- [x] Add liveness/readiness endpoints and surface unavailable SSD storage in the UI.
- [x] Add GitHub Actions tests and publish tested images to GHCR only when application or image-build inputs change.
- [x] Document LXC, SSD marker, private registry authentication, manual update, and rollback procedures.
- [ ] Reserve LXC 106's current DHCP address (192.168.0.169) in the router.
- [x] Restrict the app's HTTP port to 192.168.0.0/24 with a scoped Proxmox firewall rule.
- [x] Write and verify matching SSD storage markers after confirming the Proxmox SSD mount.
- [x] Deploy the full-SHA GHCR image to LXC 106 with LAN-only HTTP access; verify readiness and the rendered Nuvio movie list.
- [ ] Verify an end-to-end managed-file publish and Jellyfin playback on the mounted SSD.
- [ ] Complete and exercise the safe idle/drain protocol before enabling automatic container replacement.
- [ ] Consider an atomic same-filesystem staging-to-movies rename to reduce peak space for large remuxes.

## Jellyfin, Home Assistant, and share setup

- [ ] Trigger Jellyfin library refresh after successful publication/deletion; make it retry independently from download state.
- [ ] Add Home Assistant webhook notification on completion and actionable failures; keep an interface for future HA actions.
- [x] Plan direct Proxmox host-to-LXC bind mounts for this single-node deployment; SMB/NFS is unnecessary.
- [ ] Verify filesystem permissions, free-space reporting, and atomic publish behavior on the actual mounted SSD.

## Future automatic synchronization

- [ ] Add periodic reconciliation only after Nuvio removal and token refresh semantics are verified.
- [ ] Define how first-run newest-first sync interacts with a storage budget and minimum free-space reserve.
- [ ] Add an explicit eviction policy that only removes registered managed files; do not re-download evicted movies unless policy says eligible.
- [ ] Ensure partial/failed Nuvio reads never trigger deletions and prevent overlapping reconciliation jobs.
