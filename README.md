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

Register two accounts with strong passwords, use separate browser profiles or a private window, and start a direct conversation. No demo accounts are seeded. Development API documentation is available at `https://localhost:7151/swagger`.

## Checks

```powershell
dotnet run --project tests/Baat.Infrastructure.Checks
```

Without `BAAT_TEST_SQLSERVER`, this runs rich-content, voice-container, presence, and SQL schema generation checks; live database checks are skipped. To also run integration checks, set `BAAT_TEST_SQLSERVER` to a dedicated test server connection with create/drop database permission. The runner creates a uniquely named test database and attempts to remove it in cleanup.

Browser checks require Node.js 22+, Chromium/Edge, and running API/client instances connected to a disposable database:

```powershell
$env:BAAT_BROWSER_PATH='C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'
node tests/browser-chat.mjs https://localhost:7242 https://localhost:7151
```

The browser runner creates test users and conversations. Do not run it against a production instance. Optional screenshots go to `BAAT_SCREENSHOT_DIR`; generated test artifacts are excluded from Git.

## Configuration and deployment limitations

- Development generates a temporary JWT signing key when none is configured. For Production, configure `Jwt__Key` as a Base64 value representing at least 32 cryptographically random bytes, and provide `ConnectionStrings__Baat` through your host's secret configuration.
- `src/Baat.Client/wwwroot/appsettings.json` is public browser configuration. Never place secrets there. Set `ApiBaseUrl` to your deployed API URL, or remove the property to use the hosting origin.
- Automatic database creation/upgrades currently run only in Development. Production schema provisioning must be arranged separately; the SQL upgrade file alone is not a complete initial database provisioning process.
- Uploads are stored under `src/Baat.Api/App_Data/files` locally. Production needs persistent private storage and backups.
- Presence is held in process memory. Multiple API instances need coordinated presence and SignalR scaling.
- Configure production HTTPS, allowed origins, host settings, and appropriate operational/security controls before exposing a public service. Public source availability does not imply a production security audit.

## Demo and publishing

The screenshot above is a name-localized showcase image using Wali and Ali, adapted from an existing automated demo. See [the showcase kit](docs/SHOWCASE.md) for the demo sequence, LinkedIn draft, and publishing steps.

No project license has been selected yet. Public visibility alone does not grant a general license to reuse or distribute this code. Existing third-party assets retain their own licenses.
