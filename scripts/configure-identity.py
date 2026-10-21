"""Configure the companion API for browser MSAL and Teams tab SSO."""
import argparse
import json
import subprocess
from urllib.parse import urlparse
from uuid import uuid4


def az(*args):
    return json.loads(subprocess.check_output(["az", *args, "-o", "json"], text=True))


def patch(application_id: str, body: dict):
    subprocess.run(
        ["az", "rest", "--method", "PATCH",
         "--url", f"https://graph.microsoft.com/v1.0/applications/{application_id}",
         "--body", json.dumps(body), "--output", "none"], check=True,
    )


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--app-id", required=True)
    parser.add_argument("--url", required=True)
    args = parser.parse_args()
    app = az("ad", "app", "show", "--id", args.app_id)
    scopes = (app.get("api") or {}).get("oauth2PermissionScopes") or []
    scope_id = next(
        (scope["id"] for scope in scopes if scope.get("value") == "access_as_user"),
        str(uuid4()),
    )
    graph_id = "00000003-0000-0000-c000-000000000000"
    chat_message_send_id = "116b7235-7cc6-461e-b163-8e55691d839e"
    read_installed_apps_id = "c395395c-ff9a-4dba-bc1f-8372ba9dca84"
    resource_uri = f"api://{urlparse(args.url).hostname}/{args.app_id}"
    teams_clients = [
        "1fec8e78-bce4-4aaf-ab1b-5451cc387264",
        "5e3ce6c0-2b1f-4285-8d4b-75ee78787346",
    ]
    web = app.get("web") or {}
    web_redirects = list(web.get("redirectUris") or [])
    api = {
        "requestedAccessTokenVersion": 2,
        "oauth2PermissionScopes": [{
            "id": scope_id, "value": "access_as_user", "type": "User", "isEnabled": True,
            "adminConsentDisplayName": "Use Teams support",
            "adminConsentDescription": "Access your own support conversation and share your screen on request.",
            "userConsentDisplayName": "Use Teams support",
            "userConsentDescription": "Access your support conversation and share your screen on request.",
        }],
    }
    required_resource_access = app.get("requiredResourceAccess") or []
    graph_access = next(
        (item for item in required_resource_access if item.get("resourceAppId") == graph_id),
        None,
    )
    if graph_access is None:
        graph_access = {"resourceAppId": graph_id, "resourceAccess": []}
        required_resource_access.append(graph_access)
    for permission_id in (chat_message_send_id, read_installed_apps_id):
        if not any(item.get("id") == permission_id for item in graph_access["resourceAccess"]):
            graph_access["resourceAccess"].append({"id": permission_id, "type": "Scope"})
    body = {
        "identifierUris": [resource_uri],
        "api": api,
        "spa": {"redirectUris": [args.url.rstrip("/") + "/"]},
        "web": {**web, "redirectUris": web_redirects},
        "requiredResourceAccess": required_resource_access,
    }
    patch(app["id"], body)
    patch(app["id"], {
        "api": {
            **api,
            "preAuthorizedApplications": [
                {"appId": client_id, "delegatedPermissionIds": [scope_id]}
                for client_id in teams_clients
            ],
        },
    })
    principals = az("ad", "sp", "list", "--filter", f"appId eq '{args.app_id}'")
    if not principals:
        az("ad", "sp", "create", "--id", args.app_id)
    print(f"Configured browser/Teams SSO and delegated Graph ChatMessage.Send + TeamsAppInstallation.ReadForUser for {resource_uri}.")


if __name__ == "__main__":
    main()
