import {
  BrowserCacheLocation,
  PublicClientApplication,
} from "@azure/msal-browser";

export class SignInRequired extends Error {
  constructor() {
    super("Your sign-in needs attention. Select Sign in to continue.");
  }
}

export class TeamsSignInError extends Error {
  constructor(cause: unknown) {
    const detail = cause instanceof Error ? cause.message : String(cause);
    super(`Teams SSO did not complete: ${detail.slice(0, 300)}`);
  }
}

export interface AuthClient {
  signedIn: boolean;
  redirectError: boolean;
  companion: boolean;
  signIn: (redirect?: boolean) => Promise<void>;
  token: () => Promise<string | null>;
  redeemToken: () => Promise<string | null>;
}

let initialization: Promise<AuthClient> | undefined;

export function initializeAuth(teamsToken?: () => Promise<string>, companion = false): Promise<AuthClient> {
  initialization ??= createAuth(teamsToken, companion).catch((error: unknown) => {
    initialization = undefined;
    throw error;
  });
  return initialization;
}

async function createAuth(teamsToken?: () => Promise<string>, companion = false): Promise<AuthClient> {
  const response = await fetch("/api/config", { cache: "no-store" });
  if (!response.ok) throw new Error("Sign-in configuration is unavailable. Reload to try again.");
  const config: unknown = await response.json();
  if (!config || typeof config !== "object" ||
      !("tenantId" in config) || typeof config.tenantId !== "string" ||
      !/^[a-zA-Z0-9.-]+$/.test(config.tenantId) ||
      !("clientId" in config) || typeof config.clientId !== "string" ||
      !("scope" in config) || typeof config.scope !== "string" || !config.scope) {
    throw new Error("The server has not configured sign-in correctly.");
  }
  if (teamsToken) {
    let signedIn = false;
    try {
      await teamsToken();
      signedIn = true;
    } catch {
      // The explicit Sign in action can retry consent or recover a transient host failure.
    }
    return {
      get signedIn() { return signedIn; },
      redirectError: false,
      companion: false,
      async signIn() {
        try {
          await teamsToken();
          signedIn = true;
        } catch (error) {
          signedIn = false;
          throw new TeamsSignInError(error);
        }
      },
      async token() {
        try {
          const token = await teamsToken();
          signedIn = true;
          return token;
        } catch {
          signedIn = false;
          throw new SignInRequired();
        }
      },
      async redeemToken() {
        try {
          const token = await teamsToken();
          signedIn = true;
          return token;
        } catch {
          signedIn = false;
          throw new SignInRequired();
        }
      },
    };
  }
  const scopes = [config.scope];
  const client = new PublicClientApplication({
    auth: {
      clientId: config.clientId,
      authority: `https://login.microsoftonline.com/${config.tenantId}`,
      redirectUri: window.location.origin + "/",
      navigateToLoginRequestUrl: false,
    },
    cache: { cacheLocation: BrowserCacheLocation.SessionStorage },
  });
  await client.initialize();
  let redirectError = false;
  try {
    const result = await client.handleRedirectPromise();
    if (result?.account) client.setActiveAccount(result.account);
  } catch {
    redirectError = true;
  }
  client.setActiveAccount(client.getActiveAccount() ?? client.getAllAccounts()[0] ?? null);
  return {
    get signedIn() { return !!client.getActiveAccount(); },
    redirectError,
    companion,
    async signIn(redirect = false) {
      if (redirect) {
        await client.loginRedirect({ scopes });
      } else {
        const result = await client.loginPopup({ scopes });
        client.setActiveAccount(result.account);
      }
    },
    async token() {
      if (companion) return null;
      const account = client.getActiveAccount();
      if (!account) throw new SignInRequired();
      try {
        return (await client.acquireTokenSilent({ account, scopes })).accessToken;
      } catch {
        throw new SignInRequired();
      }
    },
    async redeemToken() {
      const account = client.getActiveAccount();
      if (!account) throw new SignInRequired();
      try {
        return (await client.acquireTokenSilent({ account, scopes })).accessToken;
      } catch {
        throw new SignInRequired();
      }
    },
  };
}
