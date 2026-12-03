# Auth — register and sign in with email and password

- **Status:** Approved (2026-11-25), revision 2. All §12 decisions approved as written (password minimum 12) · Issue: #17 "feat: register and sign in with email and password"
- **Owner:** Dhawal · **Implementer:** main session (Claude) · **Tests:** `test-engineer` agent · **Review:** `code-reviewer` agent
- **Related:** [ADR-0001](../adr/0001-technology-stack.md) (Identity + JWT), [ADR-0002](../adr/0002-mobile-ui-and-client-libraries.md) (openapi-fetch, TanStack Query, the `health.ts` exception), [ADR-0003](../adr/0003-deployment-and-delivery.md) (migrations in the pipeline, expand/contract, Pages Git integration, web may ship before the API), [phase0-backend-scaffold](phase0-backend-scaffold.md), [phase0-mobile-scaffold](phase0-mobile-scaffold.md) (deferred `(auth)`/`(app)` groups), [phase0-deploy](phase0-deploy.md) (§8.1 reserved `Jwt__SigningKey`, §11 fork previews and client IP, CORS)
- **ADR:** [ADR-0004 — Authentication and session tokens](../adr/0004-authentication-and-session-tokens.md) (**Accepted**, revision 2).
- **Delivery: four PRs** (§9), in this order, each verified in production before the next merges:
  - **PR A** backend + regenerated client + `render.yaml`
  - **PR B** the Cloudflare Pages Function proxy (`mobile/functions`, no app code)
  - **PR C** the app (screens, session, client) — this was "PR B" in revision 1
  - **PR D** contract step: remove the production CORS origins and the unused Pages variable

### What changed in revision 2 (and why)

The human rejected three things in revision 1. Each is now a requirement, and the design changed around it:

| Rejected in revision 1                                    | Now                                                                                                                                                                                                                       |
| --------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Web token in `localStorage` (script-readable)             | Access token **in memory only** on every platform. Web refresh token in an **httpOnly `__Host-` cookie**, made first-party by a **Pages Function proxy** (§6.1). Native refresh token in `expo-secure-store`              |
| No server-side revocation (24 h token valid until expiry) | **15 min** access token + **per-request check** of the security stamp and session (§4.9). Rotating refresh tokens with **reuse detection** (§3.3, §4.5). Sign-out and sign-out-everywhere take effect on the next request |
| Key rotation as the only lever, signing everyone out      | Rotation is now invisible (clients refresh). Levers: sign out, sign out everywhere, emergency stamp-bump SQL (§7.4)                                                                                                       |

Still no custom domain (free-tier rule; ADR-0004 records the revisit trigger).

## 1. Problem & acceptance criteria

FlowPilot has no users. Every later feature (projects, tasks, AI plans) needs an authenticated user to scope data to. This feature adds email + password accounts, short-lived JWT access tokens, rotating refresh tokens with server-side revocation, the `ICurrentUser` abstraction, the first EF migration, and a same-origin proxy for the web, all shipped through the existing pipeline.

Terms used below: **web mode** = a request that reached the API through our Pages proxy (verified by the proxy secret); refresh token travels in a cookie. **Native mode** = any other request (direct to Render); refresh token travels in the JSON body. See §4.1.

### Backend (PR A)

**Register: `POST /api/auth/register`**

- **Given** an email with no account and a password that meets the policy (§3.4), **when** I register, **then** I get **201** with an access token, its expiry and my profile (`id`, `email`, `createdAt` in UTC), plus a `Location: /api/me` header. The access token works on `GET /api/me` straight away.
  - In **native mode** the body also contains `refreshToken` (43 characters) and `refreshTokenExpiresAt`. No `Set-Cookie` header.
  - In **web mode** `refreshToken` is `null` and the response sets the `__Host-fp_rt` cookie with `Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=<seconds to expiry>` and **no** `Domain`.
- **Given** a password that breaks one or more rules, **then** I get **400** validation problem details with **one message per failed rule** in `errors.password`. No account is created.
- **Given** a malformed, blank or over-long email, **then** **400** with `errors.email`. If the password is also bad, both keys are in the same response.
- **Given** an email that already has an account (case-insensitive, surrounding whitespace ignored), **then** **409** with `errors.email = ["An account with this email already exists."]`. The database still has exactly one account for that email, **even when two registrations race**.
- **Given** a registered user, **then** the stored password is a hash, and the `RefreshTokens` table holds only a SHA-256 hash of the refresh token, never the token itself.

**Sign in: `POST /api/auth/login`**

- **Given** correct credentials, **then** **200** with the same body and cookie rules as register.
- **Given** web mode and a request that already carries a valid `__Host-fp_rt` cookie, **when** I sign in, **then** the old cookie's session is revoked (reason `Replaced`) before the new one is issued.
- **Given** a wrong password, an unknown email, or a locked-out account, **then** **401** with `title` exactly **"Email or password is incorrect"**, and identical `status`, `title`, `detail` in all three cases.
- **Given** a blank or over-long email or password, **then** **400** (shape check only).
- **Given** 10 consecutive failed sign-ins for one account, **then** further attempts return the same generic 401 for 15 minutes, even with the correct password. After that, the correct password works.

**Refresh: `POST /api/auth/refresh`**

- **Given** a valid, active refresh token (cookie in web mode, `{ "refreshToken": "…" }` in native mode), **then** **200** with a new access token and a **new** refresh token (new cookie, or new `refreshToken` in the body). The old refresh token is marked rotated.
- **Given** a refresh token that was rotated **more than 30 s ago**, **when** it's presented again, **then** **401**, **and** every token in its family is revoked (reason `ReuseDetected`): the successor's next refresh is also 401, and access tokens carrying that session id get 401 on the next request.
- **Given** a refresh token that was rotated **30 s ago or less** and whose family is still active, **then** **200** with a new access token and a new sibling refresh token. The family is **not** revoked and the earlier successor keeps working.
- **Given** the same active refresh token sent by **5 concurrent requests**, **then** every response is 200 and the family is not revoked.
- **Given** a refresh token that is unknown, expired (idle 14 days or absolute 90 days), revoked by sign-out, or whose user's security stamp changed or whose user no longer exists, **then** **401** with `title` exactly **"Session expired"**, identical in every case.
- **Given** a token that's refreshed repeatedly, **then** each new token's expiry is `min(now + 14 days, sign-in time + 90 days)`.

**Sign out: `POST /api/auth/logout`**

- **Given** a refresh token (cookie or body), **then** **204**. Its whole family is revoked (reason `Logout`). In web mode the response clears the cookie (`Max-Age=0`, same name, path and flags).
- **Given** an access token issued for that session, **when** it's used after sign-out, **then** **401** immediately (not at expiry).
- **Given** an unknown, expired or already-revoked refresh token, **then** still **204** (idempotent). Other sessions of the same user are untouched.

**Sign out everywhere: `POST /api/auth/logout-all`**

- **Given** a valid access token, **then** **204**. The user's security stamp changes and every refresh family of that user is revoked (reason `LogoutAll`). In web mode the cookie is cleared.
- **Given** any access token of that user issued before the call (any device), **when** used afterwards, **then** **401** on the next request. Every refresh token of that user then returns 401.
- **Given** no or an invalid access token, **then** **401**.

**Current user: `GET /api/me`**

- **Given** a valid access token, **then** **200** with exactly `{ id, email, createdAt }` for the token's user only. No route parameter can address another user.
- **Given** no token, a malformed token, a token signed with another key, a wrong issuer or audience, `alg: none`, an expired token, a token without `sid` or `sst`, a token whose `sst` doesn't match the user's current stamp, a token whose session was revoked, or a token whose user no longer exists, **then** **401** `application/problem+json` with `WWW-Authenticate: Bearer error="invalid_token"` and no `error_description`.

**Web mode, CSRF and the proxy trust (§4.10, §4.11)**

- **Given** a request with the **correct** `X-FlowPilot-Proxy-Secret`, **then** the API uses `X-FlowPilot-Client-IP` as the client IP for rate limiting, and auth endpoints use the cookie.
- **Given** a request with a **wrong or no** proxy secret, **then** `X-FlowPilot-Client-IP` and `X-FlowPilot-Proxy-Origin` are ignored, the client IP is the forwarded connection IP, and auth endpoints use the body. A wrong secret logs one `ProxySecretMismatch` warning without any header values.
- **Given** a direct (non-proxied) request with `X-FlowPilot-Client: web` to any `/api/auth/*` endpoint, **then** **403** (fail closed: the web must never get a refresh token in a body).
- **Given** a web-mode request to `register`, `login`, `refresh`, `logout` or `logout-all` that lacks `X-FlowPilot-Client: web`, or whose `Origin` is missing or differs from `X-FlowPilot-Proxy-Origin`, **then** **403** problem details, and no token is issued, rotated or revoked.

**Rate limiting**

- **Given** more than **10** sign-in requests from one client IP within any 5 minutes, **then** **429** problem details with `Retry-After`. More than **5** registrations per IP per clock hour → 429. More than **60** refresh + sign-out requests per IP in any 5 minutes → 429. Other IPs aren't affected.
- **Given** two web-mode requests with different `X-FlowPilot-Client-IP` values and the correct secret, **then** they count against different buckets. **Given** the same with a wrong secret, **then** they share the connection IP's bucket.

**Configuration and startup**

- **Given** any environment other than Development and a missing, non-base64 or too-short (< 32 bytes decoded) `Jwt:SigningKey` **or** `Proxy:SharedSecret`, or the committed Development proxy secret, **when** the API starts, **then** it fails at startup with an error naming the setting (never its value).
- **Given** Development and no signing key, **then** the API starts with a random per-process key and logs a warning.
- **Given** `dotnet build backend/FlowPilot.sln` with no secrets (CI), **then** the build succeeds and `flowpilot.json` is regenerated.
- **Given** any auth request, **then** no log line contains the password, an access or refresh token, its hash, the `Authorization` or `Cookie` header, or the proxy secret.

**Delivery**

- **Given** PR A merged, **when** `deploy` runs, **then** the bundle applies the `InitialAuth` migration as `flowpilot_migrator`, and `flowpilot_app` has SELECT/INSERT/UPDATE/DELETE on the four Identity tables and `RefreshTokens` (§7.9 step 3).
- **Given** `Jwt__SigningKey` or `Proxy__SharedSecret` missing on Render, **then** the new version fails health checks, Render keeps the previous version and the run turns red.
- **Given** PR A, **then** `flowpilot.json` and `schema.d.ts` contain the six operations and a `Bearer` security scheme on `/api/me` and `/api/auth/logout-all`. Both drift checks pass.

### Proxy (PR B)

- **Given** a request to `https://flowpilot-64c.pages.dev/api/<path>?<query>` or `/health/<path>`, **then** the Pages Function forwards it to `API_ORIGIN` with the same method, path, query and body, and returns the API's status, body and `Set-Cookie` headers.
- **Given** a forwarded request, **then** it carries `X-FlowPilot-Proxy-Secret`, `X-FlowPilot-Client-IP` (from `CF-Connecting-IP`) and `X-FlowPilot-Proxy-Origin` (the proxy's own origin), and **no** client-supplied value of those headers, `X-Forwarded-For` or `Forwarded`.
- **Given** a request whose path isn't under `/api/auth/`, **then** the `Cookie` header is not forwarded.
- **Given** a POST, PUT, PATCH or DELETE whose `Origin` isn't exactly the proxy's own origin (or is missing), **then** **403** without contacting the API. **Given** `OPTIONS`, **then** **405**.
- **Given** `API_ORIGIN` or `PROXY_SHARED_SECRET` isn't configured, **then** **500** problem details naming the missing variable, without contacting the API. **Given** the API is unreachable, **then** **502** problem details.
- **Given** a request for a static asset (`/`, `/_expo/…`), **then** the Function doesn't run (`_routes.json`), so it doesn't count against the Workers quota.

### App (PR C)

- **Given** no session, **when** the app opens on any platform, **then** I see **sign-in** with a link to **register**, without waiting for the server.
- **Given** valid credentials or a successful registration, **then** I land on **home**, which shows my email, **Sign out** and **Sign out of all devices**.
- **Given** I'm signed in, **when** I fully close and reopen the app (web: close the browser and reopen; iOS/Android: kill and relaunch) within 14 days of last use, **then** I land on home without signing in again.
- **Given** a reopened app with a saved session while the server is asleep, **then** I see "Signing you in…", then after 5 s **"Waking up the server…"**, then home. I never see the sign-in screen flash first.
- **Given** a saved session that the server rejects, **then** I see sign-in with **"Your session has expired. Sign in again."**
- **Given** the server can't be reached during startup within the wake window, **then** I see **"Can't reach the server"** with **Retry**, and my saved session is **kept**.
- **Given** an access token that expires while I use the app, **then** it's refreshed in the background (about a minute before expiry, and on any 401) and the failed request is retried once. I don't notice.
- **Given** two browser tabs open on the app, **when** both reload at the same moment, **then** both end up signed in.
- **Given** I press **Sign out** in one tab, **then** that tab and every other open tab of the same browser show sign-in, the query cache is cleared, and Back doesn't show home.
- **Given** I press **Sign out of all devices**, **then** this device shows sign-in, and the app on any other device shows sign-in with the expired notice at its next request.
- **Given** the web app in production, **then** no token is ever in `localStorage`, `sessionStorage` or `document.cookie`. `localStorage` holds only `flowpilot.sessionHint` (an expiry timestamp).
- **Given** I'm signed in and open `/login` or `/register`, **then** I'm sent to home. **Given** I'm signed out and open `/`, **then** I'm sent to sign-in.
- **Given** an auth screen, **then** it handles loading, field errors (400/409), form errors (401, 403, 429 with the wait time, network, 5xx) and cold start.

### Cleanup (PR D)

- **Given** PR C live and verified, **when** PR D is deployed, **then** the API sends no `Access-Control-Allow-Origin` for any `pages.dev` origin, and the production web still works (it's same-origin).

## 2. Out of scope

- Password reset, email confirmation, **change password**, social login, passkeys, MFA, profile editing, roles and admin, projects/tasks.
- **Account deletion** (later MVP issue). §7.5 describes exactly how this design supports it.
- An "active devices" list or "sign out other devices except this one". The schema allows it later (§3.3).
- Storing IP address or user agent per session (§3.3, privacy).
- Signing-key overlap (`kid`, two valid keys) and asymmetric keys (§10 Q11).
- Syncing **sign-in** across tabs (sign-out is synced). A second tab on the sign-in screen stays there until reloaded.
- Clearing an iOS Keychain entry left over from a previous install (§6.9).
- Storing the user's IANA timezone (§3.5).
- A breached-password check (external call on the sign-up path; follow-up).
- "Remember where I was going" redirects after sign-in (only home exists).
- A global per-IP rate limiter for every endpoint, and per-user limits on `/api/me`. The AI feature brings the `"ai"` policy.
- **Visual design.** The design-foundation issue owns it. Auth screens use the shared `src/ui` primitives (§6.8).
- Bottom tabs in `(app)`.
- A custom domain (free-tier rule; ADR-0004 revisit trigger).
- Native store builds (EAS). Native release builds still need `EXPO_PUBLIC_API_URL`; nothing changes there.

## 3. Domain & data model

### 3.1 Where the user lives

- The **Domain** project gets **no user entity**. The architecture tests forbid `Microsoft.AspNetCore.*` in Domain and Application. Future domain entities refer to the owner by `Guid UserId` with **no navigation property**.
- **Infrastructure** gets `ApplicationUser : IdentityUser<Guid>` with one added property: `CreatedAt` (`DateTimeOffset`, UTC), and `RefreshToken` (an auth persistence record, not a domain entity; `Infrastructure/Identity/RefreshToken.cs`).
- `AppDbContext` changes base class to **`IdentityUserContext<ApplicationUser, Guid>`** (users, claims, logins and user-tokens tables; **no role tables**) and gains `DbSet<RefreshToken> RefreshTokens`. `OnModelCreating` calls `base.OnModelCreating` first, then `ApplyConfigurationsFromAssembly`.
- Rejected: a Domain `User` linked 1:1 to the Identity user (two tables, a sync problem). `IdentityDbContext` with roles (two unused tables). Reusing `AspNetUserTokens` for refresh tokens: its key is `(UserId, LoginProvider, Name)`, so one row per user per name, with no family, expiry or revocation columns, and lookup is by user, not by token hash.

### 3.2 Identity tables (migration `InitialAuth`)

EF/Npgsql default naming (PascalCase, quoted).

**`AspNetUsers`**

| Column                                                                      | Type (Postgres)            | Null | Notes                                                                                                                                                                       |
| --------------------------------------------------------------------------- | -------------------------- | ---- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Id`                                                                        | `uuid` PK                  | no   | `Guid.CreateVersion7()` set by our code                                                                                                                                     |
| `UserName` / `NormalizedUserName`                                           | `varchar(256)`             | yes  | Always `UserName = email` (trimmed). `UserNameIndex` (Identity default) is **unique**                                                                                       |
| `Email` / `NormalizedEmail`                                                 | `varchar(256)`             | yes  | Stored as entered (trimmed), normalized upper-invariant. **`EmailIndex` reconfigured as unique** (Identity's default is non-unique) so "one account per email" is a DB rule |
| `CreatedAt`                                                                 | `timestamp with time zone` | no   | **New.** From `TimeProvider.GetUtcNow()`                                                                                                                                    |
| `PasswordHash`                                                              | `text`                     | yes  | Identity v3 format (PBKDF2-HMAC-SHA512)                                                                                                                                     |
| `SecurityStamp`                                                             | `text`                     | yes  | **Now load-bearing.** Its hash goes into every access token and refresh family. Changing it revokes every session of the user (§4.9, §7.4). Set by Identity on create       |
| `ConcurrencyStamp`                                                          | `text`                     | yes  | Optimistic concurrency on updates                                                                                                                                           |
| `LockoutEnd`, `LockoutEnabled`, `AccessFailedCount`                         | Identity defaults          |      | Lockout (§3.4)                                                                                                                                                              |
| `EmailConfirmed`, `PhoneNumber`, `PhoneNumberConfirmed`, `TwoFactorEnabled` | Identity defaults          |      | Unused. Part of `IdentityUser`; cost nothing                                                                                                                                |

**`AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens`**: Identity defaults, FK to `AspNetUsers.Id` with **cascade delete**, indexed `UserId`. Unused now.

### 3.3 `RefreshTokens` (new, same migration)

One row per issued refresh token. A **family** is every token descended from one sign-in (one device or browser). The family id is also the session id (`sid`) in access tokens.

| Column            | Type (Postgres) | Null | Notes                                                                                                                                                                         |
| ----------------- | --------------- | ---- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Id`              | `uuid` PK       | no   | `Guid.CreateVersion7()`                                                                                                                                                       |
| `UserId`          | `uuid`          | no   | FK → `AspNetUsers.Id`, **`ON DELETE CASCADE`**. Indexed (`IX_RefreshTokens_UserId`): revoke-all and cascade use it                                                            |
| `FamilyId`        | `uuid`          | no   | Same for every token of one sign-in. `Guid.CreateVersion7()` at sign-in                                                                                                       |
| `TokenHash`       | `bytea`         | no   | SHA-256 of the raw 32 token bytes. **Unique** (`IX_RefreshTokens_TokenHash`): the lookup key. Check constraint `octet_length("TokenHash") = 32`                               |
| `StampHash`       | `bytea`         | no   | First 16 bytes of SHA-256 of the user's `SecurityStamp` when the family was created. Refresh fails if it no longer matches (§4.5). Check `octet_length = 16`                  |
| `CreatedAt`       | `timestamptz`   | no   |                                                                                                                                                                               |
| `ExpiresAt`       | `timestamptz`   | no   | Idle expiry of **this** token: `min(CreatedAt + 14 d, FamilyExpiresAt)`                                                                                                       |
| `FamilyExpiresAt` | `timestamptz`   | no   | Absolute cap: sign-in time + 90 d, copied to every token of the family (no separate family table). Check `"ExpiresAt" <= "FamilyExpiresAt"`                                   |
| `RevokedAt`       | `timestamptz`   | yes  | Set when rotated or revoked. `NULL` = active                                                                                                                                  |
| `RevokedReason`   | `varchar(20)`   | yes  | `Rotated`, `Logout`, `LogoutAll`, `ReuseDetected`, `Replaced` (enum stored as string, readable in the SQL editor). Check: `("RevokedAt" IS NULL) = ("RevokedReason" IS NULL)` |
| `ReplacedById`    | `uuid`          | yes  | The successor's `Id` when rotated. Forensics only ("which token replaced which"). **No FK**, so the cleanup can delete rows in any order                                      |

Extra index: **partial** `IX_RefreshTokens_FamilyId_Active` on `("FamilyId") WHERE "RevokedAt" IS NULL`. Normally one row per family matches it. It serves the per-request session check (§4.9), the grace check and family revocation.

**Why these choices**

- **Hash, not the token.** A database leak (backup, SQL editor screenshot) doesn't yield usable tokens. Plain SHA-256 is enough because the input is 256 random bits: there's nothing to brute-force, so a slow hash (bcrypt, PBKDF2) would only add CPU, and a deterministic hash is needed for the indexed lookup. No pepper (it would add a secret for no practical gain at this entropy).
- **Stamp hash on the family.** It makes the security stamp the single switch: anything that changes the stamp (sign-out everywhere now; password change and reset later, which Identity does automatically) kills every refresh token without each future feature remembering to revoke rows.
- **No IP address or user agent.** Options were none, coarse (IP `/24`, "Chrome on Windows") or full. An IP address is personal data. Keeping it for 90 days needs a purpose, and no feature uses it yet. **Store none.** An "active devices" feature can add a nullable `DeviceLabel varchar(64)` (expand-only) and decide then.
- **No separate families table.** `FamilyExpiresAt` is copied to each row instead. One table, one cleanup rule. Revoking a family is one `UPDATE … WHERE "FamilyId" = @f AND "RevokedAt" IS NULL`, which normally touches one row.

**Lifetimes** (config, §4.14):

- Access token **15 min**.
- Refresh token **14 days idle, sliding** (each rotation pushes it out): a weekly user stays signed in; an abandoned device dies in two weeks.
- **90 days absolute** from sign-in: even a family kept alive by constant use (including by a thief who refreshes quietly) ends, and the user signs in again.
- **Grace window 30 s** (§10 Q6).

**Growth and cleanup:** while used, a device rotates about every 14 minutes (≈ 32 rows per 8 h of active use). Rows are kept until their own `ExpiresAt` so reuse detection works for a token's whole life. A row is ~150 bytes, so even heavy use is kilobytes per user. A small hosted sweep deletes rows with `ExpiresAt < now` (§4.15).

**No index on `ExpiresAt` (deliberate, approved 2026-11-26).** This departs from the backend rule "index every filter column". Only the background sweep filters on `ExpiresAt` alone. Without an index it scans the table: about a millisecond at portfolio scale, and seconds only at millions of rows. With one, every refresh would pay **two extra index writes**. The successor insert is one. The revocation update is the other: it's never a HOT update, because `RevokedAt` is in the partial index's predicate, so every index gets a new entry. That would move cost from a 6-hourly background job onto the hottest write path. **Revisit trigger:** the sweep's logged duration (§4.15) regularly exceeds ~1 s, or the table passes ~1M rows. The fix is an expand-only migration with `CREATE INDEX CONCURRENTLY` (Npgsql `IsCreatedConcurrently()`), which doesn't block writes.

Configuration lives in `Infrastructure/Persistence/Configurations/ApplicationUserConfiguration.cs` and `RefreshTokenConfiguration.cs`. The human creates the migration (hands-on rule): `dotnet ef migrations add InitialAuth -p backend/src/FlowPilot.Infrastructure -s backend/src/FlowPilot.Infrastructure`.

### 3.4 Identity options (code, not config)

Unchanged from revision 1:

| Setting                                                     | Value                                                                                                            | Why                                                                                                 |
| ----------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------- |
| `Password.RequiredLength`                                   | **12**                                                                                                           | §10 Q4                                                                                              |
| `Password.RequireDigit/Lowercase/Uppercase/NonAlphanumeric` | **false**                                                                                                        | No composition rules (NIST SP 800-63B)                                                              |
| `Password.RequiredUniqueChars`                              | **4**                                                                                                            | Rejects `aaaaaaaaaaaa` and `abababababab`                                                           |
| Custom `IPasswordValidator`: `EmailNotInPasswordValidator`  | rejects a password containing the email's local part (case-insensitive, local part ≥ 3 chars) or the whole email | NIST "context-specific words"                                                                       |
| Max password length                                         | **128** (FluentValidation, before Identity)                                                                      | Bounds hashing work                                                                                 |
| `User.RequireUniqueEmail`                                   | true                                                                                                             | Plus the unique index                                                                               |
| `User.AllowedUserNameCharacters`                            | `""` (any)                                                                                                       | `UserName` is the email; the default set would reject valid emails. Our validator owns email format |
| `Lockout.AllowedForNewUsers`                                | true                                                                                                             |                                                                                                     |
| `Lockout.MaxFailedAccessAttempts`                           | **10**                                                                                                           | Per-account brake (§10 Q5)                                                                          |
| `Lockout.DefaultLockoutTimeSpan`                            | **15 min**                                                                                                       | Short, to limit the "lock a victim out" DoS                                                         |
| `SignIn.RequireConfirmedEmail`                              | false                                                                                                            | Out of scope                                                                                        |
| Token providers / Data Protection                           | **not registered**                                                                                               | Nothing needs them. `UpdateSecurityStampAsync` doesn't need a token provider                        |

Lockout does **not** end existing sessions. It brakes password guessing; killing a real user's sessions because someone else guessed wrong would be a DoS.

`AppIdentityErrorDescriber` wording (one message per rule): "Password must be at least 12 characters.", "Password must use at least 4 different characters.", "Password must not contain your email address."; FluentValidation adds "Password must be at most 128 characters." and "Password is required."

### 3.5 Timezone at registration: not captured

Unchanged. Keep the per-request IANA zone convention (`mobile/CLAUDE.md`). A nullable column later is expand-only; it becomes useful only when the server acts without a request (reminders).

### 3.6 Migration and backward compatibility

- **Purely additive:** five new tables, no change to existing objects. The live version ignores them, so it satisfies expand/contract (ADR-0003). App rollback in Render stays safe.
- One migration (`InitialAuth`) for Identity and `RefreshTokens`, because they ship in the same PR and neither is useful alone.
- Default privileges (`ALTER DEFAULT PRIVILEGES … TO flowpilot_app`, already run as `flowpilot_migrator`) should cover all five tables and the `AspNetUserClaims.Id` identity sequence. **Verified after the first deploy** (§7.9 step 3); a failure is fixed by a one-off `GRANT`, not code.
- `PostgresFixture` applies migrations once per container (test-only).
- A test asserts `HasPendingModelChanges()` is `false`.

## 4. API contract

All JSON is camelCase. Numbers are strict JSON numbers (`JsonNumberHandling.Strict`, set in PR A task 10). Otherwise OpenAPI documents every integer as "integer or string". Timestamps are ISO-8601 UTC (`DateTimeOffset`). Errors are RFC 7807 problem details with `traceId`. Wrong `Content-Type` → 415. Malformed JSON → 400.

### 4.1 Transport modes: web (cookie) and native (body)

The API decides the mode from a fact the client can't forge (§10 Q7):

| Mode       | When                                                           | Refresh token goes out                                      | Refresh token comes in                        |
| ---------- | -------------------------------------------------------------- | ----------------------------------------------------------- | --------------------------------------------- |
| **Web**    | the request carries the correct proxy secret (§4.10)           | `Set-Cookie: __Host-fp_rt=…`; body `refreshToken` is `null` | cookie only; a body `refreshToken` is ignored |
| **Native** | anything else                                                  | body `refreshToken`; **never** a `Set-Cookie`               | body only; cookies are never read             |
| (rejected) | not proxied **and** `X-FlowPilot-Client: web` on `/api/auth/*` | **403**, nothing issued                                     | —                                             |

The last row makes a misconfigured proxy (secret missing or rotated on one side only) fail closed instead of handing the web a refresh token in a readable body.

**The cookie** (written only by the Api helper `RefreshCookie`):

```text
Set-Cookie: __Host-fp_rt=<43 chars base64url>; Max-Age=<seconds until ExpiresAt>; Path=/; Secure; HttpOnly; SameSite=Strict
```

- **`__Host-` prefix** (requires `Secure`, `Path=/`, no `Domain`). Chosen over `__Secure-` with `Path=/api/auth` because previews are subdomains of production's host: a preview (unreviewed code) could set a cookie with `Domain=flowpilot-64c.pages.dev` and plant its own session on production ("cookie tossing" or login CSRF). Browsers refuse `__Host-` cookies that have a `Domain`, so a subdomain can't set or overwrite ours.
- The cost of `Path=/` is that the browser sends the cookie with every request to the web origin. The proxy forwards `Cookie` **only** to `/api/auth/*` (§6.1), so it reaches Render only where it's needed. Static asset requests carry it to Cloudflare's edge, which terminates TLS for all our traffic anyway.
- `Max-Age` makes it persistent (survives a browser restart) and is renewed on every rotation.
- Clearing: same name, `Path`, flags, empty value and `Max-Age=0`.
- `SameSite=Strict`: never sent on cross-site requests or cross-site navigations. **Not enough alone**: previews are same-site with production. §4.11 covers that.

### 4.2 Contract types (Api, `Endpoints/Auth/Contracts.cs`)

```text
RegisterRequest      { email: string, password: string }
LoginRequest         { email: string, password: string }
RefreshTokenRequest  { refreshToken?: string | null }          // native mode; omitted or {} in web mode
UserResponse         { id: uuid, email: string, createdAt: date-time }
AuthResponse         {
  accessToken: string,
  tokenType: "Bearer",
  expiresIn: int,                       // seconds (900)
  expiresAt: date-time,
  refreshToken: string | null,          // native mode only; null in web mode
  refreshTokenExpiresAt: date-time,     // both modes
  user: UserResponse
}
```

- `expiresIn` lets the client compute expiry from its own clock (robust to a wrong device clock). `expiresAt` is informational.
- `refreshTokenExpiresAt` lets the client skip a pointless startup refresh when the session has certainly expired (§6.5). It is not secret.

Example (native mode):

```json
{
  "accessToken": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9…",
  "tokenType": "Bearer",
  "expiresIn": 900,
  "expiresAt": "2026-11-25T09:30:02.123+00:00",
  "refreshToken": "q3J2bX0p8kQx…",
  "refreshTokenExpiresAt": "2026-12-09T09:15:02.123+00:00",
  "user": {
    "id": "0193…",
    "email": "ada@example.com",
    "createdAt": "2026-11-25T09:15:02.123+00:00"
  }
}
```

### 4.3 `POST /api/auth/register`

| Item       | Value                                                                                                                                                                                                                                                 |
| ---------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Auth       | anonymous (endpoint-level `AllowAnonymous`)                                                                                                                                                                                                           |
| CSRF       | web mode: §4.11                                                                                                                                                                                                                                       |
| Rate limit | `auth-register` (§4.12)                                                                                                                                                                                                                               |
| Request    | `RegisterRequest`. Email trimmed, 1–254 chars, `^[^@\s]+@[^@\s]+\.[^@\s]+$`. Password not trimmed, 1–128, plus §3.4                                                                                                                                   |
| 201        | `AuthResponse`, `Location: /api/me`, plus the cookie in web mode. Creates the user and the first refresh token of a new family                                                                                                                        |
| 400        | validation problem details with **all failed rules for both fields**                                                                                                                                                                                  |
| 403        | CSRF failure or web-without-proxy (§4.11)                                                                                                                                                                                                             |
| 409        | `{ "title": "Email already registered", "status": 409, "detail": "An account with this email already exists. Sign in instead.", "errors": { "email": ["An account with this email already exists."] } }`. Also for a racing insert (Postgres `23505`) |
| 429        | §4.12                                                                                                                                                                                                                                                 |
| OpenAPI    | `Register`, tag `Auth`                                                                                                                                                                                                                                |

### 4.4 `POST /api/auth/login`

| Item       | Value                                                                                                                                                                                                     |
| ---------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Auth       | anonymous                                                                                                                                                                                                 |
| CSRF       | web mode: §4.11                                                                                                                                                                                           |
| Rate limit | `auth-login`                                                                                                                                                                                              |
| Request    | `LoginRequest`. Email required, ≤ 254 after trimming. Password required, ≤ 128. No format or policy check                                                                                                 |
| 200        | `AuthResponse` (+ cookie in web mode). New family. In web mode, a valid incoming `__Host-fp_rt` has its family revoked (`Replaced`), so re-signing-in on a browser doesn't leave an orphaned live session |
| 400        | blank or over-long fields only                                                                                                                                                                            |
| 401        | `{ "title": "Email or password is incorrect", "status": 401, "detail": "Email or password is incorrect." }`, identical for unknown email, wrong password and locked                                       |
| 403, 429   | §4.11, §4.12                                                                                                                                                                                              |
| OpenAPI    | `Login`, tag `Auth`                                                                                                                                                                                       |

**Enumeration and timing defence** (unchanged): an unknown email or locked account still runs one password verification against a fixed dummy hash computed at startup. A wrong password calls `AccessFailedAsync`. Success resets the counter only if it's above 0. `CheckPasswordAsync` re-hashes on `SuccessRehashNeeded`.

### 4.5 `POST /api/auth/refresh`

| Item       | Value                                                                                                                                                                     |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Auth       | anonymous (the refresh token is the credential); **no** `Authorization` needed, so it works after the access token expired                                                |
| CSRF       | web mode: §4.11                                                                                                                                                           |
| Rate limit | `auth-session` (§4.12)                                                                                                                                                    |
| Request    | native: `RefreshTokenRequest` with `refreshToken` required, ≤ 128 chars. Web: empty body or `{}` (nullable body parameter)                                                |
| 200        | `AuthResponse` with a new access token and a new refresh token (cookie or body)                                                                                           |
| 400        | native mode with `refreshToken` missing or > 128 chars                                                                                                                    |
| 401        | `{ "title": "Session expired", "status": 401, "detail": "Your session has expired. Sign in again." }`, identical for every failure cause. Web mode also clears the cookie |
| 403, 429   | §4.11, §4.12                                                                                                                                                              |
| OpenAPI    | `RefreshSession`, tag `Auth`; request body optional                                                                                                                       |

**Algorithm** (`RefreshSessionHandler` in Application, persistence in Infrastructure's `RefreshTokenStore`; one DB transaction):

1. `hash = SHA256(base64url-decode(token))`. A token that doesn't decode to exactly 32 bytes → 401 (no DB call).
2. Load the row by `TokenHash` **joined to the user** (`SecurityStamp`, `Email`, `CreatedAt`). No row → 401.
3. `ExpiresAt <= now` → 401.
4. User missing (can't happen with the cascade, but checked) or `StampHash ≠ hash(user.SecurityStamp)` (compared with `CryptographicOperations.FixedTimeEquals`) → 401.
5. **Row active** (`RevokedAt IS NULL`): **compare-and-set** `UPDATE "RefreshTokens" SET "RevokedAt" = now, "RevokedReason" = 'Rotated', "ReplacedById" = @newId WHERE "Id" = @id AND "RevokedAt" IS NULL` (EF `ExecuteUpdateAsync`).
   - 1 row affected → insert the successor (`Id = @newId`, same `FamilyId`, `StampHash`, `FamilyExpiresAt`; `ExpiresAt = min(now + idle, FamilyExpiresAt)`), commit, issue tokens.
   - 0 rows affected → a concurrent request rotated it first. Re-read the row and continue at step 6.
6. **Row rotated** (`RevokedReason = 'Rotated'`):
   - `now - RevokedAt <= grace` **and** the family still has an active row → **grace path**: insert a **sibling** (new token, same family, same expiry rule), commit, issue tokens. Log `RefreshTokenGraceReuse {UserId, FamilyId}` at Information.
   - otherwise → **reuse detected**: `UPDATE … SET "RevokedAt" = now, "RevokedReason" = 'ReuseDetected' WHERE "FamilyId" = @f AND "RevokedAt" IS NULL`, commit, log `RefreshTokenReuseDetected {UserId, FamilyId}` at **Warning**, return 401.
7. Row revoked for any other reason → 401.
8. Access token: `sub = UserId`, `sid = FamilyId`, `sst = base64url(first 16 bytes of SHA256(SecurityStamp))`.

Why compare-and-set instead of `SELECT … FOR UPDATE`: no raw SQL, one statement, and the "lost the race" branch is exactly the grace path. Siblings created in the grace path stay valid; on web the browser keeps whichever `Set-Cookie` arrived last and the other sibling is never presented and expires (idle). That's harmless: it was only ever sent to the same client over TLS.

### 4.6 `POST /api/auth/logout`

| Item       | Value                                                                                                                                                                                                   |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Auth       | anonymous (the refresh token identifies the session). Works with an expired access token                                                                                                                |
| CSRF       | web mode: §4.11 (stops a page from signing the user out)                                                                                                                                                |
| Rate limit | `auth-session`                                                                                                                                                                                          |
| Request    | as refresh                                                                                                                                                                                              |
| 204        | Always for a well-formed request, even if the token is unknown or already revoked (idempotent; reveals nothing). Revokes the token's family (`Logout`) if it belongs to one. Web mode clears the cookie |
| 400        | native mode with `refreshToken` missing or over-long                                                                                                                                                    |
| 403, 429   | §4.11, §4.12                                                                                                                                                                                            |
| OpenAPI    | `Logout`, tag `Auth`                                                                                                                                                                                    |

Revoking the family also kills that session's **access tokens** on their next request (the `sid` check, §4.9).

### 4.7 `POST /api/auth/logout-all` (sign out everywhere)

| Item       | Value                                                                                                                                     |
| ---------- | ----------------------------------------------------------------------------------------------------------------------------------------- |
| Auth       | **Bearer JWT required** (inherited from the `/api` group). Not CSRF-able through the cookie, because the cookie isn't the credential here |
| CSRF       | web mode still requires `X-FlowPilot-Client` and a matching `Origin` (it clears the cookie), §4.11                                        |
| Rate limit | none (authenticated, cheap)                                                                                                               |
| Request    | no body                                                                                                                                   |
| 204        | `UserManager.UpdateSecurityStampAsync(user)`, then revoke every active row of the user (`LogoutAll`). Web mode clears the cookie          |
| 401        | standard                                                                                                                                  |
| OpenAPI    | `LogoutAll`, tag `Auth`, security `Bearer`                                                                                                |

Why in this issue (§10 Q9): it's one endpoint and one button on top of the stamp mechanism, it's the self-service answer to "I lost my phone", and account deletion reuses the same building blocks.

### 4.8 `GET /api/me`

| Item       | Value                                                                                                                      |
| ---------- | -------------------------------------------------------------------------------------------------------------------------- |
| Auth       | Bearer JWT required                                                                                                        |
| Rate limit | none                                                                                                                       |
| 200        | `UserResponse`, exactly three properties                                                                                   |
| 401        | problem details + `WWW-Authenticate: Bearer error="invalid_token"`, no `error_description` (`IncludeErrorDetails = false`) |
| OpenAPI    | `GetCurrentUser`, tag `Me`, security `Bearer`                                                                              |

The handler reads `ICurrentUser.RequiredUserId` and projects with `AsNoTracking` + `Select`. A missing user is already a 401 from the session check (§4.9).

### 4.9 Authentication, the per-request session check, authorization

- `AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer()`, configured lazily through `AddOptions<JwtBearerOptions>(scheme).Configure<IOptions<JwtOptions>>(…)` so build-time OpenAPI generation never reads the key.
  - `TokenValidationParameters`: `ValidIssuer`, `ValidAudience`, symmetric `IssuerSigningKey`, `ValidAlgorithms = ["HS256"]`, `ValidateLifetime`, `RequireExpirationTime`, `RequireSignedTokens`, `ClockSkew = 30 s`.
  - `MapInboundClaims = false`. `IncludeErrorDetails = false`. Never `ShowPII` or `LogCompleteSecurityArtifact`.
- **`JwtBearerEvents.OnTokenValidated` → `ISessionValidator.IsCurrentAsync(userId, sessionId, stampClaim, ct)`** (Application interface; Infrastructure implementation):
  - Parse `sub` and `sid` as `Guid` and read `sst`. Any missing or malformed → `context.Fail(...)`.
  - **One query**, `AsNoTracking`, projected:

    ```csharp
    db.Users.Where(u => u.Id == userId)
        .Select(u => new
        {
            u.SecurityStamp,
            SessionActive = db.RefreshTokens.Any(t =>
                t.FamilyId == sessionId && t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now),
        })
        .SingleOrDefaultAsync(ct);
    ```

  - No row (user deleted), `SessionActive == false` (signed out, reuse detected, sign-out everywhere, idle-expired) or the stamp hash differs (constant-time compare) → `context.Fail("session")` → 401.
  - A database exception is **not** caught: the request fails with 500 problem details. Fail closed (no access), and the client doesn't sign out on 5xx.
  - **No caching** (§10 Q8 and ADR-0004).
- `sst` is a truncated hash, not the raw stamp, because the JWT payload is readable by whoever holds the token. Bonus: someone who stole the signing key still can't mint a working token for another user without that user's stamp hash.
- **Secure by default:** `var api = app.MapGroup("/api").RequireAuthorization();`. `api.MapGroup("/auth")` holds the auth endpoints. **`AllowAnonymous` goes on each anonymous endpoint** (register, login, refresh, logout), not on the group, so `logout-all` in the same group inherits the requirement. (An `[AllowAnonymous]` anywhere in an endpoint's metadata skips authorization, so a group-level one would silently disable it.)
  - Rejected: a global `FallbackPolicy` (turns unknown-route 404s into 401s and catches the health endpoints).
  - An integration test enumerates `EndpointDataSource` and fails if any `/api/**` endpoint lacks an authorization requirement, except the allowlist `POST /api/auth/{register,login,refresh,logout}`.
- **Pipeline order:** `UseForwardedHeaders` (non-Development) → `UseExceptionHandler` → `UseStatusCodePages` → **`UseClientContext`** (§4.10) → `UseCors("web")` → `UseAuthentication` → `UseAuthorization` → `UseRateLimiter` → endpoints. `UseStatusCodePages` turns the empty 401 challenge into problem details (verified by test).
- `HttpCurrentUser` (Api, scoped) exposes `UserId`, `RequiredUserId` and `SessionId` (from `sid`).

### 4.10 Client context: proxy trust and the client IP

**Problem.** Behind the proxy, the API's connection comes from Cloudflare, so `RemoteIpAddress` (Render's right-most `X-Forwarded-For` entry) is a Cloudflare egress address shared by many users. The proxy must pass the real client IP, and the API must believe it **only** when the request really came through our proxy. Otherwise anyone could call Render directly with a made-up IP header and get a fresh rate-limit bucket per request.

**Mechanism: a shared secret.**

- `Proxy:SharedSecret` (Render env `Proxy__SharedSecret`, `sync: false`) and the Pages secret `PROXY_SHARED_SECRET` hold the same value: 32 random bytes, base64.
- Middleware `ClientContextMiddleware` (Api) runs once per request:
  1. Read and **remove** `X-FlowPilot-Proxy-Secret` from the request (nothing later can log it).
  2. Compare: SHA-256 of the presented value vs SHA-256 of the configured value, with `CryptographicOperations.FixedTimeEquals`. Hashing first makes both inputs 32 bytes, so the comparison is constant-time regardless of length.
  3. **Match** → `IsWebProxy = true`. `ClientIp = IPAddress.TryParse(X-FlowPilot-Client-IP)` (a single address; lists or garbage → `null`, logged at Warning `ProxyClientIpMissing`). `ProxyOrigin = X-FlowPilot-Proxy-Origin`.
  4. **Present but wrong** → treated as direct. Log `ProxySecretMismatch` at Warning (no values). It's either an attacker or a half-done rotation, and either is worth seeing.
  5. **Absent** → direct.
  6. Direct: `ClientIp = Connection.RemoteIpAddress` (after forwarded headers, `ForwardLimit = 1`, unchanged). `X-FlowPilot-Client-IP` and `X-FlowPilot-Proxy-Origin` are **removed** so nothing downstream reads unverified values.
  7. The result goes into an `IClientContextFeature { IPAddress? ClientIp; bool IsWebProxy; string? ProxyOrigin }` on `HttpContext.Features`.
- Rate limiter partitions, the transport mode (§4.1) and the CSRF check (§4.11) all read this feature, never the raw headers.
- _Found in implementation (PR A task 6):_
  - `X-FlowPilot-Client-IP` and `X-FlowPilot-Proxy-Origin` are removed in **every** case, not only for direct requests. Downstream code can then only read the feature, which enforces the rule above.
  - The client IP must be a single plain address. `IPAddress.TryParse` alone accepts loose forms (`"1"` → `0.0.0.1`, `"203.0.113"` → `203.0.0.113`), so an IPv4 value needs exactly three dots. IPv4-mapped IPv6 is unwrapped to IPv4, so one client gets one rate-limit key.
  - The middleware reads the secret on the first request, not in its constructor, because the build-time OpenAPI run builds the pipeline without secrets. Real runs have already validated the secret at startup.
  - The IPv6 `/64` partition key (listed under unit tests in §8.1) belongs to the rate limiter and is built and tested in task 14.

**IP resolution rules**

| Traffic                                       | Client IP used                                                                   |
| --------------------------------------------- | -------------------------------------------------------------------------------- |
| Web, through the proxy, secret OK             | `X-FlowPilot-Client-IP` (the proxy copies `CF-Connecting-IP`)                    |
| Web, through the proxy, secret OK, IP missing | partition key `"proxy-unknown"` (shared; logged)                                 |
| Native (direct to Render)                     | Render's right-most `X-Forwarded-For` (today's behaviour)                        |
| Anyone with a wrong or no secret              | same as native; any IP header is ignored                                         |
| Development                                   | forwarded headers off; the dev proxy (§6.2) sends the dev secret and `127.0.0.1` |

**How it interacts with Render's `X-Forwarded-For`.** Unchanged for direct traffic. For proxied traffic Render appends the Cloudflare egress IP, which becomes `RemoteIpAddress` and is then overridden by the verified header. We deliberately don't use `CF-Connecting-IP` on the API side: Cloudflare sets its own value on Worker subrequests (reportedly a fixed Cloudflare address, _unverified_), and a direct caller can send any `CF-*` header to Render.

**Production finding (2026-12-02, after PR A deployed): the right-most `X-Forwarded-For` entry is _not_ the client for direct traffic.**

- **Check 3** (11 failed sign-ins from one laptop straight to Render): eleven 401s, and no 429. Each request landed in a different rate-limit bucket, so the right-most entry must vary per request: an intermediate hop (likely a Cloudflare edge or a Render load-balancer node), not the caller.
- **Check 3b** (the same 11 with the real proxy secret and a fixed `X-FlowPilot-Client-IP`): ten 403s, then 429. The limiter works, so only the IP source is wrong.
- Render's documentation doesn't say which header carries the client IP, or how many hops `X-Forwarded-For` contains.

**Impact:** per-IP limits are effectively off for direct (native) callers. Per-account lockout and web traffic through the proxy are unaffected.

**Plan:**

1. A temporary diagnostic endpoint, `GET /api/debug/forwarding` (branch `fix/client-ip-diagnostics`). It requires sign-in, shows the caller only their own raw forwarding headers, is hidden from OpenAPI and logs nothing. Read it from two networks, and with spoofed values.
2. A fix PR sets the rule the evidence supports (a `ForwardLimit` or a header that Render overwrites), removes the endpoint, and records Render's real behaviour here.

**This blocks PR B** (§11).

**Threat model of the secret.** Whoever has it can choose their own rate-limit bucket and get cookie mode. It doesn't let anyone act as a user. That's why one secret shared by production and same-repo previews is acceptable, and why a leak is a rotation chore, not an incident. **Fork previews would receive it** (preview secrets are available to preview Functions), so fork previews must be off (§7.8).

**Startup validation:** outside Development, `Proxy:SharedSecret` must be valid base64 of ≥ 32 bytes and must not equal the committed Development value. Development uses that committed value from `appsettings.Development.json` (not a secret; the dev proxy sends the same one). The `Testing` environment gets a key from `ApiFactory`.

### 4.11 CSRF defence (web mode)

The refresh cookie is sent automatically, so endpoints that read or set it need CSRF protection. Layers:

1. **`SameSite=Strict`**: blocks every cross-**site** request (another website). It doesn't block same-site, cross-origin pages, and our previews are same-site with production.
2. **Proxy `Origin` check** (§6.1): for any non-GET/HEAD request, `Origin` must equal the proxy's own origin exactly, otherwise 403 before contacting the API. `OPTIONS` gets 405, so a cross-origin page can never get a preflight approved for a custom header. Browsers send `Origin` on every non-GET/HEAD request, same-origin included.
3. **API check** on register, login, refresh, logout and logout-all in web mode (`AuthTransport.EnsureWebRequest`):
   - `X-FlowPilot-Client: web` is present. A custom header can't come from an HTML form, and a cross-origin `fetch` with it needs a preflight, which layer 2 refuses.
   - `Origin` is present and equals `ProxyOrigin` (set by the trusted proxy). Defence in depth if the proxy check is ever lost.
   - Any failure → **403** `{ "title": "Request rejected", "status": 403, "detail": "This request failed a browser security check." }`. The reason is logged at Information (`CsrfCheckFailed {Reason}`).
4. Login and register are included (login CSRF would sign a victim into the attacker's account).

Native mode has no cookies, so no CSRF check.

### 4.12 Rate limiting (built-in `Microsoft.AspNetCore.RateLimiting`)

| Policy          | Partition key                             | Algorithm      | Default                             | Applied to                                              |
| --------------- | ----------------------------------------- | -------------- | ----------------------------------- | ------------------------------------------------------- |
| `auth-login`    | client IP from §4.10 (IPv6: `/64` prefix) | sliding window | **10 / 5 min**, 5 segments, queue 0 | `POST /api/auth/login`                                  |
| `auth-register` | same                                      | fixed window   | **5 / 1 h**, queue 0                | `POST /api/auth/register`                               |
| `auth-session`  | same                                      | sliding window | **60 / 5 min**, 5 segments, queue 0 | `POST /api/auth/refresh`, `/logout` (one shared bucket) |

- `auth-session` sizing: each open tab refreshes at load and about every 14 minutes, so a household behind one NAT with several devices and some reload-spamming stays far below 60 per 5 minutes. Refresh tokens can't be brute-forced (256 bits), so this limit is about CPU and DB load, not guessing.
- Null IP → `"unknown"`. Limits come from `RateLimiting:{Login,Register,Session}:*` in `appsettings.json`; tests lower them.
- `OnRejected` writes 429 problem details (`title: "Too many attempts"`) with `Retry-After` in whole seconds, rounded up.
  - _Found in implementation (PR A task 14):_ only the fixed-window limiter (`auth-register`) puts `RetryAfter` on a rejected lease. .NET's sliding-window limiter gives nothing.
  - For `auth-login` and `auth-session` the API therefore sends the policy's **whole window** (300 s). It's an honest upper bound: by then every earlier attempt has slid out, so a client that waits it out always succeeds. The exact value isn't knowable from the lease.
  - The sign-in screen's "Try again in N minutes" (§6) keeps working.
- In-memory, single instance; counters reset on restart (revisit trigger: more than one instance).
- No CORS concern any more: production web is same-origin, so `Retry-After` is readable without `Access-Control-Expose-Headers`.

### 4.13 CORS

- Production web becomes same-origin through the proxy, and previews use their own proxy. **Production needs no CORS at all.**
- **PR A doesn't change CORS.** The live web (pre-PR C) still calls Render cross-origin for `/health/ready`. Removing the origins first would break it.
- **PR D** removes `Cors__AllowedOrigins__0/1` from `render.yaml` **and** from the Render dashboard (whether a Blueprint sync deletes removed variables is _unverified_). The policy code stays: with no configured origins it allows nothing (already tested). This is the **contract** half of expand/contract, applied to configuration.
- Development needs no CORS either, because the dev proxy (§6.2) makes local web same-origin too. Only if that fallback fails (§6.2) would Development get a credentialed CORS entry for `http://localhost:8081`, and only in `appsettings.Development.json`. **Never `AllowCredentials()` with a wildcard origin.**
- The revision-1 tightening (explicit headers and methods, exposed `Retry-After`, preflight max-age) is dropped: nothing in production uses CORS.

### 4.14 Configuration (`appsettings.json`, non-secret defaults)

```json
"Jwt": { "Issuer": "flowpilot-api", "Audience": "flowpilot-app", "AccessTokenMinutes": 15, "SigningKey": "" },
"RefreshTokens": { "IdleDays": 14, "AbsoluteDays": 90, "ReuseGraceSeconds": 30, "CleanupIntervalHours": 6 },
"Proxy": { "SharedSecret": "" },
"AuthCookie": { "Name": "__Host-fp_rt", "Secure": true },
"RateLimiting": {
  "Login": { "PermitLimit": 10, "WindowSeconds": 300, "SegmentsPerWindow": 5 },
  "Register": { "PermitLimit": 5, "WindowSeconds": 3600 },
  "Session": { "PermitLimit": 60, "WindowSeconds": 300, "SegmentsPerWindow": 5 }
}
```

- All bound with `AddOptions<T>().Bind(...).Validate(...).ValidateOnStart()`. Messages name the setting, never the value.
  - _Found in implementation:_ the build-time OpenAPI generator **does** start the host (in Production, with no secrets, locally and in CI), so `ValidateOnStart` would break `dotnet build`. `ValidateOnStart` is therefore skipped only while `BuildTimeDocumentGeneration.IsActive` (the entry assembly is `GetDocument.Insider`, the check ASP.NET Core documents for this). Every real run still fails fast.
  - `JwtOptions`: key valid base64 ≥ 32 bytes; issuer and audience not blank; `AccessTokenMinutes` 5–60.
  - `RefreshTokenOptions`: `IdleDays` 1–90; `AbsoluteDays` ≥ `IdleDays` and ≤ 365; `ReuseGraceSeconds` 0–120; `CleanupIntervalHours` 0–168 (0 disables the sweep; tests use it).
  - `ProxyOptions`: §4.10.
  - `AuthCookieOptions`: outside Development the name must start with `__Host-` **and** `Secure` must be true. Development may override both, only if browsers refuse `__Host-` on `http://localhost` (§6.2). A `__Host-` name with `Secure = false` is refused in every environment, because browsers silently drop that cookie.
- **Development only:** an empty signing key is replaced by a random per-process key with a warning (unchanged).
- **Generating secrets (human):** `openssl rand -base64 48`, or PowerShell `[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))`. Use a different value for each secret.
- **Locally:** optional `dotnet user-secrets init/set` for a stable signing key (unchanged; README).

### 4.15 Cleanup of expired refresh tokens

- **Options:**
  - (a) delete the user's expired rows on each sign-in: no background code, but abandoned accounts keep their rows forever;
  - (b) a small `BackgroundService`;
  - (c) a scheduled GitHub Actions job running SQL: needs a DB secret in a scheduled workflow;
  - (d) `pg_cron` on Neon: needs an always-on compute (burns CU-hours).
- **Recommendation: (b)** `RefreshTokenCleanupService` (Infrastructure): `PeriodicTimer` every `CleanupIntervalHours` (first run 5 minutes after start), `ExecuteDeleteAsync` on `ExpiresAt < now` in batches of 1,000 until a batch is short. Free, ~40 lines, bounded garbage.
  - It runs only while Render is awake, which means there's traffic and Neon is awake too. At worst it wakes Neon once per interval while Render idles before spinning down (seconds of compute).
  - Batching via `Take` inside `ExecuteDeleteAsync` was _unverified_ on Npgsql. **Verified (PR A task 15):** `Where(ExpiresAt < now).OrderBy(Id).Take(n).ExecuteDeleteAsync()` deletes in true batches against Postgres 17, so the raw-SQL fallback isn't needed.
  - _Structure as built:_ `RefreshTokenStore.DeleteExpiredBatchAsync` (via `IExpiredRefreshTokenDeleter`), then `RefreshTokenSweeper` (the batch loop and both logs; one cut-off time per sweep), then `RefreshTokenCleanupService` (the hosted loop, a fresh DI scope per sweep, `RefreshTokenSweepFailed` at Error on failure).
  - _Testing note:_ since .NET 10, `BackgroundService` starts `ExecuteAsync` on a background thread. Tests that drive the loop with a `FakeTimeProvider` must let it register its first delay before advancing the clock.
  - Errors are logged and the loop continues; a failed sweep never crashes the host.
  - **Every completed sweep logs** `RefreshTokenSweepCompleted {DeletedCount, Batches, ElapsedMs}` at Information. Elapsed time comes from `TimeProvider.GetTimestamp()`/`GetElapsedTime()`, so tests can control it. The log carries counts and timing only, never ids or hashes. It's the evidence for the `ExpiresAt` index revisit trigger (§3.3). A sweep that takes longer than 1 s also logs `RefreshTokenSweepSlow` at **Warning**, so crossing the trigger shows up without anyone reading Information logs. The threshold is a constant, not config.

### 4.16 OpenAPI and client regeneration

- A document transformer adds the `Bearer` scheme (`http`, `bearer`, `JWT`); an operation transformer adds it to endpoints with authorization metadata (`/api/me`, `/api/auth/logout-all`).
- Optional, for documentation only: an `apiKey`-in-cookie scheme `RefreshCookie` (`__Host-fp_rt`) on refresh and logout. openapi-typescript ignores security schemes.
- `dotnet build` rewrites `flowpilot.json`; `npm --prefix mobile run gen:api` rewrites `schema.d.ts`; both committed with each endpoint (drift checks). PR A ships `schema.d.ts` with no mobile code using it.

## 5. AI design

None. No Gemini calls, no `AiSuggestion`.

## 6. Frontend

### 6.1 The web proxy (Cloudflare Pages Function, PR B)

**How Pages deploys today** (checked in `ci.yml`, the runbook and phase0-deploy §7.2): Cloudflare Pages **Git integration**, root directory `mobile`, build command `npm run export:web`, output `dist`. CI never deploys Pages. Pages compiles a `functions/` directory at the project's **root directory** and deploys it with the site, so **`mobile/functions/` ships without any CI or `wrangler` change** (_unverified_ for root-directory projects: confirmed on the PR B preview by the build log listing compiled Functions and `/api/...` reaching Render).

**Files**

```text
mobile/
├─ functions/
│  ├─ api/[[path]].ts        # export const onRequest = (ctx) => proxyToApi(ctx.request, ctx.env)
│  └─ health/[[path]].ts     # same; health.ts calls /health/ready on the web origin
├─ edge/
│  ├─ proxy.ts               # the proxy logic: pure function over the Fetch API (Request → Response)
│  ├─ types.ts               # minimal hand-written PagesFunction/Env types (no @cloudflare/workers-types)
│  └─ __tests__/proxy.test.ts
└─ public/_routes.json       # { "version": 1, "include": ["/api/*", "/health/*"], "exclude": [] }
```

`edge/` sits outside `functions/` so Pages doesn't turn helper files into routes. `public/_routes.json` is copied to `dist/` by `expo export` and tells Pages to invoke the Function only for those paths, so static asset requests never count against the quota.

**Environment** (Pages → Settings → Variables and Secrets, **production and preview**): `API_ORIGIN` = `https://flowpilot-api-9e2u.onrender.com` (plain text), `PROXY_SHARED_SECRET` (type **Secret**). Changes apply to new deployments only (_unverified_; the runbook says to redeploy).

**`proxyToApi(request, env)`**

1. Missing `API_ORIGIN` or `PROXY_SHARED_SECRET` → 500 problem details `"Proxy not configured: <NAME>"`. Never forward without the secret.
2. `OPTIONS` → 405. Any non-GET/HEAD with `Origin !== new URL(request.url).origin` (missing included) → 403 problem details. Neither contacts the API.
3. Upstream URL: `API_ORIGIN` + the same pathname + search.
4. **Headers are allow-listed, not block-listed:** `accept`, `accept-language`, `content-type`, `authorization`, `origin`, `x-flowpilot-client`, `if-none-match`; plus `cookie` **only** for paths under `/api/auth/`. Everything else is dropped, including any client-sent `x-flowpilot-*`, `x-forwarded-*`, `forwarded`, `cf-*`.
5. Added: `x-flowpilot-proxy-secret`, `x-flowpilot-client-ip` (from `CF-Connecting-IP`; omitted if absent), `x-flowpilot-proxy-origin` (its own origin).
6. `fetch(upstream, { method, headers, body: request.body (non-GET/HEAD), redirect: "manual" })`.
7. Response: status and body passed through. Headers copied except `access-control-*` and hop-by-hop headers. Every `Set-Cookie` is preserved (`getSetCookie()`); no rewriting, because the API sets no `Domain`. Added: `Cache-Control: no-store` (if the API didn't set one) and `X-Content-Type-Options: nosniff` (`_headers` doesn't apply to Function responses).
8. Network error or exception → 502 problem details `{ "title": "Bad gateway", "status": 502 }`. Nothing about the error is echoed.

CPU per call is tiny (header copying; waiting on `fetch` isn't CPU time). Render's ~1 min cold start must fit inside whatever wall-clock limit a Worker subrequest has (_unverified_, §11).

**Free limits** (_unverified_, check the Cloudflare dashboard at setup): Pages Functions share the **Workers Free** quota, believed to be **100,000 requests/day** and **10 ms CPU per invocation**. Past the daily limit, Function requests fail with a Cloudflare error until the reset at 00:00 UTC. Static pages still load, and the app shows "Couldn't reach the server". Native is unaffected (direct to Render). No bill: there's no payment method. Expected use is hundreds of requests a day.

### 6.2 API base URL and local development

**Base-URL rules** (`src/lib/api/base-url.ts`, PR C):

| Platform        | Base URL                                                                                                                                                                                                 |
| --------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| web (all modes) | `""`: same origin, relative `/api/...` and `/health/...`. `EXPO_PUBLIC_API_URL` is **ignored** on web, so nobody can accidentally point the web straight at Render (cross-site cookie, broken on Safari) |
| iOS / Android   | `EXPO_PUBLIC_API_URL`, else the dev defaults (`10.0.2.2:5165` / `localhost:5165`), else **throw** in production builds (unchanged)                                                                       |

- `export:web` drops its `require-env EXPO_PUBLIC_API_URL` prefix (the variable no longer affects web). `scripts/require-env.mjs` stays for future native release builds.
- CI's `Web build check` loses its placeholder variable (PR C). The Pages variable `EXPO_PUBLIC_API_URL` is deleted in PR D.
- The proxy's missing-config 500 replaces the old build-time fail-fast on web. It's caught by the post-deploy smoke test (§7.9).

**Local development** (one rule: the web is same-origin locally too):

- `npm run web` serves on `http://localhost:8081`. The API runs on `http://localhost:5165`.
- `mobile/metro.config.js` adds a **dev-only** middleware via `config.server.enhanceMiddleware`. It forwards `/api/*` and `/health/*` to `FLOWPILOT_DEV_API_URL` (default `http://localhost:5165`) with the same header rules as §6.1, the Development proxy secret, `x-flowpilot-client-ip: 127.0.0.1` and `x-flowpilot-proxy-origin: http://localhost:8081`. It uses Node's built-in `fetch` (no dependency) and reuses `edge/proxy.ts` if Metro's config can load it; a ~40-line copy is acceptable because it's dev-only.
- Native in dev calls the API directly (body mode), as today.
- **Cookie on `http://localhost`:** Chrome and Firefox treat `localhost` as a secure context and accept `Secure` cookies there; whether they accept the `__Host-` prefix on plain-HTTP localhost is _unverified_, and Safari is known to be stricter. Fallback: `AuthCookie:Name = "fp_rt_dev"` and `Secure` off in `appsettings.Development.json` only (validation forbids both outside Development).
- If Expo CLI ignores `enhanceMiddleware` for the web dev server (_unverified_ on SDK 57), fallback: in Development only, CORS `"web"` allows `http://localhost:8081` **with credentials** (exact origin, no wildcard), the web dev build uses `http://localhost:5165` as its base with `credentials: "include"`, and the Development API treats requests with `X-FlowPilot-Client: web` from that exact origin as web mode. `localhost:8081` and `localhost:5165` are **same-site** (ports don't count), so `SameSite=Strict` cookies still flow. Rejected as the primary because it adds an environment branch inside security code.
- Optional fidelity check, not required: `npx wrangler pages dev dist` runs the real Function locally against an exported build. `wrangler` isn't added as a dependency.

### 6.3 Layout (PR C)

```
mobile/
├─ public/_headers                         # NEW CSP and security headers (§7.3)
├─ metro.config.js                         # EDIT dev proxy (§6.2)
├─ app/
│  ├─ _layout.tsx                          # EDIT providers, session bootstrap, splash/unreachable, Stack.Protected
│  ├─ index.tsx                            # DELETE (home moves to (app)/index.tsx)
│  ├─ (auth)/{_layout.tsx, login.tsx, register.tsx}
│  └─ (app)/{_layout.tsx, index.tsx}
└─ src/
   ├─ lib/auth/
   │  ├─ credential-store.ts               # interface + types
   │  ├─ credential-store.native.ts        # expo-secure-store: refresh token + its expiry
   │  ├─ credential-store.web.ts           # session hint only (localStorage), the cookie is the credential
   │  ├─ refresh.ts                        # refreshSession(): single-flight + Web Locks on web
   │  ├─ auth-channel.ts / .web.ts          # BroadcastChannel sign-out sync (web); no-op native
   │  └─ session-store.ts                  # Zustand, memory only: status, accessToken, expiry, notice, timers
   ├─ lib/api/
   │  ├─ base-url.ts                       # EDIT (§6.2)
   │  ├─ client.ts                         # EDIT middleware (§6.6)
   │  └─ problem.ts                        # NEW parse problem details
   └─ features/auth/
      ├─ api/{auth-keys.ts, use-login.ts, use-register.ts, use-me.ts, use-sign-out.ts, use-sign-out-everywhere.ts}
      ├─ schemas/{auth-rules.ts, login-schema.ts, register-schema.ts}
      ├─ components/{login-form.tsx, register-form.tsx, home-screen.tsx, cold-start-banner.tsx, session-splash.tsx}
      └─ __tests__/
```

### 6.4 Credential storage

The access token is **never persisted** on any platform: it lives in the Zustand store (no `persist` middleware) and dies with the JS runtime.

`credentialStore` (Metro picks `.native.ts` / `.web.ts`):

```ts
type SavedSession = { kind: "body"; refreshToken: string; expiresAtMs: number } | { kind: "cookie"; expiresAtMs: number };
load(): Promise<SavedSession | null>;
save(auth: AuthResponse): Promise<void>; // after login, register, refresh
clear(): Promise<void>;
```

- **Native:** `expo-secure-store`, key `flowpilot.refreshToken`, value JSON `{ refreshToken, expiresAtMs }` (~100 bytes). Option `keychainAccessible: WHEN_UNLOCKED_THIS_DEVICE_ONLY`, so it isn't migrated to another device through backups.
  - **Write order on refresh:** save the new token to secure-store **before** updating state. If the app dies between the server's rotation and the save, the next launch presents the rotated token: inside 30 s that's the grace path, later it's reuse detection and one sign-in. Accepted (§11).
- **Web:** no credential at all. `localStorage["flowpilot.sessionHint"] = expiresAtMs` (a number). It means "a refresh cookie probably exists until then" and lets startup skip a refresh call (and a cold-start wait) when there's certainly no session. It's set from `refreshTokenExpiresAt` and cleared on sign-out or a 401. A stale or missing hint only costs one wasted call or one sign-in. Guarded by `typeof window !== "undefined"` (static rendering in Node). **Flagged for approval** (§12), since it's the one thing the web writes to `localStorage`.
- Corrupt or missing fields → `load()` clears and returns `null`.

### 6.5 Session state machine (`session-store.ts`)

```
            ┌──────────────┐
  app start │ initializing │ read credentialStore (no network)
            └──────┬───────┘
     none / expired│            saved session
         ┌─────────┘            └─────────┐
         ▼                                ▼
   ┌───────────┐  401 (notice=expired)  ┌───────────┐ network/5xx/429 after wake window ┌─────────────┐
   │ signedOut │◄────────────────────── │ restoring │──────────────────────────────────►│ unreachable │
   └─────┬─────┘                        └─────┬─────┘◄─────────── Retry ────────────────└─────────────┘
         │ login/register OK                  │ 200
         ▼                                    ▼
   ┌──────────────────────────────────────────────┐
   │ signedIn { accessToken, accessExpiresAtMs }  │── refresh 401 / sign out / broadcast ──► signedOut
   └──────────────────────────────────────────────┘
```

- `status: "initializing" | "restoring" | "signedOut" | "signedIn" | "unreachable"`, plus `restoringSlow: boolean` (true after 5 s or after the first failed attempt) and `notice: "expired" | null`.
- **Startup (`bootstrap()`, once from the root layout effect):** load the saved session. None or `expiresAtMs` in the past → clear it, `signedOut` (no network call: the sign-in screen appears at once and its layout starts the server warm-up). Otherwise `restoring` → `refreshSession()`.
- **`restoring` retry policy:** network errors, timeouts, 5xx, 502 and 429 are retried with `SERVER_STATUS_POLICY` backoff inside its 90 s wake window. Per-attempt timeout 100 s. 401 → clear, `signedOut` with `notice = "expired"`. Window exhausted → `unreachable` (saved session **kept**; Retry re-enters `restoring`).
- **`signedIn`:** a timer refreshes at `accessExpiresAtMs − 60 s`. On native, `AppState → active` refreshes if less than 60 s remain (timers don't run while suspended).
- **Sign out (`signOut(reason?)`):** clear the store and the timer, `credentialStore.clear()`, `queryClient.clear()`, broadcast `signed-out` (web), then call `POST /api/auth/logout` **best effort** (2 s timeout; local sign-out never waits on the network). Native sends the refresh token in the body before deleting it from memory.
- **Sign out everywhere:** `POST /api/auth/logout-all` with the access token; on 204 or 401 → `signOut()` locally (skipping the logout call). On a network error, show an error and stay signed in (the user must know it didn't happen).
- **Cross-tab (web):** `BroadcastChannel("flowpilot-auth")`. Receiving `signed-out` → local `signOut()` without a server call. Unsupported browser → no sync; the other tab's next request fails at the `sid` check, then its refresh fails, and it signs out.
- The profile is server state (TanStack Query), never in Zustand.

### 6.6 Refresh single-flight and the API client

- **`refreshSession()`** (`src/lib/auth/refresh.ts`):
  - Module-level single-flight: concurrent callers in one JS runtime share one promise.
  - **Web:** the call runs inside `navigator.locks.request("flowpilot-refresh", …)` when available (Safari 15.4+, Chrome, Firefox). Tabs then refresh one after another, each sending the cookie the previous tab just received, so the normal multi-tab case never touches the grace window. Without Web Locks, the server's grace window absorbs the race.
  - Uses a bare `authClient` (`createClient` **without** the auth middleware) to avoid recursion. Web sends `X-FlowPilot-Client: web` and no body; native sends `{ refreshToken }`.
  - On 200: `credentialStore.save(...)` **first**, then update the store.
- **Rejected:** sharing one access token between tabs over BroadcastChannel. It spreads the token through another channel and needs leader election. Per-tab refresh is one call per tab every 14 minutes.
- **`apiClient` middleware (openapi-fetch):**
  - `onRequest`: `Authorization: Bearer <token>` when signed in. On web, every request also gets `X-FlowPilot-Client: web`. Fetch's default `credentials: "same-origin"` sends the cookie on web.
  - `onResponse`: a **401 on a request that carried a token**, not to `/api/auth/*` → `await refreshSession()` → on success, **retry the original request once** with the new token. Safe for non-idempotent calls, because a 401 from authentication means the endpoint never ran. Refresh 401 → `signOut("expired")`. Refresh network failure → return the original 401 as an error, **no** sign-out.
  - Whether openapi-fetch 0.17 lets `onResponse` return a replacement `Response`, and whether the request body can be replayed (clone in `onRequest`), is _unverified_. Fallback: a thin wrapper around `apiClient` calls with the same behaviour.
- `problem.ts` → `{ status, title, detail, fieldErrors, retryAfterSeconds? }`.
- `health.ts` is unchanged in code. Its `${apiBaseUrl}/health/ready` becomes the same-origin `/health/ready` on web, served by the proxy.

### 6.7 Routing and guards

- The root `_layout.tsx` renders `<SessionSplash />` while `initializing` or `restoring` ("Signing you in…", then "Waking up the server… The free server sleeps when idle. This can take up to a minute." when `restoringSlow`). `unreachable` renders "Can't reach the server" + **Retry**. Otherwise:
  - `<Stack.Protected guard={status === "signedIn"}>` around `(app)`
  - `<Stack.Protected guard={status === "signedOut"}>` around `(auth)`
- During static export the root renders the splash (no browser APIs in Node); the client then bootstraps. No flash of the wrong screen. `Stack.Protected` with static export is _unverified_ on SDK 57; fallback: `<Redirect>` in each group layout.
- `(auth)` initial route `login`; links between login and register.

### 6.8 Screens and states

Auth screens use `src/ui` primitives. If design foundation hasn't landed, PR C adds a minimal unstyled `TextField` (§11 risks).

**Forms** (unchanged): React Hook Form + zod mirroring the server rules from one `auth-rules.ts`; server field errors override client ones; `autoComplete`/`textContentType` for password managers; Enter submits; labelled inputs; announced errors.

**Mutations:** `useLogin`, `useRegister` → on success `queryClient.clear()`, `credentialStore.save`, store `signIn`, `setQueryData(authKeys.me(), user)`. No automatic retry (register isn't idempotent). Timeout 100 s. `authKeys = { all: ["auth"], me: () => [...all, "me"] }`.

**State table (login and register)**

| Situation                                 | What the user sees                                                                                                  |
| ----------------------------------------- | ------------------------------------------------------------------------------------------------------------------- |
| Idle                                      | form, submit enabled                                                                                                |
| Submitting                                | button busy ("Signing in…" / "Creating account…"), inputs disabled                                                  |
| Submitting > 5 s, or warm-up `waking`     | **"Waking up the server…"** (`ColdStartBanner`)                                                                     |
| Warm-up `unreachable` (before submitting) | "Can't reach the server" + Retry; submitting still allowed                                                          |
| 400                                       | messages under the fields                                                                                           |
| 409 (register)                            | under email + "Sign in instead" link                                                                                |
| 401 (login)                               | "Email or password is incorrect"                                                                                    |
| 403                                       | "Something went wrong on our side. Reload the page and try again." (proxy or CSRF misconfiguration; never expected) |
| 429                                       | "Too many attempts. Try again in N minutes."                                                                        |
| Network / timeout / 5xx / 502             | "Couldn't reach the server. Check your connection and try again."                                                   |
| `notice = "expired"`                      | "Your session has expired. Sign in again." (cleared on submit)                                                      |

**Server warm-up:** `(auth)/_layout.tsx` calls `useServerStatus()` once (single consumer). It isn't used during `restoring`; the refresh call itself wakes the server.

**Home (`(app)/index.tsx`):** `useMe()` with network/5xx retry (`SERVER_STATUS_POLICY`), never on 401. States: loading, waking, error + Retry, success "Signed in as {email}" + **Sign out** + **Sign out of all devices** (confirmation dialog: "This signs you out on every device, including this one.").

### 6.9 Web vs native

|                       | Web                                                   | iOS / Android                                                             |
| --------------------- | ----------------------------------------------------- | ------------------------------------------------------------------------- |
| Access token          | memory                                                | memory                                                                    |
| Refresh token         | `__Host-fp_rt` httpOnly cookie (script never sees it) | `expo-secure-store`, `WHEN_UNLOCKED_THIS_DEVICE_ONLY`                     |
| `localStorage`        | `flowpilot.sessionHint` only (an expiry number)       | n/a                                                                       |
| API path              | same origin `/api` → Pages Function → Render          | direct to Render (`EXPO_PUBLIC_API_URL`)                                  |
| CORS / preflights     | none                                                  | n/a                                                                       |
| Multi-context refresh | single-flight + Web Locks; server grace window        | single-flight; server grace window                                        |
| Sign-out sync         | BroadcastChannel                                      | n/a (one runtime)                                                         |
| Static rendering      | splash during export; storage only in effects         | n/a                                                                       |
| Background expiry     | timer                                                 | timer + `AppState → active` check                                         |
| Security headers      | `public/_headers` CSP (§7.3)                          | n/a                                                                       |
| Reinstall             | n/a                                                   | iOS Keychain may keep the refresh token; it's still validated and expires |

## 7. Security & privacy

### 7.1 User scoping and `ICurrentUser`

- `ICurrentUser` (Application): `Guid? UserId`, `Guid RequiredUserId` (throws when anonymous: a missing authorization requirement becomes a 500, never another user's data), `Guid? SessionId`.
- `HttpCurrentUser` (Api) parses `sub` and `sid`.
- No user-owned data tables yet. `/api/me` scopes explicitly. The EF global query filter (`IUserOwned` + `ICurrentUser` in `AppDbContext`) arrives with the first user-owned entity.
- Every refresh-token query is keyed by token hash, family or `UserId` taken from a verified credential, never from client input such as a user id.
- JWT claims: `sub`, `sid`, `sst`, `jti`, `iat`, `exp`, `iss`, `aud`. None is PII. `sid` is a random UUID; `sst` is a truncated hash.

### 7.2 Input limits

| Input                          | Limit                                                                                                                                                                                                                                 |
| ------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| email                          | ≤ 254 after trimming; column 256                                                                                                                                                                                                      |
| password                       | ≤ 128; not trimmed                                                                                                                                                                                                                    |
| `refreshToken` (body)          | ≤ 128 chars (400 above); must decode to 32 bytes (401 otherwise, no DB call)                                                                                                                                                          |
| `X-FlowPilot-Client-IP`        | one IP address, parsed with `IPAddress.TryParse`; anything else is ignored                                                                                                                                                            |
| request body on auth endpoints | 4 KB via request-size metadata. **Verified (PR A task 10):** Kestrel honours it on minimal APIs (413). The in-memory `TestServer` doesn't enforce size limits, so that test runs on real Kestrel (`WebApplicationFactory.UseKestrel`) |
| headers                        | Kestrel defaults                                                                                                                                                                                                                      |

### 7.3 Token handling, logging and the XSS surface

- Never log passwords, access or refresh tokens, token hashes, the `Authorization` or `Cookie` header, `Set-Cookie` values or the proxy secret. No HTTP logging middleware. The client-context middleware removes the secret header before anything else runs.
- Log events use ids only: `UserRegistered {UserId}`, `LoginFailed`, `UserLockedOut {UserId}`, `SessionRevoked {UserId, FamilyId, Reason}`, `RefreshTokenReuseDetected {UserId, FamilyId}` (Warning), `RefreshTokenGraceReuse {UserId, FamilyId}`, `ProxySecretMismatch`, `ProxyClientIpMissing`, `CsrfCheckFailed {Reason}`. No IP addresses in logs.
- HTTPS everywhere in production (Pages and Render TLS).
- **XSS is reduced, not removed.** Injected script can't read the refresh token (httpOnly), so it can't take a durable session away. It can still use the in-memory access token, or call `/api/auth/refresh` itself through the same origin, **while the page is open**. Hence, still mandatory:
  - **`mobile/public/_headers`** (static assets; Function responses set their own headers, §6.1):
    - `Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; font-src 'self' data:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'`
    - `X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin`
    - `connect-src 'self'` now: the API is same-origin. There's no Render URL in `_headers` any more.
    - `style-src 'unsafe-inline'` because react-native-web injects styles at runtime.
    - **Risk:** inline `<script>` blocks from Expo's static export would break under `script-src 'self'`. Verified on the PR C preview: hashes if stable, otherwise `'unsafe-inline'` for scripts, recorded with the reason.
  - ESLint `react/no-danger: error`. No third-party scripts or analytics.

### 7.4 Revocation: what kills what, and how fast

| Event                                 | Access tokens                                              | Refresh tokens           | Mechanism                                                                                                                               |
| ------------------------------------- | ---------------------------------------------------------- | ------------------------ | --------------------------------------------------------------------------------------------------------------------------------------- |
| Sign out (one device)                 | that session's: **next request**                           | that family: immediately | family revoked → `sid` check fails                                                                                                      |
| Sign out everywhere                   | all of the user's: **next request**                        | all: immediately         | stamp bumped (+ rows revoked)                                                                                                           |
| Reuse of a rotated token (> 30 s)     | that session's: next request                               | that family: immediately | family revoked                                                                                                                          |
| Account deletion (later issue)        | all: next request                                          | all: deleted             | user row gone; FK cascade                                                                                                               |
| Password change / reset (later issue) | all: next request                                          | all: immediately         | Identity bumps the stamp; `StampHash` no longer matches                                                                                 |
| Emergency: sign everyone out          | all users: next request                                    | all: immediately         | SQL in the runbook: `UPDATE "AspNetUsers" SET "SecurityStamp" = gen_random_uuid()::text, "ConcurrencyStamp" = gen_random_uuid()::text;` |
| Signing key leaked or rotated         | all fail signature → clients refresh and retry (invisible) | unaffected               | new `Jwt__SigningKey` on Render, redeploy                                                                                               |
| Proxy secret leaked                   | unaffected                                                 | unaffected               | rotate both sides (runbook); impact is only rate-limit evasion                                                                          |

### 7.5 How the design supports account deletion (later issue)

The later issue needs only:

1. `DELETE /api/me` (Bearer, password re-confirmation) → `UserManager.DeleteAsync(user)`.
2. The FK cascade removes `RefreshTokens` and the Identity child rows. Future user-owned tables must also cascade from `AspNetUsers` (FK without a navigation property, configured in Infrastructure) or be deleted by the handler: **that issue decides**.
3. Every outstanding access token fails the session check on its next request (user missing). Every refresh token is gone, so other devices sign out at their next refresh.
4. The deleting device gets its cookie cleared (web) and drops its secure-store entry (native) through the normal `signOut()`.

No new tables, columns or token logic.

### 7.6 Account enumeration

- Sign-in reveals nothing in its status or body (same 401, lockout hidden). The dummy hash equalises the expensive part of the timing. _Known residual (PR A review):_ a wrong password for a real account also writes `AccessFailedCount` (one more database round trip), so with many samples an existing account is measurably slower. Accepted: register's 409 already reveals the same fact, and both are rate limited.
- Refresh and logout reveal nothing (same 401 for every cause; logout always 204).
- Register reveals a taken email (409), which is unavoidable without email confirmation. Capped by 5/h/IP.

### 7.7 The proxy: what it can and can't do

- It holds `PROXY_SHARED_SECRET` and sees all web traffic in plain text (as Cloudflare's edge already did for Pages). It never stores anything.
- It can't be used to reach anything except `API_ORIGIN` (the upstream is fixed config; the path is appended to it).
- Its `Origin` check and `OPTIONS` refusal are the main CSRF barrier against same-site previews (§4.11).
- If it's misconfigured, it fails closed (500, or the API's 403), never into body mode.

### 7.8 Previews and forks (re-evaluated with the proxy)

- Each preview origin (`<hash>.flowpilot-64c.pages.dev`, branch aliases) runs its **own** copy of the Function, calls the **production** API and gets its own **host-only** cookie. Preview and production sessions are never shared.
- Previews are **same-site** with production. `SameSite=Strict` doesn't separate them; the `__Host-` prefix (no cookie tossing) and the exact `Origin` checks (proxy + API) do.
- **Fork-PR previews: must be off before PR B merges** (was "turn off if built"; now a blocker). Reasons:
  1. A fork's Function code would receive `PROXY_SHARED_SECRET` (preview secrets) and could exfiltrate it.
  2. It could serve a phishing sign-in form on our suffix that really works.
- Same-repo branch previews stay (only the owner pushes branches). They share the production secret, which is acceptable given its small blast radius (§4.10).
- The `*.flowpilot-64c.pages.dev` CORS wildcard is removed in PR D (previews no longer need cross-origin access).

### 7.9 Delivery checks (human-run; PR A's steps are in `docs/runbooks/auth.md`, linked from `deploy.md`)

**Before merging PR A**

1. Generate two different values (§4.14). In the Render dashboard (Environment) add `Jwt__SigningKey` and `Proxy__SharedSecret`. `render.yaml` gets both as `sync: false` (Render only prompts for `sync: false` at Blueprint creation, so for this existing service they're added in the dashboard).

**After PR A deploys**

2. The pipeline applies `InitialAuth` → deploy → version and readiness verified (unchanged).
3. **Privilege check** (Neon SQL editor):

   ```sql
   SELECT table_name, string_agg(privilege_type, ',' ORDER BY privilege_type)
   FROM information_schema.role_table_grants
   WHERE grantee = 'flowpilot_app' AND (table_name LIKE 'AspNet%' OR table_name = 'RefreshTokens')
   GROUP BY table_name;
   ```

   Expect five rows, each `DELETE,INSERT,SELECT,UPDATE`.

4. **Native-mode smoke test** (PowerShell, direct to Render): register a throwaway account → `refreshToken` in the body, no `Set-Cookie`; `/api/me` with the access token → 200; refresh → new tokens; refresh again with the **old** token after 30 s → 401, and the new token is now 401 too (reuse detection); logout-all → the access token is 401. Then delete the user as the owner: `DELETE FROM "AspNetUsers" WHERE "NormalizedEmail" = upper('<email>');` (cascades remove its refresh tokens).
5. **Direct client-IP check:** 11 sign-ins within 5 minutes from one network → 429 on the 11th. From a phone hotspot straight away → 401/200, not 429. If both are limited, all native users share a bucket: **stop** and fix forwarded headers before PR B.
6. **Spoofing check:** 11 sign-ins direct to Render with `-Headers @{ "X-FlowPilot-Client-IP" = "198.51.100.<n>" }` (a different value each time) → still 429 on the 11th. Repeat with `X-FlowPilot-Proxy-Secret: wrong` → same, and Render's log shows `ProxySecretMismatch`.
7. A direct request with `X-FlowPilot-Client: web` to `/api/auth/login` → 403.

**Before merging PR B**

8. Cloudflare Pages: **fork-PR previews off** (Settings → Builds → preview branch control). Variables for **production and preview**: `API_ORIGIN` (text), `PROXY_SHARED_SECRET` (Secret, same value as Render).
9. On the **PR B preview** (`https://<hash>.flowpilot-64c.pages.dev`):
   - the build log lists the compiled Functions; `GET /health/ready` through the preview → `Healthy`;
   - `POST /api/auth/login` with `Origin` = the preview origin and `X-FlowPilot-Client: web` → 200, `refreshToken: null`, and `Set-Cookie: __Host-fp_rt=…; Path=/; Secure; HttpOnly; SameSite=Strict` with no `Domain`;
   - refresh with that cookie → 200 and a new cookie; logout → 204 and a clearing cookie;
   - `Origin: https://evil.example` → 403 from the proxy; `OPTIONS` → 405;
   - client-IP check through the proxy: 11 sign-ins from one network → 429; from the hotspot → not 429 (the proxy forwards real IPs);
   - a cold start through the proxy (after 15 min idle) completes and isn't cut off by a Cloudflare timeout;
   - a request to `/` doesn't show up in the Functions request metrics (`_routes.json` honoured).

**After PR C deploys**: the manual checks in §8.5 on production, then PR D.

**After PR D deploys**: a preflight from `https://flowpilot-64c.pages.dev` straight to Render gets no `Access-Control-Allow-Origin`; production web still works. Delete `EXPO_PUBLIC_API_URL` from Pages.

### 7.10 Data sent to Gemini

None.

### 7.11 Cost

All $0, nothing to pay for:

- New packages are MIT or Apache-2.0. Rate limiting, Web Locks, BroadcastChannel and the Fetch API are built in.
- **Pages Functions** run under the Workers Free quota (§6.1). Exceeding it means web errors until the daily reset, never a bill (no payment method).
- **Neon:** one extra PK lookup per authenticated request, plus an insert and an update per refresh (one per device every ~14 active minutes). Negligible storage (§3.3).
- **Render:** same bandwidth as before; refresh adds small responses.
- **CPU watch:** PBKDF2 on register and login only (refresh uses SHA-256). Measured in the smoke test; if logins take > 2 s warm, discuss with the human; don't lower the iteration count silently.

## 8. Testing plan

### 8.1 Backend unit (`FlowPilot.UnitTests`, no I/O, hand-written fakes)

- **Validators:** `RegisterValidator`, `LoginValidator` (as revision 1); `RefreshTokenRequestValidator` (missing, 129 chars).
- **`EmailNotInPasswordValidator`, `AppIdentityErrorDescriber`:** as revision 1.
- **Options validation:** `JwtOptions` (missing, non-base64, 31/32 bytes, minutes 4/61); `RefreshTokenOptions` (absolute < idle, grace 121, negative interval); `ProxyOptions` (missing, short, equal to the Development value outside Development). Messages name the setting and never contain the value.
- **`RefreshTokenFactory`:** 32 random bytes → 43-char base64url; hash is SHA-256 of the decoded bytes; two calls differ; a non-decodable or 31-byte token is rejected before any lookup.
- **`StampHasher`:** 16 bytes, deterministic, different stamps differ; `sst` round-trips.
- **`JwtAccessTokenIssuer`** (`FakeTimeProvider`): validates with the Api parameters; claims exactly `sub/sid/sst/jti/iat/exp/iss/aud`; `exp = now + 15 min`; `alg = HS256`.
- **Expiry rule:** `ExpiresAt = min(now + idle, FamilyExpiresAt)` at sign-in, mid-life and near the absolute cap.
- **`RefreshSessionHandler` with a fake store:** active → rotate; CAS lost → grace path; rotated inside grace with an active family → sibling; rotated inside grace with a revoked family → 401; rotated outside grace → family revoked + 401; `Logout`-revoked → 401 without further revocation; stamp mismatch → 401; expired → 401.
- **`AuthTransport`:** mode table of §4.1 (proxied → cookie, direct → body, direct + web header → reject); CSRF rules (missing header, missing Origin, Origin ≠ ProxyOrigin).
- **`ClientContext` resolution:** correct secret + IP; correct secret + garbage IP → null; wrong secret ignores headers; constant-time compare called with equal-length digests; IPv6 `/64` partition key.
- **`RegisterHandler`, `LoginHandler`, `GetCurrentUserHandler`:** as revision 1, plus: login issues a new family each time.

### 8.2 Architecture

- Existing rules stay green. `ICurrentUser`, `IIdentityService`, `ISessionValidator`, `IRefreshTokenStore` are plain interfaces in Application.
- Endpoint classes don't reference `FlowPilot.Infrastructure.Identity` types (drop with a recorded reason if NetArchTest can't express it).

### 8.3 Backend integration (`[Trait("Category","Integration")]`, Testcontainers)

Fixture: `PostgresFixture` migrates once. `ApiFactory` adds default `Jwt:SigningKey`, `Proxy:SharedSecret`, `RefreshTokens:CleanupIntervalHours = 0`, accepts overrides, and can use a `FakeTimeProvider`. Helpers: `WebRequest()` (adds the proxy secret, a client IP, `X-FlowPilot-Proxy-Origin`, `Origin`, `X-FlowPilot-Client: web` and keeps a cookie jar) and `NativeRequest()`.

- **Schema:** migrations apply; no pending changes; unique `EmailIndex`, `UserNameIndex`, `TokenHash`; the partial `FamilyId` index exists with its filter; the check constraints exist; deleting a user cascades to `RefreshTokens`.
- **Register / login:** revision-1 cases (201 + `Location`, all failed rules, 409 incl. the concurrent race, generic 401 incl. lockout, exact JSON property names), plus:
  - native: `refreshToken` present (43 chars), no `Set-Cookie`;
  - web: `refreshToken` null; `Set-Cookie` has `__Host-fp_rt`, `Path=/`, `Secure`, `HttpOnly`, `SameSite=Strict`, a positive `Max-Age`, **no** `Domain`;
  - the DB holds the hash, never the raw token;
  - web login with an existing valid cookie revokes the old family (`Replaced`).
- **Refresh:**
  - rotation: new token works, old row `Rotated` with `ReplacedById` set;
  - **reuse after grace** (advance time 31 s): 401, every row in the family revoked `ReuseDetected`, the successor gets 401, an access token with that `sid` gets 401 on `/api/me`;
  - **reuse inside grace** (advance 10 s): 200, family intact, the first successor still works;
  - **concurrency:** 5 parallel refreshes with the same token (`Task.WhenAll`), native and web → all 200, no row `ReuseDetected`;
  - idle expiry (advance 14 d + 1 s) → 401; absolute cap: keep refreshing every 13 days until day 90 → the last successor's `ExpiresAt` equals `FamilyExpiresAt`, then 401;
  - stamp change (via `UserManager`) → refresh 401;
  - web mode reads only the cookie (a body token is ignored); native mode ignores a cookie;
  - unknown token, malformed token → identical 401 body; 401 in web mode clears the cookie.
- **Logout / logout-all:**
  - logout → 204, family revoked, that session's access token 401 on `/api/me` **immediately**, another device's session still works;
  - unknown token → 204; repeated logout → 204;
  - logout-all → 204, all families revoked, stamp changed, access tokens from two sessions both 401, refresh tokens 401;
  - logout-all without a token → 401.
- **Deletion-style revocation:** delete the user row through the DbContext → its access token 401, refresh 401, rows gone.
- **`/api/me`:** 200 with exactly three fields; two users each see only themselves; the 401 matrix of §1 including missing `sid`/`sst`, wrong `sst`, revoked session, deleted user; `WWW-Authenticate` without `error_description`.
- **CSRF (web mode):** missing `X-FlowPilot-Client` → 403; missing `Origin` → 403; `Origin` ≠ `X-FlowPilot-Proxy-Origin` → 403; in each case no row changed. Direct request with `X-FlowPilot-Client: web` → 403.
- **Proxy-secret IP trust:**
  - correct secret, `X-FlowPilot-Client-IP` A then B → separate buckets (A hits 429, B doesn't);
  - wrong secret, varying `X-FlowPilot-Client-IP` → one shared bucket (by `X-Forwarded-For`), and `ProxySecretMismatch` logged;
  - no secret + `X-FlowPilot-Client-IP` → ignored;
  - the secret header is not visible to a test endpoint after the middleware (removed).
- **Rate limiting:** login, register and session limits → 429 + `Retry-After`; IPv6 same `/64` shares a bucket.
- **Endpoint guard:** every `/api/**` endpoint requires authorization except the four allowlisted.
- **Startup:** Production without signing key or proxy secret → throws naming it; short values throw; the Development proxy value in Production throws; Development without a signing key starts.
- **Cleanup:** seed expired and live rows; run `DeleteExpiredAsync(now, batchSize: 2)` → only expired rows gone, across several batches. `RefreshTokenSweepCompleted` is logged with the right `DeletedCount` and `Batches`, and contains no ids or hashes.
- **Log safety:** capture logs across register, login, refresh (incl. reuse), logout, logout-all, `/api/me` and a wrong-secret request; assert no captured message or exception contains the password, any access or refresh token, its base64 hash, `Bearer `, `__Host-fp_rt=` or the proxy secret.
- **Existing** health, version, forwarded-headers, CORS and error-handling tests stay green.

### 8.4 Proxy (`mobile/edge/__tests__/proxy.test.ts`, Jest with `@jest-environment node`, `fetch` mocked)

- Forwards method, path, query and body to `API_ORIGIN`; `redirect: "manual"`.
- Adds the secret, `x-flowpilot-client-ip` from `CF-Connecting-IP`, `x-flowpilot-proxy-origin`.
- Drops client-sent `x-flowpilot-proxy-secret`, `x-flowpilot-client-ip`, `x-forwarded-for`, `forwarded`, `cf-*`, and unknown headers.
- `Cookie` forwarded to `/api/auth/refresh` and `/api/auth/login`, **not** to `/api/me` or `/health/ready`.
- POST with a foreign or missing `Origin` → 403 and `fetch` never called; GET with a foreign Origin passes; `OPTIONS` → 405.
- Missing `API_ORIGIN` or secret → 500 naming it, `fetch` never called.
- Upstream throws → 502 problem; nothing from the error in the body.
- Two `Set-Cookie` headers survive; `access-control-*` stripped; `Cache-Control: no-store` and `nosniff` added.

### 8.5 Mobile (Jest + RNTL; network mocked at `src/lib/api`; fake timers)

- **`base-url`:** web → `""` whatever `EXPO_PUBLIC_API_URL` says; native rules unchanged (dev defaults, production throw).
- **`credential-store.native`** (secure-store mocked): round trip; corrupt JSON → null + cleared; `WHEN_UNLOCKED_THIS_DEVICE_ONLY` passed.
- **`credential-store.web`:** saves only the hint number; never writes a token anywhere (assert `localStorage` keys and values after a full sign-in flow); no `window` → null, no throw.
- **`refresh`:** two concurrent callers → one network call; uses `navigator.locks.request` when present and works without it; saves credentials before updating the store (order asserted).
- **`session-store`:**
  - bootstrap: none → `signedOut` without a network call; expired hint → `signedOut` without a call; saved → `restoring` → 200 → `signedIn`; 401 → `signedOut` + `expired` + cleared;
  - network failures for the whole wake window → `unreachable`, saved session kept; Retry → `restoring`;
  - `restoringSlow` after 5 s;
  - proactive refresh at expiry − 60 s;
  - native `AppState → active` with < 60 s left → refresh;
  - sign out clears everything, posts `signed-out`, calls logout without awaiting it; a received `signed-out` signs out without calling logout.
- **API middleware:** adds `Authorization`; web adds `X-FlowPilot-Client`; 401 → one refresh → original retried once with the new token; two parallel 401s → one refresh; refresh 401 → `signOut("expired")`; refresh network error → no sign-out; a 401 from `/api/auth/login` → no refresh.
- **`problem.ts`:** 400, 401, 403, 409, 429 + `Retry-After`, non-JSON bodies.
- **Routing** (`renderRouter`): splash while initializing/restoring (no sign-in flash); `unreachable` screen; guards as revision 1.
- **Screens:** login, register and home cases as revision 1, plus 403 message, "Sign out of all devices" (confirmation → `logout-all` → sign-in), and its network-error message.
- **Manual (recorded in PR C):**
  - web (Chrome **and** Safari/iOS Safari): sign in, reload, close and reopen the browser → still signed in; DevTools shows `__Host-fp_rt` as HttpOnly/Secure/Strict and `document.cookie` doesn't include it; `localStorage` has only the hint;
  - two tabs: reload both at once → both signed in; sign out in one → the other shows sign-in;
  - sign out of all devices on web → the Android app shows sign-in at its next request;
  - Android emulator / Expo Go: kill and relaunch → signed in; iPhone via Expo Go if available, otherwise "not verified";
  - cold start after > 15 min idle on web and native → "Waking up the server…" → home;
  - CSP: no violations in the console.

## 9. Task breakdown

Conventional Commits, no Claude signature. The human runs every `dotnet ef`, `git`-write, Docker, install and dashboard step (hands-on rule).

### PR A — branch `feat/auth-backend`

0. **Gate:** the human approves the backend packages (§11).
1. [backend] Application: `Result<T>` with error kinds (Validation, Conflict, Unauthorized, Forbidden); `ICurrentUser`, `IIdentityService`, `IAccessTokenIssuer`, `ISessionValidator`, `IRefreshTokenStore`; FluentValidation. Unit tests. → `feat(backend): auth abstractions in application`
2. [backend] Infrastructure: `ApplicationUser`, `AppDbContext : IdentityUserContext<…>`, `ApplicationUserConfiguration`, Identity options, `AppIdentityErrorDescriber`, `EmailNotInPasswordValidator`, `IdentityService`. Unit tests. → `feat(backend): identity user store`
3. [backend] `RefreshToken` entity + `RefreshTokenConfiguration` (indexes, partial index, check constraints, cascade). → `feat(backend): refresh token persistence model`
4. [backend] **Human runs** `dotnet ef migrations add InitialAuth …`; commit it. `PostgresFixture` migrates. Schema tests. → `feat(backend): initial auth migration`
5. [backend] `JwtOptions`, `RefreshTokenOptions`, validation, Development ephemeral key; `JwtAccessTokenIssuer` (`sid`, `sst`); `RefreshTokenFactory`, `StampHasher`; `appsettings.json` placeholders. Unit tests. → `feat(backend): token issuing primitives`
6. [backend] Api: `ProxyOptions` + `ClientContextMiddleware` + `IClientContextFeature`; `appsettings.Development.json` dev proxy value. Unit + integration tests (secret, IP rules, header removal). → `feat(backend): trust the web proxy for client context`
7. [backend] Api: JwtBearer setup + `OnTokenValidated` session check (`SessionValidator` in Infrastructure), `HttpCurrentUser`, `/api` group, `GET /api/me`, OpenAPI bearer transformers, regenerated `flowpilot.json` and `schema.d.ts`. Tests: `/api/me` 401 matrix, startup fail-fast, endpoint guard. → `feat(backend): jwt authentication with per-request session check`
8. [backend] Api: `AuthTransport` (mode selection, `RefreshCookie` writer, CSRF checks) + `AuthCookieOptions`. Unit tests. → `feat(backend): cookie and body transport for refresh tokens`
9. [backend] `RefreshTokenStore` (create family, CAS rotate, sibling, revoke family, revoke user). Integration tests against Postgres. → `feat(backend): refresh token store`
10. [backend] Register endpoint (+ first family), contracts, regenerated OpenAPI + client. Tests. → `feat(backend): register endpoint`
11. [backend] Login endpoint (+ `Replaced` revocation in web mode). Tests incl. lockout. → `feat(backend): login endpoint`
12. [backend] Refresh endpoint + `RefreshSessionHandler`. Tests: rotation, reuse, grace, concurrency, expiry, stamp, web/native. → `feat(backend): refresh endpoint with rotation and reuse detection`
13. [backend] Logout + logout-all. Tests incl. immediate access-token revocation and deletion-style revocation. → `feat(backend): sign out and sign out everywhere`
14. [backend] Rate limiter policies (`auth-login`, `auth-register`, `auth-session`) partitioned by client context; 429 problem details. Tests. → `feat(backend): rate limit auth endpoints`
15. [backend] `RefreshTokenCleanupService` + test (including the `RefreshTokenSweepCompleted` and `RefreshTokenSweepSlow` logs, §4.15). → `feat(backend): sweep expired refresh tokens`
16. [backend] Log-safety integration test (+ fixes). → `test(backend): no credentials in logs`
17. [infra] `render.yaml`: `Jwt__SigningKey` and `Proxy__SharedSecret` with `sync: false`. → `chore(deploy): declare auth secrets`
18. [docs] Runbook: generating and setting both secrets before merge, rotating them (signing key: invisible; proxy secret: Render first, then Pages + redeploy, expect minutes of web 403/429), emergency sign-out SQL, privilege check, native smoke test, client-IP and spoofing checks, deleting a test user. README "Run locally". `backend/CLAUDE.md` (`/api` group, per-endpoint `AllowAnonymous`, `ICurrentUser`, client context, never log credentials). → `docs: auth operations and local setup`

Then: `test-engineer` → `code-reviewer` → fixes → walkthrough → the human sets both secrets on Render → pushes, opens the PR → CI green → merge → §7.9 steps 2–7 together.

### PR B — branch `feat/auth-proxy` (after PR A is verified in production)

0. **Gate:** the human turns fork previews off and sets `API_ORIGIN` and `PROXY_SHARED_SECRET` in Pages (production and preview), §7.9 step 8.
1. [mobile] `edge/proxy.ts`, `edge/types.ts` + tests (node environment). Jest/tsconfig/ESLint picks up `edge/` and `functions/` (adjust config if needed). → `feat(mobile): same-origin api proxy logic`
2. [mobile] `functions/api/[[path]].ts`, `functions/health/[[path]].ts`, `public/_routes.json`. → `feat(mobile): pages functions for the api proxy`
3. [docs] Runbook: Pages Functions variables and secrets, fork previews, preview verification (§7.9 step 9), quota check, proxy-secret rotation. phase0-deploy cross-reference. → `docs: web proxy operations`

Then: reviews → the human pushes → **verify on the PR preview** (§7.9 step 9) → merge → repeat the cookie and IP checks on production. The live app is unchanged (it still calls Render directly), so this merge is invisible to users.

### PR C — branch `feat/auth-mobile` (after PR B is verified in production)

0. **Gate:** the human approves the mobile packages and runs `npx expo install expo-secure-store` and `npm i zustand react-hook-form @hookform/resolvers zod`.
1. [mobile] Commit the dependency changes. → `chore(mobile): add auth dependencies`
2. [mobile] `base-url` rules (web `""`), `export:web` without the env check, CI `Web build check` without the placeholder, tests. → `feat(mobile): same-origin api base url on web`
3. [mobile] Metro dev proxy (§6.2); README "Run locally" web section. → `feat(mobile): dev server api proxy`
4. [mobile] `credential-store` (`.native`/`.web`) + tests. → `feat(mobile): credential storage`
5. [mobile] `refresh.ts` (single-flight, Web Locks), `auth-channel`, `session-store` (state machine, timers, AppState) + tests. → `feat(mobile): session state machine`
6. [mobile] `apiClient` middleware (auth header, web client header, 401 → refresh → retry) + `problem.ts` + tests. → `feat(mobile): authenticated api client`
7. [mobile] Route groups and guards, `SessionSplash`, unreachable screen, `(auth)/_layout` warm-up + `ColdStartBanner`, `(app)` home with `useMe`; delete `app/index.tsx`; adapt server-status tests. → `feat(mobile): auth route groups and session bootstrap`
8. [mobile] Minimal `TextField` **only if** design foundation hasn't landed. → `feat(mobile): text field primitive`
9. [mobile] Login screen + tests. → `feat(mobile): sign in screen`
10. [mobile] Register screen + tests. → `feat(mobile): register screen`
11. [mobile] Sign out + sign out of all devices on home + tests. → `feat(mobile): sign out and sign out everywhere`
12. [mobile] `public/_headers` + ESLint `react/no-danger`; verify on the preview. → `feat(mobile): web security headers`
13. [docs] `mobile/CLAUDE.md` (`src/lib/auth`, memory-only access token, base-URL rule, `edge/` + `functions/`); this spec's implementation notes. → `docs: mobile auth notes`

Then: `test-engineer` → `code-reviewer` → manual checks on the preview (§8.5) → the human pushes, opens and merges → production check.

### PR D — branch `chore/cors-contract` (after PR C is verified in production)

1. [infra] Remove `Cors__AllowedOrigins__0/1` from `render.yaml`; the human deletes them in the Render dashboard too. → `chore(deploy): drop production cors origins`
2. [docs] Runbook and phase0-deploy notes: CORS no longer used in production; delete Pages `EXPO_PUBLIC_API_URL`. → `docs: web is same-origin`

## 10. Decisions on the open questions

### Q1. Token storage, web vs native

- **Decision:** memory-only access token everywhere. Web refresh token in the `__Host-fp_rt` httpOnly cookie through the same-origin proxy. Native refresh token in `expo-secure-store`.
- **Rejected:**
  - `localStorage`: the human's reason (any script can read and exfiltrate it);
  - `sessionStorage` or memory only: fails "survives restart";
  - a cookie set directly by Render: third-party, blocked by Safari/iOS;
  - a custom domain: costs money;
  - a KV-backed BFF: more edge code and free-tier write limits for little gain;
  - AsyncStorage on native: plain text.

### Q2. Access-token lifetime and refresh tokens

- **Decision:** 15 min access, rotating refresh tokens, 14 d idle / 90 d absolute, reuse detection.
- **Rejected:**
  - 24 h without refresh (no revocation; the human rejected it);
  - 5 min access (more refresh traffic and quota for no gain, because the per-request check already revokes instantly);
  - no absolute cap (a quietly refreshed stolen family would live forever).

### Q3. Duplicate email → 409. Unchanged

Sign-in, refresh and logout stay enumeration-resistant.

### Q4. Password policy

Unchanged: min 12, max 128, ≥ 4 unique, no email, no composition rules (or min 15).

### Q5. Rate limits

Unchanged for login, register and lockout. New: `auth-session` 60 / 5 min / IP for refresh + logout. Partitioning now uses the client context (§4.10). Cloudflare WAF rate limiting in front of Render would need a custom domain (costs money).

### Q6. Concurrent refreshes

- **Decision:** client single-flight (all platforms) + Web Locks across tabs + a 30 s server grace window that issues a sibling token.
- **Rejected:**
  - grace only (noisy);
  - client only (one race signs the user out);
  - deterministic HMAC successors (non-standard, extra secret);
  - no rotation (no theft signal);
  - sharing tokens between tabs via BroadcastChannel (more exposure, leader election).

### Q7. How the API picks cookie or body mode

- **Decision:** the server decides: verified proxy → cookie, direct → body, web-labelled but unproxied → 403.
- **Rejected:**
  - a client flag (an XSS could request body mode on login);
  - an `Origin` heuristic (implicit, forgeable by non-browsers);
  - separate endpoints (duplication).

### Q8. Per-request session check and caching

- **Decision:** check the stamp hash and the session (`sid`) in one PK query on every authenticated request, **no cache**.
- Including `sid` (not only the stamp) is what makes single-device sign-out immediate, which the human asked for. Without it, a signed-out device's access token would live up to 15 minutes. It costs one `EXISTS` on a partial index inside the same query.
- **Rejected:**
  - a 30–60 s cache (delays revocation; SQL revocation would bypass invalidation);
  - stamp only (sign-out not immediate);
  - bumping the stamp on every sign-out (signs out all devices).

### Q9. Sign out everywhere in this issue?

**Yes.** One endpoint plus one button on top of the stamp mechanism. It's the user's own emergency lever and exercises the path account deletion will reuse. Deferring it would leave only an SQL lever.

### Q10. Cleanup of expired refresh tokens

**Decision:** an in-process `BackgroundService` sweep every 6 h while awake (§4.15). Rejected: per-user cleanup on sign-in (abandoned accounts keep rows forever), a GitHub Actions SQL job (DB secret in a scheduled workflow), `pg_cron` (always-on compute).

### Q11. Signing-key overlap (`kid`)

**Defer.** With refresh tokens, a rotation costs each client one extra refresh call. There's no second validator. Revisit when there is one (then asymmetric keys + JWKS).

### Q12. Where the proxy goes in the delivery

**Its own PR (B)**, between the backend and the app. It's harmless alone (the live app doesn't call it). It can be verified on its preview and in production with curl (cookie flags, CSRF, real client IPs, cold start through the Worker) before any UI depends on it. Keeping it out of PR C keeps that PR about the app. The web never ships ahead of the API it needs: A (API) → B (proxy) → C (app) → D (remove CORS).

## 11. Open questions / risks

### New dependencies (need human approval before installation)

| Package                                                     | Project / kind | License    | Why                                                                    |
| ----------------------------------------------------------- | -------------- | ---------- | ---------------------------------------------------------------------- |
| `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.x  | Infrastructure | MIT        | Identity user store on EF Core (ADR-0001)                              |
| `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.x      | Api            | MIT        | JWT validation middleware and `OnTokenValidated`                       |
| `Microsoft.IdentityModel.JsonWebTokens` 8.x                 | Infrastructure | MIT        | Token creation. Already transitive via JwtBearer; pin the same version |
| `FluentValidation` 12.x                                     | Application    | Apache-2.0 | Request validation (named in backend `CLAUDE.md`)                      |
| `expo-secure-store` (SDK 57 version via `npx expo install`) | mobile runtime | MIT        | Native refresh-token storage                                           |
| `zustand`                                                   | mobile runtime | MIT        | Session state                                                          |
| `react-hook-form`, `@hookform/resolvers`                    | mobile runtime | MIT        | Forms. Check the resolvers major supports the chosen zod major         |
| `zod`                                                       | mobile runtime | MIT        | Form schemas                                                           |

**Not added:** `@cloudflare/workers-types` (hand-written minimal types instead), `wrangler` (Pages Git integration deploys Functions; local Function runs are optional via `npx`), any cookie or proxy library (built-in Fetch API and ASP.NET cookies). Built-in, no package: rate limiting, `TimeProvider`, `RandomNumberGenerator`, `CryptographicOperations`, Web Locks, BroadcastChannel. `Microsoft.Extensions.TimeProvider.Testing` is already referenced.

### Unverified, with how each gets verified

- **Pages compiles `mobile/functions/` with root directory `mobile` under Git integration** (§6.1). PR B preview build log. If not: move to `wrangler pages deploy` from the `deploy` job (ADR-0003's revisit path; needs a Cloudflare API token secret, which is a human decision).
- **`public/_routes.json` lands in `dist/` and is honoured** (static requests don't invoke the Function). PR B preview + Functions metrics.
- **Workers Free quota figures** (100,000 requests/day, 10 ms CPU) and the over-limit behaviour. Cloudflare dashboard and docs at setup.
- **A Worker subrequest survives Render's ~1 min cold start** without a Cloudflare timeout. §7.9 step 9. If it's cut off, the client retry loop still recovers once Render is awake, but the first attempt fails; record it.
- **`CF-Connecting-IP` on Pages Function requests is the real client IP and can't be spoofed by the client.** §7.9 step 9 (two networks).
- **What Cloudflare adds to Worker subrequests** (`CF-Connecting-IP`, `X-Forwarded-For`) and Render's resulting `X-Forwarded-For`. Doesn't affect our rules (we ignore both for proxied traffic), but recorded.
- **Render's right-most `X-Forwarded-For` is the real client for direct traffic** (phase0-deploy §11). §7.9 step 5. **Blocks PR B** if it fails.
- **Pages variable and secret changes need a redeploy** to reach Functions. Runbook says to redeploy regardless.
- **Fork-PR previews:** whether Pages builds them and whether they receive preview secrets. Checked and turned off at §7.9 step 8 either way.
- **Render:** `sync: false` values for an existing service are set in the dashboard; deleting variables from `render.yaml` may not delete them from the service (PR D).
- **`__Host-` and `Secure` cookies on `http://localhost`** in Chrome, Firefox and Safari (§6.2). Fallback config exists.
- **Expo CLI honours Metro `server.enhanceMiddleware` for the web dev server** (SDK 57). Fallback in §6.2.
- **openapi-fetch 0.17 middleware can replace a response and replay the request body** (§6.6). Fallback: a wrapper.
- **Minimal API nullable body** (`RefreshTokenRequest?`) with an empty body and no `Content-Type`. Integration test; fallback: read the body manually.
- **`UseStatusCodePages` writes problem details for a 401 produced by `context.Fail` in `OnTokenValidated`.** Integration test; fallback: `OnChallenge`.
- ~~**EF `ExecuteDeleteAsync` with `Take` on Npgsql** (§4.15).~~ Verified in PR A task 15: works.
- **Partial index (`HasFilter`) and check constraints generated as intended.** Schema test.
- **Safari ITP doesn't cap our cookie's lifetime.** It's set by an HTTP response from the site's own host (Pages), not by script or a third-party IP. Checked manually in Safari over a few days; if capped to 7 days, idle sessions shorter than 14 days on Safari are the only effect.
- **Web Locks and BroadcastChannel** on the browsers we test (Safari 15.4+). Feature-detected; the grace window covers the gap.
- **Build-time OpenAPI generation doesn't trigger `ValidateOnStart`** for the three options classes. `dotnet build` with no secrets.
- **Identity lockout honours `TimeProvider`.** Decides how the lockout test advances time.
- **`Stack.Protected` with static web export; CSP vs Expo's static output.** PR C preview.
- **Minimal API request-size metadata** under Kestrel.
- **Default privileges cover the five new tables** (§7.9 step 3).

### Risks

- **The proxy is a single point of failure for web** and spends a shared free quota. Anyone can burn the daily quota by hammering `/api/*` on our Pages domain, which takes the web app down until 00:00 UTC (native unaffected). Accepted for a demo. Watch the Functions metrics after launch.
- **A per-request DB check means Neon problems become auth failures** (5xx, not sign-outs). Accepted; it's the cost of immediate revocation.
- **False sign-out from a lost refresh response** retried after the 30 s grace, or the app being killed between the server's rotation and the secure-store write. Rare; the cost is one sign-in. Raising the grace window trades this against theft tolerance.
- **Proxy-secret rotation causes a short web outage** (403 or shared-bucket 429s) until both sides match. Runbook: off-peak, Render first, then Pages + redeploy. A two-value overlap (`Proxy:SharedSecrets` list) can be added if it ever matters.
- **XSS still acts as the user while the page is open.** CSP, the lint rule and no third-party scripts stay mandatory.
- **More moving parts** than revision 1: four PRs, two secrets on two platforms, an edge function. Mitigated by ordering, previews and the runbook.
- **Ordering with the design-foundation issue.** If it lands first, auth screens use its `TextField`; otherwise PR C task 8. **The human chooses.**
- **Public sign-up.** Fine now (no AI cost). Before the Gemini feature, reconsider invite-only or a stricter register limit.
- **PBKDF2 on Render Free CPU.** Measured in the smoke test.
- **Client and server password rules can drift.** One `auth-rules.ts`, server errors win, comments cross-reference.
- **iOS Keychain survives reinstall**, so a reinstalled app may still be signed in. Accepted (the token is still validated and expires).

## 12. Decisions for the human to approve

1. **ADR-0004 revision 2** (Proposed → Accepted): Identity + self-issued HS256 JWT (15 min) + rotating opaque refresh tokens + per-request stamp/session check; web cookie through a Pages Function proxy; native secure-store.
2. **Per-request check includes the session (`sid`), not just the stamp**, so single-device sign-out is immediate. **No caching.** (§10 Q8)
3. **Lifetimes:** access 15 min; refresh 14 days idle (sliding), 90 days absolute; grace window 30 s. (§3.3, §10 Q2, Q6)
4. **`RefreshTokens` schema** as in §3.3, including `StampHash` and **no IP or user-agent storage**.
5. **Cookie `__Host-fp_rt`, `Path=/`, `SameSite=Strict`**, with the proxy forwarding `Cookie` only to `/api/auth/*` (instead of `__Secure-` + `Path=/api/auth`). (§4.1)
6. **Mode chosen by the server** from the proxy secret; unproxied web requests fail closed with 403. (§10 Q7)
7. **CSRF layers:** `SameSite=Strict` + exact `Origin` checks in the proxy and the API + required `X-FlowPilot-Client: web`. (§4.11)
8. **Proxy trust via a shared secret** (`Proxy__SharedSecret` / `PROXY_SHARED_SECRET`), the IP rules in §4.10, one secret for production and same-repo previews.
9. **The web `localStorage` session hint** (`flowpilot.sessionHint`, an expiry number, not a credential) to skip cold-start waits for signed-out visitors. (§6.4)
10. **Sign out everywhere in this issue** (`POST /api/auth/logout-all` + button). (§10 Q9)
11. **Cleanup by an in-process sweep** every 6 h. (§10 Q10)
12. **No `kid` / key overlap now**; signing-key rotation is invisible via refresh. (§10 Q11)
13. **Local web dev through a Metro dev proxy**, with the credentialed-CORS fallback only in Development. (§6.2)
14. **Production CORS removed** after the new web is live (PR D); no CORS tightening work in PR A.
15. **Fork-PR previews off** on Pages, now a blocker for PR B.
16. **Rate limits:** login 10/5 min, register 5/h, refresh + logout 60/5 min, all per client IP (IPv6 `/64`); lockout 10 failures → 15 min behind the generic 401.
17. **Duplicate email → 409**; **password policy** min 12 (or 15); **no IANA timezone**; **Development-only ephemeral signing key**; **`/api` requires auth by default** with per-endpoint `AllowAnonymous` and the guard test. (Unchanged from revision 1.)
18. **Four PRs:** A backend → B proxy → C app → D CORS contract, each verified in production before the next, and the order relative to the design-foundation issue.
19. **New packages** in §11 (four NuGet, five npm). No Cloudflare packages.

## 13. PR A code review: findings and decisions (2026-12-01)

The `code-reviewer` agent reviewed the whole branch. It found 0 blockers, 2 major, 4 minor and 4 nits. Each claim was verified against the code before acting on it.

**Fixed in PR A**

| Finding | Problem                                                                                                                                                                                                                                                | Fix                                                                                                                                                                                                                                 | Test                                                                                                                                  |
| ------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------- |
| MAJOR 1 | After losing the rotation race, the refresh handler re-read the row but didn't re-check the owner's stamp. A refresh racing "sign out everywhere" could mint an access token signed with the **new** stamp, which passed the session check for 15 min. | The stamp check is part of `IssueInFamilyAsync`, so no path can issue without it. `RefreshTokenGraceReuse` is logged only when a sibling is actually issued.                                                                        | `RefreshSessionHandlerTests.Losing_the_race_to_a_sign_out_everywhere_issues_nothing`                                                  |
| MAJOR 2 | Under READ COMMITTED, revoking a family (or a user) waited on a token being rotated, re-checked only that row, and never saw the successor the rotation inserted. Sign-out, sign-out-everywhere and reuse detection could leave a live token.          | `RefreshTokenStore.RevokeActiveAsync` runs the UPDATE at least twice, and again while a pass still finds rows (cap 5). The second statement's fresh snapshot sees the committed successor. Normally one extra no-op indexed UPDATE. | `RefreshTokenStoreTests.Revocation_catches_a_successor_inserted_by_a_concurrent_rotation` (family and user; reproduced failing first) |
| MINOR 5 | `InTransactionAsync` claimed "safe to retry", but an entity added by a failed attempt would stay tracked and be inserted twice on a retry. Not reachable today (no retrying strategy configured).                                                      | `ChangeTracker.Clear()` at the start of each attempt.                                                                                                                                                                               | (covered by existing transaction tests)                                                                                               |
| MINOR 6 | The concurrency test used 2 requests; §1 says 5.                                                                                                                                                                                                       | 5 concurrent refreshes: all 200, 5 distinct tokens, 5 active rows, the original rotated with `ReplacedById`, no `ReuseDetected`.                                                                                                    | `RefreshEndpointTests.Five_concurrent_refreshes_of_one_token_all_stay_signed_in`                                                      |

**Accepted or deferred, with reasons**

- **MINOR 3, login timing leaks existence:** accepted and recorded in §7.6. Register's 409 reveals the same fact more cheaply.
- **MINOR 4, registration isn't atomic** (user committed, then the first token inserted separately): deferred. A failure between the two steps returns a 500 for an account that now exists; a retry gets a 409, and **sign-in works**, so nothing is lost. Wrapping both in one transaction needs care with Identity's unique-violation path (a failed statement aborts a Postgres transaction). Revisit with account deletion.
- **NIT, the reuse-detected event is logged before commit:** deferred. A failed commit is a 500 and rare; the Warning would then overstate. Fold into a later "outcome after commit" refactor.
- **NIT, `ProxySecretMismatch` can be used to flood the logs** (a Warning per request, triggerable by anyone): deferred to after PR B. If it shows up in Render's logs, throttle it to once a minute per process.
- **NIT, `CreateLogger` per request** in `AuthEndpoints`: cosmetic; deferred.
- **NIT, web registration doesn't replace an existing browser session** as login does: deferred to PR C, where the app decides whether a signed-in user can reach the register screen at all.
