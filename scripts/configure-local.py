"""Write private local settings for the conventional Teams bot and companion."""
import argparse
import json
import os
import secrets
from pathlib import Path
from urllib.parse import urlparse
from uuid import UUID

from dotenv import dotenv_values


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--web-url", required=True)
    parser.add_argument("--tenant-id", required=True)
    parser.add_argument("--api-client-id", required=True)
    parser.add_argument("--teams-app-id", required=True)
    parser.add_argument("--bot-env", required=True)
    parser.add_argument("--api-env", required=True)
    parser.add_argument("--bot-principal-id", required=True)
    parser.add_argument("--model-endpoint", required=True)
    parser.add_argument("--model-deployment", default="gpt-5.4")
    args = parser.parse_args()
    url = urlparse(args.web_url)
    if url.scheme != "https" or not url.hostname or url.username or url.password or url.query or url.fragment:
        parser.error("--web-url must be an HTTPS URL without credentials, query or fragment")
    model = urlparse(args.model_endpoint)
    if model.scheme != "https" or not model.hostname or model.username or model.password or model.query or model.fragment:
        parser.error("--model-endpoint must be an HTTPS URL without credentials, query or fragment")
    root = Path(__file__).resolve().parents[1]
    tenant = str(UUID(args.tenant_id))
    api_client_id = str(UUID(args.api_client_id))
    bot_settings = dotenv_values(args.bot_env)
    api_settings = dotenv_values(args.api_env)
    bot_client_id = str(UUID(bot_settings.get("CLIENT_ID", "")))
    bot_client_secret = bot_settings.get("CLIENT_SECRET", "")
    bot_tenant = str(UUID(bot_settings.get("TENANT_ID", "")))
    bot_principal_id = str(UUID(args.bot_principal_id))
    if bot_tenant != tenant:
        parser.error("The bot credential tenant does not match --tenant-id")
    if not bot_client_secret:
        parser.error("--bot-env must contain CLIENT_SECRET")
    api_client_secret = api_settings.get("CLIENT_SECRET", "")
    if not api_client_secret:
        parser.error("--api-env must contain CLIENT_SECRET")
    target = root / ".env.local"
    previous = dotenv_values(target) if target.exists() else {}
    settings = {
        "SUPPORT_LOCAL": "1",
        "TENANT_ID": tenant,
        "API_CLIENT_ID": api_client_id,
        "TEAMS_APP_ID": str(UUID(args.teams_app_id)),
        "API_CLIENT_SECRET": api_client_secret,
        "API_RESOURCE_URI": f"api://{url.hostname}/{api_client_id}",
        "AGENT_PRINCIPAL_ID": bot_principal_id,
        "AGENT_CLIENT_ID": bot_client_id,
        "LOCAL_SERVICE_TOKEN": previous.get("LOCAL_SERVICE_TOKEN") or secrets.token_urlsafe(48),
        "COMPANION_SESSION_SECRET": previous.get("COMPANION_SESSION_SECRET") or secrets.token_urlsafe(48),
        "BROKER_URL": "http://127.0.0.1:3000",
        "PUBLIC_URL": args.web_url.rstrip("/"),
        "MODEL_ENDPOINT": args.model_endpoint.rstrip("/") + "/",
        "MODEL_DEPLOYMENT": args.model_deployment,
        "PORT": "3000",
        "Connections__ServiceConnection__Settings__AuthType": "ClientSecret",
        "Connections__ServiceConnection__Settings__ClientId": bot_client_id,
        "Connections__ServiceConnection__Settings__ClientSecret": bot_client_secret,
        "Connections__ServiceConnection__Settings__AuthorityEndpoint": f"https://login.microsoftonline.com/{tenant}",
    }
    with os.fdopen(os.open(target, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w") as output:
        for key, value in settings.items():
            output.write(f"{key}={json.dumps(value)}\n")
    target.chmod(0o600)
    print("Wrote .env.local (owner-only). No credentials printed.")


if __name__ == "__main__":
    main()
