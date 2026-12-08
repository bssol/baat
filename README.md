# Baat

A real-time chat application built with ASP.NET Core, Blazor WebAssembly, SignalR, and SQL Server.

![Baat desktop chat with a voice message](docs/images/desktop-chat.png)

## Features

- User registration and login with ASP.NET Core Identity and browser authentication cookies.
- Direct messages, channels, and channel membership.
- Real-time messaging, online/away/offline presence, and delivery/read receipts.
- Rich message formatting, pasted tables, and CSV attachments for large pasted tables.
- Message editing and deletion.
- Image/file attachments and browser-recorded voice notes, with a 10 MB upload limit.
- Responsive chat interface for desktop and mobile.

These features are implemented in the source. This is a portfolio project under development, with the deployment limitations described below.

## Technology and structure

| Project | Responsibility |
| --- | --- |
| `src/Baat.Api` | ASP.NET Core endpoints, authentication, and hosted client |
| `src/Baat.Client` | Blazor WebAssembly interface and browser integrations |
| `src/Baat.Application` | Chat handlers, contracts, and validation |
| `src/Baat.Domain` | Users, conversations, messages, attachments, and receipts |
| `src/Baat.Infrastructure` | EF Core SQL Server persistence, SignalR, and local file storage |
| `src/Shared` | Shared rich-content validation |
| `tests/Baat.Infrastructure.Checks` | Executable validation and optional database integration checks |
| `tests/browser-chat.mjs` | Chromium browser regression checks |

Targets .NET 10. The root `global.json` selects an installed stable .NET 10 SDK.

## Run locally

Prerequisites: .NET 10 SDK, SQL Server (or SQL Server Express/LocalDB), and a modern browser. The examples below use PowerShell.

```powershell
dotnet restore Baat.slnx
dotnet build Baat.slnx
dotnet dev-certs https --trust
```

Configure a connection to your own development SQL Server using an environment variable in the terminal that will run the API:

```powershell
$env:ConnectionStrings__Baat='Server=(localdb)\MSSQLLocalDB;Database=Baat;Integrated Security=true;TrustServerCertificate=true'
dotnet run --project src/Baat.Api --launch-profile https
```

The checked-in default connection uses the local SQL Server instance (`Server=.`) with Windows authentication. Override it as above if you use LocalDB or a different instance. Never commit database passwords.

In Development, startup creates the database if absent and applies the project's schema upgrade routine. Use a dedicated development database and a login with permission to create/update it.

Open **https://localhost:7151**. The API hosts the Blazor client. Alternatively, start the standalone client in a second terminal:

```powershell
dotnet run --project src/Baat.Client --launch-profile https
```

Open **https://localhost:7242** for the standalone client. Its configuration points to the API at `https://localhost:7151/`.

New account requests remain Pending until an administrator approves them. Development config selects the existing `adnan` account as the initial administrator. On a fresh database, supply `BootstrapAdmin__Password` through environment configuration to create that account. No default password is stored. Once any administrator exists, bootstrap does not promote accounts again. Remove the bootstrap password after initial setup. Production must explicitly configure `BootstrapAdmin__UserName`.

Sign in as the administrator and open **Manage users** from the left rail (`/admin/users`). Approve your team's requests, then use separate browser profiles or a private window to start a conversation. Existing accounts also become Pending when an older database is upgraded; their conversations and messages are preserved. Only the selected initial admin is activated automatically. Development API documentation is available at `https://localhost:7151/swagger`.

## Team accounts and profile pictures

- Admins can approve/reject requests, edit display names, change Admin/Member roles, deactivate/reactivate accounts and review the latest 100 admin activity entries. Pending requests have a one-click Delete action that permanently removes the unused account and records the username in the audit history. Accounts with chat history cannot be deleted, including older accounts made Pending by an upgrade; deactivate those accounts instead. The last active admin cannot be removed or demoted.
- Pending, Rejected and Deactivated accounts cannot access contacts, conversations, attachments, avatars or the chat hub. Status/role changes revoke existing cookies and live connections; the user must sign in again after approval/reactivation.
- Admins can create a single-use password reset link, valid for one hour, and share it privately with the user. Issuing a new link revokes older links and existing sessions. Passwords are never shown to admins. Persistent ASP.NET Data Protection keys are needed for reset links and cookies to survive server restarts/deployment.
- My profile supports JPEG/PNG uploads and picture removal. The browser resizes pictures to fit 512 × 512 before upload. Originals must be at most 10 MB; the server accepts at most 2 MB with dimensions up to 2048 × 2048. Pictures are stored in SQL Server and served only to authenticated active users. Initials remain the fallback when no image is available.

## Checks

```powershell
dotnet run --project tests/Baat.Infrastructure.Checks
```

Without `BAAT_TEST_SQLSERVER`, this runs rich-content, voice-container, presence, and SQL schema generation checks; live database checks are skipped. To also run integration checks, set `BAAT_TEST_SQLSERVER` to a dedicated test server connection with create/drop database permission. The runner creates a uniquely named test database and attempts to remove it in cleanup.

Account/API integration checks create a separate disposable database and cover approval, admin permissions, private avatars, HTTP/SignalR revocation, password resets and last-admin protection:

```powershell
$env:BAAT_TEST_SQLSERVER='Server=.;Integrated Security=true;TrustServerCertificate=true'
# Optional: include targeted UI checks and local screenshots in tests/artifacts/accounts.
$env:BAAT_TEST_BROWSER='C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'
dotnet run --project tests/Baat.Account.Checks
```

Browser checks require Node.js 22+, Chromium/Edge, and running API/client instances connected to a disposable database:

```powershell
$env:BAAT_BROWSER_PATH='C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'
$env:BAAT_TEST_ADMIN_USER='your-disposable-test-admin'
$env:BAAT_TEST_ADMIN_PASSWORD='<set a test-only password>'
node tests/browser-chat.mjs https://localhost:7242 https://localhost:7151
```

The browser runner creates test users and conversations. Do not run it against a production instance. Optional screenshots go to `BAAT_SCREENSHOT_DIR`; generated test artifacts are excluded from Git.

## Configuration and deployment limitations

- Development generates a temporary JWT signing key when none is configured. For Production, configure `Jwt__Key` as a Base64 value representing at least 32 cryptographically random bytes, and provide `ConnectionStrings__Baat` through your host's secret configuration.
- `src/Baat.Client/wwwroot/appsettings.json` is public browser configuration. Never place secrets there. Set `ApiBaseUrl` to your deployed API URL, or remove the property to use the hosting origin.
- Automatic database creation/upgrades run in Development, or with an explicit `Database__UpgradeOnStartup=true` configuration. Production schema changes should be applied during a planned deployment with a backup; the SQL upgrade file alone is not a complete initial database provisioning process.
- Uploads are stored under `src/Baat.Api/App_Data/files` locally. Production needs persistent private storage and backups.
- Presence is held in process memory. Multiple API instances need coordinated presence and SignalR scaling.
- If the frontend and API run on different origins in production, set `Cors:AllowedOrigins` in the deployed API's `appsettings.json` to the frontend origins, for example `https://chat.example.com`. Use the scheme, hostname, and port (if needed), with no path or trailing slash. Requests from the API's own origin work without a CORS entry.
- Configure production HTTPS, host settings, and appropriate operational/security controls before exposing a public service. Public source availability does not imply a production security audit.

## Demo and publishing

The screenshot above is a name-localized showcase image using Wali and Ali, adapted from an existing automated demo. See [the showcase kit](docs/SHOWCASE.md) for the demo sequence, LinkedIn draft, and publishing steps.
Licensed under the [MIT License](LICENSE). Third-party assets retain their own licenses.
