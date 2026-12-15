# Verification checklist

Each item in the feature inventory (`claude/ayuda-feature-inventory.md` in the project) is listed below with the code that implements it and the evidence that it behaves identically.

## Evidence used (all run on 2026-12-02)

| ID | Evidence | Result |
|---|---|---|
| **T-BE** | The original backend test files (`auth`, `request-chat`, `donation-barangay`, `geocoding`) run **unmodified** against the C# server through `tests/node-compat`. | **46 / 46 pass** |
| **T-FE** | The original front-end test files (`donor-consolidation`, `report`) run unmodified against `wwwroot`. | **17 / 17 pass** |
| **T-X** | xUnit: `NodeParityTests`, `GeocoderTests` (the 4 module-level geocoding tests, ported), `SmtpMailerTests`. | **18 / 18 pass** (see the build note under Differences) |
| **AB** | `tests/contract`: one scripted session of 189 requests sent to the original Express server and to the C# server with the same frozen clock. Status, headers and body are compared after normalising random UUIDs and tokens. The session covers every route, error paths, static edge cases, rate limits, the 48-hour expiry and recovery. | **189 / 189 identical**, 131 of them byte-for-byte without normalisation |
| **DB** | Copies of your real `data/ayuda.sqlite` opened by both servers; every read endpoint called as each of your 6 accounts; `sqlite_master` compared before and after opening. | **96 / 96 byte-identical**; schema unchanged by either server |
| **VIS** | `tests/visual`: the same seeded data on both servers. Screenshots of every screen for every role (household, pending household, official, donor, DSWS) plus public pages and 8 dialogs, at 1440 px and 390 px. | **70 / 70 identical**: 66 pixel-identical, 4 differ by at most 1/255 in one colour channel (anti-aliasing), 0 visible differences |
| **HASH** | `sha256sum` of every `wwwroot` file against the original files. | identical |

## Checklist

| Inventory item | Code | Evidence |
|---|---|---|
| **A. Front end unchanged** (HTML, JS, CSS, images, vendor libraries at the same URLs) | `wwwroot/` (timestamps preserved) | HASH, VIS, T-FE, AB (static steps) |
| **B0. Pipeline:** security headers + CSP | `Pipeline.SecurityHeaders` | AB (every response), T-BE "map serves only its local vendor assets" |
| B0. `Cache-Control: no-store` on `/api` | `Pipeline.Api` | AB, T-BE geocoding "same-origin endpoint" |
| B0. `X-Ayuda-Tab` validation and per-tab cookie selector | `Pipeline.Api`, `RequestToken` | T-BE "tab selectors reject malformed headers…", "one browser can keep … sessions independent"; AB |
| B0. Cross-site / Origin check (403) and JSON content-type (415) | `Pipeline.Api` | T-BE "JSON and origin checks…"; AB |
| B0. 5 MB limit (413), invalid JSON (400), "Send a JSON object." | `Pipeline.ReadJson` | AB (oversized, malformed, primitive, array, empty-body cases) |
| B0. Session lookup, expiry, rejected-household logout | `Pipeline.Api` | T-BE "tab sessions … expire after eight hours", geocoding "requires an approved household session" |
| B0. API 404, page 404, 500 handler | `Pipeline.NotFound`, `Pipeline.Errors` | AB (unknown paths, PUT, OPTIONS, `/api`) |
| **B1. Auth:** session, register, login, logout, change-password, forgot-password, reset-password, every message and status | `AuthController` | T-BE (27 auth tests), AB, DB |
| Scrypt hashes compatible with existing accounts | `Security/Passwords.cs` | T-X `VerifiesPasswordHashesCreatedByTheNodeServer`; T-BE (tests insert users with Node-made hashes) |
| Constant-time compare, dummy hash for unknown users | `SecurityUtil.VerifyPassword`, `AuthController.Login` | code review; T-BE |
| validEmail (.com, 254 characters, Gmail hyphen rule), validPhilippineMobile, validPassword | `SecurityUtil` | T-X `ValidatorsMatchSecurityCjs`; T-BE email/mobile tests |
| OTP HMAC over `JSON.stringify([email, challengeId, code])`, 10-minute expiry, 5 attempts, single use | `SecurityUtil.CodeDigest`, `AuthController` | T-X `DigestsMatchNode`; T-BE "expired recovery codes…", "five wrong guesses…", "concurrent requests can consume a recovery code only once" |
| Password change and reset revoke other sessions | `AuthController` | T-BE "password change and recovery revoke only the affected account…" |
| 8-hour session, cookie attributes, `__Host-` prefix with `COOKIE_SECURE` | `SessionCookies` | T-BE "tab sessions retain secure cookie attributes…"; AB (exact `Set-Cookie` text) |
| **B2. Notifications** (40 latest, unread count, read, read-all, 404) | `NotificationsController` | AB, T-BE request-chat notification tests, DB |
| **B3. Location reverse** (role check, coordinate validation, per-household limit, shared 1 request/second gate, cache, timeout, failures) | `LocationController`, `Services/Geocoder.cs` | T-BE (8 geocoding HTTP tests), T-X (4 ported module tests + 2), AB |
| **B4. Requests:** list scoping, create, edit (Under Verification only, barangay locked), approve (→ Pledged when an active pledge exists), reject (cancels reservations), fulfil (completes reservations) | `RequestsController` | T-BE "household requests persist…", "empty dashboard data … workflows"; AB; DB; VIS |
| Request chat (after approval only, household ↔ officials of that barangay, 2,000 characters, open after fulfilment, never changes status, rate limit) | `RequestsController.Messages/Send` | T-BE (8 request-chat tests); AB; VIS (chat dialogs) |
| **B5. Donations:** eligible barangays, list scoping, pledges (48 h, one active per donor per request), general donations, edit (Pending Approval only), cancel, approve/reject, negative-amount rule | `DonationsController` | T-BE "donors can cancel…", "empty dashboard data…"; AB; VIS |
| Donation / pledge chat (private donor ↔ officials) | `DonationsController.Messages/Send` | T-BE "request pledge conversations connect only…"; AB |
| **B6. Accounts:** scoped lists, residency proof (PDF/JPG/PNG/WebP up to 2 MB, file-signature check, reviewers only, deleted after review), officials creation, approve/reject | `AccountsController`, `AyudaCore.ParseResidencyProof` | T-BE "residency proof is private…", "account approval is scoped…", "public registration cannot assign administrator privileges…"; AB; DB |
| **B7. Static serving** (exact file list, ETag/Last-Modified, ranges, conditional GET, nothing else exposed) | `StaticAssets` | T-BE "static serving exposes frontend assets without exposing…"; AB (HEAD, range, 416, If-Match, If-None-Match, traversal, case-insensitivity, trailing slash) |
| **C. Data model:** 13 tables, columns, CHECKs, indexes, triggers, seeds (statuses, 80 barangays) | `Data/Database.cs` | DB (schema unchanged); T-BE `legacy transactions are backfilled…` |
| Legacy migrations (text barangays and statuses → foreign keys, `BRG-` ids → opaque ids) | `Data/Database.cs` | T-BE (3 donation-barangay tests) |
| Reference codes `REQ`/`DON-YYYYMMDD-NNN` in Philippine time | `Data/Reference.cs` | T-X `ReferenceCodesUsePhilippineDates`; T-BE backfill test; AB |
| JSON shapes, key order, null handling, timestamp format | `AyudaCore.NormalizeRequest/Donation`, `Infrastructure/Js.cs` | AB; DB; T-X number and string tests |
| **D. Status transitions** | Controllers + `AyudaCore.ExpireServerPledges` | T-BE workflow tests; AB (includes a 49-hour jump that expires a pledge) |
| **E. All 12 notification triggers** with exact titles and bodies | Controllers via `AyudaCore.Notify*` | AB (notification lists for every role compared byte-for-byte); T-BE |
| **F. Rate limits** (12 buckets) and time limits | `AyudaCore.Rate`, controllers | T-BE "email delivery is limited by resend cooldown…", geocoding limit tests; AB (registration limit) |
| 30-minute cleanup of sessions, codes and rate limits | `CleanupService` | code review (no observable output) |
| Lazy 48-hour pledge expiry (same call sites) | `AyudaCore.ExpireServerPledges` | T-BE "chat refreshes an expired pledge status…"; AB |
| **G. E-mail:** Gmail SMTP (465 implicit TLS / STARTTLS), Resend, subject and bodies, configured rules, delivery happens after the 202 response, failures delete the code | `Services/Mailer.cs`, `AuthController.SendRecovery` | T-X `SmtpMailerTests`; T-BE recovery tests and "missing email configuration…" |
| **H. Configuration and startup** (validation order and messages, admin bootstrap, warnings) | `Program.cs`, `AyudaSettings` | code review; T-BE (admin bootstrap); manual run |
| **I. Every screen and role** | unchanged front end + identical API | VIS (70 pairs); T-FE |

## Differences

These are all the known ways the port is not 100% identical. None of them changes what the app shows or does.

1. **EF Core is not used.** Data access is ADO.NET (`Microsoft.Data.Sqlite`) running the original SQL statements unchanged. The original relies on SQLite-specific behaviour (`json_extract` in queries and triggers, `ORDER BY … rowid`, `INSERT OR IGNORE/REPLACE`, `BEGIN IMMEDIATE`, ISO strings compared as text). Translating that through EF Core could change results, and EF Core could not be built or tested in this environment. An EF Core model can be added on top if you need one.
2. **Response header order and transport headers.** Kestrel writes headers in its own order and does not send `Connection: keep-alive` / `Keep-Alive: timeout=5`. Header names and values are otherwise identical. Browsers do not depend on header order.
3. **E-mail MIME layout.** The subject, plain-text body and HTML body are identical. The MIME boundary, Message-ID and header order come from the new SMTP client. A small built-in client replaces nodemailer, because `System.Net.Mail` cannot use Gmail's port 465 implicit TLS. It is tested against both TLS modes.
4. **Geocoder HTTP client.** It sends the same query and the same `Accept`, `Accept-Language` and `User-Agent`. Low-level transport headers differ from Node's `fetch`. .NET's automatic retries are switched off so each lookup makes exactly one provider request, as before.
5. **Configuration source.** `.env` is no longer read: use appsettings, User Secrets or environment variables. `NODE_ENV=production` still enables the HTTPS check.
6. **Front-end messages that mention `npm start`** are unchanged, as required, and are now inaccurate.
7. **Test seams.** Code in `Testing/TestHooks.cs` (injected clock, mailer, geocoder timeout, migrate-only mode, deterministic ids) exists in the binary. It is active only when `AYUDA_TEST_HOOKS=1` is set.
8. **Edge cases not reproduced byte-for-byte**, none reachable from the front end:
   - request bodies in non-UTF-8 charsets;
   - Unicode special-casing differences between JavaScript `toLowerCase` and .NET `ToLowerInvariant` (for example `İ`);
   - parsing of non-ISO legacy timestamps;
   - Node versus Kestrel limits on header size and request line length.
9. **Build verification environment.** nuget.org was blocked where this port was built. The server was compiled against `Microsoft.Data.Sqlite` 10.0.0 built from its official source, linked to the system SQLite. The xUnit sources were compiled and run with a minimal xUnit-compatible runner. On your machine, `dotnet build` and `dotnet test` restore the real packages. The test project uses floating versions (`xunit.v3` 3.*, `xunit.runner.visualstudio` 3.*, `Microsoft.NET.Test.Sdk` 17.*). Run `dotnet test` once to confirm with the real xUnit.
10. **Node-only tooling left as is:** README's "Remove all Records" script, the original `output/*.cjs` browser checks and the original `.vscode` launch config.
