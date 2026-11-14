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
- Automatic Nuvio reconciliation, eviction, Jellyfin refresh, Home Assistant calls, and automatic container replacement remain future work unless explicitly pulled into scope.
