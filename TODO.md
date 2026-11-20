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
- [x] Reject obvious non-media content types before publishing; local video-content validation is intentionally not performed.
- [x] Treat AIOStreams source-size metadata as an estimate; use actual HTTP Content-Length when available and reject truncated/oversized transfer bodies.
- [x] Persist the managed-file registry and constrain delete-local to registered paths under `MEDIA_ROOT`, refusing symlink paths and changed file metadata.
- [ ] Validate and release durable SQLite user-requested download recovery; after update, re-resolve cached sources and restart from byte zero (no byte-range continuation).
- [ ] Add focused tests for Nuvio response parsing/pagination, download size limits/cancellation, and redirect safety.
- [x] Add a local run guide and smoke-test the Blazor page against the configured Nuvio account.
- [x] Complete a manual movie download in the local test environment and verify the managed copy.

## Movies, Settings, Logs, and safe updates

- [x] Keep administrator login credentials env-only; Nuvio/AIOStreams credential settings use the restricted write-only helper path. Home Assistant integration remains out of scope.
- [x] Add bounded redacted structured application events and Logs view.
- [x] Render application events in a terminal-style viewer with severity filtering, follow-tail polling, copy-visible, and confirmation-gated database-only clear via authenticated antiforgery-protected `DELETE /api/v1/logs`.
- [x] Record source-search outcomes, sync attempt stage/safe error/attempt ID, and make log reads fail visibly; manual Nuvio sync retries can start a fresh attempt after failure, with a 10-minute deadline covering fetch and snapshot persistence.
- [x] Add a confirmation-gated Settings restart through the restricted updater channel; wait for the normal maintenance drain, safely cancel queued/active downloads, defer while busy, and require readiness plus a fresh idle acknowledgment. Restart capability is advertised only by the updated updater.
- [ ] Publish and verify the protocol-2 updater artifact, install it only through the approved verified updater procedure, and coordinate an approved app/helper rollout before enabling Settings restart in production.
- [x] Rename the library page to Movies and add Settings/Logs navigation.
- [x] Add env-only administrator login credentials and reject login over untrusted HTTP.
- [x] Require administrator authentication for Movies, Settings, Logs, and interactive endpoints; add logout, expiry revalidation, and local return-path checks.
- [x] Add exact-IP, one-hop forwarded-header trust for the Cloudflared HTTPS origin; ignore spoofed headers from untrusted peers.
- [x] Release B: default automatic updates on only when settings are absent; preserve explicit opt-out and fail closed to off for corrupt, incomplete, or unsupported settings in app and helper.
- [ ] Set `TRUSTED_PROXY_IPS=192.168.0.134` in the deployment `.env` and verify the HTTPS administrator-login route (Cloudflare Access is optional defense in depth).
- [x] Add the HTTPS-only write-only integration credential editor and protected, allowlisted credential-to-env helper path; admin credentials remain excluded.
- [x] Add an administrator-session JSON API for cached movies/library/storage/logs, explicit movie actions, settings and updater control; require CSRF for mutations and keep secret-bearing integration values write-only.
- [x] Move the default library page to `/movies`, retain `/` as a redirect, and add bounded log polling plus a scrollable log view.
- [x] Replace management Minimal APIs with authenticated feature-specific attribute-routed MVC controllers, share movie query/eligibility/batch execution and storage projection in Application, simplify settings routes, and remove Changes/inert integration endpoints. OpenAPI remains out of scope.
- [x] Move administrator login/logout to Razor Pages and render all UI timestamps in the browser's local timezone (Manila fallback).
- [ ] Complete manual-only updater flow: remove scheduled checks/preferences, add immediate restricted-helper activation, safely cancel update-affected downloads, and show version/progress in Settings.
- [ ] Add focused tests for update cancellation (including no restart after cancellation), already-current images, pull failure, readiness failure, rollback, and safe publication/deletion boundaries; run full Release suite.
- [ ] Commit/push and verify image plus updater artifact CI for the exact commit; coordinate the approved app/helper rollout on CT 106 and verify readiness, version, status, and credential fencing.
- [x] Add in-process maintenance admission gate covering queued/in-flight downloads, source previews, and managed-file deletion.
- [x] Add app-side atomic maintenance request/acknowledgment protocol and bounded expiry handling.
- [x] Add the LXC root-helper control loop, env credential updates, bounded recovery, and fake-runner update/rollback tests.
- [x] Add explicit source preview and estimated download-size column.
- [x] Deploy Release A source-size correction (`8d31aff`) to LXC 106 at immutable digest `sha256:020876879188878629ed16b589ca5c8a02189d8058e9498225e8f1c43b232d7f`; verify readiness, all four control mounts, UID 1000 access, anonymous redirect, HTTPS login, fresh idle/release acknowledgment, and restore the updater timer.
- [x] Deploy Release B at `sha256:467d98f7102306e84e4445f97276dafabc3bae1db6311306cfdc86228607cc43` after fresh maintenance-window confirmation; verify fresh idle/release acknowledgments, readiness, control mounts, helper availability, automatic-updates-on, and restore the enabled timer.
- [x] Deploy initial source-size scanning from `fe505d3b2139d5cfa76d318137555a41fb49af15`; verify previous-revision migration compatibility, CI, restricted online backup/restore, readiness, schema marker, scan outcomes, fresh idle acknowledgment, and updater-timer restoration.
- [x] Refresh the Movies, Settings, Logs, sign-in, and sign-out UI with a consistent dark-only design; add selectable movies, safe existing-operation bulk actions, and a newest-first saved-movie fit estimate for storage.
- [x] Sort managed movie segments largest-to-smallest in the storage bar and replace the square-icon legend with rich, keyboard-focusable segment details. Add SemVer Git release tags, publish `latest` only from validated `vMAJOR.MINOR.PATCH` releases, and show installed/latest versions in Settings.

## SQLite library cache and history

- [x] Persist the selected Nuvio profile index in SQLite, use it for each runtime library fetch, rotate the opaque library scope on change, and immediately refresh without editing `.env` or restarting.
- [x] Add a Settings Nuvio profile selector that lists safe profile names/indices and applies the selected index from SQLite; invalidate the previous profile generation and link to the selector from the library profile error.
- [x] Add versioned SQLite schema for scoped library snapshots, check runs, changes, safe size summaries, and cache preferences; reject unsupported newer DB schemas.
- [x] Render cached Nuvio movies and locally managed movies without a remote request on page navigation; keep removed local files accessible.
- [x] Enforce saved membership from the current complete local snapshot at queue admission and serialize admission against snapshot commits; recovery of already persisted user-requested jobs remains separate.
- [x] Add startup/one-minute-default configurable/manual library checking, coalescing, bounded retry backoff, atomic successful snapshots, first-run baseline, and retained add/remove history.
- [x] Keep complete Nuvio membership authoritative while filling missing per-movie metadata from that movie's stored row; tolerate optional omissions and repeated entries, report safe failure reasons, and allow a failed check to recover on the next manual retry.
- [x] Add the off-by-default Auto-manage control: queue eligible saved movies, cancel removed automatic jobs, delete any registered managed file after two successful absent snapshots, and reclaim space oldest-saved-first using automatic files only. Fixed SQLite persistence of absence confirmations for manual downloads; deployed revision `a8b5e8b` to LXC 106 at `sha256:1aacbf19919a8d73b9a4c36165b78ca719a66e6db82ba99cf1f2bb7c5a475316`. Readiness passed, the updater released with zero active operations, and Lowlifes was removed after two successful absent snapshots.
- [x] Persist five-minute source-size summaries and context-scoped initial-check state; scan saved, not-local movies with at most two concurrent source searches, and retry unavailable sources using persisted capped backoff. Add explicit selected-size checks and generation-scoped invalidation. Never persist stream candidates, URLs, credentials, or headers.
- [ ] Complete migration-security review for unsupported/unknown schema adoption, corruption/read-only behavior, and readiness reporting. The Changes UI/history feature was removed; its persisted legacy table is retained but no longer written.
- [x] Run `tests/test_web_authentication.py` in this WSL environment through Windows `python.exe` + `dotnet.exe`, with isolated Windows temporary state and explicitly forwarded synthetic environment.
- [ ] Add synthetic performance measurements and Chrome browser checks; browser, responsive/accessibility, and query performance validation remain incomplete.
- [x] Add a SQLite online-backup API and test restoring/integrity-checking an isolated backup. A production operator CLI/restore workflow remains out of scope.
- [x] Complete the single-stage state cleanup: settings, managed-file registry, download recovery, cache generations/fences, and bounded events use SQLite with one-time validated legacy imports; production cutover and database integrity/schema checks are verified. A restricted online recovery backup was created and verified before cutover.

## Stable updater and remaining application state migration

- [x] Keep the Settings restart action visible and clickable when the installed helper does not advertise restart support; return a clear prerequisite message without submitting an unsupported operation. Restart execution still requires a capable host helper.
- [x] Automatically assign and publish the next patch release on tested code-changing pushes to `master`; serialize release assignment and reuse a tag when rerunning the same commit.
- [x] Install and activate the C# updater as the sole image updater and credential-change handler; retire the Python image-update path in the coordinated cutover. The restricted SQLite recovery backup was verified before rollout.
- [x] Keep Settings update checks manifest-only (no image-layer pulls), correlate completion with the submitted request, bound registry checks, and report pending/write failures distinctly.
- [ ] Extend updater safety verification: digest-pinned apply, maintenance drain, fresh post-restart zero-work acknowledgment, and readiness have been verified in production; rollback and interrupted-transaction recovery still have automated test coverage only.
- [x] Complete the one-stage SQLite cleanup in source and production: remove continuous mirrors/reimports; retain bounded one-time importers and the external privileged control channel.
- [ ] Add import/restore tests and a single coordinated cutover runbook; no multi-version legacy operation is required.
- [ ] Review and prune only confirmed-unused container images/updater artifacts after the cutover; preserve the restricted recovery backup and any updater backup required for safe recovery.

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

## Optional Jellyfin movie-library integration

- [x] Add a generation-scoped, transactional, paginated Jellyfin filesystem-movie snapshot with bounded responses, retained complete snapshots on failure, startup/periodic/manual sync, and safe connection status.
- [x] Replace helper-based Jellyfin credential storage with encrypted SQLite configuration, explicit one-time legacy import, fail-closed clear semantics, separately protected Data Protection keys, and actionable HTTP 401 diagnosis. Nuvio/AIOStreams helper paths remain unchanged.
- [x] Merge Nuvio, Jellyfin, and app-managed movies using exact IMDb IDs; expose All/Nuvio-saved/Downloaded views and prevent downloads for movies already available locally.
- [x] Add persisted capped-backoff source retries with bounded concurrency, selected-movie storage projection, and best-effort targeted Jellyfin publication notification with a coalesced scan fallback.
- [x] Add focused tests for movie merging, retry persistence/backoff, credential fencing, repeat-sync replacement, and preservation of complete snapshots after invalid responses.
- [x] Complete the explicitly approved coordinated Jellyfin configuration rollout through the restricted updater; verify app readiness, applied schema migration, zero active operations, released maintenance gate, and re-enabled updater timer. A valid Jellyfin API key is still needed to verify successful sync.
- [x] Refresh the movie list with Nuvio Watch Progress-sized rows, Nuvio/Metahub poster URLs, Queue/source statuses, independent sync controls, and visible Jellyfin scan progress.
- [x] Deploy managed-registry-only deletion for Jellyfin-visible movies: exact relative-path association, file/sidecar or dedicated-folder preview, fail-closed storage/path guards, and local deletion followed by a separate Jellyfin scan. Focused race/symlink tests pass; never use a Jellyfin item-delete request or perform real deletion tests.
- [x] Suppress locally deleted Jellyfin items in the app until a complete snapshot confirms absence, and render completed-file sizes in the shared “Download size” row; preserve Nuvio-saved rows and verify suppression persistence/clearing with tests.
- [x] Base downloaded status on verified storage presence rather than Jellyfin membership; show unknown when a safe path check is unavailable and add a “Not downloaded” view for saved movies confirmed missing from storage.

## Optional playback/deployment checks (no app integrations)

- [x] Plan direct Proxmox host-to-LXC bind mounts for this single-node deployment; SMB/NFS is unnecessary.
- [ ] Verify filesystem permissions, free-space reporting, and atomic publish behavior on the actual mounted SSD.

## Automatic saved-movie management

- [x] Add opt-in polling reconciliation for eligible currently saved and future movies; failed/incomplete snapshots fail closed, unsaves require two successful snapshots, and profile changes rebaseline.
- [x] Restrict unsave deletion to registered app-managed files and oldest-first storage eviction to automatic downloads; suppress re-download of still-saved evicted or known-unavailable movies.
- [x] Persist ownership, removal confirmations, recovery state, and profile-scoped suppression; cover the behavior with focused worker, storage, and download tests.
- [ ] Observe normal Nuvio polling/removal and token refresh behavior in production before considering any expansion beyond this explicitly opt-in feature.
