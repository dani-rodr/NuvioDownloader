#!/bin/sh
set -eu

ROOT=/opt/nuvio-downloader
SCRIPT_SOURCE=${1:-./nuvio-downloader-update.py}
SERVICE_SOURCE=${2:-./nuvio-downloader-update.service}
TIMER_SOURCE=${3:-./nuvio-downloader-update.timer}

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this installer as root inside LXC 106." >&2
    exit 1
fi
if [ ! -f "$ROOT/compose.lxc.yaml" ] || [ ! -f "$ROOT/.env" ]; then
    echo "The Nuvio Downloader deployment files are missing." >&2
    exit 1
fi
if [ "$(stat -c '%a' "$ROOT/.env")" != "600" ]; then
    echo "The deployment .env must have mode 0600." >&2
    exit 1
fi
if ! grep -Eq '^[[:space:]]*user:[[:space:]]*"?1000:1000"?[[:space:]]*$' "$ROOT/compose.lxc.yaml"; then
    echo "The Compose app identity must remain numeric UID:GID 1000:1000." >&2
    exit 1
fi
for file in "$SCRIPT_SOURCE" "$SERVICE_SOURCE" "$TIMER_SOURCE"; do
    if [ ! -f "$file" ]; then
        echo "An updater installation file is missing." >&2
        exit 1
    fi
done

install -d -o root -g root -m 0750 "$ROOT/control"
install -d -o root -g 1000 -m 0750 "$ROOT/control/status" "$ROOT/control/maintenance"
install -d -o root -g 1000 -m 1730 "$ROOT/control/inbox" "$ROOT/control/ack"
install -d -o root -g root -m 0700 "$ROOT/control/docker-config"
install -o root -g root -m 0750 "$SCRIPT_SOURCE" /usr/local/libexec/nuvio-downloader-update.py
install -o root -g root -m 0644 "$SERVICE_SOURCE" /etc/systemd/system/nuvio-downloader-update.service
install -o root -g root -m 0644 "$TIMER_SOURCE" /etc/systemd/system/nuvio-downloader-update.timer

systemctl daemon-reload
echo "Updater installed but not scheduled. Provision the GHCR credential, validate the deployed app and helper status, then enable the timer explicitly."
