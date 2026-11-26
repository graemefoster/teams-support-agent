"""Generate a conventional Teams personal app package from live endpoints."""
import argparse
import json
from pathlib import Path
from urllib.parse import urlparse
from uuid import UUID
from zipfile import ZIP_DEFLATED, ZipFile


def https_url(value: str, name: str):
    parsed = urlparse(value)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password:
        raise ValueError(f"{name} must be a public HTTPS URL")
    if parsed.query or parsed.fragment:
        raise ValueError(f"{name} must not include a query or fragment")
    return parsed


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--teams-app-id", required=True)
    parser.add_argument("--bot-client-id", required=True)
    parser.add_argument("--api-client-id", required=True)
    parser.add_argument("--web-url", required=True)
    parser.add_argument("--message-url", required=True)
    parser.add_argument("--version", default="2.0.0")
    parser.add_argument("--output", default="manifest/manifest.zip")
    parser.add_argument("--bot-sso", action="store_true")
    args = parser.parse_args()

    teams_app_id = str(UUID(args.teams_app_id))
    bot_client_id = str(UUID(args.bot_client_id))
    api_client_id = str(UUID(args.api_client_id))
    web = https_url(args.web_url.rstrip("/"), "--web-url")
    message = https_url(args.message_url.rstrip("/"), "--message-url")
    root = Path(__file__).resolve().parents[1]
    manifest_dir = root / "manifest"
    output = root / args.output
    resource_uri = (
        f"api://botid-{api_client_id}"
        if api_client_id == bot_client_id
        else f"api://{web.hostname}/{api_client_id}"
    )
    if args.bot_sso:
        resource_uri = f"api://{web.hostname}/botid-{bot_client_id}"
    web_url = args.web_url.rstrip("/")

    manifest = {
        "$schema": "https://developer.microsoft.com/json-schemas/teams/v1.30/MicrosoftTeams.schema.json",
        "manifestVersion": "1.30",
        "version": args.version,
        "id": teams_app_id,
        "developer": {
            "name": "Teams Support Demo",
            "websiteUrl": web_url,
            "privacyUrl": f"{web_url}/privacy.html",
            "termsOfUseUrl": f"{web_url}/terms.html",
        },
        "name": {
            "short": "Teams Support",
            "full": "Teams Support",
        },
        "description": {
            "short": "On-demand screen-aware support in Teams.",
            "full": (
                "Chat with the support bot and use the Live session tab for the read-only transcript. "
                "Open the browser companion to explicitly share a screen. The bot provides guidance "
                "only and cannot control your desktop."
            ),
        },
        "icons": {"outline": "outline.png", "color": "color.png"},
        "accentColor": "#235747",
        "bots": [{
            "botId": bot_client_id,
            "scopes": ["personal"],
            "supportsFiles": False,
            "isNotificationOnly": False,
            "commandLists": [{
                "scopes": ["personal"],
                "commands": [
                    {"title": "me", "description": "Sign in and read your Microsoft Graph profile"},
                    {"title": "signout", "description": "Clear the bot's Graph sign-in"},
                ],
            }],
        }],
        "copilotAgents": {
            "customEngineAgents": [{
                "id": bot_client_id,
                "type": "bot",
                "disclaimer": {
                    "text": (
                        "This support agent provides guidance and can inspect a screen only after "
                        "you explicitly share it and request analysis. It cannot control your device."
                    ),
                },
            }],
        },
        "staticTabs": [
            {"entityId": "conversations", "scopes": ["personal"]},
            {
                "entityId": "livesession",
                "name": "Live session",
                "contentUrl": f"{web_url}/",
                "websiteUrl": f"{web_url}/",
                "scopes": ["personal"],
            },
        ],
        "permissions": ["identity"],
        "validDomains": [web.hostname, message.hostname, "*.botframework.com", "token.botframework.com"],
        "webApplicationInfo": {"id": api_client_id, "resource": resource_uri},
        "defaultInstallScope": "personal",
    }

    output.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(output, "w", ZIP_DEFLATED) as package:
        package.writestr("manifest.json", json.dumps(manifest, indent=2) + "\n")
        package.write(manifest_dir / "color.png", "color.png")
        package.write(manifest_dir / "outline.png", "outline.png")
    print(f"Wrote {output} for {web_url}.")


if __name__ == "__main__":
    main()
