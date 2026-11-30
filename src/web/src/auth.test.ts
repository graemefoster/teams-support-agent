import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => {
  const state = { account: null as { homeAccountId: string } | null };
  return {
    state,
    initialize: vi.fn(),
    redirect: vi.fn(),
    popup: vi.fn(),
    loginRedirect: vi.fn(),
    silent: vi.fn(),
    accounts: vi.fn(),
    configuration: vi.fn(),
  };
});

vi.mock("@azure/msal-browser", () => ({
  BrowserCacheLocation: { SessionStorage: "sessionStorage" },
  InteractionRequiredAuthError: class InteractionRequiredAuthError extends Error {},
  PublicClientApplication: class {
    constructor(config: unknown) { mocks.configuration(config); }
    initialize = mocks.initialize;
    handleRedirectPromise = mocks.redirect;
    loginPopup = mocks.popup;
    loginRedirect = mocks.loginRedirect;
    acquireTokenSilent = mocks.silent;
    getAllAccounts = mocks.accounts;
    getActiveAccount() { return mocks.state.account; }
    setActiveAccount(value: { homeAccountId: string } | null) { mocks.state.account = value; }
  },
}));

beforeEach(() => {
  vi.resetModules();
  vi.clearAllMocks();
  mocks.state.account = null;
  mocks.initialize.mockResolvedValue(undefined);
  mocks.redirect.mockResolvedValue(null);
  mocks.popup.mockResolvedValue({ account: { homeAccountId: "account" } });
  mocks.accounts.mockReturnValue([]);
  mocks.silent.mockResolvedValue({ accessToken: "access-token" });
  vi.stubGlobal("window", { location: { origin: "https://support.example" } });
  vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify({
    tenantId: "tenant-id", clientId: "client-id", scope: "api://client-id/access_as_user",
  }))));
});
afterEach(() => vi.unstubAllGlobals());

describe("authentication", () => {
  it("fetches public config and initializes without interactive sign-in", async () => {
    const { initializeAuth } = await import("./auth");
    const client = await initializeAuth();
    expect(client.signedIn).toBe(false);
    expect(mocks.popup).not.toHaveBeenCalled();
    expect(mocks.loginRedirect).not.toHaveBeenCalled();
    expect(fetch).toHaveBeenCalledExactlyOnceWith("/api/config", { cache: "no-store" });
    expect(mocks.configuration).toHaveBeenCalledWith(expect.objectContaining({
      cache: { cacheLocation: "sessionStorage" },
      auth: expect.objectContaining({
        redirectUri: "https://support.example/",
        authority: "https://login.microsoftonline.com/tenant-id",
      }),
    }));
  });

  it("only starts popup authentication when explicitly invoked", async () => {
    const { initializeAuth } = await import("./auth");
    const client = await initializeAuth();
    await client.signIn();
    expect(mocks.popup).toHaveBeenCalledExactlyOnceWith({ scopes: ["api://client-id/access_as_user"] });
    expect(client.signedIn).toBe(true);
  });

  it("makes redirect authentication an explicit choice", async () => {
    const { initializeAuth } = await import("./auth");
    const client = await initializeAuth();
    await client.signIn(true);
    expect(mocks.loginRedirect).toHaveBeenCalledExactlyOnceWith({ scopes: ["api://client-id/access_as_user"] });
    expect(mocks.popup).not.toHaveBeenCalled();
  });

  it("does not launch interaction when a cached token requires it", async () => {
    const { initializeAuth, SignInRequired } = await import("./auth");
    mocks.accounts.mockReturnValue([{ homeAccountId: "account" }]);
    const client = await initializeAuth();
    mocks.silent.mockRejectedValue(new Error("renewal failed"));
    await expect(client.token()).rejects.toBeInstanceOf(SignInRequired);
    expect(mocks.popup).not.toHaveBeenCalled();
    expect(mocks.loginRedirect).not.toHaveBeenCalled();
  });

  it("reports redirect errors but permits a later explicit sign-in", async () => {
    const { initializeAuth } = await import("./auth");
    mocks.redirect.mockRejectedValue(new Error("identity-provider details"));
    const client = await initializeAuth();
    expect(client.redirectError).toBe(true);
    await client.signIn();
    expect(client.signedIn).toBe(true);
  });

  it("returns only silently acquired API access tokens", async () => {
    const { initializeAuth } = await import("./auth");
    mocks.accounts.mockReturnValue([{ homeAccountId: "account" }]);
    const client = await initializeAuth();
    await expect(client.token()).resolves.toBe("access-token");
    expect(mocks.silent).toHaveBeenCalledWith({
      account: { homeAccountId: "account" }, scopes: ["api://client-id/access_as_user"],
    });
  });

  it("uses Teams SSO instead of MSAL when hosted in Teams", async () => {
    const teamsToken = vi.fn().mockResolvedValue("teams-token");
    const { initializeAuth } = await import("./auth");
    const client = await initializeAuth(teamsToken);
    expect(client.signedIn).toBe(true);
    await expect(client.token()).resolves.toBe("teams-token");
    expect(teamsToken).toHaveBeenCalledTimes(2);
    expect(mocks.configuration).not.toHaveBeenCalled();
  });

  it("requires explicit Entra sign-in for a companion sharing link", async () => {
    const { initializeAuth, SignInRequired } = await import("./auth");
    const client = await initializeAuth(undefined, true);
    expect(client.signedIn).toBe(false);
    expect(client.companion).toBe(true);
    await expect(client.token()).resolves.toBeNull();
    await expect(client.redeemToken()).rejects.toBeInstanceOf(SignInRequired);
    expect(fetch).toHaveBeenCalled();
    expect(mocks.configuration).toHaveBeenCalled();
  });

  it("allows explicit retry when initial Teams SSO requires attention", async () => {
    const teamsToken = vi.fn()
      .mockRejectedValueOnce(new Error("consent required"))
      .mockResolvedValue("teams-token");
    const { initializeAuth } = await import("./auth");
    const client = await initializeAuth(teamsToken);
    expect(client.signedIn).toBe(false);
    await client.signIn();
    expect(client.signedIn).toBe(true);
  });

  it("surfaces the bounded Teams host error for an explicit SSO retry", async () => {
    const teamsToken = vi.fn().mockRejectedValue(new Error("resource configuration mismatch"));
    const { initializeAuth, TeamsSignInError } = await import("./auth");
    const client = await initializeAuth(teamsToken);
    await expect(client.signIn()).rejects.toEqual(
      new TeamsSignInError(new Error("resource configuration mismatch")),
    );
  });
});
