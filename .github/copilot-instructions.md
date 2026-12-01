# Repository conventions

- Target .NET 10 for the agent and broker. Keep the React/TypeScript frontend;
  do not replace it with Blazor.
- Write idiomatic C# and ASP.NET Core, not mechanical translations of Python or
  TypeScript. Prefer established framework conventions and clear, strongly typed
  domain models over ad hoc dictionaries and JSON manipulation where practical.
- Put non-secret configuration defaults in `appsettings.json`. Supply
  environment-specific values through standard .NET configuration providers,
  including `__`-separated environment variables, and use user secrets for local
  credentials. Name Foundry environment variables to match the configuration
  keys rather than translating them with `AddInMemoryCollection` at startup.
- Prefer dependency injection and typed options with startup validation.
  Keep `Program.cs` focused on service registration and middleware/endpoint wiring.
- Use asynchronous I/O, propagate cancellation tokens, and keep failures explicit.
  Preserve authentication, tenant/user isolation, capture consent, and delivery
  fencing when refactoring.
- Preserve the hosted-agent Activity Protocol contract: listen on port 8088,
  route `/activity/messages` to the Microsoft 365 Agents SDK, and expose
  `/readiness` and `/liveness`. Keep `/api/messages` for local Teams tooling with
  JWT authentication. Foundry's isolated gateway authenticates hosted activity
  ingress using BotServiceRbac; do not require a second channel JWT inside that
  hosted route. Never enable gateway trust from a caller-supplied header or body,
  and preserve application tenant/user/conversation validation.
- Prioritize working end-to-end behavior over cosmetic cleanup. Keep refactoring
  separate from functional fixes unless it is necessary for correctness; do not
  expand a hotfix into a repository-wide modernization.
- Verify changes with focused tests, including hosting, routing, and
  authentication boundaries when those are affected. A healthy process or active
  Foundry session does not prove that a Teams message received a reply.
- This code is read by customers. Prefer short, single-purpose methods with
  descriptive names and an XML doc comment (`///`, or JSDoc in TypeScript)
  explaining intent over long methods. Avoid inline `//` comments: extract a
  well-named method instead.
