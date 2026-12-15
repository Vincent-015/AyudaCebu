# AYUDA CEBU: ASP.NET Core port

This is the AYUDA CEBU relief-coordination app with its Node.js/Express backend rewritten in C# on ASP.NET Core (.NET 10 LTS, MVC controllers). The front end is the original one, copied byte-for-byte into `src/Ayuda.Web/wwwroot`. The backend answers with the same JSON, status codes, error messages, cookies and headers, and opens your existing `data/ayuda.sqlite` without any migration.

## Layout

| Path | What it is |
|---|---|
| `src/Ayuda.Web/Program.cs` | Startup: the checks, order and messages of `server/index.cjs` |
| `src/Ayuda.Web/Controllers/` | One MVC controller per API area (auth, notifications, location, requests, donations, accounts) |
| `src/Ayuda.Web/Infrastructure/Pipeline.cs` | The Express middleware stack: security headers, tab cookie selector, origin and JSON checks, session lookup, 404s |
| `src/Ayuda.Web/Infrastructure/Js.cs`, `Http.cs`, `StaticAssets.cs` | Express/JavaScript-identical JSON, ETags, cookies and static file serving |
| `src/Ayuda.Web/Data/Database.cs` | `server/database.cjs`: schema, seed data and legacy migrations (same SQL) |
| `src/Ayuda.Web/Security/Passwords.cs` | scrypt (compatible with existing hashes), digests, validators |
| `src/Ayuda.Web/Services/` | Shared helpers from `createApp()`, the mailer (Gmail SMTP or Resend) and the geocoder |
| `src/Ayuda.Web/wwwroot/` | Unchanged front end and vendor libraries (jsPDF 4.2.1, jspdf-autotable 5.0.8, Leaflet 1.9.4) |
| `tests/Ayuda.Tests/` | xUnit tests (see Testing) |
| `tests/node-compat/` | The original backend test files, verbatim, plus an adapter that runs them against this server |
| `tests/frontend/` | The original front-end test files, verbatim, run against `wwwroot` |
| `tests/contract/` | A/B byte comparison with the original Express server |
| `tests/visual/` | Screenshot comparison with the original server, all roles and screens |
| `VERIFICATION.md` | Feature-by-feature checklist with the proof for each item |

## Requirements

- .NET 10 SDK.
- Node.js 22.13 or newer, only for running the original JavaScript test suites.

## Configuration

Settings keep their original names (`HOST`, `PORT`, `APP_ORIGIN`, …). They are read from three places; later ones win:

1. `src/Ayuda.Web/appsettings.json`: non-secret defaults only.
2. User Secrets: for development; only loaded when `ASPNETCORE_ENVIRONMENT=Development`, which `dotnet run` sets.
3. Environment variables: for production.

The app no longer reads `.env`. Move your values once, from the `src/Ayuda.Web` folder:

```powershell
cd src/Ayuda.Web
dotnet user-secrets set OTP_SECRET "<64 hex characters>"
dotnet user-secrets set ADMIN_EMAIL "<admin email>"
dotnet user-secrets set ADMIN_PASSWORD "<admin password>"
dotnet user-secrets set SMTP_USER "<sender Gmail address>"
dotnet user-secrets set SMTP_PASS "<Gmail App Password>"
dotnet user-secrets set MAIL_FROM "<sender Gmail address>"
# Only for Resend: dotnet user-secrets set MAIL_PROVIDER resend ; dotnet user-secrets set RESEND_API_KEY "<key>"
```

To generate an OTP secret without Node:

```powershell
[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLower()
```

| Setting | Meaning (unchanged) |
|---|---|
| `HOST`, `PORT` | Listen address. Default `127.0.0.1:3000`. |
| `APP_ORIGIN` | Must match the URL in the browser. Used for the cross-site check. |
| `COOKIE_SECURE` | `true` uses the `__Host-ayudaSession` cookie with `Secure` (HTTPS only). |
| `DATABASE_PATH` | SQLite file. Relative to the working folder. Default `./data/ayuda.sqlite`. |
| `OTP_SECRET` | Required, at least 32 characters. |
| `ADMIN_NAME`, `ADMIN_EMAIL`, `ADMIN_PASSWORD` | Creates the first DSWS admin only if none exists. Never resets an account. |
| `MAIL_PROVIDER`, `SMTP_HOST`, `SMTP_PORT`, `SMTP_SECURE`, `SMTP_USER`, `SMTP_PASS`, `MAIL_FROM`, `RESEND_API_KEY` | Recovery e-mail. |
| `GEOCODING_REVERSE_URL`, `GEOCODING_USER_AGENT` | Nominatim-compatible reverse geocoding. |
| `NODE_ENV` | Still honoured: `production` requires an HTTPS `APP_ORIGIN` and `COOKIE_SECURE=true`. It is kept so a default .NET run, which reports "Production", does not suddenly enforce HTTPS. |

> **Security:** the original repository's `.env.example` contains a real Gmail App Password, the admin password and the OTP secret, and it is pushed to GitHub. Revoke that App Password, change the admin password and generate a new `OTP_SECRET`.

## Run

```powershell
cd src/Ayuda.Web
dotnet run
```

Open **http://localhost:3000**. Startup messages are the same as before (`AYUDA CEBU is running at …`). In VS Code, use **Launch AYUDA (ASP.NET Core) and Chrome**.

**Use your existing data:** stop the Node server first, then do one of the following:
- Copy `data/ayuda.sqlite` (and any `ayuda.sqlite-wal` / `-shm` next to it) into `src/Ayuda.Web/data/`.
- Point `DATABASE_PATH` at the existing file.

Accounts, passwords, sessions, requests, donations, chats and notifications all carry over. Signed-in browser tabs stay signed in, because the cookie names and session tokens are the same.

**Publish:** `dotnet publish src/Ayuda.Web -c Release -o publish`, then run `dotnet Ayuda.Web.dll` from the `publish` folder with your settings as environment variables.

## Testing

```powershell
dotnet test                                    # xUnit: parity, geocoder, SMTP and the original JS suites
$env:AYUDA_ORIGINAL = "C:\path\to\AYUDA 2.0"   # optional: enables the byte-for-byte A/B comparison
dotnet test
```

| Suite | What it proves |
|---|---|
| `NodeParityTests` | scrypt verifies hashes created by the Node server. HMAC/SHA-256 digests, validators, JSON number and string formatting, `trim()` and Philippine-date references all match values produced by the original code. |
| `GeocoderTests` | The 4 module-level tests from `geocoding.test.cjs`, ported. Plus the bounds and gate checks. |
| `SmtpMailerTests` | Recovery e-mail over implicit TLS and over STARTTLS against an in-process SMTP server; exact subject and bodies. |
| `OriginalSuiteTests` | Runs the **original** test files unmodified: 46 backend tests against this server, and 17 front-end tests against `wwwroot`. With `AYUDA_ORIGINAL` set, it also runs the A/B contract check. These need Node.js and are skipped without it. |

You can also run the suites directly:
- `node tests/node-compat/run.cjs`
- `node tests/frontend/run.cjs`
- `node tests/contract/contract.cjs "<original folder>"`

Screenshot comparison, all roles, desktop and mobile (needs Python with `playwright` and `pillow`):

```powershell
node tests/visual/serve-pair.cjs "<original folder>"   # leave running
python tests/visual/capture.py                          # writes tests/visual/screenshots/report.txt
```

## Route map: Express → ASP.NET Core

Every route keeps its path, method, payload and responses. GET routes also answer HEAD, as Express did.

| Express route (server/app.cjs) | C# endpoint |
|---|---|
| `GET /api/auth/session` | `AuthController.Session` |
| `POST /api/auth/register` | `AuthController.Register` |
| `POST /api/auth/login` | `AuthController.Login` |
| `POST /api/auth/logout` | `AuthController.Logout` |
| `POST /api/auth/change-password` | `AuthController.ChangePassword` |
| `POST /api/auth/forgot-password` | `AuthController.ForgotPassword` (e-mail sent after the 202, like `setImmediate`) |
| `POST /api/auth/reset-password` | `AuthController.ResetPassword` |
| `GET /api/notifications` | `NotificationsController.List` |
| `POST /api/notifications/read-all` | `NotificationsController.ReadAll` |
| `POST /api/notifications/:id/read` | `NotificationsController.Read` |
| `POST /api/location/reverse` | `LocationController.Reverse` |
| `GET /api/requests` | `RequestsController.List` |
| `POST /api/requests` | `RequestsController.Create` |
| `POST /api/requests/:id/edit` | `RequestsController.Edit` |
| `POST /api/requests/:id/approve` | `RequestsController.Approve` |
| `POST /api/requests/:id/reject` | `RequestsController.Reject` |
| `POST /api/requests/:id/fulfill` | `RequestsController.Fulfill` |
| `GET /api/requests/:id/messages` | `RequestsController.Messages` |
| `POST /api/requests/:id/messages` | `RequestsController.Send` |
| `GET /api/donations/eligible-barangays` | `DonationsController.EligibleBarangays` |
| `GET /api/donations` | `DonationsController.List` |
| `POST /api/donations` | `DonationsController.Create` |
| `POST /api/donations/:id/edit` | `DonationsController.Edit` |
| `POST /api/donations/:id/cancel` | `DonationsController.Cancel` |
| `POST /api/donations/:id/approve` | `DonationsController.Approve` |
| `POST /api/donations/:id/reject` | `DonationsController.Reject` |
| `GET /api/donations/:id/messages` | `DonationsController.Messages` |
| `POST /api/donations/:id/messages` | `DonationsController.Send` |
| `GET /api/accounts` | `AccountsController.List` |
| `GET /api/accounts/:id/residency-proof` | `AccountsController.ResidencyProof` |
| `POST /api/accounts/:id/residency-proof` | `AccountsController.UploadResidencyProof` |
| `POST /api/accounts/officials` | `AccountsController.CreateOfficial` |
| `POST /api/accounts/:id/approve` | `AccountsController.Approve` |
| `POST /api/accounts/:id/reject` | `AccountsController.Reject` |
| `app.use('/api', …)` 404 | `Pipeline.NotFound` → "API endpoint not found." |
| `GET /` and the 12 assets | `Pipeline.NotFound` → `StaticAssets` (same file list) |
| `GET /vendor/jspdf.umd.min.js`, `/vendor/jspdf.plugin.autotable.min.js`, `/vendor/leaflet/leaflet.js`, `/vendor/leaflet/leaflet.css` | `StaticAssets` from `wwwroot/vendor` |
| Final 404 | "Page not found." |
| Error handler | `Pipeline.Errors` → 500 "The server could not complete this request. Please try again." |
| 30-minute cleanup `setInterval` | `CleanupService` (hosted service) |

## What is not identical

See `VERIFICATION.md` → "Differences".
