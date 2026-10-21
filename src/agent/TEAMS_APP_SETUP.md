# Connect Teams Support to Microsoft Teams

> **Migration note (October 7, 2026):** the repository now contains a .NET 10
> agent and ASP.NET Core broker. The deployment observations below describe the
> earlier Python/Node deployment and are retained as operational history. Deploy
> the new .NET artifacts before using these steps for end-to-end acceptance.

Register and deploy the agent and companion in your own environment first.
Deployment-specific identities and packages are not checked in. The sample
manifest contains fictional IDs and example domains.

Generate a companion-enabled package from the repository root:

```sh
python3 scripts/package-teams.py --teams-app-id <teams-manifest-app-id> \
  --bot-client-id <bot-app-id> --api-client-id <api-app-id> \
  --web-url https://<web-host> --message-url https://<message-host>
```

Use the generated `manifest/manifest.zip` for the Chat and Live session trial.
The Teams manifest app ID, bot client ID, and API client ID have distinct roles;
use the values from your registrations. Register the tab SSO resource URI for
your companion's hostname and API app ID.

The deployed agent's broker/public URLs must match the companion. On October 2,
2026, agent version `2` became active after direct REST deployment of the token
scope correction. It requests `<api-client-id>/.default` using the API's
registered application ID rather than the unregistered `api://<api-client-id>`
alias. Its identity and environment were preserved, and downloaded code matched
the uploaded ZIP hash. Tab SSO continues to use the hostname-based resource URI.
Packaging and deployment do not publish the app or prove an authenticated
Teams conversation and screen-sharing round trip.

Sideload the companion-enabled package using one of the methods below.
Per-user custom app upload must be permitted by tenant policy;
admin involvement may be required if it is disabled.

## Sideload — Teams UI (no extra tooling)

1. In Teams, go to **Apps** -> **Manage your apps** -> **Upload an app**.
2. Select **Upload a custom app**, choose the repository's `manifest/manifest.zip`,
   then **Add** (or update the existing app).
3. Select **Open**, then send a message to talk to your agent.
4. Open **Live session** and confirm sign-in and the transcript load.
5. Send `/share` in chat, open the companion link, and explicitly start sharing.
   Send `/analyze` in Teams to request one screenshot analysis, then stop sharing.

Upload a custom app guide: https://learn.microsoft.com/microsoftteams/platform/concepts/deploy-and-publish/apps-upload

## Or sideload — command line (atk)

The Microsoft 365 Agents Toolkit CLI (atk) installs the same package from a terminal.
`--scope Personal` is a per-user install, subject to tenant policy. From the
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
