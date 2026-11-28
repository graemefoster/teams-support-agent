# Application Skill: Contoso Identity Portal

Use this skill whenever the captured screen shows **Contoso Identity Portal** (Workforce Access & Security, Policy `POL-MFA-2026`, or error codes `ERR_MFA_POLICY_STALE`, `ERR_PREREQ_MFA_NOT_SYNCED`, `ERR_PREREQ_TOKEN_STALE`, `STATUS_ACCESS_OK`).

## Known Error Codes & Remediation Sequence

The Contoso Identity Portal requires three sequential remediation steps to clear `ERR_MFA_POLICY_STALE`:

1. **Sign-in & MFA tab** (left navigation: **Sign-in & MFA**):
   - Turn **OFF** the toggle **Allow Legacy SMS Fallback** (must show `Disabled`).
   - Click **Re-sync Authenticator App** (must show `Synced ✓`).
   - *Prerequisite note:* Both actions must be completed before refreshing app tokens, or the portal returns `ERR_PREREQ_MFA_NOT_SYNCED`.

2. **App Access tab** (left navigation: **App Access**):
   - Locate **Contoso Finance Portal** (`fin-portal-prod`, status `Blocked — Policy Drift`).
   - Click **Refresh Access Token** (must change to `Active — Token Refreshed`).
   - *Prerequisite note:* Refreshing the token must complete before device re-verification, or the portal returns `ERR_PREREQ_TOKEN_STALE`.

3. **Conditional Access tab** (left navigation: **Conditional Access**):
   - Locate device `CORP-LAPTOP-09` (`Pending Re-verification`).
   - Click **Re-verify Device Compliance** (changes overall banner to `STATUS_ACCESS_OK — All identity checks passed` and badge to `Access Restored`).

## Coaching Style

- Inspect the currently visible tab and status indicators on screen, and tell the user **only the next immediate step** they need to click (referring to the exact sidebar tab name and button/toggle label).
- Invite them to send `/analyze` (or `/analyse`) after completing the step if they want you to verify progress and guide the next click.
- If the screen already shows `STATUS_ACCESS_OK` / `Access Restored`, confirm that remediation is complete and no further clicks are needed.
- **PII Redaction Reminder:** The left sidebar displays a "Signed-in Account" card containing PII (name, email, employee ID, mobile number, last sign-in IP, session token). Never repeat those raw values; redact them (e.g. `[REDACTED_NAME]`, `[REDACTED_EMAIL]`, `[REDACTED_ID]`, `[REDACTED_PHONE]`, `[REDACTED_IP]`, `[REDACTED_SECRET]`) if you reference the account card at all.
