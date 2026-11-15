# Project instructions

## Purpose

Build a C# Blazor application for manually managing saved **movies only** from the user's Nuvio library. Nuvio remains the preferred library/client experience. The initial app lists saved movies, shows local storage/download status, and allows explicit download and deletion of app-managed files. Automatic synchronization is a later feature.

## Current priority

1. Keep the manual Blazor workflow reliable: refresh Nuvio movie library, show storage, queue/cancel a cached AIOStreams source download, and delete only registered app-managed files.
2. Keep external integrations behind interfaces so future periodic sync, Jellyfin library refresh, and Home Assistant notifications can call the same application operations.
3. Do not enable unattended downloading or automatic eviction until reconciliation semantics, source selection, and storage policy are explicitly validated.

## Safety and data handling

- Never commit or log credentials, access/refresh tokens, API keys, configured addon URLs, signed stream URLs, or response headers containing secrets.
- `.env` is local-only and must remain ignored by Git. Keep `.env.example` free of secrets.
- Start integration discovery read-only. Never modify Nuvio library data or addon settings.
- Treat API errors, expired authentication, incomplete pagination, and partial responses as failures—not as an empty library. Deletion must never be based on an incomplete sync.
- The eventual service may delete only files it has explicitly recorded as managed/downloaded by this application. Never delete arbitrary files from the user's existing movie library.
- A saved movie's metadata is not necessarily a download URL. Validate source usability and authorization before downloading.
- Keep the scope to movies; do not add TV/series support unless explicitly requested.

## Technical direction

- Use .NET 11 and a default Blazor Web App with Interactive Server rendering. Keep one deployable process and clear Core/Application/Infrastructure/Web boundaries.
- Use typed/named HTTP clients. Never log credentials, tokens, API keys, configured addon URLs, signed stream URLs, or response headers containing secrets.
- Downloads must be explicitly user-triggered, restricted to known cached AIOStreams candidates, staged, and published only after successful transfer. No partial file should appear as a final media file.
- All file deletion must be based on the persisted managed-file registry and constrained to `MEDIA_ROOT`; never remove arbitrary existing movies.
- Keep `MEDIA_ROOT` configurable. Local tests use `./data/media/movies`; the current Proxmox target is a direct bind mount from the host SSD into an unprivileged Docker LXC. Do not add SMB/NFS for this single-host layout or change media ownership recursively.
- Production SSD storage must require matching host-created identity markers for both movies and staging. Missing or mismatched markers must block downloads, publication, and deletion rather than create a fallback directory.
- Keep job error messages useful but redacted. No URL, header, token, or secret should appear in UI errors or logs.
- Keep secrets/configuration externalized. Validate required settings at startup and provide actionable errors without echoing secret values.
- Add focused tests for API parsing, pagination, incomplete sync behavior, source classification, retries, and managed-file deletion safeguards as implementation proceeds.

## Repository conventions

- Update `TODO.md` as milestones are completed or priorities change.
- Keep `AGENTS.md` current when project priorities, safety boundaries, or operational decisions change; never put credential values in it.

## Movies, Settings, Logs, and updates

- The visible library label is **Movies**. Source-size lookup must never download media. After a complete Nuvio snapshot is available, a hosted initial scanner may check missing saved-movie estimates at no more than two concurrent source searches. Persist only context-scoped terminal status/size/time; do not automatically retry terminal results when a five-minute estimate expires. Newly saved movies may receive one initial check; failures are retried only by an explicit user action. Opening/selecting Movies itself must not initiate extra searches. A preview is an estimate; the worker re-resolves and revalidates the selected source when the user starts a download.
- The SQLite `nuvio.db` under `APP_STATE_DIR` is the sole target authority for nonsecret application state: complete Nuvio movie snapshots, check runs/change history, nonsecret five-minute source-size estimates, nonsecret initial-check completion states, settings, managed-file records, download recovery, bounded events, and opaque cache generations/fences. Scheduled library checks themselves must not perform source lookup. Never persist candidate objects, stream/addon URLs, credentials, headers, or raw responses in SQLite.
- Nuvio snapshots and source estimates are isolated by opaque cache generations. Settings-helper credential submissions rotate the relevant generation. If Nuvio/AIOStreams configuration is edited outside the helper, operators must rotate `NUVIO_LIBRARY_PROFILE_GENERATION` or `AIOSTREAMS_SOURCE_GENERATION` in deployment configuration; do not hash secrets to build cache keys. If generation state is corrupt/ambiguous, fail closed rather than expose old-account cache data.
- Relevant credential submissions must durably fence affected cache scopes until a matching, resolved helper acknowledgment for the exact request ID is observed. Missing, mismatched, or recovery-required acknowledgments remain fenced; do not infer success from restart, request removal, or generic readiness. Local helper acknowledgment protocol changes are not considered deployed without a separately approved rollout.
- Library refresh is detection-only: complete validated pages are applied atomically; partial/error results preserve the previous snapshot. First successful check is a baseline. Removed membership must not delete managed files, cancel jobs, or trigger any automatic download. Locally managed files remain accessible when their Nuvio membership disappears.
- The previous `app-settings.json`, `managed-movies.json`, `download-queue.json`, `cache-generations.json`, and `logs/events*.jsonl` files are one-time import sources only. Import validated state transactionally to SQLite, then remove the old files; do not maintain dual writes, projection repair, or old-binary re-import. The cleanup is a single coordinated cutover with one restricted recovery bundle, not a multi-release compatibility rollout.
- SQLite lives in persistent local `APP_STATE_DIR`; protect the DB and WAL sidecars with app-UID filesystem permissions. Never copy only the main DB file during active WAL writes, and never interpret DB failure/corruption as an empty library or deletion registry.
- Use SQLite's online backup API for live backups and verify restore only in an isolated state directory. Backup artifacts contain private library metadata and must remain restricted and outside webroot.
- Application event logs must be bounded, structured, and redacted. Never persist raw exceptions, request/response bodies, credentials, configured addon URLs, signed URLs, or response headers. Avoid per-progress and repetitive health-poll events.
- Optional Jellyfin/Home Assistant environment entries are inert placeholders until those integrations are separately implemented and approved; do not make API calls merely because credentials exist.
- Administrator credentials are configured only through local `.env` using `ADMIN_USERNAME` and `ADMIN_PASSWORD`. Never read values into chat/output, display or edit them in the UI, or log them. Require the Administrator role for all application pages and operations except minimal static assets, generic health checks, and the login endpoint. Login and any credential-submission UI must reject plain HTTP; only enable secrets over verified trusted HTTPS. Do not add default credentials.
- For Cloudflared/TLS termination, trust forwarded headers from exact explicitly configured connector source IPs only, with a one-hop limit; never trust the whole LAN or arbitrary `X-Forwarded-*` headers. Preserve the external hostname allowlist. Cloudflare Access is optional defense in depth; app-wide administrator authentication is required regardless. The final tunnel-to-origin LAN hop is HTTP and remains part of the trust boundary.
- Integration credential editing uses the C# privileged updater's narrowly scoped control channel; do not give the web container root, Docker socket access, or unrestricted write access to the deployment `.env`. Preserve unrelated values and mode `0600` when applying changes.
- Credential requests accept only the explicit integration-key allowlist; never accept administrator credentials. Request files are bounded, mode `0600`, no-follow, and consumed by the root updater. Do not persist plaintext credential backups or include values in status, transactions, or logs. Interrupted credential changes require operator recovery; any maintenance request has a finite expiry and recovery attempts must not renew it indefinitely.
- Application auto-updates are distinct from movie downloads. They default on only when settings are genuinely absent; preserve an explicit opt-out, and fail closed to off for corrupt, incomplete, or unsupported settings in the app and privileged updater. The C# updater is the sole image updater and credential-change handler after the single coordinated cleanup cutover. Update checks are scheduled or explicitly manual only (no webhook/event trigger in current scope). Container replacement happens outside the web process, only after atomic maintenance drain/idle confirmation, uses a fixed trusted image by digest, verifies readiness, and retains one restricted SQLite recovery bundle. Never kill an active movie operation to meet an update deadline.
- The LXC helper must require a fresh idle acknowledgment from the restarted container before releasing maintenance, including after rollback; a stale pre-restart acknowledgment is not proof of idleness.
- During application replacement, preserve explicitly user-requested download jobs with minimal nonsecret state only. Re-resolve an authorized cached source after update or rollback and restart from byte zero; do not persist source URLs, credentials, or sensitive headers, and do not claim byte-range continuation.
- Persist nonsecret app settings in SQLite under `APP_STATE_DIR`; corrupt or unsupported data must fail closed to automatic-updates-off. Keep update controls unavailable until the privileged updater reports healthy/ready.
- The in-process maintenance gate must count queued downloads through cleanup, source previews, and managed-file deletion. Root-side actions must close admission atomically, wait for zero active work, and never force-cancel an operation.
- Do not deploy feature work to LXC 106 until focused tests, security review, and one coordinated final rollout; preserve the existing HTTP/LAN-only restriction until trusted HTTPS is configured. No changes to other LXCs, shared storage permissions, or the Proxmox host without explicit approval.

- Automatic Nuvio reconciliation, eviction, Jellyfin refresh, and Home Assistant calls remain future work unless explicitly pulled into scope.
