#!/bin/sh
set -eu

ROOT=/opt/nuvio-downloader
TARGET="$ROOT/control/ghcr-read-token"

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this command as root inside LXC 106." >&2
    exit 1
fi
if [ ! -d "$ROOT/control/docker-config" ]; then
    echo "Install the updater helper before provisioning its registry credential." >&2
    exit 1
fi

umask 077
printf 'Enter a dedicated GitHub token with read:packages only: ' >&2
stty -echo
restore_terminal() {
    stty echo 2>/dev/null || true
}
cleanup() {
    restore_terminal
    if [ -n "${TEMP_FILE:-}" ]; then
        rm -f -- "$TEMP_FILE"
    fi
    unset TOKEN 2>/dev/null || true
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
if ! IFS= read -r TOKEN; then
    restore_terminal
    unset TOKEN
    echo "Credential input failed; nothing was saved." >&2
    exit 1
fi
stty echo
printf '\n' >&2
if [ -z "$TOKEN" ]; then
    unset TOKEN
    echo "No credential was saved." >&2
    exit 1
fi

TEMP_FILE=$(mktemp "$ROOT/control/.ghcr-token.XXXXXX")
chmod 0600 "$TEMP_FILE"
printf '%s' "$TOKEN" > "$TEMP_FILE"
unset TOKEN
chown root:root "$TEMP_FILE"
mv -f "$TEMP_FILE" "$TARGET"
chmod 0600 "$TARGET"
echo "Dedicated GHCR credential installed without displaying its value."
