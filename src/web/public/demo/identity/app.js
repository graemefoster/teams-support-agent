(function () {
  const state = {
    smsFallbackEnabled: true,
    authenticatorSynced: false,
    financeTokenRefreshed: false,
    deviceVerified: false,
    activeTab: "overview",
  };

  const navItems = Array.from(document.querySelectorAll(".nav-item"));
  const panels = {
    overview: document.getElementById("tab-overview"),
    mfa: document.getElementById("tab-mfa"),
    apps: document.getElementById("tab-apps"),
    compliance: document.getElementById("tab-compliance"),
  };

  const overallBadge = document.getElementById("overall-badge");
  const statusBanner = document.getElementById("status-banner");
  const bannerTitle = document.getElementById("banner-title");
  const bannerBody = document.getElementById("banner-body");

  const ovMfaStatus = document.getElementById("ov-mfa-status");
  const ovAppStatus = document.getElementById("ov-app-status");
  const ovCompStatus = document.getElementById("ov-comp-status");
  const diagCode = document.getElementById("diag-code");

  const smsToggle = document.getElementById("sms-fallback-toggle");
  const smsLabel = document.getElementById("sms-fallback-label");
  const authSyncDesc = document.getElementById("auth-sync-desc");
  const mfaFeedback = document.getElementById("mfa-feedback");

  const financeAppStatus = document.getElementById("finance-app-status");
  const appsFeedback = document.getElementById("apps-feedback");

  const complianceDesc = document.getElementById("compliance-desc");
  const complianceFeedback = document.getElementById("compliance-feedback");

  function setTab(tab) {
    state.activeTab = tab;
    navItems.forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.tab === tab);
    });
    Object.entries(panels).forEach(([key, panel]) => {
      panel.classList.toggle("active", key === tab);
    });
  }

  function render() {
    const mfaReady = !state.smsFallbackEnabled && state.authenticatorSynced;
    const allHealthy = mfaReady && state.financeTokenRefreshed && state.deviceVerified;

    smsToggle.checked = state.smsFallbackEnabled;
    smsLabel.textContent = state.smsFallbackEnabled ? "Enabled" : "Disabled";

    if (state.authenticatorSynced) {
      authSyncDesc.innerHTML =
        'Current state: <strong class="state-ok">Synced ✓</strong> (just now).';
    } else {
      authSyncDesc.innerHTML =
        'Current state: <strong class="state-error">Out of Sync</strong> (last synced 42 days ago).';
    }

    if (mfaReady) {
      ovMfaStatus.textContent = "Compliant · Authenticator Synced";
      ovMfaStatus.className = "card-value state-ok";
    } else if (!state.smsFallbackEnabled) {
      ovMfaStatus.textContent = "SMS Off · Authenticator Out of Sync";
      ovMfaStatus.className = "card-value state-warn";
    } else if (state.authenticatorSynced) {
      ovMfaStatus.textContent = "Synced · Legacy SMS Still Enabled";
      ovMfaStatus.className = "card-value state-warn";
    } else {
      ovMfaStatus.textContent = "Out of Sync · SMS Fallback On";
      ovMfaStatus.className = "card-value state-error";
    }

    if (state.financeTokenRefreshed) {
      ovAppStatus.textContent = "Active — Token Refreshed";
      ovAppStatus.className = "card-value state-ok";
      financeAppStatus.textContent = "Active — Token Refreshed";
      financeAppStatus.className = "state-ok";
    } else {
      ovAppStatus.textContent = "Blocked — Policy Drift";
      ovAppStatus.className = "card-value state-error";
      financeAppStatus.textContent = "Blocked — Policy Drift";
      financeAppStatus.className = "state-error";
    }

    if (state.deviceVerified) {
      ovCompStatus.textContent = "Compliant ✓";
      ovCompStatus.className = "card-value state-ok";
      complianceDesc.innerHTML =
        'Compliance state: <strong class="state-ok">Compliant ✓</strong> (verified just now).';
    } else {
      ovCompStatus.textContent = "Pending Re-verification";
      ovCompStatus.className = "card-value state-warn";
      complianceDesc.innerHTML =
        'Compliance state: <strong class="state-warn">Pending Re-verification</strong>';
    }

    if (allHealthy) {
      overallBadge.textContent = "Access Restored";
      overallBadge.className = "badge badge-ok";
      statusBanner.className = "banner banner-ok";
      bannerTitle.textContent = "STATUS_ACCESS_OK — All identity checks passed";
      bannerBody.textContent =
        "MFA policy POL-MFA-2026 is satisfied, Contoso Finance Portal token is active, and CORP-LAPTOP-09 is compliant.";
      diagCode.textContent = "STATUS_ACCESS_OK";
    } else {
      overallBadge.textContent = "Access Restricted";
      overallBadge.className = "badge badge-error";
      statusBanner.className = "banner banner-error";
      bannerTitle.textContent = "ERR_MFA_POLICY_STALE — Finance & VPN access blocked";
      bannerBody.textContent =
        "Your Authenticator registration is out of sync and/or policy remediation is incomplete. Complete Sign-in & MFA, App Access, and Conditional Access.";
      diagCode.textContent = "ERR_MFA_POLICY_STALE";
    }
  }

  navItems.forEach((btn) => {
    btn.addEventListener("click", () => setTab(btn.dataset.tab));
  });

  smsToggle.addEventListener("change", () => {
    state.smsFallbackEnabled = smsToggle.checked;
    mfaFeedback.textContent = state.smsFallbackEnabled
      ? "Legacy SMS Fallback is enabled (not compliant with POL-MFA-2026)."
      : "Legacy SMS Fallback disabled.";
    mfaFeedback.className = state.smsFallbackEnabled
      ? "inline-feedback state-warn"
      : "inline-feedback state-ok";
    render();
  });

  document.getElementById("resync-auth-btn").addEventListener("click", () => {
    state.authenticatorSynced = true;
    mfaFeedback.textContent = state.smsFallbackEnabled
      ? "Authenticator re-synced, but Allow Legacy SMS Fallback is still enabled."
      : "Authenticator re-synced and POL-MFA-2026 is now satisfied. Next: open App Access.";
    mfaFeedback.className = state.smsFallbackEnabled
      ? "inline-feedback state-warn"
      : "inline-feedback state-ok";
    render();
  });

  document.getElementById("refresh-token-btn").addEventListener("click", () => {
    if (state.smsFallbackEnabled || !state.authenticatorSynced) {
      appsFeedback.textContent =
        "ERR_PREREQ_MFA_NOT_SYNCED — Disable Legacy SMS Fallback and Re-sync Authenticator App in Sign-in & MFA first.";
      appsFeedback.className = "inline-feedback state-error";
      return;
    }
    state.financeTokenRefreshed = true;
    appsFeedback.textContent =
      "Contoso Finance Portal token refreshed. Next: open Conditional Access to re-verify device compliance.";
    appsFeedback.className = "inline-feedback state-ok";
    render();
  });

  document.getElementById("reverify-device-btn").addEventListener("click", () => {
    if (!state.financeTokenRefreshed) {
      complianceFeedback.textContent =
        "ERR_PREREQ_TOKEN_STALE — Refresh the Contoso Finance Portal access token in App Access first.";
      complianceFeedback.className = "inline-feedback state-error";
      return;
    }
    state.deviceVerified = true;
    complianceFeedback.textContent =
      "STATUS_ACCESS_OK — CORP-LAPTOP-09 verified compliant. Access is fully restored.";
    complianceFeedback.className = "inline-feedback state-ok";
    render();
  });

  document.getElementById("reset-demo-btn").addEventListener("click", () => {
    state.smsFallbackEnabled = true;
    state.authenticatorSynced = false;
    state.financeTokenRefreshed = false;
    state.deviceVerified = false;
    mfaFeedback.textContent = "";
    appsFeedback.textContent = "";
    complianceFeedback.textContent = "";
    setTab("overview");
    render();
  });

  render();
})();
