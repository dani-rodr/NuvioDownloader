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
- [x] Load the last complete Nuvio library snapshot from SQLite without waiting for a page-time remote call; check at startup, on schedule, or manually; retain failed snapshots.
- [x] Add manual AIOStreams search and accept only cached HTTPS URL candidates from a named non-local source.
- [x] Add a single background download worker with progress, cancellation, bounded queue, size limits, staging/destination free-space reserves, and safe HTTPS redirect handling.
- [x] Validate a video stream with `ffprobe` before publishing; reject obvious non-media content types.
- [x] Treat AIOStreams source-size metadata as an estimate; use actual HTTP Content-Length when available and reject truncated/oversized transfer bodies.
- [x] Persist the managed-file registry and constrain delete-local to registered paths under `MEDIA_ROOT`, refusing symlink paths and changed file metadata.
- [ ] Validate and release durable user-requested download recovery; JSON remains the rollback-readable projection while recovery state is mirrored into SQLite and can repair a corrupt projection only from a consistent recorded copy. After update/rollback, re-resolve cached sources and restart from byte zero (no byte-range continuation).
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
- [ ] Release B: default automatic updates on only when settings are absent; preserve explicit opt-out and fail closed to off for corrupt, incomplete, or unsupported settings in app and helper.
- [ ] Set `TRUSTED_PROXY_IPS=192.168.0.134` in the deployment `.env` and verify the HTTPS administrator-login route (Cloudflare Access is optional defense in depth).
- [x] Add the HTTPS-only write-only integration credential editor and protected, allowlisted credential-to-env helper path; admin credentials remain excluded.
- [x] Add scheduled/manual image update checks, configurable frequency, idle-only application, and digest-pinned rollback in the LXC helper.
- [x] Add in-process maintenance admission gate covering queued/in-flight downloads, source previews, and managed-file deletion.
- [x] Add app-side atomic maintenance request/acknowledgment protocol and bounded expiry handling.
- [x] Add the LXC root-helper control loop, env credential updates, bounded recovery, and fake-runner update/rollback tests.
- [x] Add explicit source preview and estimated download-size column.
- [x] Deploy Release A source-size correction (`8d31aff`) to LXC 106 at immutable digest `sha256:020876879188878629ed16b589ca5c8a02189d8058e9498225e8f1c43b232d7f`; verify readiness, all four control mounts, UID 1000 access, anonymous redirect, HTTPS login, fresh idle/release acknowledgment, and restore the updater timer.
- [x] Deploy Release B at `sha256:467d98f7102306e84e4445f97276dafabc3bae1db6311306cfdc86228607cc43` after fresh maintenance-window confirmation; verify fresh idle/release acknowledgments, readiness, control mounts, helper availability, automatic-updates-on, and restore the enabled timer.
- [x] Deploy initial source-size scanning from `fe505d3b2139d5cfa76d318137555a41fb49af15`; verify previous-revision migration compatibility, CI, restricted online backup/restore, readiness, schema marker, scan outcomes, fresh idle acknowledgment, and updater-timer restoration.
- [ ] User: sign in and verify the authenticated Settings page shows the helper available and automatic updates enabled. Do not submit credentials or start a real download as part of this check.
- [x] Refresh the Movies, Settings, Logs, sign-in, and sign-out UI with a consistent dark-only design; add selectable movies, safe existing-operation bulk actions, and a newest-first saved-movie fit estimate for storage.

## SQLite library cache and history

- [x] Add versioned SQLite schema for scoped library snapshots, check runs, changes, safe size summaries, and cache preferences; reject unsupported newer DB schemas.
- [x] Render cached Nuvio movies and locally managed movies without a remote request on page navigation; keep removed local files accessible.
- [x] Enforce saved membership from the current complete local snapshot at queue admission and serialize admission against snapshot commits; recovery of already persisted user-requested jobs remains separate.
- [x] Add startup/15-minute configurable/manual library checking, coalescing, bounded retry backoff, atomic successful snapshots, first-run baseline, and retained add/remove history.
- [x] Persist five-minute source-size summaries and context-scoped terminal initial-check status; scan saved movies with at most two concurrent source searches, check new membership once, and keep retries user-triggered. Add explicit selected-size checks and generation-scoped invalidation. Never persist stream candidates, URLs, credentials, or headers.
- [ ] Complete migration-security review for unsupported/unknown schema adoption, corruption/read-only behavior, readiness reporting, bounded history, and responsive Changes UI.
- [x] Run `tests/test_web_authentication.py` in this WSL environment through Windows `python.exe` + `dotnet.exe`, with isolated Windows temporary state and explicitly forwarded synthetic environment.
- [ ] Add synthetic performance measurements and Chrome browser checks; browser, responsive/accessibility, and query performance validation remain incomplete.
- [x] Add a SQLite online-backup API and test restoring/integrity-checking an isolated backup. A production operator CLI/restore workflow remains out of scope.
- [ ] Preserve rollback compatibility while bridging JSON application state into SQLite. Settings and managed-file registry bridges are implemented in this source branch; the helper's `app-settings.json` contract remains supported, while download recovery and remaining components are not cut over.
- [ ] Finish the versioned SQLite application-settings store/projection bridge: SQLite row plus revisioned legacy JSON projection and rollback-era JSON re-import are implemented and tested; the previous deployed source version successfully opened the additive schema in an isolated test DB, but power-loss/restore cases and the other state components remain before any production cutover.
- [ ] Complete and review the managed-file registry SQLite bridge: source branch now imports, validates and synchronizes `managed-movies.json` with SQLite and has focused managed-file safeguards tests; still verify crash/power-loss recovery and old-binary writes against copied production data before any deployment.
- [ ] Complete and review the SQLite download-recovery bridge: source branch now mirrors the bounded queue to `DownloadRecovery` and restores a missing/corrupt JSON projection only when the import marker and row count agree; focused restart/corruption tests pass, but interruption and restore compatibility still need verification.

## Stable updater and remaining application state migration

- [ ] Complete a deployable `NuvioDownloader.Updater` executable with a strict versioned request protocol; the current branch has check/apply request handling and partial recovery, but is not wired to production services.
- [ ] Publish and activate the C# updater as a versioned Linux self-contained artifact alongside container pushes; CI packaging and a checksum-verifying operator installer are staged and locally smoke-tested, but there is no trusted LXC download/bootstrap/service activation path yet.
- [ ] Finish and prove fixed-image update apply, idle drain, fresh post-restart acknowledgment, readiness, rollback, and interrupted-transaction recovery; fake-runner tests now cover apply success, readiness rollback, pre-transaction cancellation, and healthy interrupted-transaction recovery, but production-layout integration and full helper parity remain incomplete.
- [ ] Wire the Web request/UI to the transitional Python protocol and the eventual C# updater service without allowing a manual check to apply an image; prove systemd scheduling and recovery continue when Web is unavailable.
- [ ] Move update policy/scheduling into the web application while keeping privileged Docker and rollback operations outside the web container.
- [ ] Finish verified, rollback-compatible SQLite state migration. Settings, managed-file registry, and download recovery bridges now exist in source; bounded events, update operations, and opaque cache generation/fencing remain JSON-only or schema-only, and none of these bridges have passed production-copy crash/restore verification.
- [ ] Add old-binary/restore compatibility tests and coordinated deployment runbook; do not cut over authoritative state until legacy rollback projections are proven.
- [ ] After the rollback window, remove only superseded stores/helper code and expired artifacts; retain verified backups and the previous working image during the approved retention window.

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
- [x] Exercise the safe idle/drain protocol with a fresh synthetic maintenance request before enabling automatic container replacement.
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
