#!/bin/sh
set -eu

DEST=/usr/local/libexec/nuvio-downloader-updater
SOURCE=${1:?Pass the verified self-contained updater executable path.}
EXPECTED_SHA256=${2:?Pass the SHA-256 digest from the trusted build artifact.}

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this installer as root inside LXC 106." >&2
    exit 1
fi
case "$EXPECTED_SHA256" in
    *[!0-9a-f]*|'')
        echo "The expected updater checksum is invalid." >&2
        exit 1
        ;;
esac
if [ "${#EXPECTED_SHA256}" -ne 64 ] || [ ! -f "$SOURCE" ] || [ -L "$SOURCE" ]; then
    echo "The verified updater executable is missing or invalid." >&2
    exit 1
fi

ACTUAL_SHA256=$(sha256sum -- "$SOURCE" | awk '{print $1}')
if [ "$ACTUAL_SHA256" != "$EXPECTED_SHA256" ]; then
    echo "The updater checksum does not match the trusted build artifact." >&2
    exit 1
fi

LIBEXEC_DIR=$(dirname "$DEST")
if [ ! -d "$LIBEXEC_DIR" ] || [ -L "$LIBEXEC_DIR" ] || [ -L "$DEST" ] || { [ -e "$DEST" ] && [ ! -f "$DEST" ]; }; then
    echo "The updater installation directory is unsafe." >&2
    exit 1
fi

STAGED="$LIBEXEC_DIR/.nuvio-downloader-updater-stage-$$"
BACKUP=""
cleanup() {
    rm -f -- "$STAGED"
}
trap cleanup EXIT HUP INT TERM
install -o root -g root -m 0750 -- "$SOURCE" "$STAGED"
if [ "$("$STAGED" --version 2>/dev/null)" != "nuvio-downloader-updater protocol=1" ]; then
    echo "The staged updater failed its protocol health check." >&2
    exit 1
fi

if [ -e "$DEST" ]; then
    BACKUP="$DEST.previous.$(date -u +%Y%m%dT%H%M%SZ)"
    if [ -e "$BACKUP" ]; then
        echo "A retained updater backup already uses the selected timestamp." >&2
        exit 1
    fi
    install -o root -g root -m 0750 -- "$DEST" "$BACKUP"
fi

mv -f -- "$STAGED" "$DEST"
if [ "$("$DEST" --version 2>/dev/null)" != "nuvio-downloader-updater protocol=1" ]; then
    if [ -n "$BACKUP" ]; then
        RESTORE="$LIBEXEC_DIR/.nuvio-downloader-updater-restore-$$"
        install -o root -g root -m 0750 -- "$BACKUP" "$RESTORE"
        mv -f -- "$RESTORE" "$DEST"
    else
        rm -f -- "$DEST"
    fi
    echo "The installed updater failed its protocol health check; the previous binary was restored." >&2
    exit 1
fi

echo "Updater binary installed and verified. No systemd service or timer was changed."
