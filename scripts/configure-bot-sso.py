"""Configure the Azure Bot delegated Graph OAuth connection without printing credentials."""
import argparse
import json
import os
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--subscription", required=True)
    parser.add_argument("--resource-group", required=True)
    parser.add_argument("--bot-name", required=True)
    parser.add_argument("--app-id", required=True)
    parser.add_argument("--tenant-id", required=True)
    parser.add_argument("--resource-uri", required=True)
    parser.add_argument("--connection-name", default="graph")
    args = parser.parse_args()
    connection = subprocess.run([
        "az", "bot", "authsetting", "list",
        "--subscription", args.subscription,
        "--resource-group", args.resource_group,
        "--name", args.bot_name, "--output", "json",
    ], check=True, capture_output=True, text=True)
    for existing in json.loads(connection.stdout):
        if existing["name"].split("/")[-1] != args.connection_name:
            continue
        properties = existing["properties"]
        if properties["serviceProviderId"] == "c00b44ab-5e16-c44c-af26-2fd5bc55eb18":
            details = subprocess.run([
                "az", "bot", "authsetting", "show",
                "--subscription", args.subscription,
                "--resource-group", args.resource_group,
                "--name", args.bot_name, "--setting-name", args.connection_name,
                "--output", "json",
            ], check=True, capture_output=True, text=True)
            properties = json.loads(details.stdout)["properties"]
            parameters = {
                item["key"].lower(): item["value"] for item in properties["parameters"]
            }
            if properties["clientId"] != args.app_id \
                    or parameters.get("tenantid") != args.tenant_id \
                    or parameters.get("tokenexchangeurl") != args.resource_uri \
                    or properties["scopes"] != "openid profile offline_access User.Read":
                parser.error("Existing federated OAuth connection differs from the requested settings; refusing to overwrite it.")
            print(f"Preserved federated OAuth connection {args.connection_name}; no client secret required.")
            return
    secret = os.environ.get("API_CLIENT_SECRET")
    if not secret:
        parser.error("Set API_CLIENT_SECRET to the SSO app registration's existing credential.")
    resource_id = (
        f"/subscriptions/{args.subscription}/resourceGroups/{args.resource_group}"
        f"/providers/Microsoft.BotService/botServices/{args.bot_name}"
        f"/connections/{args.connection_name}"
    )
    body = {
        "location": "global",
        "properties": {
            "clientId": args.app_id,
            "clientSecret": secret,
            "serviceProviderId": "30dd229c-58e3-4a48-bdfd-91ec48eb906c",
            "scopes": "openid profile offline_access User.Read",
            "parameters": [
                {"key": "TenantId", "value": args.tenant_id},
                {"key": "TokenExchangeUrl", "value": args.resource_uri},
            ],
        },
    }
    with tempfile.NamedTemporaryFile(mode="w+", suffix=".json") as payload:
        json.dump(body, payload)
        payload.flush()
        subprocess.run([
            "az", "rest", "--method", "PUT",
            "--url", f"https://management.azure.com{resource_id}?api-version=2022-09-15",
            "--body", f"@{payload.name}", "--output", "none",
        ], check=True)
    print(f"Configured OAuth connection {args.connection_name} with delegated Graph User.Read.")


if __name__ == "__main__":
    main()
