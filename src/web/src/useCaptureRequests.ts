import { useEffect, useRef } from "react";
import type { SupportSession } from "./api";
import type { SharingController } from "./useSharing";

/**
 * Answers each broker capture request at most once: uploads a frame when this window
 * owns the requested sharing generation, otherwise explains why it cannot.
 */
export function useCaptureRequests(
  session: SupportSession | null,
  sharing: SharingController,
  onError: (cause: unknown) => void,
): void {
  const attempted = useRef<string | null>(null);

  useEffect(() => {
    const pending = session?.pendingCapture;
    if (!pending || attempted.current === pending.id || sharing.busy()) return;
    attempted.current = pending.id;
    if (session.sharing && session.generation === pending.generation && sharing.owns(pending.generation)) {
      sharing.capture(pending);
    } else {
      onError(new Error("A screen was requested, but this window is not sharing. Start sharing here, then ask again."));
    }
  }, [session, sharing.mode, sharing.captureStatus]);
}
