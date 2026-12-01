# Verification record

Date: 2026-12-01

- `dotnet build Baat.slnx --no-restore --disable-build-servers -m:1`: passed with .NET SDK 10.0.404; zero warnings and errors.
- `dotnet run --project tests/Baat.Infrastructure.Checks --no-restore --disable-build-servers`: passed rich-document validation, 49/50-row boundary checks, unsafe-content rejection, voice container/type checks, multi-tab presence checks, and SQL Server schema generation.
- Live SQL Server checks were skipped because `BAAT_TEST_SQLSERVER` was not configured.
- Browser regression checks were not rerun during this preparation. The README screenshot was inspected and copied from an existing test artifact containing generated demo users.
- Source/configuration pattern scan found no obvious embedded password, API key, or private key. This was a limited review, not an exhaustive security audit.
- Default database configuration uses local Windows authentication. No credentials were added.
- Local uploads, generated test artifacts, IDE settings, build output, environment files, and common certificate/private-key files are excluded by `.gitignore`.

Build and validation required execution outside the restricted sandbox because MSBuild task-host startup was blocked inside it.

Before a public push: choose a license, check the commit author email, and review the staged source/configuration. Before deploying a live service: resolve the production limitations documented in README.
