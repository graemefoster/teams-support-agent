"""Configure the broker API app registration for App Service Easy Auth and service tokens."""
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
    parser.add_argument("--resource-uri", help="Existing API identifier URI to keep.")
    args = parser.parse_args()
    app = az("ad", "app", "show", "--id", args.app_id)
    scopes = (app.get("api") or {}).get("oauth2PermissionScopes") or []
    scope_id = next(
        (scope["id"] for scope in scopes if scope.get("value") == "access_as_user"),
        str(uuid4()),
    )
    resource_uri = args.resource_uri or f"api://{urlparse(args.url).hostname}/{args.app_id}"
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
    identifier_uris = list(app.get("identifierUris") or [])
    if resource_uri not in identifier_uris:
        identifier_uris.append(resource_uri)
    web = app.get("web") or {}
    easy_auth_redirect = args.url.rstrip("/") + "/.auth/login/aad/callback"
    web_redirects = [uri for uri in web.get("redirectUris") or [] if "token.botframework.com" not in uri]
    if easy_auth_redirect not in web_redirects:
        web_redirects.append(easy_auth_redirect)
    body = {
        "identifierUris": identifier_uris,
        "api": api,
        # App Service Easy Auth signs the companion page in with an ID token (no client secret).
        "web": {
            "redirectUris": web_redirects,
            "implicitGrantSettings": {"enableIdTokenIssuance": True},
        },
    }
    patch(app["id"], body)
    principals = az("ad", "sp", "list", "--filter", f"appId eq '{args.app_id}'")
    if not principals:
        az("ad", "sp", "create", "--id", args.app_id)
    print(f"Configured companion sign-in and Easy Auth redirect for {resource_uri}.")


if __name__ == "__main__":
    main()
