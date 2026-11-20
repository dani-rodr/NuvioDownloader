import http.client
import json
import os
import shutil
import socket
import subprocess
import tempfile
import time
import unittest
from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import urlencode


REPO = Path(__file__).resolve().parents[1]
APP_DLL = REPO / "src" / "NuvioDownloader.Web" / "bin" / "Release" / "net11.0" / "NuvioDownloader.Web.dll"
TEST_USERNAME = "nuvio-auth-smoke-user"
TEST_PASSWORD = "Smoke-Only-Secret-Not-A-Production-Credential"


class InputParser(HTMLParser):
    def __init__(self):
        super().__init__()
        self.inputs = {}

    def handle_starttag(self, tag, attrs):
        if tag == "input":
            fields = dict(attrs)
            if fields.get("name"):
                self.inputs[fields["name"]] = fields.get("value", "")


class WebApp:
    def __init__(self, trusted_proxy: str, include_admin: bool):
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            self.port = listener.getsockname()[1]
        runtime = shutil.which("dotnet.exe") or shutil.which("dotnet")
        if runtime is None:
            raise RuntimeError("The .NET runtime required by the authentication smoke test is unavailable.")
        self.windows_runtime = Path(runtime).name.lower() == "dotnet.exe"
        self.wsl_windows_runtime = self.windows_runtime and os.name != "nt"
        temp_directory = self.windows_temp_directory() if self.wsl_windows_runtime else None
        self.temp_root = tempfile.TemporaryDirectory(prefix="nuvio-auth-http-", dir=temp_directory)
        self.root = Path(self.temp_root.name)
        application_dll = self.windows_path(APP_DLL) if self.wsl_windows_runtime else str(APP_DLL)
        environment = os.environ.copy()
        environment.pop("ADMIN_USERNAME", None)
        environment.pop("ADMIN_PASSWORD", None)
        environment.update({
            "ASPNETCORE_ENVIRONMENT": "Production",
            "ASPNETCORE_URLS": f"http://127.0.0.1:{self.port}",
            "TRUSTED_PROXY_IPS": trusted_proxy,
            "APP_STATE_DIR": self.runtime_path(self.root / "state"),
            "MEDIA_ROOT": self.runtime_path(self.root / "media"),
            "DOWNLOAD_STAGING_ROOT": self.runtime_path(self.root / "staging"),
            "REQUIRE_MEDIA_STORAGE_MARKERS": "false",
        })
        if self.wsl_windows_runtime:
            forwarded = [
                "ASPNETCORE_ENVIRONMENT",
                "ASPNETCORE_URLS",
                "TRUSTED_PROXY_IPS",
                "APP_STATE_DIR/p",
                "MEDIA_ROOT/p",
                "DOWNLOAD_STAGING_ROOT/p",
                "REQUIRE_MEDIA_STORAGE_MARKERS",
                "ADMIN_USERNAME",
                "ADMIN_PASSWORD",
            ]
            existing = environment.get("WSLENV", "").split(":")
            environment["WSLENV"] = ":".join(dict.fromkeys([*existing, *forwarded]))
        if include_admin:
            environment["ADMIN_USERNAME"] = TEST_USERNAME
            environment["ADMIN_PASSWORD"] = TEST_PASSWORD
        self.process = subprocess.Popen(
            [runtime, application_dll],
            cwd=self.root,
            env=environment,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        try:
            self.wait_until_ready()
        except Exception:
            self.close()
            raise

    def close(self):
        self.process.terminate()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)
        self.temp_root.cleanup()

    def wait_until_ready(self):
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise RuntimeError("The authentication smoke-test app exited during startup.")
            try:
                status, _, _ = self.request("GET", "/health/live")
                if status == 200:
                    return
            except OSError:
                time.sleep(0.2)
        raise TimeoutError("The authentication smoke-test app did not become ready.")

    @staticmethod
    def windows_temp_directory():
        result = subprocess.run(
            ["cmd.exe", "/c", "echo", "%TEMP%"],
            cwd="/",
            capture_output=True,
            text=True,
            check=True,
        )
        windows_path = result.stdout.strip()
        converted = subprocess.run(["wslpath", "-u", windows_path], capture_output=True, text=True, check=True)
        return converted.stdout.strip()

    @staticmethod
    def windows_path(path):
        result = subprocess.run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True)
        return result.stdout.strip()

    def runtime_path(self, path):
        return self.windows_path(path) if self.wsl_windows_runtime else str(path)

    def request(self, method, path, headers=None, body=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=5)
        connection.request(method, path, body=body, headers=headers or {})
        response = connection.getresponse()
        result = response.status, response, response.read()
        connection.close()
        return result


class WebAuthenticationSmokeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not APP_DLL.is_file():
            raise RuntimeError("Build NuvioDownloader.Web in Release before running this test.")

    def test_application_requires_admin_but_keeps_health_anonymous(self):
        app = WebApp("127.0.0.1", include_admin=True)
        self.addCleanup(app.close)

        for path in ("/", "/movies", "/settings", "/logs", "/not-found", "/Error"):
            with self.subTest(path=path):
                status, response, _ = app.request("GET", path)
                self.assertEqual(302, status)
                self.assertIn("/admin/login", response.getheader("Location", ""))

        status, _, _ = app.request("POST", "/_blazor/negotiate?negotiateVersion=1", {"Content-Type": "application/json"}, "{}")
        self.assertIn(status, {401, 302, 403})
        self.assertEqual(200, app.request("GET", "/health/live")[0])
        self.assertIn(app.request("GET", "/health/ready")[0], {200, 503})
        self.assertEqual(426, app.request("GET", "/admin/login")[0])

        status, login_response, login_page = app.request(
            "GET",
            "/admin/login?ReturnUrl=https%3A%2F%2Fattacker.invalid",
            {"X-Forwarded-Proto": "https"},
        )
        self.assertEqual(200, status)
        self.assertIn("no-store", login_response.getheader("Cache-Control", ""))
        login_form = self.parse_form(login_page)
        self.assertEqual("/", login_form["returnUrl"])
        cookies = self.cookies(login_response)
        self.assertTrue(cookies)

        form_headers = {
            "X-Forwarded-Proto": "https",
            "Content-Type": "application/x-www-form-urlencoded",
            "Cookie": self.cookie_header(cookies),
        }
        bad_csrf_status, _, _ = app.request(
            "POST", "/admin/login", form_headers,
            urlencode({"username": TEST_USERNAME, "password": TEST_PASSWORD, "__RequestVerificationToken": "missing"}),
        )
        self.assertEqual(400, bad_csrf_status)

        wrong_status, wrong_response, _ = app.request(
            "POST", "/admin/login", form_headers,
            urlencode({
                "username": TEST_USERNAME,
                "password": "incorrect-smoke-test-password",
                "__RequestVerificationToken": login_form["__RequestVerificationToken"],
            }),
        )
        self.assertEqual(302, wrong_status)
        self.assertEqual("/admin/login?invalid=1", wrong_response.getheader("Location"))
        self.assertNotIn("NuvioDownloader.Admin.v2", self.cookies(wrong_response))

        status, login_response, _ = app.request(
            "POST", "/admin/login", form_headers,
            urlencode({
                "username": TEST_USERNAME,
                "password": TEST_PASSWORD,
                "returnUrl": "/",
                "__RequestVerificationToken": login_form["__RequestVerificationToken"],
            }),
        )
        self.assertEqual(302, status)
        self.assertEqual("/", login_response.getheader("Location"))
        auth_cookies = self.cookies(login_response)
        self.assertIn("NuvioDownloader.Admin.v2", auth_cookies)
        auth_cookie_header = self.cookie_header(auth_cookies)
        set_cookies = [value for key, value in login_response.getheaders() if key.lower() == "set-cookie"]
        self.assertTrue(any("secure" in value.lower() for value in set_cookies))

        nav_logout_form = None
        nav_logout_cookies = dict(auth_cookies)
        for path in ("/movies", "/settings", "/logs"):
            with self.subTest(authenticated_path=path):
                status, page_response, body = app.request("GET", path, {"X-Forwarded-Proto": "https", "Cookie": auth_cookie_header})
                self.assertEqual(200, status)
                if path == "/movies":
                    self.assertIn(b"Movies", body)
                    self.assertIn(b"Sign out", body)
                    self.assertIn(b'name="__RequestVerificationToken"', body)
                    self.assertGreaterEqual(body.count(b'<!--Blazor:{"type":"server"'), 2)
                    nav_logout_form = self.parse_form(body)
                    nav_logout_cookies.update(self.cookies(page_response))

        self.assertEqual(426, app.request("GET", "/admin/logout", {"Cookie": auth_cookie_header})[0])
        status, logout_response, logout_page = app.request(
            "GET", "/admin/logout", {"X-Forwarded-Proto": "https", "Cookie": auth_cookie_header}
        )
        self.assertEqual(200, status)
        self.assertIn(b"__RequestVerificationToken", logout_page)
        root_status, root_response, _ = app.request("GET", "/", {"X-Forwarded-Proto": "https", "Cookie": auth_cookie_header})
        self.assertEqual(302, root_status)
        self.assertEqual("/movies", root_response.getheader("Location"))
        logout_cookie_header = self.cookie_header(nav_logout_cookies)
        self.assertEqual(401, app.request("GET", "/api/v1/movies")[0])
        csrf_status, csrf_response, csrf_body = app.request("GET", "/api/v1/session/csrf", {
            "X-Forwarded-Proto": "https", "Cookie": auth_cookie_header,
        })
        self.assertEqual(200, csrf_status)
        nav_logout_cookies.update(self.cookies(csrf_response))
        csrf = json.loads(csrf_body)
        mutation_headers = {
            "X-Forwarded-Proto": "https", "Cookie": self.cookie_header(nav_logout_cookies),
            "Content-Type": "application/json", csrf["headerName"]: csrf["requestToken"],
        }
        self.assertEqual(200, app.request("PUT", "/api/v1/settings/library", mutation_headers, '{"checkIntervalMinutes":30}')[0])
        self.assertEqual(400, app.request("PUT", "/api/v1/settings/library", {
            "X-Forwarded-Proto": "https", "Cookie": self.cookie_header(nav_logout_cookies), "Content-Type": "application/json",
        }, '{"checkIntervalMinutes":30}')[0])
        self.assertEqual(400, app.request("DELETE", "/api/v1/logs", {
            "X-Forwarded-Proto": "https", "Cookie": self.cookie_header(nav_logout_cookies),
        })[0])
        clear_status, _, clear_body = app.request("DELETE", "/api/v1/logs", mutation_headers)
        self.assertEqual(200, clear_status, clear_body.decode("utf-8", errors="replace"))
        self.assertEqual("Cleared", json.loads(clear_body)["status"])
        self.assertIsNotNone(nav_logout_form)
        status, logout_response, _ = app.request(
            "POST", "/admin/logout",
            {
                "X-Forwarded-Proto": "https",
                "Content-Type": "application/x-www-form-urlencoded",
                "Cookie": logout_cookie_header,
            },
            urlencode({"__RequestVerificationToken": nav_logout_form["__RequestVerificationToken"]}),
        )
        self.assertEqual(302, status)
        self.assertEqual("/admin/login", logout_response.getheader("Location"))

        limiter_headers = {"X-Forwarded-Proto": "https", "Content-Type": "application/x-www-form-urlencoded"}
        for _ in range(2):
            status, _, _ = app.request("POST", "/admin/login", limiter_headers, "invalid=1")
            self.assertEqual(400, status)
        status, _, _ = app.request("POST", "/admin/login", limiter_headers, "invalid=1")
        self.assertEqual(429, status)

    def test_untrusted_forwarded_proto_does_not_enable_login(self):
        app = WebApp("127.0.0.2", include_admin=True)
        self.addCleanup(app.close)

        status, _, _ = app.request("GET", "/admin/login", {"X-Forwarded-Proto": "https"})
        self.assertEqual(426, status)

    def test_missing_admin_configuration_fails_login_closed(self):
        app = WebApp("127.0.0.1", include_admin=False)
        self.addCleanup(app.close)

        status, response, body = app.request("GET", "/admin/login", {"X-Forwarded-Proto": "https"})
        self.assertEqual(200, status)
        form = self.parse_form(body)
        cookies = self.cookies(response)
        status, response, _ = app.request(
            "POST", "/admin/login",
            {
                "X-Forwarded-Proto": "https",
                "Content-Type": "application/x-www-form-urlencoded",
                "Cookie": self.cookie_header(cookies),
            },
            urlencode({
                "username": TEST_USERNAME,
                "password": TEST_PASSWORD,
                "__RequestVerificationToken": form["__RequestVerificationToken"],
            }),
        )
        self.assertEqual(302, status)
        self.assertEqual("/admin/login?invalid=1", response.getheader("Location"))
        self.assertNotIn("NuvioDownloader.Admin.v2", self.cookies(response))

    @staticmethod
    def parse_form(body):
        parser = InputParser()
        parser.feed(body.decode("utf-8"))
        if "__RequestVerificationToken" not in parser.inputs:
            raise AssertionError("Antiforgery token was not rendered.")
        return parser.inputs

    @staticmethod
    def cookies(response):
        parsed = {}
        for header in response.getheaders():
            if header[0].lower() == "set-cookie":
                pair = header[1].split(";", 1)[0]
                if "=" in pair:
                    name, value = pair.split("=", 1)
                    parsed[name] = value
        return parsed

    @staticmethod
    def cookie_header(cookies):
        return "; ".join(f"{name}={value}" for name, value in cookies.items())


if __name__ == "__main__":
    unittest.main()
