# Runbook — authentication

How to set up, check, rotate and use the auth secrets and levers in production.
Design and reasoning: [auth spec](../features/auth.md) · [ADR-0004](../adr/0004-authentication-and-session-tokens.md).
General deployment: [deploy runbook](deploy.md).

| Secret                | Where it lives                                                               | What it does                                                                 | If it leaks                                                                                      |
| --------------------- | ---------------------------------------------------------------------------- | ---------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| `Jwt__SigningKey`     | Render env var only                                                          | Signs the 15-minute access tokens                                            | Someone could mint tokens, though not for a real user without that user's stamp hash. Rotate now |
| `Proxy__SharedSecret` | Render env var **and** Pages secret `PROXY_SHARED_SECRET` (PR B), same value | Proves a request came through our web proxy (trusted client IP, cookie mode) | Someone could pick their own rate-limit bucket. A rotation chore, not an incident                |

Neither value is ever in git, an issue, a PR, a log or a chat message. Locally, Development needs neither: the API makes a random signing key per process, and the proxy uses a committed, public Development value that every other environment refuses.

## 1. Before merging PR A (one-time)

1. Generate **two different** values, one per secret (PowerShell; 32 random bytes, base64):

   ```powershell
   [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
   ```

   Run it twice and keep both in your password manager.

2. **Render → flowpilot-api → Environment → Add environment variable**:
   - `Jwt__SigningKey` = the first value
   - `Proxy__SharedSecret` = the second value

   Save. Render restarts the **current** version, which ignores these variables, so nothing changes yet.
   `render.yaml` lists both with `sync: false`, but Render only prompts for those when a Blueprint is first created. For our existing service, the dashboard is the place.

3. Why first: outside Development the new version **refuses to start** without valid values. If they're missing, the health check fails, Render keeps the old version, and the CI deploy turns red. That's safe, but it's a failed deploy.

## 2. After PR A deploys

Do these on production, in order. API = `https://flowpilot-api-9e2u.onrender.com`.

### 2.1 The pipeline did its part

The `deploy` job applied `InitialAuth`, deployed, and verified `/health/version` and `/health/ready`. Neon → **Tables** now shows `AspNetUsers`, `AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens` and `RefreshTokens`.

### 2.2 Privilege check (Neon SQL editor, any role)

```sql
SELECT table_name, string_agg(privilege_type, ',' ORDER BY privilege_type)
FROM information_schema.role_table_grants
WHERE grantee = 'flowpilot_app' AND (table_name LIKE 'AspNet%' OR table_name = 'RefreshTokens')
GROUP BY table_name;
```

Expect five rows, each `DELETE,INSERT,SELECT,UPDATE`. If one is missing, fix it with a one-off grant **as the owner** (not code), for example
`GRANT SELECT, INSERT, UPDATE, DELETE ON "RefreshTokens" TO flowpilot_app;`. `AspNetUserClaims` also has an identity sequence; if inserting a claim ever fails with a permission error, run `GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO flowpilot_app;`.

### 2.3 Native smoke test (PowerShell, straight to Render)

Paste this into PowerShell. It prints one line per check; every line should say `OK`.

```powershell
$api = "https://flowpilot-api-9e2u.onrender.com"
$email = "smoke-$(Get-Random)@example.com"
$pw = "correct horse battery staple"
function Post($path, $body, $token) {
  $h = @{}; if ($token) { $h.Authorization = "Bearer $token" }
  try { Invoke-WebRequest "$api$path" -Method Post -ContentType "application/json" -Headers $h -Body ($body | ConvertTo-Json) -UseBasicParsing }
  catch { $_.Exception.Response }
}
function Me($token) {
  try { (Invoke-WebRequest "$api/api/me" -Headers @{ Authorization = "Bearer $token" } -UseBasicParsing).StatusCode }
  catch { [int]$_.Exception.Response.StatusCode }
}
function Check($name, $ok) { "{0,-45} {1}" -f $name, ($(if ($ok) { "OK" } else { "FAIL" })) }

$r = Post "/api/auth/register" @{ email = $email; password = $pw }
$s = $r.Content | ConvertFrom-Json
Check "register 201"                 ([int]$r.StatusCode -eq 201)
Check "refresh token in body (43)"   ($s.refreshToken.Length -eq 43)
Check "no Set-Cookie on native"      (-not $r.Headers["Set-Cookie"])
Check "/api/me 200"                  ((Me $s.accessToken) -eq 200)

$r2 = Post "/api/auth/refresh" @{ refreshToken = $s.refreshToken }
$s2 = $r2.Content | ConvertFrom-Json
Check "refresh 200, new token"       ([int]$r2.StatusCode -eq 200 -and $s2.refreshToken -ne $s.refreshToken)

"Waiting 31 s for the grace window to pass..."; Start-Sleep 31
Check "old token reused -> 401"      ([int](Post "/api/auth/refresh" @{ refreshToken = $s.refreshToken }).StatusCode -eq 401)
Check "new token now dead too -> 401" ([int](Post "/api/auth/refresh" @{ refreshToken = $s2.refreshToken }).StatusCode -eq 401)
Check "its access token dead -> 401" ((Me $s2.accessToken) -eq 401)

$l = (Post "/api/auth/login" @{ email = $email; password = $pw }).Content | ConvertFrom-Json
Check "logout-all 204"               ([int](Post "/api/auth/logout-all" @{} $l.accessToken).StatusCode -eq 204)
Check "access token after logout-all -> 401" ((Me $l.accessToken) -eq 401)
"Test account: $email (delete it, step 2.6)"
```

Render's logs should show `UserRegistered`, `RefreshTokenReuseDetected` (Warning) and `SessionRevoked`, with user ids only: no email, token or IP.

**CPU watch:** registration and sign-in hash the password (PBKDF2), which is deliberately slow. If a warm sign-in takes more than ~2 s, raise it; don't lower the hashing cost to fix it.

### 2.4 Client-IP check (rate limiting sees real users)

1. From your home network, run 11 failed sign-ins within 5 minutes:

   ```powershell
   1..11 | % { [int](Post "/api/auth/login" @{ email = "nobody@example.com"; password = "x" }).StatusCode }
   ```

   Expect ten `401` and then `429`.

2. Straight away, run one from a **phone hotspot** (a different network): expect `401`, not `429`.

If the hotspot is limited too, every native user shares one bucket, meaning Render's forwarded headers aren't giving us the client IP. **Stop** and fix that before PR B.

### 2.5 Spoofing checks

1. 11 sign-ins, each claiming a different client IP without the proxy secret, must still be limited:

   ```powershell
   1..11 | % { try { [int](Invoke-WebRequest "$api/api/auth/login" -Method Post -ContentType "application/json" -UseBasicParsing `
     -Headers @{ "X-FlowPilot-Client-IP" = "198.51.100.$_" } -Body '{"email":"nobody@example.com","password":"x"}').StatusCode }
     catch { [int]$_.Exception.Response.StatusCode } }
   ```

   Expect `429` by the 11th. (Wait 5 minutes after 2.4 first, or you'll see 429 straight away.)

2. Repeat with `"X-FlowPilot-Proxy-Secret" = "wrong"` added: same result, and Render's log shows `ProxySecretMismatch`.
3. A direct request that claims to be the web app must be refused:

   ```powershell
   try { Invoke-WebRequest "$api/api/auth/login" -Method Post -ContentType "application/json" -UseBasicParsing `
     -Headers @{ "X-FlowPilot-Client" = "web" } -Body '{"email":"nobody@example.com","password":"x"}' }
   catch { [int]$_.Exception.Response.StatusCode }   # 403
   ```

### 2.6 Delete the test account (Neon SQL editor, as the owner)

```sql
DELETE FROM "AspNetUsers" WHERE "NormalizedEmail" = upper('<the smoke-test email>');
```

The cascade removes its refresh tokens. Any access token it still had stops working on the next request.

## 3. Rotating the secrets

| Secret                | How                                                                                                                                                                                                              | What users notice                                                                                           |
| --------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------- |
| `Jwt__SigningKey`     | Generate a new value (§1) → Render → Environment → replace → save (Render restarts)                                                                                                                              | **Nothing.** Old access tokens fail the signature check, and clients refresh silently. Nobody is signed out |
| `Proxy__SharedSecret` | **Off-peak.** Generate a new value → Render first (restart) → then Pages → Settings → Variables → `PROXY_SHARED_SECRET` (production **and** preview) → retry the latest Pages deployment so Functions pick it up | Between the two steps (minutes), web auth calls get 403 or share one 429 bucket. Native apps are unaffected |

Rotate the signing key only if it may have leaked; it isn't routine maintenance. After any rotation, run **Actions → CI → Run workflow** on `main` and repeat the first four checks of §2.3.

## 4. Emergency levers

| Situation                             | Lever                                                                                                                                                 | Effect                                                                     |
| ------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------- |
| One user's account is compromised     | Ask them to use **Sign out of all devices**, or run the SQL below for that user only (add `WHERE "NormalizedEmail" = upper('…')`)                     | Their sessions end on the next request                                     |
| Sign **everyone** out (e.g. a breach) | Neon SQL editor, as the owner:<br>`UPDATE "AspNetUsers" SET "SecurityStamp" = gen_random_uuid()::text, "ConcurrencyStamp" = gen_random_uuid()::text;` | Every access and refresh token fails on its next use. Passwords still work |
| Signing key leaked                    | Rotate it (§3)                                                                                                                                        | Invisible to users                                                         |

The stamp update works because every token carries a hash of its user's security stamp, and the API checks it on every request with no cache. No deploy or restart is needed.

## 5. What to watch in Render's logs

| Event                        | Level       | Meaning / action                                                                                                                                                                |
| ---------------------------- | ----------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `RefreshTokenReuseDetected`  | **Warning** | An old refresh token was used again after the grace window, so that session was ended. A few are normal (a restored phone backup); a burst for one user may mean a stolen token |
| `UserLockedOut`              | **Warning** | 10 wrong passwords for one account; locked for 15 min. Many accounts at once suggests a credential-stuffing attempt                                                             |
| `ProxySecretMismatch`        | **Warning** | Someone sent a wrong proxy secret, or a rotation is half done (§3)                                                                                                              |
| `ProxyClientIpMissing`       | **Warning** | The proxy didn't send a usable client IP; those web users share one rate-limit bucket. Check the Pages Function                                                                 |
| `RefreshTokenSweepSlow`      | **Warning** | The expired-token cleanup took over 1 s: the trigger to revisit the `ExpiresAt` index decision (spec §3.3)                                                                      |
| `RefreshTokenSweepFailed`    | Error       | The cleanup failed (usually Neon waking up); it retries at the next interval                                                                                                    |
| `CsrfCheckFailed`            | Information | A browser request failed the Origin/header check (403). Expected occasionally; many from one page means a bug or an attack                                                      |
| `RefreshTokenSweepCompleted` | Information | Every 6 h while awake: rows deleted, batches, milliseconds                                                                                                                      |

Logs never contain passwords, tokens, cookies, secrets, emails or IP addresses (enforced by `LogSafetyTests`). If you ever see one, treat it as a bug and an incident: rotate whatever leaked.

## 6. Startup failures

| Message in Render's log                                             | Fix                                                                                    |
| ------------------------------------------------------------------- | -------------------------------------------------------------------------------------- |
| `Jwt:SigningKey must be base64 of at least 32 random bytes`         | `Jwt__SigningKey` missing or wrong on Render (§1)                                      |
| `Proxy:SharedSecret must be base64 of at least 32 random bytes`     | `Proxy__SharedSecret` missing or wrong on Render (§1)                                  |
| `Proxy:SharedSecret is the public Development value`                | Someone pasted the value from `appsettings.Development.json`. Generate a real one (§1) |
| `AuthCookie: outside Development the name must start with __Host-…` | An `AuthCookie__*` override reached production. Remove it                              |

In each case Render keeps serving the previous version until the new one starts.
