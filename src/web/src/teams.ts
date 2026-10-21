let hostApp: typeof import("@microsoft/teams-js").app | undefined;
let hostAuthentication: typeof import("@microsoft/teams-js").authentication | undefined;
export const isEmbedded = window.self !== window.top;

export async function initializeTeams(): Promise<boolean> {
  if (!isEmbedded) return false;
  let timeout = 0;
  try {
    const { app, authentication } = await import("@microsoft/teams-js");
    await Promise.race([
      (async () => {
        await app.initialize();
      })(),
      new Promise<never>((_, reject) => { timeout = window.setTimeout(() => reject(new Error("Host unavailable")), 4000); }),
    ]);
    hostApp = app;
    hostAuthentication = authentication;
    return true;
  } catch { return false; }
  finally { clearTimeout(timeout); }
}

export async function getTeamsAuthToken(): Promise<string> {
  if (!hostAuthentication) throw new Error("Teams authentication is unavailable.");
  return hostAuthentication.getAuthToken();
}

export async function openCompanion(pairingCode: string | null): Promise<void> {
  const url = new URL("/", window.location.origin);
  if (pairingCode) url.hash = new URLSearchParams({ pair: pairingCode }).toString();
  if (hostApp) {
    await hostApp.openLink(url.toString());
  } else {
    window.open(url.toString(), "_blank", "noopener,noreferrer");
  }
}
