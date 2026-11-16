#!/bin/sh
set -eu

ROOT=/opt/nuvio-downloader
DEST=/usr/local/libexec/nuvio-downloader-updater
SOURCE=${1:?Pass the verified self-contained C# updater executable.}
EXPECTED_SHA256=${2:?Pass the checksum from the trusted build artifact.}
UPDATE_SERVICE=${3:?Pass the C# updater service unit.}
UPDATE_PATH=${4:?Pass the immediate updater path unit.}
RECOVERY_DB=${5:?Pass the verified pre-cutover SQLite recovery backup.}
RECOVERY_SHA256=${6:?Pass the recovery backup SHA-256 digest.}

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this installer as root inside LXC 106." >&2
    exit 1
fi
case "$EXPECTED_SHA256" in
    *[!0-9a-f]*|'') echo "The updater checksum is invalid." >&2; exit 1 ;;
esac
if [ "${#EXPECTED_SHA256}" -ne 64 ] || [ ! -f "$SOURCE" ] || [ -L "$SOURCE" ]; then
    echo "The verified updater executable is missing or invalid." >&2
    exit 1
fi
if [ ! -f "$ROOT/compose.lxc.yaml" ] || [ ! -f "$ROOT/.env" ] || [ "$(stat -c '%a' "$ROOT/.env")" != 600 ]; then
    echo "The deployment files are missing or have unsafe permissions." >&2
    exit 1
fi
case "$RECOVERY_SHA256" in
    *[!0-9a-f]*|'') echo "The recovery backup checksum is invalid." >&2; exit 1 ;;
esac
if [ "${#RECOVERY_SHA256}" -ne 64 ] \
    || [ "$(dirname "$RECOVERY_DB")" != "$ROOT/control/backups" ] \
    || ! printf '%s\n' "$(basename "$RECOVERY_DB")" | grep -Eq '^nuvio-state-pre-cutover-[0-9]{8}T[0-9]{6}Z\.db$' \
    || [ ! -f "$RECOVERY_DB" ] || [ -L "$RECOVERY_DB" ] \
    || [ "$(stat -c '%u:%g:%a' "$RECOVERY_DB")" != 0:0:600 ] \
    || [ "$(sha256sum -- "$RECOVERY_DB" | awk '{print $1}')" != "$RECOVERY_SHA256" ]; then
    echo "The restricted SQLite recovery backup is missing or failed verification." >&2
    exit 1
fi
if ! grep -Eq '^[[:space:]]*user:[[:space:]]*"?1000:1000"?[[:space:]]*$' "$ROOT/compose.lxc.yaml"; then
    echo "The app must remain on numeric UID:GID 1000:1000." >&2
    exit 1
fi
for file in "$UPDATE_SERVICE" "$UPDATE_PATH"; do
    if [ ! -f "$file" ] || [ -L "$file" ]; then
        echo "A trusted updater or credential-helper installation file is missing." >&2
        exit 1
    fi
done
if systemctl is-active --quiet nuvio-downloader-update.service; then
    echo "The updater service must be inactive during the coordinated cutover." >&2
    exit 1
fi
if [ -e "$ROOT/control/update-transaction.json" ] || [ -e "$ROOT/control/maintenance/maintenance-request.json" ]; then
    echo "A transaction or maintenance request is still present; resolve it before cutover." >&2
    exit 1
fi
if [ -e "$ROOT/control/inbox/update-operation.json" ]; then
    echo "A pending update request must be resolved before helper cutover." >&2
    exit 1
fi
if find "$ROOT/control/inbox" -maxdepth 1 -type f -name 'credentials-*.json' -print -quit | grep -q .; then
    echo "A pending credential request must be resolved before cutover." >&2
    exit 1
fi
OLD_PYTHON_UPDATER=/usr/local/libexec/nuvio-downloader-update.py
if [ -e "$OLD_PYTHON_UPDATER" ] && { [ -L "$OLD_PYTHON_UPDATER" ] || [ ! -f "$OLD_PYTHON_UPDATER" ]; }; then
    echo "The previous Python updater path is unsafe; refusing the cutover." >&2
    exit 1
fi
ACTUAL_SHA256=$(sha256sum -- "$SOURCE" | awk '{print $1}')
if [ "$ACTUAL_SHA256" != "$EXPECTED_SHA256" ]; then
    echo "The updater checksum does not match the trusted build artifact." >&2
    exit 1
fi
if [ ! -d /usr/local/libexec ] || [ -L /usr/local/libexec ] || [ -L "$DEST" ] \
    || { [ -e "$DEST" ] && [ ! -f "$DEST" ]; }; then
    echo "The updater installation path is unsafe." >&2
    exit 1
fi

STAMP=$(date -u +%Y%m%dT%H%M%SZ)
STAGED=/usr/local/libexec/.nuvio-downloader-updater-stage-$$
BACKUP=""
cleanup() { rm -f -- "$STAGED"; }
trap cleanup EXIT HUP INT TERM
install -o root -g root -m 0750 -- "$SOURCE" "$STAGED"
if [ "$("$STAGED" --version 2>/dev/null)" != "nuvio-downloader-updater protocol=1" ]; then
    echo "The staged updater failed its protocol health check." >&2
    exit 1
fi
if [ "$("$STAGED" --verify-recovery-db "$RECOVERY_DB" "$RECOVERY_SHA256" 2>/dev/null)" != "RecoveryBackupVerified" ]; then
    echo "The restricted SQLite recovery backup failed integrity or schema verification." >&2
    exit 1
fi
if [ -e "$DEST" ]; then
    BACKUP="$ROOT/control/backups/nuvio-downloader-updater.previous-$STAMP"
    install -o root -g root -m 0600 -- "$DEST" "$BACKUP"
fi
systemctl disable --now nuvio-downloader-update.timer >/dev/null 2>&1 || true
mv -f -- "$STAGED" "$DEST"

install -o root -g root -m 0644 -- "$UPDATE_SERVICE" /etc/systemd/system/.nuvio-downloader-update.service.stage
install -o root -g root -m 0644 -- "$UPDATE_PATH" /etc/systemd/system/.nuvio-downloader-update.path
mv -f /etc/systemd/system/.nuvio-downloader-update.service.stage /etc/systemd/system/nuvio-downloader-update.service
mv -f /etc/systemd/system/.nuvio-downloader-update.path /etc/systemd/system/nuvio-downloader-update.path

if [ -e "$OLD_PYTHON_UPDATER" ]; then rm -- "$OLD_PYTHON_UPDATER"; fi
rm -f -- "$ROOT/control/update-helper-state.json"
systemctl daemon-reload
rm -f /etc/systemd/system/nuvio-downloader-update.timer
systemctl daemon-reload
systemctl enable --now nuvio-downloader-update.path

echo "C# updater installed with immediate request activation; image updates remain manual-only."
if [ -n "$BACKUP" ]; then echo "Previous C# updater retained at $BACKUP"; fi
