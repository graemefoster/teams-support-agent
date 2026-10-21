# Connect Teams Support to Microsoft Teams

Register and deploy the agent and companion using your own identities and
endpoints. No deployment-specific app package is checked into this repository.

From the repository root, generate the companion-enabled package:

```sh
python3 scripts/package-teams.py --teams-app-id <teams-manifest-app-id> \
  --bot-client-id <bot-app-id> --api-client-id <api-app-id> \
  --web-url https://<web-host> --message-url https://<message-host>
```

Sideload the generated `manifest/manifest.zip` using one of the methods below.
Per-user custom app upload must be permitted by tenant policy; admin involvement
may be required if it is disabled.

## Sideload — Teams UI (no extra tooling)

1. In Teams, go to **Apps** -> **Manage your apps** -> **Upload an app**.
2. Select **Upload a custom app**, choose `manifest/manifest.zip`, then **Add**.
3. Select **Open**, then send a message to talk to your agent.

Upload a custom app guide: https://learn.microsoft.com/microsoftteams/platform/concepts/deploy-and-publish/apps-upload

## Or sideload — command line (atk)

The Microsoft 365 Agents Toolkit CLI (atk) installs the same package from a terminal.
`--scope Personal` is a per-user install, subject to tenant policy. Run from the
repository root:

```sh
npm install -g @microsoft/m365agentstoolkit-cli   # one-time; requires Node.js
atk auth login                                     # sign in with your M365 account
atk install --file-path manifest/manifest.zip --scope Personal
```

atk prints a TitleId and a Teams deep link you can open to launch the agent.
atk CLI reference: https://learn.microsoft.com/microsoftteams/platform/toolkit/microsoft-365-agents-toolkit-cli

If **Upload a custom app** is missing or greyed out, custom app upload is turned off for
your tenant, or you want everyone in your org to get it from the org app catalog. Both need
a Teams admin: https://learn.microsoft.com/microsoftteams/platform/concepts/build-and-test/prepare-your-o365-tenant
