"""Run the local support app and M365 Agents Playground without bot credentials."""
import argparse
import base64
import os
from pathlib import Path
import secrets
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import time
from urllib.error import URLError
from urllib.parse import urlparse
from urllib.request import urlopen
from uuid import UUID


ROOT = Path(__file__).resolve().parents[1]
SYNTHETIC_CLIENT_ID = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"


def model_settings():
    keys = {"TENANT_ID", "MODEL_ENDPOINT", "MODEL_DEPLOYMENT"}
    values = {}
    source = ROOT / ".env.local"
    if source.exists():
        for line in source.read_text().splitlines():
            key, separator, value = line.partition("=")
            if separator and key.strip() in keys:
                parts = shlex.split(value, comments=True)
                if len(parts) != 1:
                    raise ValueError(f"{key.strip()} must contain one value.")
                values[key.strip()] = parts[0]
    values.update({key: os.environ[key] for key in keys if key in os.environ})
    values["TENANT_ID"] = str(UUID(values.get("TENANT_ID", "")))
    endpoint = urlparse(values.get("MODEL_ENDPOINT", ""))
    if endpoint.scheme != "https" or not endpoint.hostname or (
        endpoint.username or endpoint.password or endpoint.query or endpoint.fragment
    ):
        raise ValueError("MODEL_ENDPOINT must be an HTTPS model endpoint without credentials.")
    return values


def check_port(port):
    with socket.socket() as connection:
        if connection.connect_ex(("127.0.0.1", port)) == 0:
            raise RuntimeError(f"Port {port} is already in use; no existing process was stopped.")


def wait_ready(process, url, log, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"A service exited; inspect {log}.")
        try:
            with urlopen(url, timeout=1) as response:
                if response.status == 200:
                    return
        except (URLError, TimeoutError):
            pass
        time.sleep(0.25)
    raise RuntimeError(f"Service readiness timed out; inspect {log}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet", help="Path to a .NET SDK with the .NET 10 runtime.")
    parser.add_argument("--playground-port", type=int, default=56150)
    parser.add_argument("--broker-url", default=None, help="Optional remote HTTPS broker URL (e.g. Azure App Service) instead of local broker.")
    parser.add_argument("--api-client-id", default=None, help="Optional Entra API_CLIENT_ID for --broker-url.")
    parser.add_argument("--playground-user-id", default=None, help="Optional Entra user OID for Playground:UserId (match signed-in browser user for remote broker).")
    parser.add_argument("--mcp-endpoint", default=None, help="Optional remote MCP endpoint (e.g. Azure AI Gateway URL) for ScreenSpecialist.")
    parser.add_argument("--mcp-scope", default=None, help="Optional Entra scope for --mcp-endpoint.")
    args = parser.parse_args()
    if not 1024 <= args.playground_port <= 65535 or args.playground_port in (3000, 8088, 8089, 11000, 11001, 11002):
        parser.error("--playground-port must be an unreserved port between 1024 and 65535.")

    tools = {}
    for name in (args.dotnet, "node", "npm", "azurite", "agentsplayground", "az"):
        executable = shutil.which(name)
        if not executable:
            parser.error(f"Required tool is missing: {name}")
        tools[name] = str(Path(executable).resolve())
    settings = model_settings()
    for port in (3000, 8088, 8089, 11000, 11001, 11002, args.playground_port):
        check_port(port)

    login = subprocess.run(
        [tools["az"], "account", "show", "--query", "tenantId", "-o", "tsv"],
        capture_output=True, text=True, check=False,
    )
    if login.returncode or login.stdout.strip().lower() != settings["TENANT_ID"].lower():
        parser.error("Run az login for the configured TENANT_ID before starting Playground.")
    runtimes = subprocess.check_output([tools[args.dotnet], "--list-runtimes"], text=True)
    if not any(line.startswith("Microsoft.AspNetCore.App 10.") for line in runtimes.splitlines()):
        parser.error("--dotnet must select an installation with the ASP.NET Core 10 runtime.")

    os.umask(0o077)
    logs = ROOT / ".azure" / "playground"
    logs.mkdir(parents=True, exist_ok=True, mode=0o700)
    subprocess.run(
        [tools[args.dotnet], "build", str(ROOT / "TeamsSupportAgent.sln"),
         f"/bl:{logs}/build-{{}}.binlog"],
        cwd=ROOT, check=True,
    )

    key = base64.b64encode(secrets.token_bytes(32)).decode()
    connection_string = (
        f"DefaultEndpointsProtocol=http;AccountName=supportplayground;AccountKey={key};"
        "BlobEndpoint=http://127.0.0.1:11000/supportplayground;"
        "TableEndpoint=http://127.0.0.1:11002/supportplayground"
    )
    broker_url = args.broker_url.rstrip("/") if args.broker_url else "http://localhost:3000"
    api_client_id = args.api_client_id or SYNTHETIC_CLIENT_ID
    environment = {
        **os.environ,
        **settings,
        "SUPPORT_LOCAL": "1",
        "ASPNETCORE_ENVIRONMENT": "Development",
        "DOTNET_ENVIRONMENT": "Development",
        "API_CLIENT_ID": api_client_id,
        "API_RESOURCE_URI": f"api://{api_client_id}",
        "AGENT_CLIENT_ID": SYNTHETIC_CLIENT_ID,
        "AGENT_PRINCIPAL_ID": SYNTHETIC_CLIENT_ID,
        "BROKER_URL": broker_url,
        "PUBLIC_URL": broker_url,
        "SCREEN_SPECIALIST_URL": "http://127.0.0.1:8089/",
        "SCREEN_SESSION_STORE_DIR": str(logs / "screen-sessions"),
        "LOCAL_SERVICE_TOKEN": secrets.token_urlsafe(48),
        "COMPANION_SESSION_SECRET": secrets.token_urlsafe(48),
        "Storage__DevelopmentConnectionString": connection_string,
        "TABLE_NAME": "SupportPlayground",
        "Playground__Enabled": "true",
        **({"Playground__UserId": args.playground_user_id} if args.playground_user_id else {}),
        "Connections__ServiceConnection__Settings__AuthType": "ClientSecret",
        "Connections__ServiceConnection__Settings__ClientId": SYNTHETIC_CLIENT_ID,
        "Connections__ServiceConnection__Settings__ClientSecret": "playground-simulation-not-a-credential",
        "Connections__ServiceConnection__Settings__AuthorityEndpoint":
            f"https://login.microsoftonline.com/{settings['TENANT_ID']}",
        "OTEL_SDK_DISABLED": "true",
    }
    environment.pop("APPLICATIONINSIGHTS_CONNECTION_STRING", None)
    environment.pop("FOUNDRY_AGENT_SESSION_ID", None)
    children = []
    outputs = []

    def start(name, command, cwd, extra=None):
        log = logs / f"{name}.log"
        output = log.open("w")
        outputs.append(output)
        process = subprocess.Popen(
            command, cwd=cwd, env={**environment, **(extra or {})},
            stdout=output, stderr=subprocess.STDOUT, start_new_session=True,
        )
        children.append((process, name, log))
        return process, log

    def interrupted(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        if not args.broker_url:
            azurite_command = [tools["node"], tools["azurite"]]
            node_version = subprocess.check_output([tools["node"], "--version"], text=True)
            if int(node_version.lstrip("v").split(".")[0]) >= 26:
                azurite_command = [
                    tools["npm"], "exec", "--yes", "--package=node@22", "--", "node", tools["azurite"],
                ]
            azurite, _ = start("azurite", [
                *azurite_command, "--blobPort", "11000", "--queuePort", "11001",
                "--tablePort", "11002", "--blobHost", "127.0.0.1", "--queueHost", "127.0.0.1",
                "--tableHost", "127.0.0.1", "--inMemoryPersistence",
                "--skipApiVersionCheck", "--disableTelemetry", "--silent",
            ], ROOT, {"AZURITE_ACCOUNTS": f"supportplayground:{key}"})
            deadline = time.monotonic() + 60
            for port in (11000, 11002):
                while True:
                    if azurite.poll() is not None or time.monotonic() > deadline:
                        raise RuntimeError(f"Azurite did not start; inspect {logs / 'azurite.log'}.")
                    with socket.socket() as connection:
                        if connection.connect_ex(("127.0.0.1", port)) == 0:
                            break
                    time.sleep(0.25)
            broker, log = start("broker",
                [tools[args.dotnet], "bin/Debug/net10.0/SupportWeb.dll"],
                ROOT / "src/broker/dotnet", {"URLS": "http://localhost:3000"})
            wait_ready(broker, "http://localhost:3000/healthz", log)
        screen_sessions = logs / "screen-sessions"
        screen_sessions.mkdir(parents=True, exist_ok=True, mode=0o700)
        # The Foundry AgentServer host binds to PORT and overrides URLS.
        screen_env = {"URLS": "http://127.0.0.1:8089", "PORT": "8089"}
        if args.mcp_endpoint:
            screen_env["MCP_ENDPOINT"] = args.mcp_endpoint
        if args.mcp_scope:
            screen_env["MCP_SCOPE"] = args.mcp_scope
        screen_specialist, log = start("screen-specialist",
            [tools[args.dotnet], "bin/Debug/net10.0/ScreenSpecialist.dll"],
            ROOT / "src/screen-agent/dotnet", screen_env)
        wait_ready(screen_specialist, "http://127.0.0.1:8089/readiness", log)
        agent, log = start("agent",
            [tools[args.dotnet], "bin/Debug/net10.0/SupportAgent.dll"],
            ROOT / "src/agent/dotnet", {"URLS": "http://127.0.0.1:8088"})
        wait_ready(agent, "http://127.0.0.1:8088/readiness", log)
        playground, log = start("playground", [
            tools["node"], "--require", str(ROOT / "scripts/playground-loopback.cjs"),
            tools["agentsplayground"], "-e", "http://127.0.0.1:8088/playground/messages",
            "-c", "msteams", "--delivery-mode", "default",
            "--service-url", f"http://127.0.0.1:{args.playground_port}/_connector",
            "--disable-telemetry", "--port", str(args.playground_port),
        ], ROOT, {
            "TEAMSAPPTESTER_BROWSER": "none",
            "M365_AGENTS_PLAYGROUND_LOGFILE": str(logs / "playground-details.log"),
            "AUTH_CLIENT_ID": "", "AUTH_CLIENT_SECRET": "", "AUTH_TENANT_ID": "",
        })
        wait_ready(playground, f"http://127.0.0.1:{args.playground_port}", log)
        print(f"Playground: http://localhost:{args.playground_port}", flush=True)
        print("Send /share, open the sharing card, start sharing, then send /analyze.", flush=True)
        print(f"Local simulation only; /me requires Teams. Private logs: {logs}", flush=True)
        print("Ctrl+C stops only this stack. Azurite data is discarded on exit.", flush=True)
        while True:
            for process, name, log in children:
                if process.poll() is not None:
                    raise RuntimeError(f"{name} exited; inspect {log}.")
            time.sleep(1)
    finally:
        for process, _, _ in reversed(children):
            if process.poll() is None:
                os.killpg(process.pid, signal.SIGTERM)
        for process, _, _ in reversed(children):
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
        for output in outputs:
            output.close()


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        print("\nStopped the local Playground stack.")
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
