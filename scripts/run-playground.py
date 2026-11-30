"""Run the local agent or Microsoft 365 Agents Playground with private settings."""

import argparse
import json
import os
from pathlib import Path
from uuid import uuid5, NAMESPACE_URL


ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("component", choices=("agent", "playground"))
    args = parser.parse_args()
    settings = {}
    for line in (ROOT / ".env.local").read_text().splitlines():
        if line.strip() and not line.lstrip().startswith("#"):
            key, value = line.split("=", 1)
            settings[key] = json.loads(value)
    if settings.get("SUPPORT_LOCAL") != "1":
        raise SystemExit("Playground requires SUPPORT_LOCAL=1 in .env.local.")
    env = {**os.environ, **settings}
    os.chdir(ROOT)
    if args.component == "agent":
        env["Playground__Enabled"] = "true"
        os.execvpe("dotnet", [
            "dotnet", "run", "--project", "src/agent/dotnet/SupportAgent.csproj",
        ], env)

    state = ROOT / ".azure" / "playground"
    state.mkdir(parents=True, exist_ok=True)
    users = "".join(
        f"""\
  - id: user-{n}
    name: User {n}
    userPrincipleName: user{n}@example.com
    aadObjectId: {uuid5(NAMESPACE_URL, f"playground-user-{n}")}
    givenName: User
    surname: "{n}"
    email: user{n}@example.com
"""
        for n in range(1, 6)
    )
    config = state / "config.yml"
    content = f"""\
version: "0.1.2"
tenantId: {settings["TENANT_ID"]}
bot:
  id: {settings["Connections__ServiceConnection__Settings__ClientId"]}
  name: Teams Support
currentUser:
  id: playground-user
  name: Playground User
  userPrincipleName: playground@example.com
  aadObjectId: 11111111-1111-4111-8111-111111111111
  givenName: Playground
  surname: User
  email: playground@example.com
users:
{users}personalChat:
  id: playground-personal-chat
groupChat:
  id: playground-group-chat
  name: Group Chat
team:
  id: playground-team
  name: Playground Team
  aadGroupId: 22222222-2222-4222-8222-222222222222
  channels: []
"""
    with os.fdopen(os.open(config, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w") as file:
        file.write(content)
    env.update({
        "M365_AGENTS_PLAYGROUND_CONFIG_PATH": str(config),
        "M365_AGENTS_PLAYGROUND_LOGFILE": str(state / "playground.log"),
        "AUTH_CLIENT_ID": settings["Connections__ServiceConnection__Settings__ClientId"],
        "AUTH_CLIENT_SECRET": settings["Connections__ServiceConnection__Settings__ClientSecret"],
        "AUTH_TENANT_ID": settings["TENANT_ID"],
    })
    os.execvpe("npm", [
        "npm", "exec", "--yes", "--package", "@microsoft/m365agentsplayground",
        "--", "agentsplayground", "-e", "http://127.0.0.1:8089/api/messages",
        "-c", "msteams", "--service-url", "http://127.0.0.1:56150/_connector",
        "--host", "127.0.0.1", "--port", "56150", "--disable-telemetry",
    ], env)


if __name__ == "__main__":
    main()
