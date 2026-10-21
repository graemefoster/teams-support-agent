# Teams support demo

Implement the approved session plan: a .NET 10 Microsoft 365 Agents SDK agent
on Foundry Hosted Agents using raw Activity Protocol; an authenticated ASP.NET Core
capture broker and React personal Teams tab/browser companion; on-demand images
only; a read-only mirrored conversation in the companion. All messages and
analysis requests originate in Teams through Activity Protocol. The browser has
sharing/Stop/End controls, not chat input or an Analyze button.

The agent requests each screenshot through one authenticated HTTP call to the
broker. The browser polls for a pending capture and uploads a fresh frame; the
broker returns the image bytes in the original HTTP response. No Invocations
protocol, broker-to-agent command calls, WebSockets, or SignalR.

Use an existing Foundry project, deployment `gpt-5.4`, single-tenant personal
Teams scope. No desktop control, audio, background image collection, arbitrary
chat access, or changes to existing Foundry networking. End Session deletes
application-owned text; screenshots are never archived by the application.

Defaults selected for autonomous implementation: supporting resources in
the configured resource group, distinct names; personal sideload only; one analysis at a time per
user; JPEG/PNG <=4 MiB and longest edge <=1920; 30-second capture deadline and
120-second analysis deadline. Cloud/client behavior must be verified, not inferred
from local mocks. Native control remains a separate later phase.
