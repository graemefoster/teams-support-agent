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
    parser.add_argument("--bot-client-id", help="Enable bot SSO alongside tab SSO.")
    args = parser.parse_args()
    app = az("ad", "app", "show", "--id", args.app_id)
    scopes = (app.get("api") or {}).get("oauth2PermissionScopes") or []
    scope_id = next(
        (scope["id"] for scope in scopes if scope.get("value") == "access_as_user"),
        str(uuid4()),
    )
    graph_id = "00000003-0000-0000-c000-000000000000"
    user_read_id = "e1fe6dd8-ba31-4d61-89e7-88639da4683d"
    resource_suffix = f"botid-{args.bot_client_id}" if args.bot_client_id else args.app_id
    resource_uri = f"api://{urlparse(args.url).hostname}/{resource_suffix}"
    teams_clients = [
        "1fec8e78-bce4-4aaf-ab1b-5451cc387264",
        "5e3ce6c0-2b1f-4285-8d4b-75ee78787346",
    ]
    web = app.get("web") or {}
    web_redirects = list(web.get("redirectUris") or [])
    oauth_redirect = "https://token.botframework.com/.auth/web/redirect"
    if args.bot_client_id and oauth_redirect not in web_redirects:
        web_redirects.append(oauth_redirect)
    api = {
        **(app.get("api") or {}),
        "requestedAccessTokenVersion": 2,
        "oauth2PermissionScopes": [
            *[scope for scope in scopes if scope.get("value") != "access_as_user"],
            {
            "id": scope_id, "value": "access_as_user", "type": "User", "isEnabled": True,
            "adminConsentDisplayName": "Use Teams support",
            "adminConsentDescription": "Access your own support conversation and share your screen on request.",
            "userConsentDisplayName": "Use Teams support",
            "userConsentDescription": "Access your support conversation and share your screen on request.",
            },
        ],
    }
    required_resource_access = app.get("requiredResourceAccess") or []
    graph_access = next(
        (item for item in required_resource_access if item.get("resourceAppId") == graph_id),
        None,
    )
    if args.bot_client_id and graph_access is None:
        graph_access = {"resourceAppId": graph_id, "resourceAccess": []}
        required_resource_access.append(graph_access)
    if args.bot_client_id:
        if not any(item.get("id") == user_read_id for item in graph_access["resourceAccess"]):
            graph_access["resourceAccess"].append({"id": user_read_id, "type": "Scope"})
    identifier_uris = list(app.get("identifierUris") or [])
    if resource_uri not in identifier_uris:
        identifier_uris.append(resource_uri)
    spa = app.get("spa") or {}
    spa_redirects = list(spa.get("redirectUris") or [])
    spa_redirect = args.url.rstrip("/") + "/"
    if spa_redirect not in spa_redirects:
        spa_redirects.append(spa_redirect)
    body = {
        "identifierUris": identifier_uris,
        "api": api,
        "spa": {**spa, "redirectUris": spa_redirects},
        "web": {**web, "redirectUris": web_redirects},
        "requiredResourceAccess": required_resource_access,
    }
    patch(app["id"], body)
    authorized_clients = api.get("preAuthorizedApplications") or []
    for client_id in teams_clients:
        client = next((item for item in authorized_clients if item["appId"] == client_id), None)
        if client is None:
            client = {"appId": client_id, "delegatedPermissionIds": []}
            authorized_clients.append(client)
        if scope_id not in client["delegatedPermissionIds"]:
            client["delegatedPermissionIds"].append(scope_id)
    patch(app["id"], {"api": {**api, "preAuthorizedApplications": authorized_clients}})
    principals = az("ad", "sp", "list", "--filter", f"appId eq '{args.app_id}'")
    if not principals:
        az("ad", "sp", "create", "--id", args.app_id)
    print(f"Configured browser/Teams SSO for {resource_uri}; bot SSO enabled: {bool(args.bot_client_id)}.")


if __name__ == "__main__":
    main()
