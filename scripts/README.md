# Scripts

Run every script from the repository root in PowerShell 7. Scripts marked **elevated** need an administrator session. Private values come only from the ignored `.env` file and `.secrets/` directory; see [`.env.example`](../.env.example). For the full order, follow [Set up DaHub on a new machine](../README.md#set-up-dahub-on-a-new-machine).

## Set up a machine

| Script | What it does |
| --- | --- |
| `check-prerequisites.ps1` | Read-only check of the OS, toolchain, SQL Server, IIS and TLS settings. Changes nothing. |
| `setup-windows-host.ps1` | **Elevated.** Turns on IIS, installs the ASP.NET Core Hosting Bundle and URL Rewrite, turns off TLS 1.0/1.1 and optionally adds firewall rules. Supports `-WhatIf`. |
| `setup-sql-server.ps1` | **Elevated.** Secures a local SQL Server instance (loopback only, pinned certificate, forced encryption, `sa` disabled), creates the database, applies migrations and grants restricted runtime access. Supports `-WhatIf`. |
| `setup-dev-https.ps1` | Creates the development HTTPS certificate for the API and frontend. Add `-Trust` to trust it for your account. |
| `configure-dev-settings.ps1` | Stores the local database and Okta settings in the API's .NET User Secrets. |

## Run DaHub

| Script | What it does |
| --- | --- |
| `start-local.ps1` | Starts the API (`-Service Api`) or the Angular frontend (`-Service Web`) for development. |
| `bootstrap-first-admin.ps1` | Enrolls the first administrator once, from `.secrets/first-admin.json`. Use `-VerifyOnly` to check an existing bootstrap. |
| `publish-iis-site.ps1` | **Elevated.** Publishes DaHub to a dedicated IIS site on one HTTPS origin, with optional Okta sign-in. Supports `-WhatIf`. |

## Check your work

| Script | What it does |
| --- | --- |
| `verify.ps1` | Full build, analyzers, tests with coverage gates, formatting and browser tests. CI runs it. |
| `verify-security.ps1` | Secret scan of the source and Git history, and NuGet and npm dependency audits. Needs Gitleaks. CI runs it. |
| `test-e2e.ps1` | Browser tests in Chromium, Firefox and WebKit against an isolated API. |
| `test-dev-sql-security.ps1` | SQL Server encryption and unsafe-feature checks. Needs `DAHUB_TEST_SQL_CONNECTION_FILE`. |
| `test-dev-database.ps1` | Migrations, constraints, rollback and runtime permissions on a disposable database. Needs `DAHUB_TEST_SQL_CONNECTION_FILE`. |
| `test-dev-https.ps1` | Tests the development certificate scripts with temporary certificates. |
| `test-windows-setup.ps1` | Tests temporary Windows ACLs and uses fixtures for IIS publishing and firewall rules. |
| `format.ps1` | Applies backend and frontend formatting. |

## Maintain

| Script | What it does |
| --- | --- |
| `check-dev-https.ps1` | Checks that the development certificate is trusted and not close to expiry. |
| `renew-dev-https.ps1` | Replaces the development certificate. Stop the API and frontend first. |
| `remove-dev-https.ps1` | Removes the development certificate and its trust. Stop the API and frontend first. |
| `configure-github-security.ps1` | For repository administrators: inspects GitHub security settings and branch protection, and applies them with `-Apply`. |

## Used by other scripts

You don't run these directly.

| File | Used by |
| --- | --- |
| `dahub-env.ps1` | Shared helpers for the setup scripts. |
| `dahub-iis.ps1` | IIS pool validation, firewall rules and publish checks. |
| `sql/DaHubSql.cs` | SQL helper run by `setup-sql-server.ps1`, `publish-iis-site.ps1` and `bootstrap-first-admin.ps1`. |
| `sql/grant-runtime.sql` | Grants and checks restricted runtime access for SQL setup and IIS, and is exercised on a disposable database. |
| `bootstrap-admin.sql` | The one-time first-admin batch run by `bootstrap-first-admin.ps1`. |
| `manage-dev-https.ps1` | The certificate logic behind the `*-dev-https.ps1` scripts. |
| `initialize-verification-npm.ps1` | Prepares the pinned npm copy used by the verification and formatting scripts. |
