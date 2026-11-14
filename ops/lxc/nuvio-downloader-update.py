#!/usr/bin/env python3
"""Idle-only updater for the dedicated Nuvio Downloader Docker LXC."""

from __future__ import annotations

import fcntl
import json
import os
import re
import stat
import subprocess
import tempfile
import time
import uuid
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Callable, Sequence


ROOT = Path("/opt/nuvio-downloader")
IMAGE = "ghcr.io/dani-rodr/nuviodownloader"
CONTAINER = "nuvio-downloader"
MAX_REQUEST_BYTES = 4096
MAX_CREDENTIAL_REQUEST_BYTES = 32 * 1024
CHECK_TIMEOUT_SECONDS = 180
DRAIN_TIMEOUT_SECONDS = 15 * 60
OPERATION_TIMEOUT_SECONDS = 20 * 60
READINESS_TIMEOUT_SECONDS = 180
RESTART_ACK_TIMEOUT_SECONDS = 60
FREQUENCY_MINUTES = {0: 15, 1: 60, 2: 360, 3: 1440}
DIGEST_PATTERN = re.compile(r"^ghcr\.io/dani-rodr/nuviodownloader@sha256:[0-9a-f]{64}$")
TAG_PATTERN = re.compile(r"^[A-Za-z0-9_.-]{1,128}(?:@sha256:[0-9a-f]{64})?$")
DIGEST_PIN_PATTERN = re.compile(r"^latest@sha256:[0-9a-f]{64}$")
INTEGRATION_KEYS = {
    "NUVIO_EMAIL", "NUVIO_PASSWORD", "NUVIO_API_KEY",
    "AIOSTREAMS_MANIFEST_URL", "AIOSTREAMS_USER_UUID", "AIOSTREAMS_USER_PASSWORD",
    "JELLYFIN_BASE_URL", "JELLYFIN_API_KEY",
    "HOME_ASSISTANT_BASE_URL", "HOME_ASSISTANT_API_KEY",
}


class HelperFailure(Exception):
    """A safe, fixed-code failure; never carries subprocess diagnostics."""

    def __init__(self, code: str):
        super().__init__(code)
        self.code = code


@dataclass(frozen=True)
class RuntimeSettings:
    auto_update: bool = True
    frequency_minutes: int = 15
    valid: bool = True


@dataclass(frozen=True)
class HelperRequest:
    kind: str
    request_id: str
    payload: dict[str, object]


class UpdateHelper:
    def __init__(
        self,
        root: Path = ROOT,
        runner: Callable[..., subprocess.CompletedProcess[str]] = subprocess.run,
        clock: Callable[[], datetime] = lambda: datetime.now(timezone.utc),
        enforce_root_security: bool = True,
    ) -> None:
        self.root = root
        self.runner = runner
        self.clock = clock
        self.enforce_root_security = enforce_root_security
        self.env_path = root / ".env"
        self.state_dir = root / "state"
        self.control_dir = root / "control"
        self.inbox_dir = self.control_dir / "inbox"
        self.status_dir = self.control_dir / "status"
        self.maintenance_dir = self.control_dir / "maintenance"
        self.ack_dir = self.control_dir / "ack"
        self.lock_path = self.control_dir / "update-helper.lock"
        self.state_path = self.control_dir / "update-helper-state.json"
        self.settings_path = self.state_dir / "app-settings.json"
        self.status_path = self.status_dir / "update-status.json"
        self.credential_ack_path = self.status_dir / "credential-cache-ack.json"
        self.transaction_path = self.control_dir / "update-transaction.json"
        self.maintenance_request_path = self.maintenance_dir / "maintenance-request.json"
        self.maintenance_ack_path = self.ack_dir / "maintenance-ack.json"
        self.docker_config = root / "control" / "docker-config"
        self.registry_token_path = root / "control" / "ghcr-read-token"

    @property
    def app_uid(self) -> int:
        return 1000 if self.enforce_root_security else os.getuid()

    def run_once(self, force_check: bool = False) -> dict[str, object]:
        self._ensure_layout()
        with self.lock_path.open("a", encoding="ascii") as lock_file:
            self._secure_file(lock_file.fileno(), 0o600)
            try:
                fcntl.flock(lock_file.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise HelperFailure("AlreadyRunning") from None

            recovery = self._recover_transaction()
            if recovery is not None:
                return recovery

            request = self._consume_request()
            if request is None and force_check:
                request = HelperRequest("CheckOnly", uuid.uuid4().hex, {})
            settings = self._read_settings()
            state = self._read_helper_state()
            if request is not None and request.kind == "InvalidUpdateOperation":
                raise HelperFailure("ControlStorageUnavailable")
            if request is not None and request.kind == "CredentialChange":
                return self._apply_credentials(request, settings, state)

            request_id = request.request_id if request is not None else None
            now = self.clock()
            due = force_check or request_id is not None or self._is_due(state, now, settings.frequency_minutes)
            if not due:
                return self._write_status(
                    "Waiting",
                    "No check is due.",
                    settings,
                    state,
                    request_id,
                )

            if not self._registry_token_available():
                state["lastCheckAt"] = now.isoformat()
                self._record_check(now)
                return self._write_status("RegistryCredentialMissing", "A dedicated read-only GHCR credential is not configured.", settings, state, request_id)

            self._login_registry()
            self._pull_latest()
            latest_digest = self._latest_digest()
            running_image_id = self._running_image_id()
            latest_image_id = self._latest_image_id()
            available = latest_image_id != running_image_id
            self._record_check(now)
            state["lastCheckAt"] = now.isoformat()

            if not available:
                return self._write_status("UpToDate", "The installed image is current.", settings, state, request_id, latest_digest)

            if request is not None and request.kind == "CheckOnly":
                return self._write_status(
                    "UpdateAvailable",
                    "A newer image is available; this check did not apply it.",
                    settings,
                    state,
                    request_id,
                    latest_digest,
                )

            if request is not None and request.kind == "Apply":
                if request.payload.get("targetDigest") != latest_digest:
                    return self._write_status(
                        "UpdateAvailable",
                        "The requested image is no longer the latest verified image; check again before applying.",
                        settings,
                        state,
                        request_id,
                        latest_digest,
                    )
                previous_digest = self._running_digest(running_image_id)
                if previous_digest is None:
                    return self._write_status(
                        "RollbackReferenceUnavailable",
                        "A digest-pinned rollback reference could not be confirmed; the update was not applied.",
                        settings,
                        state,
                        request_id,
                        latest_digest,
                    )
                return self._apply_update(f"latest@{previous_digest}", latest_digest, settings, state, request_id)

            if settings.valid and settings.auto_update:
                previous_digest = self._running_digest(running_image_id)
                if previous_digest is None:
                    return self._write_status(
                        "RollbackReferenceUnavailable",
                        "A digest-pinned rollback reference could not be confirmed; the update was not applied.",
                        settings,
                        state,
                        request_id,
                        latest_digest,
                    )
                return self._apply_update(f"latest@{previous_digest}", latest_digest, settings, state, request_id)

            return self._write_status("UpdateAvailable", "A newer image is available; automatic application is off.", settings, state, request_id, latest_digest)

    def _ensure_layout(self) -> None:
        for path in (self.state_dir, self.control_dir, self.inbox_dir, self.status_dir, self.maintenance_dir, self.ack_dir, self.docker_config):
            if not path.is_dir() or path.is_symlink():
                raise HelperFailure("ControlStorageUnavailable")
        if self.enforce_root_security:
            expected_modes = {
                self.control_dir: (0, 0o750),
                self.status_dir: (1000, 0o750),
                self.maintenance_dir: (1000, 0o750),
                self.inbox_dir: (1000, 0o1730),
                self.ack_dir: (1000, 0o1730),
                self.docker_config: (0, 0o700),
            }
            for path, (expected_group, expected_mode) in expected_modes.items():
                info = path.stat()
                if info.st_uid != 0 or info.st_gid != expected_group or stat.S_IMODE(info.st_mode) != expected_mode:
                    raise HelperFailure("ControlStorageUnavailable")
            self._verify_env_file()

    def _verify_env_file(self) -> None:
        try:
            info = self.env_path.lstat()
        except OSError:
            raise HelperFailure("ConfigurationUnavailable") from None
        if not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode) or info.st_uid != 0 or stat.S_IMODE(info.st_mode) != 0o600:
            raise HelperFailure("ConfigurationPermissionsInvalid")

    def _registry_token_available(self) -> bool:
        if not self.registry_token_path.exists():
            return False
        try:
            info = self.registry_token_path.lstat()
            owner_ok = not self.enforce_root_security or info.st_uid == 0
            return stat.S_ISREG(info.st_mode) and not stat.S_ISLNK(info.st_mode) and owner_ok and stat.S_IMODE(info.st_mode) == 0o600 and 1 <= info.st_size <= 4096
        except OSError:
            return False

    def _login_registry(self) -> None:
        token = self.registry_token_path.read_bytes()
        if b"\n" in token or b"\r" in token or b"\0" in token:
            raise HelperFailure("RegistryCredentialInvalid")
        env = os.environ.copy()
        env["DOCKER_CONFIG"] = str(self.docker_config)
        result = self.runner(
            ["docker", "login", "ghcr.io", "--username", "dani-rodr", "--password-stdin"],
            input=token,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=30,
            check=False,
            env=env,
        )
        if result.returncode != 0:
            raise HelperFailure("RegistryAuthenticationFailed")

    def _pull_latest(self) -> None:
        self._docker(["pull", f"{IMAGE}:latest"], timeout=CHECK_TIMEOUT_SECONDS)

    def _latest_digest(self) -> str:
        output = self._docker(["image", "inspect", f"{IMAGE}:latest", "--format", "{{range .RepoDigests}}{{println .}}{{end}}"], capture=True)
        for line in output.splitlines():
            candidate = line.strip()
            if DIGEST_PATTERN.fullmatch(candidate):
                return candidate.rsplit("@", 1)[1]
        raise HelperFailure("ImageDigestUnavailable")

    def _running_image_id(self) -> str:
        return self._docker(["inspect", "--format", "{{.Image}}", CONTAINER], capture=True).strip()

    def _latest_image_id(self) -> str:
        return self._docker(["image", "inspect", f"{IMAGE}:latest", "--format", "{{.Id}}"], capture=True).strip()

    def _running_digest(self, image_id: str) -> str | None:
        output = self._docker(
            ["image", "inspect", image_id, "--format", "{{range .RepoDigests}}{{println .}}{{end}}"],
            capture=True,
        )
        for line in output.splitlines():
            candidate = line.strip()
            if DIGEST_PATTERN.fullmatch(candidate):
                return candidate.rsplit("@", 1)[1]

        # Some Docker/overlay2 versions omit RepoDigests from an image ID even when
        # the running container was created from a digest-pinned image reference.
        # Recover the pin only when that exact container-config reference still
        # resolves locally to the running image ID.
        configured_reference = self._docker(
            ["inspect", "--format", "{{.Config.Image}}", CONTAINER], capture=True
        ).strip()
        match = re.fullmatch(
            rf"{re.escape(IMAGE)}:(latest@sha256:[0-9a-f]{{64}})", configured_reference
        )
        if match is None or not DIGEST_PIN_PATTERN.fullmatch(match.group(1)):
            return None
        try:
            referenced_image_id = self._docker(
                ["image", "inspect", configured_reference, "--format", "{{.Id}}"], capture=True
            ).strip()
        except HelperFailure:
            return None
        if referenced_image_id != image_id:
            return None
        return match.group(1).rsplit("@", 1)[1]

    def _apply_update(
        self,
        previous_tag: str,
        digest: str,
        settings: RuntimeSettings,
        state: dict[str, object],
        request_id: str | None,
    ) -> dict[str, object]:
        if not DIGEST_PIN_PATTERN.fullmatch(previous_tag) or not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
            raise HelperFailure("ImageReferenceInvalid")
        self._validate_storage_markers()
        self._compose(["config", "--quiet"])
        request_id = uuid.uuid4().hex
        self._write_maintenance_request(request_id)
        self._write_status("Draining", "Waiting for active application work to finish.", settings, state, request_id, digest)
        if not self._wait_for_idle(request_id):
            self._remove_maintenance_request()
            return self._write_status("DeferredBusy", "Application work did not become idle before the deadline; no update was applied.", settings, state, request_id, digest)

        new_tag = f"latest@{digest}"
        self._atomic_json(self.transaction_path, {
            "schemaVersion": 1,
            "requestId": request_id,
            "previousTag": previous_tag,
            "newTag": new_tag,
            "recoveryExpiresAt": (self.clock() + timedelta(seconds=OPERATION_TIMEOUT_SECONDS)).isoformat(),
            "recoveryAttempted": False,
        }, 0o600)
        try:
            self._write_maintenance_request(
                request_id,
                expires_at=self._transaction_recovery_expiry(),
            )
            self._replace_env_value("IMAGE_TAG", new_tag)
            self._compose(["config", "--quiet"])
            self._remove_stale_acknowledgment()
            self._compose(["up", "-d", "--force-recreate", "--pull", "never"], timeout=120)
            if not self._wait_for_healthy():
                raise HelperFailure("ReadinessFailed")
            if not self._wait_for_idle(
                request_id,
                not_before=self._container_started_at(),
                timeout_seconds=RESTART_ACK_TIMEOUT_SECONDS,
            ):
                raise HelperFailure("ReadinessFailed")
        except Exception:
            rollback_ok = self._rollback(previous_tag, request_id)
            if rollback_ok:
                self._remove_file_if_regular(self.transaction_path)
                self._remove_maintenance_request()
                return self._write_status("RolledBack", "The update failed readiness checks; the previous image was restored.", settings, state, request_id, digest)
            self._mark_recovery_attempted()
            return self._write_status("RollbackFailed", "Update and rollback readiness checks failed; operator attention is required.", settings, state, request_id, digest)

        self._remove_file_if_regular(self.transaction_path)
        self._remove_maintenance_request()
        return self._write_status("Updated", "The new image passed readiness checks.", settings, state, request_id, digest)

    def _apply_credentials(
        self,
        request: HelperRequest,
        settings: RuntimeSettings,
        state: dict[str, object],
    ) -> dict[str, object]:
        changes = request.payload.get("changes")
        clear = request.payload.get("clear")
        if request.payload.get("invalid") or not isinstance(changes, dict) or not isinstance(clear, list):
            self._write_credential_ack(request.request_id, "CredentialRequestInvalid", resolved=True)
            return self._write_status("CredentialRequestInvalid", "The credential request was rejected.", settings, state, request.request_id)

        try:
            self._validate_credential_changes(changes, clear)
            self._validate_storage_markers()
        except HelperFailure as failure:
            self._write_credential_ack(request.request_id, failure.code, resolved=True)
            return self._write_status(failure.code, "Credential update could not be validated.", settings, state, request.request_id)

        self._write_maintenance_request(request.request_id, operation="CredentialChange")
        self._write_status("Draining", "Waiting for active application work to finish.", settings, state, request.request_id)
        if not self._wait_for_idle(request.request_id):
            self._remove_maintenance_request()
            self._write_credential_ack(request.request_id, "DeferredBusy", resolved=True)
            return self._write_status("DeferredBusy", "Application work did not become idle before the deadline; no credentials were changed.", settings, state, request.request_id)

        previous_env = self.env_path.read_bytes()
        previous_tag = self._read_env_value("IMAGE_TAG")
        self._atomic_json(self.transaction_path, {
            "schemaVersion": 1,
            "kind": "Credentials",
            "requestId": request.request_id,
            "previousTag": previous_tag,
            "changedKeys": sorted(set(changes) | set(clear)),
            "recoveryExpiresAt": (self.clock() + timedelta(seconds=OPERATION_TIMEOUT_SECONDS)).isoformat(),
            "recoveryAttempted": False,
        }, 0o600)
        try:
            self._write_maintenance_request(
                request.request_id,
                operation="CredentialChange",
                expires_at=self._transaction_recovery_expiry(),
            )
            self._replace_integration_values(changes, clear)
            self._compose(["config", "--quiet"])
            self._remove_stale_acknowledgment()
            self._compose(["up", "-d", "--force-recreate", "--pull", "never"], timeout=120)
            if not self._wait_for_healthy() or not self._wait_for_idle(
                request.request_id,
                not_before=self._container_started_at(),
                timeout_seconds=RESTART_ACK_TIMEOUT_SECONDS,
            ):
                raise HelperFailure("ReadinessFailed")
            self._write_credential_ack(request.request_id, "CredentialsApplied", resolved=True)
        except Exception:
            if self._restore_credentials(previous_env, request.request_id):
                self._write_credential_ack(request.request_id, "CredentialsRolledBack", resolved=True)
                self._remove_file_if_regular(self.transaction_path)
                self._remove_maintenance_request()
                return self._write_status("CredentialsRolledBack", "Credential changes failed after restart; the previous configuration was restored.", settings, state, request.request_id)
            self._mark_recovery_attempted()
            self._write_credential_ack(request.request_id, "CredentialRecoveryRequired", resolved=False)
            return self._write_status("CredentialRecoveryRequired", "Credential recovery is required; maintenance remains closed.", settings, state, request.request_id)

        self._remove_file_if_regular(self.transaction_path)
        self._remove_maintenance_request()
        return self._write_status("CredentialsApplied", "Integration credentials were updated and the application restarted.", settings, state, request.request_id)

    def _write_credential_ack(self, request_id: str, status: str, *, resolved: bool) -> None:
        if not re.fullmatch(r"[0-9a-f]{32}", request_id):
            raise HelperFailure("ControlStorageUnavailable")
        self._atomic_json(self.credential_ack_path, {
            "schemaVersion": 1,
            "requestId": request_id,
            "status": status,
            "resolved": resolved,
            "updatedAt": self.clock().isoformat(),
        }, 0o640)

    def _restore_credentials(self, previous_env: bytes, request_id: str) -> bool:
        try:
            self._remove_stale_acknowledgment()
            self._atomic_bytes(self.env_path, previous_env, 0o600)
            self._compose(["config", "--quiet"])
            self._compose(["up", "-d", "--force-recreate", "--pull", "never"], timeout=120)
            return self._wait_for_healthy() and self._wait_for_idle(
                request_id,
                not_before=self._container_started_at(),
                timeout_seconds=RESTART_ACK_TIMEOUT_SECONDS,
            )
        except Exception:
            return False

    @staticmethod
    def _validate_credential_changes(changes: dict[str, object], clear: list[object]) -> None:
        if not changes and not clear:
            raise HelperFailure("CredentialRequestInvalid")
        if any(not isinstance(key, str) or key not in INTEGRATION_KEYS for key in changes):
            raise HelperFailure("CredentialRequestInvalid")
        if any(not isinstance(key, str) or key not in INTEGRATION_KEYS for key in clear):
            raise HelperFailure("CredentialRequestInvalid")
        if len(set(clear)) != len(clear) or set(changes).intersection(clear):
            raise HelperFailure("CredentialRequestInvalid")

        for key, value in changes.items():
            if not isinstance(value, str) or not value or len(value) > 4096 or any(ord(character) < 32 or ord(character) == 127 for character in value):
                raise HelperFailure("CredentialRequestInvalid")
            if key == "AIOSTREAMS_MANIFEST_URL" and not UpdateHelper._valid_url(value, require_https=True):
                raise HelperFailure("CredentialRequestInvalid")
            if key in {"JELLYFIN_BASE_URL", "HOME_ASSISTANT_BASE_URL"} and not UpdateHelper._valid_url(value, require_https=False):
                raise HelperFailure("CredentialRequestInvalid")

    @staticmethod
    def _valid_url(value: str, require_https: bool) -> bool:
        from urllib.parse import urlsplit

        try:
            parsed = urlsplit(value)
            _ = parsed.port
            return (
                parsed.scheme in ({"https"} if require_https else {"http", "https"})
                and bool(parsed.hostname)
                and parsed.username is None
                and parsed.password is None
                and not parsed.fragment
            )
        except ValueError:
            return False

    def _replace_integration_values(self, changes: dict[str, object], clear: list[object]) -> None:
        self._verify_env_file() if self.enforce_root_security else None
        values = {key: str(value) for key, value in changes.items()}
        values.update({key: "" for key in clear})
        if any(key not in INTEGRATION_KEYS for key in values):
            raise HelperFailure("CredentialRequestInvalid")
        try:
            lines = self.env_path.read_text(encoding="utf-8").splitlines(keepends=True)
        except (OSError, UnicodeError):
            raise HelperFailure("ConfigurationUnavailable") from None

        seen: set[str] = set()
        result: list[str] = []
        for line in lines:
            body = line.rstrip("\r\n")
            name, separator, _ = body.partition("=")
            if separator and name in values:
                result.append(f"{name}={self._encode_compose_env(values[name])}\n")
                seen.add(name)
            else:
                result.append(line)

        for name, value in values.items():
            if name not in seen:
                if result and not result[-1].endswith("\n"):
                    result[-1] += "\n"
                result.append(f"{name}={self._encode_compose_env(value)}\n")

        self._atomic_text(self.env_path, "".join(result), 0o600)

    @staticmethod
    def _encode_compose_env(value: str) -> str:
        if not value:
            return ""
        return "'" + value.replace("'", "\\'") + "'"

    def _recover_transaction(self) -> dict[str, object] | None:
        try:
            info = self.transaction_path.lstat()
        except FileNotFoundError:
            return None
        except OSError:
            raise HelperFailure("UpdateRecoveryRequired") from None
        owner_invalid = self.enforce_root_security and info.st_uid != 0
        if not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode) or owner_invalid or info.st_size > MAX_REQUEST_BYTES:
            raise HelperFailure("UpdateRecoveryRequired")
        try:
            transaction = json.loads(self.transaction_path.read_text(encoding="utf-8"))
            if not isinstance(transaction, dict):
                raise ValueError
            if transaction.get("kind") == "Credentials":
                request_id = transaction["requestId"]
                changed_keys = transaction["changedKeys"]
                if (transaction.get("schemaVersion") != 1
                    or not re.fullmatch(r"[0-9a-f]{32}", request_id)
                    or not isinstance(changed_keys, list)
                    or any(key not in INTEGRATION_KEYS for key in changed_keys)
                    or not isinstance(transaction.get("recoveryAttempted", False), bool)):
                    raise ValueError
                recovery_expiry = self._parse_recovery_expiry(transaction)
                if recovery_expiry > self.clock():
                    self._write_maintenance_request(
                        request_id,
                        operation="CredentialChange",
                        expires_at=recovery_expiry,
                    )
                if not transaction.get("recoveryAttempted", False):
                    self._mark_recovery_attempted(transaction)
                settings = self._read_settings()
                state = self._read_helper_state()
                self._write_credential_ack(request_id, "CredentialRecoveryRequired", resolved=False)
                return self._write_status(
                    "CredentialRecoveryRequired",
                    "Credential recovery is required; maintenance remains closed.",
                    settings,
                    state,
                    request_id,
                )
            previous_tag = transaction["previousTag"]
            new_tag = transaction["newTag"]
            request_id = transaction["requestId"]
            if (transaction.get("schemaVersion") != 1
                    or not DIGEST_PIN_PATTERN.fullmatch(previous_tag)
                    or not DIGEST_PIN_PATTERN.fullmatch(new_tag)
                    or not re.fullmatch(r"[0-9a-f]{32}", request_id)
                    or not isinstance(transaction.get("recoveryAttempted", False), bool)):
                raise ValueError
            recovery_expiry = self._parse_recovery_expiry(transaction)
        except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError):
            raise HelperFailure("UpdateRecoveryRequired") from None

        if transaction.get("recoveryAttempted", False):
            if recovery_expiry > self.clock():
                self._write_maintenance_request(request_id, expires_at=recovery_expiry)
            settings = self._read_settings()
            state = self._read_helper_state()
            return self._write_status("RollbackFailed", "The interrupted update requires operator attention.", settings, state, request_id)

        self._mark_recovery_attempted(transaction)
        if recovery_expiry <= self.clock():
            settings = self._read_settings()
            state = self._read_helper_state()
            return self._write_status("RollbackFailed", "The interrupted update lease expired; operator attention is required.", settings, state, request_id)
        self._write_maintenance_request(request_id, expires_at=recovery_expiry)
        current_tag = self._read_env_value("IMAGE_TAG")
        if current_tag == new_tag and self._wait_for_healthy():
            if not self._wait_for_idle(
                request_id,
                not_before=self._container_started_at(),
                timeout_seconds=RESTART_ACK_TIMEOUT_SECONDS,
            ):
                if not self._rollback(previous_tag, request_id):
                    raise HelperFailure("RollbackFailed")
                self._remove_file_if_regular(self.transaction_path)
                self._remove_maintenance_request()
                settings = self._read_settings()
                state = self._read_helper_state()
                return self._write_status("RolledBack", "An interrupted update was rolled back to the previous image.", settings, state, request_id)
            self._remove_file_if_regular(self.transaction_path)
            self._remove_maintenance_request()
            settings = self._read_settings()
            state = self._read_helper_state()
            return self._write_status("Updated", "The interrupted update is healthy and has been finalized.", settings, state, request_id)

        if self._rollback(previous_tag, request_id):
            self._remove_file_if_regular(self.transaction_path)
            self._remove_maintenance_request()
            settings = self._read_settings()
            state = self._read_helper_state()
            return self._write_status("RolledBack", "An interrupted update was rolled back to the previous image.", settings, state, request_id)
        settings = self._read_settings()
        state = self._read_helper_state()
        return self._write_status("RollbackFailed", "The interrupted update requires operator attention.", settings, state, request_id)

    def _mark_recovery_attempted(self, transaction: dict[str, object] | None = None) -> None:
        if transaction is None:
            try:
                transaction = json.loads(self.transaction_path.read_text(encoding="utf-8"))
            except (OSError, ValueError, json.JSONDecodeError):
                raise HelperFailure("UpdateRecoveryRequired") from None
        if not isinstance(transaction, dict):
            raise HelperFailure("UpdateRecoveryRequired")
        self._parse_recovery_expiry(transaction)
        transaction["recoveryAttempted"] = True
        self._atomic_json(self.transaction_path, transaction, 0o600)

    def _transaction_recovery_expiry(self) -> datetime:
        try:
            transaction = json.loads(self.transaction_path.read_text(encoding="utf-8"))
            return self._parse_recovery_expiry(transaction)
        except (OSError, ValueError, TypeError, json.JSONDecodeError):
            raise HelperFailure("UpdateRecoveryRequired") from None

    @staticmethod
    def _parse_recovery_expiry(transaction: dict[str, object]) -> datetime:
        if not isinstance(transaction, dict):
            raise ValueError
        raw = transaction.get("recoveryExpiresAt")
        if not isinstance(raw, str):
            raise ValueError
        try:
            expiry = datetime.fromisoformat(raw)
        except ValueError:
            raise ValueError from None
        if expiry.tzinfo is None:
            raise ValueError
        return expiry

    def _rollback(self, previous_tag: str, request_id: str) -> bool:
        try:
            self._remove_stale_acknowledgment()
            self._replace_env_value("IMAGE_TAG", previous_tag)
            self._compose(["config", "--quiet"])
            self._compose(["up", "-d", "--force-recreate", "--pull", "never"], timeout=120)
            if not self._wait_for_healthy():
                return False
            return self._wait_for_idle(
                request_id,
                not_before=self._container_started_at(),
                timeout_seconds=RESTART_ACK_TIMEOUT_SECONDS,
            )
        except Exception:
            return False

    def _validate_storage_markers(self) -> None:
        values = self._read_env()
        storage_id = values.get("MEDIA_STORAGE_ID", "")
        if not storage_id or not Path("/media/movies").is_dir() or not Path("/media/.nuvio-staging").is_dir():
            raise HelperFailure("MediaStorageUnavailable")
        if not Path("/media").is_mount():
            raise HelperFailure("MediaStorageUnavailable")
        for marker in (Path("/media/movies/.nuvio-storage-id"), Path("/media/.nuvio-staging/.nuvio-storage-id")):
            try:
                if marker.is_symlink() or marker.read_text(encoding="utf-8").strip() != storage_id:
                    raise HelperFailure("MediaStorageMarkerMismatch")
            except OSError:
                raise HelperFailure("MediaStorageMarkerMismatch") from None

    def _write_maintenance_request(
        self,
        request_id: str,
        operation: str = "Update",
        expires_at: datetime | None = None,
    ) -> None:
        payload = {
            "schemaVersion": 1,
            "requestId": request_id,
            "operation": operation,
            "expiresAt": (expires_at or (self.clock() + timedelta(seconds=DRAIN_TIMEOUT_SECONDS))).isoformat(),
        }
        self._atomic_json(self.maintenance_request_path, payload, 0o640)

    def _wait_for_idle(
        self,
        request_id: str,
        not_before: datetime | None = None,
        timeout_seconds: int = DRAIN_TIMEOUT_SECONDS,
    ) -> bool:
        deadline = time.monotonic() + timeout_seconds
        while time.monotonic() < deadline:
            try:
                raw = self._read_untrusted_file(self.maintenance_ack_path, MAX_REQUEST_BYTES, expected_uid=self.app_uid, expected_mode=0o600)
                if raw is not None:
                    acknowledgment = json.loads(raw.decode("utf-8"))
                    if acknowledgment.get("schemaVersion") == 1 and acknowledgment.get("requestId") == request_id:
                        updated_at = acknowledgment.get("updatedAt")
                        try:
                            updated = datetime.fromisoformat(updated_at) if isinstance(updated_at, str) else None
                        except ValueError:
                            updated = None
                        if (acknowledgment.get("state") == "Idle"
                            and acknowledgment.get("activeOperations") == 0
                            and updated is not None
                            and updated.tzinfo is not None
                            and (not_before is None or updated >= not_before)):
                            return True
                        if acknowledgment.get("state") in {"Rejected", "Unavailable", "Released"}:
                            return False
            except (OSError, ValueError, json.JSONDecodeError):
                pass
            time.sleep(0.5)
        return False

    def _wait_for_healthy(self) -> bool:
        deadline = time.monotonic() + READINESS_TIMEOUT_SECONDS
        while time.monotonic() < deadline:
            try:
                state = self._docker(["inspect", "--format", "{{.State.Health.Status}}", CONTAINER], capture=True).strip()
                if state == "healthy":
                    return True
            except HelperFailure:
                pass
            time.sleep(3)
        return False

    def _container_started_at(self) -> datetime:
        raw = self._docker(["inspect", "--format", "{{.State.StartedAt}}", CONTAINER], capture=True).strip()
        try:
            started = datetime.fromisoformat(raw.replace("Z", "+00:00"))
        except ValueError:
            raise HelperFailure("DockerOperationFailed") from None
        if started.tzinfo is None:
            raise HelperFailure("DockerOperationFailed")
        return started

    def _remove_stale_acknowledgment(self) -> None:
        try:
            info = self.maintenance_ack_path.lstat()
            if info.st_uid == self.app_uid and (stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)):
                self.maintenance_ack_path.unlink()
        except FileNotFoundError:
            pass
        except OSError:
            raise HelperFailure("ControlStorageUnavailable") from None

    def _read_env(self) -> dict[str, str]:
        self._verify_env_file() if self.enforce_root_security else None
        values: dict[str, str] = {}
        try:
            for line in self.env_path.read_text(encoding="utf-8").splitlines():
                match = re.fullmatch(r"([A-Za-z_][A-Za-z0-9_]*)=(.*)", line)
                if match:
                    values[match.group(1)] = self._decode_env_value(match.group(2))
        except (OSError, UnicodeError):
            raise HelperFailure("ConfigurationUnavailable") from None
        return values

    def _read_env_value(self, name: str) -> str:
        value = self._read_env().get(name)
        if value is None:
            raise HelperFailure("ConfigurationUnavailable")
        return value

    @staticmethod
    def _decode_env_value(value: str) -> str:
        if len(value) >= 2 and value[0] == value[-1] and value[0] in {"'", '"'}:
            try:
                return json.loads(value) if value[0] == '"' else value[1:-1]
            except json.JSONDecodeError:
                return value[1:-1]
        return value.split(" #", 1)[0]

    def _replace_env_value(self, name: str, value: str) -> None:
        if name != "IMAGE_TAG" or not TAG_PATTERN.fullmatch(value):
            raise HelperFailure("ConfigurationValueRejected")
        if self.enforce_root_security:
            self._verify_env_file()
        try:
            lines = self.env_path.read_text(encoding="utf-8").splitlines(keepends=True)
        except (OSError, UnicodeError):
            raise HelperFailure("ConfigurationUnavailable") from None
        encoded_value = f"{name}={value}\n"
        result: list[str] = []
        replaced = False
        for line in lines:
            body = line.rstrip("\r\n")
            if re.match(rf"^{re.escape(name)}=", body):
                if not replaced:
                    result.append(encoded_value)
                    replaced = True
            else:
                result.append(line)
        if not replaced:
            result.append(encoded_value)
        self._atomic_text(self.env_path, "".join(result), 0o600)

    def _atomic_text(self, path: Path, text: str, mode: int) -> None:
        self._atomic_bytes(path, text.encode("utf-8"), mode)

    def _atomic_json(self, path: Path, payload: dict[str, object], mode: int) -> None:
        self._atomic_text(path, json.dumps(payload, separators=(",", ":")) + "\n", mode)

    def _atomic_bytes(self, path: Path, payload: bytes, mode: int) -> None:
        fd, temp_name = tempfile.mkstemp(prefix=".nuvio-", dir=path.parent)
        try:
            self._secure_file(fd, mode)
            with os.fdopen(fd, "wb", closefd=True) as stream:
                stream.write(payload)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temp_name, path)
            directory_fd = os.open(path.parent, os.O_DIRECTORY)
            try:
                os.fsync(directory_fd)
            finally:
                os.close(directory_fd)
        finally:
            if os.path.exists(temp_name):
                os.unlink(temp_name)

    def _remove_maintenance_request(self) -> None:
        try:
            info = self.maintenance_request_path.lstat()
            if stat.S_ISREG(info.st_mode) and not stat.S_ISLNK(info.st_mode):
                self.maintenance_request_path.unlink()
        except FileNotFoundError:
            pass
        except OSError:
            raise HelperFailure("MaintenanceReleaseFailed") from None

    @staticmethod
    def _remove_file_if_regular(path: Path) -> None:
        try:
            info = path.lstat()
            if stat.S_ISREG(info.st_mode) and not stat.S_ISLNK(info.st_mode):
                path.unlink()
        except FileNotFoundError:
            pass
        except OSError:
            raise HelperFailure("ControlStorageUnavailable") from None

    def _consume_check_request(self) -> str | None:
        requests: list[tuple[Path, str]] = []
        for path in sorted(self.inbox_dir.glob("check-*.json"), key=lambda entry: entry.name)[:64]:
            try:
                raw = self._read_untrusted_file(path, MAX_REQUEST_BYTES, expected_uid=self.app_uid, expected_mode=0o600)
                if raw is None:
                    continue
                request = json.loads(raw.decode("utf-8"))
                request_id = request.get("requestId")
                if request.get("schemaVersion") != 1 or request.get("action") != "Check" or not isinstance(request_id, str) or not re.fullmatch(r"[0-9a-f]{32}", request_id) or path.name != f"check-{request_id}.json":
                    self._remove_untrusted_request(path)
                    continue
                requests.append((path, request_id))
            except (OSError, ValueError, json.JSONDecodeError):
                self._remove_untrusted_request(path)
                continue

        if not requests:
            return None
        request_path, request_id = sorted(requests, key=lambda entry: entry[0].name)[0]
        try:
            request_path.unlink()
        except OSError:
            raise HelperFailure("ControlRequestUnavailable") from None
        return request_id

    def _consume_request(self) -> HelperRequest | None:
        for path in sorted(self.inbox_dir.glob("credentials-*.json"), key=lambda entry: entry.name)[:64]:
            match = re.fullmatch(r"credentials-([0-9a-f]{32})\.json", path.name)
            if match is None:
                self._remove_untrusted_request(path)
                continue

            request_id = match.group(1)
            try:
                info = path.lstat()
            except FileNotFoundError:
                continue
            except OSError:
                continue
            if info.st_uid != self.app_uid or not (stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)):
                continue

            raw = self._read_untrusted_file(
                path,
                MAX_CREDENTIAL_REQUEST_BYTES,
                expected_uid=self.app_uid,
                expected_mode=0o600,
            )
            if raw is None:
                self._remove_untrusted_request(path)
                return HelperRequest("CredentialChange", request_id, {"invalid": True})

            try:
                payload = json.loads(raw.decode("utf-8"))
                if (not isinstance(payload, dict)
                    or set(payload) != {"schemaVersion", "requestId", "operation", "changes", "clear"}
                    or payload.get("schemaVersion") != 1
                    or payload.get("requestId") != request_id
                    or payload.get("operation") != "CredentialChange"
                    or not isinstance(payload.get("changes"), dict)
                    or not isinstance(payload.get("clear"), list)):
                    raise ValueError
                self._validate_credential_changes(payload["changes"], payload["clear"])
            except (UnicodeError, ValueError, TypeError, HelperFailure, json.JSONDecodeError):
                self._remove_untrusted_request(path)
                return HelperRequest("CredentialChange", request_id, {"invalid": True})

            try:
                path.unlink()
            except OSError:
                raise HelperFailure("ControlRequestUnavailable") from None
            return HelperRequest("CredentialChange", request_id, payload)

        update_request = self._consume_update_operation()
        if update_request is not None:
            return update_request

        check_request_id = self._consume_check_request()
        return HelperRequest("CheckOnly", check_request_id, {}) if check_request_id is not None else None

    def _consume_update_operation(self) -> HelperRequest | None:
        path = self.inbox_dir / "update-operation.json"
        try:
            info = path.lstat()
        except FileNotFoundError:
            return None
        except OSError:
            return None
        if info.st_uid != self.app_uid or not (stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)):
            return None

        raw = self._read_untrusted_file(path, MAX_REQUEST_BYTES, expected_uid=self.app_uid, expected_mode=0o600)
        request_id = uuid.uuid4().hex
        if raw is None:
            self._remove_untrusted_request(path)
            return HelperRequest("InvalidUpdateOperation", request_id, {})
        try:
            payload = json.loads(raw.decode("utf-8"))
            if (not isinstance(payload, dict)
                or set(payload) != {"schemaVersion", "requestId", "action", "createdAtUtc", "targetDigest"}
                or payload.get("schemaVersion") != 1
                or not isinstance(payload.get("requestId"), str)
                or not re.fullmatch(r"[0-9a-f]{32}", payload["requestId"])
                or payload.get("action") not in {"CheckOnly", "Apply"}
                or not isinstance(payload.get("createdAtUtc"), str)):
                raise ValueError
            created_at = datetime.fromisoformat(payload["createdAtUtc"].replace("Z", "+00:00"))
            if created_at.tzinfo is None or abs((self.clock() - created_at.astimezone(timezone.utc)).total_seconds()) > 600:
                raise ValueError
            target_digest = payload.get("targetDigest")
            if payload["action"] == "CheckOnly":
                if target_digest is not None:
                    raise ValueError
            elif not isinstance(target_digest, str) or not re.fullmatch(r"sha256:[0-9a-f]{64}", target_digest):
                raise ValueError
            request_id = payload["requestId"]
        except (UnicodeError, ValueError, TypeError, json.JSONDecodeError):
            self._remove_untrusted_request(path)
            return HelperRequest("InvalidUpdateOperation", request_id, {})

        try:
            path.unlink()
        except OSError:
            raise HelperFailure("ControlRequestUnavailable") from None
        return HelperRequest(payload["action"], request_id, payload)

    def _read_settings(self) -> RuntimeSettings:
        try:
            self.settings_path.lstat()
        except FileNotFoundError:
            return RuntimeSettings()
        except OSError:
            return RuntimeSettings(auto_update=False, valid=False)
        try:
            raw = self._read_untrusted_file(self.settings_path, 8192, expected_uid=self.app_uid, expected_mode=0o600)
            if raw is None:
                raise ValueError
            data = json.loads(raw.decode("utf-8"))
            if not isinstance(data, dict) or not {
                "schemaVersion", "automaticUpdatesEnabled", "updateFrequency"
            }.issubset(data):
                raise ValueError
            if type(data.get("schemaVersion")) is not int or data["schemaVersion"] != 1:
                raise ValueError
            auto_update = data.get("automaticUpdatesEnabled")
            frequency = data.get("updateFrequency")
            if not isinstance(auto_update, bool) or not isinstance(frequency, int) or frequency not in FREQUENCY_MINUTES:
                raise ValueError
            return RuntimeSettings(auto_update, FREQUENCY_MINUTES[frequency], True)
        except FileNotFoundError:
            return RuntimeSettings()
        except (OSError, ValueError, json.JSONDecodeError):
            return RuntimeSettings(auto_update=False, valid=False)

    def _read_helper_state(self) -> dict[str, object]:
        try:
            result = json.loads(self.state_path.read_text(encoding="utf-8"))
            return result if isinstance(result, dict) else {}
        except (OSError, ValueError, json.JSONDecodeError):
            return {}

    @staticmethod
    def _is_due(state: dict[str, object], now: datetime, frequency_minutes: int) -> bool:
        last = state.get("lastCheckAt")
        if not isinstance(last, str):
            return True
        try:
            last_checked = datetime.fromisoformat(last)
            if last_checked.tzinfo is None:
                return True
            return now >= last_checked + timedelta(minutes=frequency_minutes)
        except ValueError:
            return True

    def _record_check(self, checked_at: datetime) -> None:
        self._atomic_json(self.state_path, {"schemaVersion": 1, "lastCheckAt": checked_at.isoformat()}, 0o600)

    def _write_status(
        self,
        status: str,
        message: str,
        settings: RuntimeSettings,
        state: dict[str, object],
        request_id: str | None = None,
        available_digest: str | None = None,
    ) -> dict[str, object]:
        payload: dict[str, object] = {
            "schemaVersion": 1,
            "helperAvailable": self._registry_token_available() and status in {
                "Waiting", "UpToDate", "UpdateAvailable", "Draining", "Updated", "RolledBack", "DeferredBusy",
                "RollbackReferenceUnavailable"
            },
            "credentialEditorAvailable": self.enforce_root_security and status not in {
                "ControlStorageUnavailable", "ConfigurationUnavailable", "ConfigurationPermissionsInvalid",
                "CredentialRecoveryRequired", "CredentialsRolledBack",
                "RollbackFailed", "UnexpectedFailure",
            },
            "status": status,
            "message": message,
            "automaticUpdatesEnabled": settings.auto_update if settings.valid else False,
            "updateFrequencyMinutes": settings.frequency_minutes,
            "lastCheckAt": state.get("lastCheckAt"),
            "updatedAt": self.clock().isoformat(),
        }
        if request_id:
            payload["requestId"] = request_id
        if available_digest and re.fullmatch(r"sha256:[0-9a-f]{64}", available_digest):
            payload["availableDigest"] = available_digest
        self._atomic_json(self.status_path, payload, 0o640)
        return payload

    def report_failure(self, code: str) -> None:
        messages = {
            "AlreadyRunning": "Another updater check is already in progress.",
            "ControlStorageUnavailable": "Updater control storage is unavailable.",
            "ConfigurationUnavailable": "Deployment configuration is unavailable.",
            "ConfigurationPermissionsInvalid": "Deployment configuration permissions are unsafe.",
            "RegistryCredentialMissing": "A dedicated read-only GHCR credential is not configured.",
            "RegistryCredentialInvalid": "The dedicated GHCR credential file is invalid.",
            "RegistryAuthenticationFailed": "GHCR authentication failed.",
            "DockerUnavailable": "Docker is unavailable.",
            "DockerOperationFailed": "The image check failed.",
            "ComposeUnavailable": "Docker Compose is unavailable.",
            "ComposeOperationFailed": "The deployment configuration could not be validated or applied.",
            "ImageDigestUnavailable": "The registry image digest could not be determined.",
            "RollbackReferenceUnavailable": "A digest-pinned rollback reference could not be confirmed; the update was not applied.",
            "ImageReferenceInvalid": "The configured image reference is invalid.",
            "MediaStorageUnavailable": "The expected SSD mount is unavailable.",
            "MediaStorageMarkerMismatch": "The SSD identity markers do not match.",
            "ReadinessFailed": "The updated container did not become ready.",
            "MaintenanceReleaseFailed": "Maintenance could not be released; operator attention is required.",
            "CredentialRequestInvalid": "The credential request was rejected.",
            "CredentialsApplied": "Integration credentials were updated and the application restarted.",
            "CredentialsRolledBack": "Credential changes failed after restart; the previous configuration was restored.",
            "CredentialRecoveryRequired": "Credential recovery is required; maintenance remains closed.",
            "UpdateRecoveryRequired": "A prior update transaction requires safe recovery.",
            "RollbackFailed": "The previous image could not be restored; operator attention is required.",
            "UnexpectedFailure": "The updater failed unexpectedly; check the fixed status code.",
        }
        try:
            self._ensure_layout()
            settings = self._read_settings()
            state = self._read_helper_state()
            self._write_status(code, messages.get(code, "The updater could not complete the requested operation."), settings, state)
        except Exception:
            pass

    def _read_untrusted_file(self, path: Path, maximum_bytes: int, expected_uid: int, expected_mode: int | None = None) -> bytes | None:
        flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NONBLOCK", 0)
        try:
            fd = os.open(path, flags)
        except FileNotFoundError:
            return None
        except OSError:
            return None
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode)
                or info.st_uid != expected_uid
                or expected_mode is not None and stat.S_IMODE(info.st_mode) != expected_mode
                or info.st_size > maximum_bytes):
                return None
            data = bytearray()
            while len(data) <= maximum_bytes:
                chunk = os.read(fd, min(1024, maximum_bytes + 1 - len(data)))
                if not chunk:
                    break
                data.extend(chunk)
            if len(data) > maximum_bytes:
                return None
            return bytes(data)
        finally:
            os.close(fd)

    def _remove_untrusted_request(self, path: Path) -> None:
        try:
            info = path.lstat()
            if info.st_uid == self.app_uid and (stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)):
                path.unlink()
        except OSError:
            pass

    def _docker(self, arguments: Sequence[str], capture: bool = False, timeout: int = 60) -> str:
        env = os.environ.copy()
        env["DOCKER_CONFIG"] = str(self.docker_config)
        try:
            result = self.runner(
                ["docker", *arguments],
                stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=timeout,
                check=False,
                env=env,
                text=True,
            )
        except (OSError, subprocess.TimeoutExpired):
            raise HelperFailure("DockerUnavailable") from None
        if result.returncode != 0:
            raise HelperFailure("DockerOperationFailed")
        return result.stdout or "" if capture else ""

    def _compose(self, arguments: Sequence[str], timeout: int = 60) -> str:
        env = os.environ.copy()
        env["DOCKER_CONFIG"] = str(self.docker_config)
        try:
            result = self.runner(
                ["docker", "compose", "--file", str(self.root / "compose.lxc.yaml"), *arguments],
                cwd=self.root,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=timeout,
                check=False,
                env=env,
                text=True,
            )
        except (OSError, subprocess.TimeoutExpired):
            raise HelperFailure("ComposeUnavailable") from None
        if result.returncode != 0:
            raise HelperFailure("ComposeOperationFailed")
        return ""

    @staticmethod
    def _secure_file(fd: int, mode: int) -> None:
        os.fchmod(fd, mode)
        if os.geteuid() == 0:
            os.fchown(fd, 0, 1000)


def main() -> int:
    helper = UpdateHelper()
    try:
        result = helper.run_once(force_check="--check-now" in os.sys.argv[1:])
        print(str(result["status"]))
        return 0
    except HelperFailure as failure:
        if failure.code != "AlreadyRunning":
            helper.report_failure(failure.code)
        print(failure.code)
        return 1
    except Exception:
        helper.report_failure("UnexpectedFailure")
        print("UnexpectedFailure")
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
