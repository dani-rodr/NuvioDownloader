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
- [ ] Verify a manual download on a deliberately small/known test file before downloading a full movie.

## Jellyfin, Home Assistant, and share setup

- [ ] Trigger Jellyfin library refresh after successful publication/deletion; make it retry independently from download state.
- [ ] Add Home Assistant webhook notification on completion and actionable failures; keep an interface for future HA actions.
- [ ] Help set up an SMB or NFS mount and configure `MEDIA_ROOT` to the mounted `movies` directory; do not store Proxmox root credentials in the app.
- [ ] Verify filesystem permissions, free-space reporting, and atomic publish behavior on the actual mounted share.

## Future automatic synchronization

- [ ] Add periodic reconciliation only after Nuvio removal and token refresh semantics are verified.
- [ ] Define how first-run newest-first sync interacts with a storage budget and minimum free-space reserve.
- [ ] Add an explicit eviction policy that only removes registered managed files; do not re-download evicted movies unless policy says eligible.
- [ ] Ensure partial/failed Nuvio reads never trigger deletions and prevent overlapping reconciliation jobs.
