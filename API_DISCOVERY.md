# API discovery notes

Read-only observations from the configured account on 2026-11-11. No library, addon, or profile data was changed; no media was downloaded. Secrets and configured URLs are intentionally omitted.

## Nuvio

- Email/password authentication against `https://api.nuvio.tv` succeeded using the Supabase-style auth endpoint documented in a third-party Nuvio client. Its public client key was used transiently and was not stored in this repository.
- `POST /rest/v1/rpc/sync_pull_profiles` returned one profile, with numeric `profile_index` 1 and a string profile `id`.
- `POST /rest/v1/rpc/sync_pull_library` accepts `{ "p_profile_id": <profile_index>, "p_limit": <n>, "p_offset": <n> }`.
- The selected profile had 27 library rows: 18 `movie` and 9 `series`. `content_id` values were IMDb-style IDs. Rows also included a database `id`, `name`, `added_at`, `created_at`, `updated_at`, `profile_id`, and metadata/artwork fields.
- `added_at` is a Unix timestamp in milliseconds. It appears suitable for newest-first ordering, but behavior when an item is saved again should be checked before relying on it as a permanent ordering key.
- Pagination was tested with limit 10 and offsets 0, 10, and 20: 10, 10, and 7 rows, with unique row IDs matching the single-page 500-row result.
- Removal semantics have not been tested; do not infer deletions except from a successful complete future sync.
- Token refresh/expiry behavior has not been tested. Authentication tokens were only held in process memory for these probes.

## AIOStreams

- The enabled AIOStreams addon was found in the selected profile. Its configured value was a base URL rather than a manifest URL; adding `/manifest.json` returned HTTP 200. The local `.env` value has been normalized to the manifest URL form. No configured URL is recorded here.
- The manifest identified AIOStreams version 2.37.0 and advertised a `stream` resource including the `movie` type.
- Initial auth troubleshooting: `HEAD /api/v1/user` with the UUID inferred from the manifest path returned HTTP 200, confirming the configuration exists. `GET` using Basic auth with the password segment from the manifest URL returned HTTP 401, both before and after URL-decoding. The separate AIOStreams configuration password was then added to local `.env`.
- After configuring the original AIOStreams configuration password separately in local `.env`, Basic-authenticated `GET /api/v1/search` worked. The newest saved Nuvio movie (Amelia’s Children) returned zero results, both with and without `requiredFields=url`, and zero per-source errors. A different saved movie returned 14 results and zero per-source errors, confirming the API/auth flow is operational. No result URLs were printed, followed, or downloaded in this search test.
- A URL-filtered search for the control movie returned seven cached candidates with size metadata and no per-source errors. A metadata-only probe of one candidate returned HTTP 307, then its HTTPS target returned HTTP 206, `application/force-download`, byte-range support, and a content length matching the candidate's advertised size (2,240,815,324 bytes). No body was read. The implementation chooses cached HTTPS URL results with a source name and excludes source names identifying Jellyfin, a local library, or Nuvio.
- A movie stream request returned four candidates. The observed entries used `externalUrl` and `streamData` fields, not the usual top-level Stremio `url` or `infoHash` fields. Values are deliberately not recorded.
- This is not yet proof that the returned candidates are usable as ordinary file downloads. AIOStreams combines multiple sources and services; playback/external links may involve provider-specific routing, headers, authorization, or debrid behavior.
- No candidate URL was followed, no file was requested, and no media was downloaded. Determine the documented AIOStreams download/offline API or inspect the safe provider-specific resolution flow before designing a downloader.

## User-provided playback-link probe

- The user authorized a bounded test of a sample provider `/play/` URL. Its URL-embedded settings were decoded locally; the Real-Debrid key was not printed or recorded here. The temporary local environment setting for that key was later removed at the user's request.
- Sent `HEAD` to the provider playback endpoint with a one-byte Range header and redirects disabled. It returned HTTP 302 to an HTTPS target. No body was read.
- Sent `HEAD` to that redirect target, again with a one-byte Range header and redirects disabled. It returned HTTP 206, `Content-Type: application/force-download`, `Accept-Ranges: bytes`, and `Content-Length: 4,915,467,707` (about 4.58 GiB). No response body was read and no further redirect was followed.
- This demonstrates that this specific sample playback URL can resolve to a range-capable HTTP download target. It does not establish that all AIOStreams candidates have this shape, nor whether probing an uncached item can start provider-side resolution. The configured sample allowed uncached sources, so keep that possible side effect in mind.

## Next validation

1. Verify Nuvio token refresh and profile-ID/index semantics using read-only calls.
2. Authenticate to the AIOStreams Search API using the original configuration password; then match an actual movie candidate to the provider playback route without leaking signed URLs or tokens.
3. Establish a safe deterministic source-selection rule, including how to exclude the local Jellyfin source; verify behavior for cached and uncached items.
4. Observe normal library polling after a user removes an item, to confirm the complete-sync deletion signal without programmatically changing account data.
