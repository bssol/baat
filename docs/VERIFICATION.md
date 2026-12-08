# Verification record

## Team account management — 2026-12-03

- Pending-request deletion follow-up: account API and headless Edge checks passed for the one-click Delete button, admin-only authorization, permanent removal, audit retention, username reuse, and protection of accounts with existing chat history. These checks used a disposable database. The build reported NU1900 warnings because NuGet vulnerability metadata was unavailable; compilation and checks succeeded.

- Solution build passed with .NET SDK 10.0.404, zero warnings/errors (`dotnet build Baat.slnx --no-restore --disable-build-servers -m:1`).
- Infrastructure checks passed against a uniquely named disposable database on local SQL Server, including repeatable upgrade from the old user/message schema, chat membership, message persistence, rich content, receipts, edits/deletion, avatar validation and live-session revocation.
- `tests/Baat.Account.Checks` passed against a separate disposable database: admin bootstrap, Pending/Rejected/Active/Deactivated accounts, authorization and privilege escalation rejection, private avatar upload/read/removal, cookie and live SignalR revocation, password reset/replay rejection, role changes, last-admin protection and audit history.
- Headless Edge checks in `tests/browser-accounts.mjs` passed signup and pending notices, approval through the admin screen, role-specific navigation, browser image conversion/upload/removal, deactivation redirect, admin-generated password reset links, password reset screen and mobile layout. Browser console exceptions and the Blazor error banner were checked. Desktop/mobile screenshots were visually inspected; outputs are local under `tests/artifacts/accounts` and excluded from Git.
- API-hosted client now uses `MapStaticAssets` in place of the older static-file/framework middleware, following [Microsoft's Blazor static-file guidance](https://learn.microsoft.com/en-us/aspnet/core/blazor/fundamentals/static-files?view=aspnetcore-10.0). This also resolves fingerprinted JavaScript imports in the hosted client.
- The existing full chat browser runner was updated for approval-based registration and syntax checked, but the entire browser chat suite was not rerun. Live chat coverage in this change comes from the infrastructure and account/SignalR checks above.
- Disposable test databases were removed after the checks. The existing Baat database was not modified during testing. Development configuration selects `adnan` for initial admin setup on next startup; other existing accounts become Pending on upgrade and need approval.
- Builds, database integration and browser checks required execution outside the restricted sandbox. No default/admin password was committed.

Date: 2026-12-01

- `dotnet build Baat.slnx --no-restore --disable-build-servers -m:1`: passed with .NET SDK 10.0.404; zero warnings and errors.
- `dotnet run --project tests/Baat.Infrastructure.Checks --no-restore --disable-build-servers`: passed rich-document validation, 49/50-row boundary checks, unsafe-content rejection, voice container/type checks, multi-tab presence checks, and SQL Server schema generation.
- Live SQL Server checks were skipped because `BAAT_TEST_SQLSERVER` was not configured.
- Browser regression checks were not rerun during this preparation. The README showcase image was adapted from an existing test artifact with AI image editing to display Wali and Ali; it is not an unmodified browser capture.
- Source/configuration pattern scan found no obvious embedded password, API key, or private key. This was a limited review, not an exhaustive security audit.
- Default database configuration uses local Windows authentication. No credentials were added.
- Local uploads, generated test artifacts, IDE settings, build output, environment files, and common certificate/private-key files are excluded by `.gitignore`.

Build and validation required execution outside the restricted sandbox because MSBuild task-host startup was blocked inside it.

Before a public push: choose a license, check the commit author email, and review the staged source/configuration. Before deploying a live service: resolve the production limitations documented in README.

## Demo name update

- Showcase names changed to Wali and Ali.
- Browser runner uses unique login usernames and sets public display names to Wali/Ali; related assertions were updated.
- node --check tests/browser-chat.mjs passed. Live browser checks were not rerun.
