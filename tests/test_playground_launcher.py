import importlib.util
import os
from pathlib import Path
import socket
import tempfile
import unittest
from unittest.mock import Mock, patch


ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("run_playground", ROOT / "scripts/run-playground.py")
launcher = importlib.util.module_from_spec(spec)
spec.loader.exec_module(launcher)


class PlaygroundLauncherTests(unittest.TestCase):
    def test_only_model_settings_are_read_without_executing_private_configuration(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / ".env.local").write_text(
                'TENANT_ID="11111111-1111-1111-1111-111111111111"\n'
                'MODEL_ENDPOINT="https://models.example/openai/v1/"\n'
                'MODEL_DEPLOYMENT="local-model"\n'
                'CLIENT_SECRET="$(not-a-command)"\n'
                'UNRELATED_SETTING="deliberately malformed\n'
            )
            with patch.object(launcher, "ROOT", root), patch.dict(os.environ, {}, clear=True):
                settings = launcher.model_settings()

        self.assertEqual({
            "TENANT_ID": "11111111-1111-1111-1111-111111111111",
            "MODEL_ENDPOINT": "https://models.example/openai/v1/",
            "MODEL_DEPLOYMENT": "local-model",
        }, settings)

    def test_environment_overrides_the_model_file_and_remote_credentials_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            environment = {
                "TENANT_ID": "11111111-1111-1111-1111-111111111111",
                "MODEL_ENDPOINT": "https://secret@models.example/",
            }
            with patch.object(launcher, "ROOT", Path(directory)), \
                    patch.dict(os.environ, environment, clear=True):
                with self.assertRaisesRegex(ValueError, "without credentials"):
                    launcher.model_settings()

    def test_occupied_ports_are_rejected_without_stopping_the_existing_service(self):
        with socket.socket() as existing:
            existing.bind(("127.0.0.1", 0))
            existing.listen()
            port = existing.getsockname()[1]
            with self.assertRaisesRegex(RuntimeError, "no existing process was stopped"):
                launcher.check_port(port)
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                pass

    def test_failed_service_is_not_reported_as_ready(self):
        process = Mock()
        process.poll.return_value = 1
        with patch.object(launcher, "urlopen") as request:
            with self.assertRaisesRegex(RuntimeError, "service exited"):
                launcher.wait_ready(process, "http://localhost:1234", Path("test.log"))
        request.assert_not_called()


if __name__ == "__main__":
    unittest.main()
