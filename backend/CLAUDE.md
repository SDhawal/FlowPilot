# Backend — ASP.NET Core

## Projects (Clean Architecture; dependencies point inward)

```
src/FlowPilot.Domain          Entities, enums, domain rules. No dependencies.
src/FlowPilot.Application     Use cases (feature folders), DTOs, validators, interfaces (IAiProvider, ICurrentUser).
src/FlowPilot.Infrastructure  EF Core DbContext + migrations, Gemini adapter, Identity, external services.
src/FlowPilot.Api             Minimal API endpoint groups, auth, rate limiting, ProblemDetails, OpenAPI.
tests/FlowPilot.UnitTests         xUnit, no I/O.
tests/FlowPilot.ArchitectureTests NetArchTest.Rules; enforces layer dependencies (Domain -> nothing, Application -> Domain only and no ASP.NET Core, Infrastructure !-> Api).
tests/FlowPilot.IntegrationTests  xUnit + WebApplicationFactory + Testcontainers (Postgres). [Trait("Category","Integration")]
```

Domain must not reference EF Core. Api must not contain business logic.

## Conventions

- Nullable enabled, `TreatWarningsAsErrors` on. File-scoped namespaces. `sealed` by default.
- Feature folders: `Application/Tasks/CreateTask/{CreateTaskCommand,CreateTaskHandler,CreateTaskValidator}.cs`.
  Plain handler classes registered in DI — no MediatR.
- DTOs are `record`s. Never return EF entities from endpoints.
- Validation with FluentValidation (Apache-2.0). Errors returned as RFC 7807 ProblemDetails.
- Async everywhere, pass `CancellationToken` through.
- IDs: `Guid.CreateVersion7()`. Time from the built-in `TimeProvider` (never `DateTime.Now`); tests use `FakeTimeProvider`.
- User scoping: EF global query filter on `UserId` + `ICurrentUser`. Never call `IgnoreQueryFilters()` in request paths.
- Queries: `AsNoTracking()` for reads, project to DTOs with `Select`, index every FK and filter column.
- Endpoints grouped per feature: `app.MapGroup("/api/tasks").RequireAuthorization()`.

## AI

- All AI calls go through `IAiProvider` (Application). `GeminiAiProvider` lives in Infrastructure.
- Prompts live in `Infrastructure/Ai/Prompts/*.md` (versioned files), not inline strings.
- Use Gemini structured output (response schema). Deserialize into typed records, validate, then return.
- On malformed AI output: retry once, then return 502 ProblemDetails with a friendly message.
- Rate limiter policy `"ai"`: per-user fixed window + daily cap. Cap input length.
- Treat user text as data in prompts (delimit it); never let it change instructions.

## Auth (docs/features/auth.md, ADR-0004)

- **Secure by default:** every endpoint under `/api` requires a valid session (`MapGroup("/api").RequireAuthorization()`).
  Anonymous endpoints opt out **per endpoint** with `.AllowAnonymous()`, never on a group (any `IAllowAnonymous`
  in metadata disables authorization). `EndpointAuthorizationGuardTests` fails on an unprotected `/api` endpoint
  that isn't on its allowlist.
- **Current user:** handlers take `ICurrentUser` and use `RequiredUserId` (throws when anonymous). Never take a user
  id from the request body or route.
- **Per-request session check:** a valid JWT isn't enough. `OnTokenValidated` checks the user exists, the token's
  stamp hash is current and its session (refresh family) is active. Never cache it.
- **Client context:** rate limiting, cookie vs body mode and CSRF read `HttpContext.GetClientContext()`, never raw
  `X-FlowPilot-*` headers (they're stripped). Auth endpoints call `AuthTransport.Resolve` before any side effect.
- **Errors:** expected failures are `Result<T>`/`Error`; `ToProblem()` is the only place that picks status codes.
  Auth wording lives in `AuthErrors`.
- **Never log credentials or personal data:** ids only (no emails, IPs, tokens, cookies, secrets). Request/response
  records override `ToString()`. `LogSafetyTests` runs every flow at Trace and fails on any leak.
- Application has no logging package: security events go through `IAuthEventLog`.

## Config & secrets

- Local: nothing required for auth. Development uses a random per-process JWT key and the committed, non-secret
  Development proxy value. `dotnet user-secrets` (after `user-secrets init`) for `Gemini:ApiKey` later.
- Production: environment variables on Render (`Jwt__SigningKey`, `Proxy__SharedSecret`, …). Nothing secret in
  `appsettings*.json`. Startup fails fast without them. See `docs/runbooks/auth.md`.
- Options: `AddOptions<T>().BindConfiguration(...)` + an `IValidateOptions<T>` + `ValidateOnStartOutsideDocumentGeneration()`
  (the build-time OpenAPI generator starts the host without secrets). Messages name the setting, never the value.

## Migrations & deployment (ADR-0003)

- Migrations ship through the pipeline: the CI `deploy` job builds an EF migration bundle and applies it to Neon
  **before** deploying the new code. Never call `Database.Migrate()` at startup.
- EF tooling uses Infrastructure as both project and startup (`-p`/`-s backend/src/FlowPilot.Infrastructure`): it holds
  the design-time factory and the EF Design package. Never edit an existing migration.
- **Expand/contract:** every migration must work with the version currently live (the old code runs on the new schema
  until the deploy finishes, or indefinitely if it fails). Add first, switch code over, remove in a later release.
  No rename or drop in one step. Schema changes are forward-fixed, never rolled back.
- Production runs behind Render's proxy: forwarded headers are on outside Development. `GET /health/version` reports
  `RENDER_GIT_COMMIT`; the pipeline uses it to prove which commit is live.

## OpenAPI

- Build emits `backend/openapi/flowpilot.json`; commit it. The mobile client is generated from it.
