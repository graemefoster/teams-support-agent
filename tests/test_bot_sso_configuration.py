import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]


def load_script(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class BotSsoConfigurationTests(unittest.TestCase):
    def test_baseline_refresh_retains_existing_bot_sso_and_spa_redirects(self):
        script = load_script("configure-identity")
        app = {
            "id": "application-object",
            "identifierUris": ["api://support.example/botid-existing-bot"],
            "spa": {"redirectUris": ["https://existing.example/"]},
            "web": {"redirectUris": ["https://token.botframework.com/.auth/web/redirect"]},
        }
        argv = ["configure-identity", "--app-id", "api-id", "--url", "https://support.example"]
        with patch.object(sys, "argv", argv), patch.object(script, "az", side_effect=[app, [{}]]), \
                patch.object(script, "patch") as update:
            script.main()
        body = update.call_args_list[0].args[1]
        self.assertIn("api://support.example/botid-existing-bot", body["identifierUris"])
        self.assertIn("api://support.example/api-id", body["identifierUris"])
        self.assertEqual(["https://existing.example/", "https://support.example/"],
                         body["spa"]["redirectUris"])
        self.assertIn("https://token.botframework.com/.auth/web/redirect", body["web"]["redirectUris"])
        self.assertEqual([], body["requiredResourceAccess"])

    def test_identity_adds_sso_without_removing_existing_access(self):
        script = load_script("configure-identity")
        app = {
            "id": "application-object", "identifierUris": ["api://existing"],
            "web": {"redirectUris": ["https://existing.example/callback"]},
            "api": {
                "oauth2PermissionScopes": [
                    {"id": "support-scope", "value": "access_as_user"},
                    {"id": "other-scope", "value": "other"},
                ],
                "preAuthorizedApplications": [
                    {"appId": "existing-client", "delegatedPermissionIds": ["other-scope"]},
                ],
            },
            "requiredResourceAccess": [{
                "resourceAppId": "00000003-0000-0000-c000-000000000000",
                "resourceAccess": [{"id": "existing-graph-scope", "type": "Scope"}],
            }],
        }
        argv = ["configure-identity", "--app-id", "api-id",
                "--url", "https://support.example", "--bot-client-id", "bot-id"]
        with patch.object(sys, "argv", argv), patch.object(script, "az", side_effect=[app, [{}]]), \
                patch.object(script, "patch") as update:
            script.main()
        body = update.call_args_list[0].args[1]
        self.assertEqual(["api://existing", "api://support.example/botid-bot-id"], body["identifierUris"])
        self.assertIn("https://existing.example/callback", body["web"]["redirectUris"])
        self.assertIn("https://token.botframework.com/.auth/web/redirect", body["web"]["redirectUris"])
        self.assertEqual({"support-scope", "other-scope"},
                         {scope["id"] for scope in body["api"]["oauth2PermissionScopes"]})
        permissions = {item["id"] for item in body["requiredResourceAccess"][0]["resourceAccess"]}
        self.assertIn("existing-graph-scope", permissions)
        self.assertIn("e1fe6dd8-ba31-4d61-89e7-88639da4683d", permissions)
        self.assertNotIn("116b7235-7cc6-461e-b163-8e55691d839e", permissions)
        self.assertNotIn("c395395c-ff9a-4dba-bc1f-8372ba9dca84", permissions)
        clients = update.call_args_list[1].args[1]["api"]["preAuthorizedApplications"]
        self.assertIn({"appId": "existing-client", "delegatedPermissionIds": ["other-scope"]}, clients)
        self.assertEqual(3, len(clients))

    def test_oauth_secret_uses_private_temporary_payload_and_is_deleted(self):
        script = load_script("configure-bot-sso")
        payload_paths = []

        def send(command, **kwargs):
            if command[1:4] == ["bot", "authsetting", "list"]:
                return subprocess.CompletedProcess(command, 0, stdout="[]")
            filename = Path(command[command.index("--body") + 1].removeprefix("@"))
            payload_paths.append(filename)
            self.assertEqual(0o600, filename.stat().st_mode & 0o777)
            body = json.loads(filename.read_text())
            self.assertEqual("unit-test-credential", body["properties"]["clientSecret"])
            self.assertNotIn("unit-test-credential", command)
            self.assertEqual("openid profile offline_access User.Read", body["properties"]["scopes"])
            self.assertIn({"key": "TokenExchangeUrl", "value": "api://support.example/botid-bot"},
                          body["properties"]["parameters"])
            self.assertTrue(kwargs["check"])

        argv = ["configure-bot-sso", "--subscription", "sub", "--resource-group", "rg",
                "--bot-name", "bot", "--app-id", "api", "--tenant-id", "tenant",
                "--resource-uri", "api://support.example/botid-bot"]
        with patch.object(sys, "argv", argv), patch.dict(os.environ, {"API_CLIENT_SECRET": "unit-test-credential"}), \
                patch.object(script.subprocess, "run", side_effect=send):
            script.main()
        self.assertEqual(1, len(payload_paths))
        self.assertFalse(payload_paths[0].exists())

    def test_oauth_refresh_preserves_federation_without_a_secret(self):
        script = load_script("configure-bot-sso")
        connection = [{
            "name": "bot/graph",
            "properties": {
                "clientId": "api",
                "serviceProviderId": "c00b44ab-5e16-c44c-af26-2fd5bc55eb18",
                "scopes": "openid profile offline_access User.Read",
                "parameters": [
                    {"key": "tenantId", "value": "tenant"},
                    {"key": "tokenExchangeUrl", "value": "api://support.example/botid-bot"},
                ],
            },
        }]
        argv = ["configure-bot-sso", "--subscription", "sub", "--resource-group", "rg",
                "--bot-name", "bot", "--app-id", "api", "--tenant-id", "tenant",
                "--resource-uri", "api://support.example/botid-bot"]
        for client in ("api", "different-api"):
            connection[0]["properties"]["clientId"] = client
            results = [
                subprocess.CompletedProcess([], 0, stdout=json.dumps(connection)),
                subprocess.CompletedProcess([], 0, stdout=json.dumps(connection[0])),
            ]
            with self.subTest(client=client), patch.object(sys, "argv", argv), \
                    patch.dict(os.environ, {}, clear=True), \
                    patch.object(script.subprocess, "run", side_effect=results) as send:
                if client == "api":
                    script.main()
                else:
                    with self.assertRaises(SystemExit):
                        script.main()
                self.assertEqual(2, send.call_count)
                self.assertEqual(["bot", "authsetting", "show"], send.call_args.args[0][1:4])

    def test_package_sso_resource_uses_bot_identity_not_api_identity(self):
        bot = "22222222-2222-4222-8222-222222222222"
        api = "33333333-3333-4333-8333-333333333333"
        with tempfile.TemporaryDirectory() as directory:
            for sso in (False, True):
                output = Path(directory) / f"manifest-{sso}.zip"
                command = [
                    sys.executable, str(ROOT / "scripts/package-teams.py"),
                    "--teams-app-id", "11111111-1111-4111-8111-111111111111",
                    "--bot-client-id", bot, "--api-client-id", api,
                    "--web-url", "https://support.example", "--message-url", "https://bot.example",
                    "--output", str(output),
                ]
                if sso:
                    command.append("--bot-sso")
                subprocess.run(command, check=True, capture_output=True)
                with ZipFile(output) as archive:
                    manifest = json.loads(archive.read("manifest.json"))
                suffix = f"botid-{bot}" if sso else api
                self.assertEqual(api, manifest["webApplicationInfo"]["id"])
                self.assertEqual(f"api://support.example/{suffix}", manifest["webApplicationInfo"]["resource"])
                self.assertIn("token.botframework.com", manifest["validDomains"])


if __name__ == "__main__":
    unittest.main()
