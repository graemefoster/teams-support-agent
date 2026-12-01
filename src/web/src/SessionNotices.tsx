import { SIGN_IN_URL } from "./api";

/** Asks the user to sign in again through Easy Auth after their session cookie expired. */
export function SignInPanel() {
  return (
    <section className="notice-panel panel">
      <div><p className="eyebrow">PRIVATE BY DESIGN</p><h2>Sign in to continue</h2>
        <p>Your sign-in has expired. Sign in with the same organization account you use in Teams.</p></div>
      <a className="button primary" href={SIGN_IN_URL}>Sign in</a>
    </section>
  );
}

/** Explains how to start a support session when the broker has none for this user. */
export function NoSessionPanel({ onRetry }: { onRetry: () => void }) {
  return (
    <section className="notice-panel panel">
      <div><h2>No support session yet</h2>
        <p>No support session yet. Send /share to the support bot in Teams, then refresh this page.</p></div>
      <button className="primary" onClick={onRetry}>Refresh</button>
    </section>
  );
}

/** Confirms that the support session has ended and sharing has stopped. */
export function SessionEndedPanel() {
  return (
    <section className="notice-panel panel">
      <div><h2>Session ended</h2>
        <p>Sharing has stopped. Send /share to the support bot in Teams to begin again.</p></div>
    </section>
  );
}

/** A dismissible error message. */
export function ErrorBanner({ message, onDismiss }: { message: string; onDismiss: () => void }) {
  return (
    <div className="error-banner" role="alert"><span>{message}</span>
      <button aria-label="Dismiss error" onClick={onDismiss}>×</button></div>
  );
}
