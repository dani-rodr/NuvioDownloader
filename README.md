# Nuvio Downloader

A .NET 11 Blazor Web App for manually viewing saved Nuvio movies, downloading an explicitly selected cached AIOStreams result, and deleting only files registered as managed by this app.

Automatic sync is intentionally not enabled. The same application operations are designed to support a future sync worker, Jellyfin refresh, and Home Assistant notification integration.

## Requirements

- .NET 11 SDK
- `ffprobe` (from FFmpeg), required to verify a video stream before publishing downloads
- Nuvio email/password and the Nuvio API client key in local `.env`
- AIOStreams manifest URL, configuration UUID, and configuration password in local `.env`

## Local run

1. Copy `.env.example` to `.env` and fill the integration credentials. `.env` is ignored by Git.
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

The app loads `.env` only when a process environment variable with the same name is not already set. Use a shell or deployment environment variable to override local settings.

## Run with Docker

Docker Compose is the recommended way to try the app. Docker builds the .NET 11 image and installs `ffprobe` in the runtime container. Your local `.env` is passed to the container but is excluded from the Docker build context and image.

1. Copy `.env.example` to `.env` and fill in the Nuvio and AIOStreams settings.
2. If your host user/group IDs are not `1000`, set `LOCAL_UID` and `LOCAL_GID` in `.env` to the output of `id -u` and `id -g`. This keeps files created in the mounted data directory owned by your user.
3. Build and start the container:

   ```sh
   mkdir -p data/media/movies data/staging data/state
   docker compose up --build -d
   ```

4. Open <http://localhost:5082>. The port is bound to localhost only because the app does not have user authentication yet.

Movies, staging files, and the managed-file registry are persisted under `./data`, mounted at `/app/data` inside the container. Compose overrides the media paths to container paths; the host media directory remains `./data/media/movies`.

To see container logs, run `docker compose logs -f`. Stop the app with `docker compose down`; your data remains under `./data`.

### VS Code tasks and Ctrl+B

The default VS Code build task **Docker: Build and run Nuvio Downloader** creates the local data directories, then runs `docker compose up --build -d`. Run it with **Ctrl+Shift+B**, or use the command palette and choose **Tasks: Run Build Task**. The **Docker: Stop Nuvio Downloader** task runs `docker compose down`.

This workspace task also sets **Ctrl+B** as your personal VS Code shortcut for **Tasks: Run Build Task**. It overrides VS Code's default Ctrl+B sidebar toggle; change or remove that shortcut in Keyboard Shortcuts if you prefer the sidebar behavior.

## Current behavior and safety

- The Movies page loads Nuvio's saved library and filters it to movies.
- Download is manual. Only AIOStreams results marked cached, associated with a named source, and containing an HTTPS URL are eligible; source names indicating Jellyfin, a local library, or Nuvio are skipped.
- Downloads run in a hosted worker, enforce a maximum size and storage reserve on staging and destination, validate a video stream with `ffprobe`, and publish through a destination-filesystem partial file without overwriting an existing file.
- The app stores its managed-file registry under `APP_STATE_DIR`. Delete-local is available only for files in that registry; it does not unsave items from Nuvio.
- Download job progress is currently in memory; a process restart stops active jobs. Managed-file records persist locally as JSON.
- No Nuvio library modifications, automatic deletion, eviction, Jellyfin API request, or Home Assistant API request is performed.
- The UI is intended for trusted local testing only; it does not yet implement user authentication.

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
