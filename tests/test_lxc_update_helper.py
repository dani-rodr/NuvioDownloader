import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path


SCRIPT = Path(__file__).parents[1] / "ops" / "lxc" / "nuvio-downloader-update.py"
SPEC = importlib.util.spec_from_file_location("nuvio_update_helper", SCRIPT)
helper_module = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
sys.modules[SPEC.name] = helper_module
SPEC.loader.exec_module(helper_module)


class FakeRunner:
    def __init__(self):
        self.calls = []
        self.omit_running_digest = False
        self.configured_image_reference = "ghcr.io/dani-rodr/nuviodownloader:latest"

    def __call__(self, args, **kwargs):
        self.calls.append((args, kwargs))
        if args[:2] == ["docker", "image"] and "--format" in args:
            template = args[-1]
            if "RepoDigests" in template:
                if args[3] == "ghcr.io/dani-rodr/nuviodownloader:latest":
                    digest = "a" * 64
                elif self.omit_running_digest:
                    digest = None
                else:
                    digest = "b" * 64
                stdout = f"ghcr.io/dani-rodr/nuviodownloader@sha256:{digest}\n" if digest else ""
            elif "{{.Id}}" == template:
                stdout = "sha256:old-image-id\n" if "@sha256:" + "b" * 64 in args[3] else "sha256:new-image-id\n"
            else:
                stdout = ""
            return subprocess.CompletedProcess(args, 0, stdout=stdout, stderr="")
        if args[:2] == ["docker", "inspect"] and "{{.Image}}" in args:
            return subprocess.CompletedProcess(args, 0, stdout="sha256:old-image-id\n", stderr="")
        if args[:2] == ["docker", "inspect"] and "{{.Config.Image}}" in args:
            return subprocess.CompletedProcess(
                args, 0,
                stdout=self.configured_image_reference + "\n",
                stderr="",
            )
        return subprocess.CompletedProcess(args, 0, stdout="", stderr="")


class UpdateHelperTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="nuvio-update-helper-")
        self.root = Path(self.temp.name)
        for directory in (
            "state", "control", "control/inbox", "control/status", "control/maintenance",
            "control/ack", "control/docker-config",
        ):
            (self.root / directory).mkdir(parents=True, exist_ok=True)
        (self.root / ".env").write_text("IMAGE_TAG=sha-previous\nMEDIA_STORAGE_ID=test-marker\nOTHER_SETTING=preserved\n", encoding="utf-8")
        self.token_path = self.root / "control" / "ghcr-read-token"
        self.token_path.write_bytes(b"fake-read-only-token")
        self.token_path.chmod(0o600)
        self.runner = FakeRunner()
        self.helper = helper_module.UpdateHelper(
            root=self.root,
            runner=self.runner,
            clock=lambda: datetime(2026, 11, 14, tzinfo=timezone.utc),
            enforce_root_security=False,
        )
        self.helper.registry_token_path = self.token_path

    def tearDown(self):
        self.temp.cleanup()

    def test_check_reports_available_image_without_applying_when_explicitly_disabled(self):
        self.write_settings(auto_update=False)
        status = self.helper.run_once()

        self.assertEqual("UpdateAvailable", status["status"])
        self.assertFalse(status["automaticUpdatesEnabled"])
        self.assertIn("availableDigest", status)
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())

    def test_missing_settings_enable_automatic_updates_by_default(self):
        self.helper._validate_storage_markers = lambda: None
        self.helper._wait_for_idle = lambda *args, **kwargs: True
        self.helper._wait_for_healthy = lambda: True
        self.helper._container_started_at = lambda: self.helper.clock()

        status = self.helper.run_once()

        self.assertEqual("Updated", status["status"])
        self.assertTrue(status["automaticUpdatesEnabled"])
        self.assertEqual("latest@sha256:" + "a" * 64, self.read_env()["IMAGE_TAG"])

    def test_auto_update_requires_digest_pinned_rollback_reference(self):
        self.write_settings(auto_update=True)
        self.runner.omit_running_digest = True

        status = self.helper.run_once()

        self.assertEqual("RollbackReferenceUnavailable", status["status"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())

    def test_running_digest_uses_container_config_pin_when_docker_omits_repo_digests(self):
        self.runner.omit_running_digest = True
        self.runner.configured_image_reference += "@sha256:" + "b" * 64
        self.helper._replace_env_value("IMAGE_TAG", "latest@sha256:" + "b" * 64)

        digest = self.helper._running_digest("sha256:old-image-id")

        self.assertEqual("sha256:" + "b" * 64, digest)

    def test_corrupt_settings_fail_closed_to_auto_update_off(self):
        (self.root / "state" / "app-settings.json").write_text("{bad", encoding="utf-8")

        status = self.helper.run_once()

        self.assertEqual("UpdateAvailable", status["status"])
        self.assertFalse(status["automaticUpdatesEnabled"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])

    def test_incomplete_settings_fail_closed_to_auto_update_off(self):
        (self.root / "state" / "app-settings.json").write_text(
            json.dumps({"schemaVersion": 1}), encoding="utf-8"
        )

        result = self.helper._read_settings()

        self.assertFalse(result.auto_update)
        self.assertFalse(result.valid)

    def test_settings_accept_revisioned_sqlite_rollback_projection(self):
        settings_path = self.root / "state" / "app-settings.json"
        settings_path.write_text(json.dumps({
            "schemaVersion": 1,
            "automaticUpdatesEnabled": False,
            "updateFrequency": 1,
            "projectionRevision": 4,
        }), encoding="utf-8")
        settings_path.chmod(0o600)

        result = self.helper._read_settings()

        self.assertTrue(result.valid)
        self.assertFalse(result.auto_update)
        self.assertEqual(60, result.frequency_minutes)

    def test_non_object_settings_fail_closed_to_auto_update_off(self):
        (self.root / "state" / "app-settings.json").write_text("[]", encoding="utf-8")

        result = self.helper._read_settings()

        self.assertFalse(result.auto_update)
        self.assertFalse(result.valid)

    def test_unsupported_or_boolean_schema_version_fails_closed(self):
        for schema_version in (2, True):
            with self.subTest(schema_version=schema_version):
                (self.root / "state" / "app-settings.json").write_text(json.dumps({
                    "schemaVersion": schema_version,
                    "automaticUpdatesEnabled": True,
                    "updateFrequency": 0,
                }), encoding="utf-8")

                result = self.helper._read_settings()

                self.assertFalse(result.auto_update)
                self.assertFalse(result.valid)

    def test_update_waits_for_drain_then_pins_digest_and_releases_request(self):
        self.write_settings(auto_update=True)
        self.helper._validate_storage_markers = lambda: None
        idle_calls = []
        self.helper._wait_for_idle = lambda *args, **kwargs: idle_calls.append((args, kwargs)) or True
        self.helper._wait_for_healthy = lambda: True
        self.helper._container_started_at = lambda: self.helper.clock()

        status = self.helper.run_once()

        expected = "latest@sha256:" + "a" * 64
        self.assertEqual("Updated", status["status"])
        self.assertEqual(expected, self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())
        self.assertFalse((self.root / "control" / "update-transaction.json").exists())
        self.assertEqual(2, len(idle_calls))
        self.assertEqual(self.helper.clock(), idle_calls[1][1]["not_before"])
        self.assertEqual(helper_module.RESTART_ACK_TIMEOUT_SECONDS, idle_calls[1][1]["timeout_seconds"])

    def test_failed_readiness_restores_previous_image_reference(self):
        self.write_settings(auto_update=True)
        self.helper._validate_storage_markers = lambda: None
        idle_calls = []
        self.helper._wait_for_idle = lambda *args, **kwargs: idle_calls.append((args, kwargs)) or True
        readiness = iter([False, True])
        self.helper._wait_for_healthy = lambda: next(readiness)
        self.helper._container_started_at = lambda: self.helper.clock()

        status = self.helper.run_once()

        self.assertEqual("RolledBack", status["status"])
        self.assertEqual("latest@sha256:" + "b" * 64, self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "update-transaction.json").exists())
        self.assertEqual(2, len(idle_calls))
        self.assertEqual(self.helper.clock(), idle_calls[1][1]["not_before"])
        self.assertEqual(helper_module.RESTART_ACK_TIMEOUT_SECONDS, idle_calls[1][1]["timeout_seconds"])

    def test_busy_application_defers_without_replacing_image(self):
        self.write_settings(auto_update=True)
        self.helper._validate_storage_markers = lambda: None
        self.helper._wait_for_idle = lambda *args, **kwargs: False

        status = self.helper.run_once()

        self.assertEqual("DeferredBusy", status["status"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "update-transaction.json").exists())
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())

    def test_interrupted_transaction_is_recovered_before_new_check(self):
        request_id = "c" * 32
        previous_tag = "latest@sha256:" + "b" * 64
        new_tag = "latest@sha256:" + "a" * 64
        self.helper._replace_env_value("IMAGE_TAG", new_tag)
        transaction_path = self.root / "control" / "update-transaction.json"
        transaction_path.write_text(json.dumps({
            "schemaVersion": 1,
            "requestId": request_id,
            "previousTag": previous_tag,
            "newTag": new_tag,
            "recoveryExpiresAt": "2026-11-14T00:20:00+00:00",
        }), encoding="utf-8")
        transaction_path.chmod(0o600)
        self.helper._wait_for_healthy = lambda: True
        self.helper._wait_for_idle = lambda *args, **kwargs: True
        self.helper._container_started_at = lambda: self.helper.clock()

        status = self.helper.run_once()

        self.assertEqual("Updated", status["status"])
        self.assertFalse(transaction_path.exists())
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())

    def test_settings_symlink_fails_closed(self):
        outside = self.root / "outside.json"
        outside.write_text(json.dumps({"schemaVersion": 1, "automaticUpdatesEnabled": True, "updateFrequency": 0}), encoding="utf-8")
        settings = self.root / "state" / "app-settings.json"
        settings.symlink_to(outside)

        result = self.helper._read_settings()

        self.assertFalse(result.auto_update)
        self.assertFalse(result.valid)

    def test_manual_check_request_is_validated_and_consumed(self):
        request_id = "b" * 32
        request = self.root / "control" / "inbox" / f"check-{request_id}.json"
        request.write_text(json.dumps({"schemaVersion": 1, "requestId": request_id, "action": "Check"}), encoding="utf-8")
        request.chmod(0o600)

        self.assertEqual(request_id, self.helper._consume_check_request())
        self.assertFalse(request.exists())

    def test_update_check_request_never_applies_even_when_auto_update_is_enabled(self):
        self.write_settings(auto_update=True)
        request_id = "c" * 32
        request = self.write_update_request(request_id, "CheckOnly")

        status = self.helper.run_once()

        self.assertEqual("UpdateAvailable", status["status"])
        self.assertEqual(request_id, status["requestId"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())
        self.assertFalse(request.exists())

    def test_apply_request_requires_digest_to_match_latest_checked_image(self):
        self.write_settings(auto_update=False)
        request_id = "d" * 32
        request = self.write_update_request(request_id, "Apply", "sha256:" + "f" * 64)
        applied = []
        self.helper._apply_update = lambda previous, digest, settings, state, request_id: applied.append(digest) or {"status": "Updated"}

        status = self.helper.run_once()

        self.assertEqual("UpdateAvailable", status["status"])
        self.assertEqual([], applied)
        self.assertTrue(request.exists() is False)

    def test_apply_request_uses_digest_pinned_image_even_with_automatic_updates_off(self):
        self.write_settings(auto_update=False)
        request_id = "e" * 32
        request = self.write_update_request(request_id, "Apply", "sha256:" + "a" * 64)
        applied = []
        self.helper._apply_update = lambda previous, digest, settings, state, request_id: applied.append((previous, digest)) or {"status": "Updated"}

        status = self.helper.run_once()

        self.assertEqual("Updated", status["status"])
        self.assertEqual([("latest@sha256:" + "b" * 64, "sha256:" + "a" * 64)], applied)
        self.assertFalse(request.exists())

    def test_manual_force_check_never_applies_when_automatic_updates_are_on(self):
        self.write_settings(auto_update=True)
        status = self.helper.run_once(force_check=True)

        self.assertEqual("UpdateAvailable", status["status"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())

    def write_update_request(self, request_id, action, target_digest=None):
        path = self.root / "control" / "inbox" / "update-operation.json"
        path.write_text(json.dumps({
            "schemaVersion": 1,
            "requestId": request_id,
            "action": action,
            "createdAtUtc": self.helper.clock().isoformat(),
            "targetDigest": target_digest,
        }), encoding="utf-8")
        path.chmod(0o600)
        return path

    def test_idle_ack_requires_timestamp_after_container_restart(self):
        request_id = "a" * 32
        acknowledgment = self.root / "control" / "ack" / "maintenance-ack.json"
        acknowledgment.write_text(json.dumps({
            "schemaVersion": 1,
            "requestId": request_id,
            "state": "Idle",
            "activeOperations": 0,
            "updatedAt": "2026-11-13T00:00:00+00:00",
        }), encoding="utf-8")
        acknowledgment.chmod(0o600)

        self.assertFalse(self.helper._wait_for_idle(
            request_id,
            not_before=self.helper.clock(),
            timeout_seconds=0,
        ))

        acknowledgment.write_text(json.dumps({
            "schemaVersion": 1,
            "requestId": request_id,
            "state": "Idle",
            "activeOperations": 0,
            "updatedAt": "2026-11-14T00:00:01+00:00",
        }), encoding="utf-8")
        self.assertTrue(self.helper._wait_for_idle(
            request_id,
            not_before=self.helper.clock(),
            timeout_seconds=1,
        ))

    def test_credential_update_preserves_other_values_and_never_reports_secret(self):
        secret = 's3cr$et"quoted\\value'
        request_id = "d" * 32
        self.write_credential_request(request_id, {"NUVIO_PASSWORD": secret}, ["JELLYFIN_API_KEY"])
        self.helper._validate_storage_markers = lambda: None
        self.helper._wait_for_idle = lambda *args, **kwargs: True
        self.helper._wait_for_healthy = lambda: True
        self.helper._container_started_at = lambda: self.helper.clock()

        status = self.helper.run_once()
        env_contents = (self.root / ".env").read_text(encoding="utf-8")
        status_contents = (self.root / "control" / "status" / "update-status.json").read_text(encoding="utf-8")

        self.assertEqual("CredentialsApplied", status["status"])
        self.assertIn("NUVIO_PASSWORD=" + helper_module.UpdateHelper._encode_compose_env(secret), env_contents)
        self.assertIn("OTHER_SETTING=preserved", env_contents)
        self.assertIn("JELLYFIN_API_KEY=", env_contents)
        self.assertNotIn(secret, status_contents)
        self.assertFalse((self.root / "control" / "inbox" / f"credentials-{request_id}.json").exists())
        cache_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))
        self.assertEqual(request_id, cache_ack["requestId"])
        self.assertEqual("CredentialsApplied", cache_ack["status"])
        self.assertTrue(cache_ack["resolved"])
        self.assertEqual(0o640, (self.root / "control" / "status" / "credential-cache-ack.json").stat().st_mode & 0o777)
        self.helper._write_status("UpToDate", "The installed image is current.", helper_module.RuntimeSettings(), {}, "other-request")
        persisted_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))
        self.assertEqual(request_id, persisted_ack["requestId"])

    def test_credential_rollback_writes_resolved_cache_acknowledgment(self):
        request_id = "c" * 32
        self.write_credential_request(request_id, {"NUVIO_API_KEY": "synthetic-new-value"}, [])
        self.helper._validate_storage_markers = lambda: None
        self.helper._wait_for_idle = lambda *args, **kwargs: True
        self.helper._replace_integration_values = lambda *args, **kwargs: (_ for _ in ()).throw(RuntimeError("synthetic apply failure"))
        self.helper._restore_credentials = lambda *args, **kwargs: True

        status = self.helper.run_once()
        cache_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))

        self.assertEqual("CredentialsRolledBack", status["status"])
        self.assertEqual((request_id, "CredentialsRolledBack", True), (cache_ack["requestId"], cache_ack["status"], cache_ack["resolved"]))

    def test_credential_request_rejects_admin_fields(self):
        request_id = "e" * 32
        self.write_credential_request(request_id, {"ADMIN_PASSWORD": "not-allowed"}, [])

        status = self.helper.run_once()

        self.assertEqual("CredentialRequestInvalid", status["status"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertNotIn("ADMIN_PASSWORD", (self.root / ".env").read_text(encoding="utf-8"))
        cache_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))
        self.assertEqual((request_id, "CredentialRequestInvalid", True), (cache_ack["requestId"], cache_ack["status"], cache_ack["resolved"]))

    def test_aistreams_manifest_url_can_contain_a_private_query_string(self):
        self.helper._validate_credential_changes(
            {"AIOSTREAMS_MANIFEST_URL": "https://addon.example/manifest?config=private-token"},
            [],
        )

    def test_busy_credential_update_does_not_modify_env_or_leave_drain_closed(self):
        request_id = "f" * 32
        self.write_credential_request(request_id, {"JELLYFIN_API_KEY": "new-key"}, [])
        self.helper._validate_storage_markers = lambda: None
        self.helper._wait_for_idle = lambda *args, **kwargs: False

        status = self.helper.run_once()

        self.assertEqual("DeferredBusy", status["status"])
        self.assertEqual("sha-previous", self.read_env()["IMAGE_TAG"])
        self.assertEqual("preserved", self.read_env()["OTHER_SETTING"])
        self.assertFalse((self.root / "control" / "maintenance" / "maintenance-request.json").exists())
        cache_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))
        self.assertEqual((request_id, "DeferredBusy", True), (cache_ack["requestId"], cache_ack["status"], cache_ack["resolved"]))

    def test_credential_recovery_transaction_stays_drained_and_reports_no_secret(self):
        request_id = "1" * 32
        transaction = self.root / "control" / "update-transaction.json"
        transaction.write_text(json.dumps({
            "schemaVersion": 1,
            "kind": "Credentials",
            "requestId": request_id,
            "previousTag": "sha-previous",
            "changedKeys": ["JELLYFIN_API_KEY"],
            "recoveryExpiresAt": "2026-11-14T00:20:00+00:00",
        }), encoding="utf-8")
        transaction.chmod(0o600)

        status = self.helper.run_once()

        self.assertEqual("CredentialRecoveryRequired", status["status"])
        request = json.loads((self.root / "control" / "maintenance" / "maintenance-request.json").read_text(encoding="utf-8"))
        self.assertEqual("CredentialChange", request["operation"])
        self.assertNotIn("credential-value", json.dumps(status))
        cache_ack = json.loads((self.root / "control" / "status" / "credential-cache-ack.json").read_text(encoding="utf-8"))
        self.assertEqual((request_id, "CredentialRecoveryRequired", False), (cache_ack["requestId"], cache_ack["status"], cache_ack["resolved"]))

    def test_credential_recovery_does_not_renew_drain_after_first_attempt(self):
        request_id = "2" * 32
        transaction = self.root / "control" / "update-transaction.json"
        transaction.write_text(json.dumps({
            "schemaVersion": 1,
            "kind": "Credentials",
            "requestId": request_id,
            "previousTag": "sha-previous",
            "changedKeys": ["JELLYFIN_API_KEY"],
            "recoveryExpiresAt": "2026-11-14T00:20:00+00:00",
            "recoveryAttempted": True,
        }), encoding="utf-8")
        transaction.chmod(0o600)

        status = self.helper.run_once()

        self.assertEqual("CredentialRecoveryRequired", status["status"])
        request = json.loads((self.root / "control" / "maintenance" / "maintenance-request.json").read_text(encoding="utf-8"))
        self.assertEqual("2026-11-14T00:20:00+00:00", request["expiresAt"])
        self.assertTrue(transaction.exists())

    def write_credential_request(self, request_id, changes, clear):
        request = self.root / "control" / "inbox" / f"credentials-{request_id}.json"
        request.write_text(json.dumps({
            "schemaVersion": 1,
            "requestId": request_id,
            "operation": "CredentialChange",
            "changes": changes,
            "clear": clear,
        }), encoding="utf-8")
        request.chmod(0o600)

    def write_settings(self, auto_update=False):
        path = self.root / "state" / "app-settings.json"
        path.write_text(json.dumps({"schemaVersion": 1, "automaticUpdatesEnabled": auto_update, "updateFrequency": 0}), encoding="utf-8")
        path.chmod(0o600)

    def read_env(self):
        return self.helper._read_env()


if __name__ == "__main__":
    unittest.main()
