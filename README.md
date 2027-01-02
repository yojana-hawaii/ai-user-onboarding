# DaHub

DaHub is an employee lifecycle application for organizations that manage onboarding, offboarding and access to internal systems. It uses an Angular frontend, an ASP.NET Core API, SQL Server persistence and a separate background worker. The current development baseline provides sign-in, local permissions, an administrative seed importer, and the job and notification infrastructure. Employee workflow screens have navigation placeholders while workflow execution and live provisioning are under development.

## Prerequisites

Install Git, **PowerShell 7.3 or newer**, the **.NET 10 SDK** (`global.json`), and **Node.js 26.x with npm 11.x**. Use SQL Server 2022 for persistence and the native security checks. Development runs natively on Windows, Windows Server 2022 with IIS is the deployment baseline, and GitHub Actions runs the same verification scripts on Ubuntu.

## Set up DaHub on a new machine

These steps set up DaHub starting from a machine with no OS, no Okta application and no DaHub configuration. Supported hosts:

- **Windows 11** Pro or Enterprise: the development machine.
- **Windows Server 2022**: the deployment baseline.
- **Windows Server 2025**: an evaluated alternative, not yet the baseline.

Use synthetic data throughout. The scripts read private values (hostnames, Okta identifiers, secrets and connection files) only from the ignored `.env` file and `.secrets/` directory.

| Step | What | Script or guide |
| --- | --- | --- |
| 1 | Install and secure the OS | Manual (below) |
| 2 | Install the toolchain and SQL Server | Manual, then `./scripts/check-prerequisites.ps1` |
| 3 | Configure IIS, TLS and the firewall | `./scripts/setup-windows-host.ps1` (elevated) |
| 4 | Development HTTPS, packages and checks | `./scripts/setup-dev-https.ps1`, `./scripts/verify.ps1` |
| 5 | Database, migrations and runtime access | `./scripts/setup-sql-server.ps1` (elevated), `./scripts/test-dev-sql-security.ps1`, `./scripts/test-dev-database.ps1` |
| 6 | Okta application and development settings | Okta admin console, then `./scripts/configure-dev-settings.ps1` |
| 7 | Start DaHub and bootstrap the first admin | `./scripts/start-local.ps1`, `./scripts/bootstrap-first-admin.ps1` |
| 8 | Local IIS site | `./scripts/publish-iis-site.ps1` (elevated) |
| 9 | Worker and notifications | [Background worker](docs/background-worker.md), [Notifications](docs/notifications.md) |
| 10 | Verify the setup | `./scripts/verify.ps1`, `./scripts/verify-security.ps1`, `./scripts/test-e2e.ps1` |

### 1. Install and secure the OS

1. Install one of the supported editions and apply all Windows updates. Record the build number.
2. Turn on BitLocker. On Windows Server, add the feature first with `Install-WindowsFeature BitLocker -IncludeAllSubFeature -IncludeManagementTools -Restart`.
3. Do daily work under a standard account and keep a separate administrator account for elevation only.
4. Set the hostname, a static address and an internal DNS name, for example `dahub.example.test`. Don't expose the host to the public internet.

These steps stay manual because they depend on your network and hardware.

### 2. Install the toolchain and SQL Server

Install the following from their official publishers:

- Git
- PowerShell 7.3 or newer, installed **machine-wide** (MSI, or `winget install --id Microsoft.PowerShell --source winget --scope machine`). A Microsoft Store install exists only for the user who installed it, so a separate administrator account can't launch it elevated.
- the .NET 10 SDK
- Node.js 26.x with npm 11.x
- Gitleaks 8.30.1
- SQL Server 2022, Express or Developer edition. On Server 2025, first confirm in Microsoft's current SQL Server 2022 requirements that it is supported, and which cumulative update it needs.

Also download, but don't run yet, the **.NET 10 ASP.NET Core Hosting Bundle** and **IIS URL Rewrite 2.1**. Step 3 installs them after IIS.

Then clone the repository and check the machine. The check is read-only and fails if a required tool is missing:

```powershell
git clone <repository-url> DaHub
cd DaHub
./scripts/check-prerequisites.ps1
```

### 3. Configure IIS, TLS and the firewall

In an **elevated** PowerShell 7 window, preview the changes and then apply them:

```powershell
./scripts/setup-windows-host.ps1 -HostingBundlePath <hosting-bundle.exe> -UrlRewritePath <rewrite_amd64.msi> -WhatIf
./scripts/setup-windows-host.ps1 -HostingBundlePath <hosting-bundle.exe> -UrlRewritePath <rewrite_amd64.msi>
```

The script detects Windows 11, Server 2022 or Server 2025 and does the following:

- enables full IIS without Windows Authentication, and stops a newly created Default Web Site;
- installs the Hosting Bundle after IIS, then URL Rewrite, accepting only installers with a valid Microsoft signature;
- exports a Schannel registry backup to `%ProgramData%\DaHub\host-backup`, then disables server TLS 1.0 and 1.1;
- with `-AllowedClients <address-or-subnet>`, adds scoped inbound allow rules for ports 80 and 443. Other Windows Firewall rules remain in effect. Review effective inbound policy before publishing to a network.

If it exits with 3010, restart Windows and run it again until it exits with 0.

### 4. Development HTTPS, packages and checks

From the repository root, as your standard account:

```powershell
./scripts/setup-dev-https.ps1 -Trust
npm.cmd --prefix src/dahub-web ci
./scripts/verify.ps1 -InstallBrowsers
```

### 5. Database, migrations and runtime access

In an **elevated** PowerShell 7 window, as a Windows account that is a SQL Server sysadmin, preview and then run the SQL setup. Pass your standard account as the runtime account:

```powershell
./scripts/setup-sql-server.ps1 -RuntimeAccount '<DOMAIN-or-COMPUTER>\<standard-user>' -WhatIf
./scripts/setup-sql-server.ps1 -RuntimeAccount '<DOMAIN-or-COMPUTER>\<standard-user>'
```

The script, with its helper `scripts/sql/DaHubSql.cs`, does the following:

- restricts SQL Server to `127.0.0.1` on a fixed port (1433 by default), pins a non-exportable certificate and forces encryption, restoring the previous settings if the restart fails;
- disables the built-in `sa` login and creates the `DaHub` database;
- applies the checked-in migrations, including `MockProvisioningActions`;
- grants the runtime account only the `dahub_app_runtime` role, and checks it has no broader rights;
- writes `sql-server.cer`, `runtime-connection` and `admin-connection` to `.secrets/sql/`. These use Windows authentication, so they contain no passwords.

Set `DAHUB_SQL_INSTANCE` or `DAHUB_SQL_PORT` in `.env` to use another instance or port. Add `-EnableSqlLogins` only on an isolated test instance, because the database test suite creates a SQL login. Then, still elevated, run the SQL checks:

```powershell
$env:DAHUB_TEST_SQL_CONNECTION_FILE = (Resolve-Path .secrets/sql/admin-connection).Path
./scripts/test-dev-sql-security.ps1
./scripts/test-dev-database.ps1
```

To restore data from another computer instead, see [Windows SQL setup and data transfer](docs/database-foundation.md#windows-sql-setup-and-data-transfer).

### 6. Okta application and development settings

In the Okta admin console, an Okta administrator does the following:

1. Creates an **OIDC Web Application** that uses the authorization code flow.
2. Registers the sign-in redirect URIs `https://localhost:4200/api/auth/callback` and `https://<iis-host>/api/auth/callback`, and the sign-out redirect URIs `https://localhost:4200/api/auth/signed-out` and `https://<iis-host>/api/auth/signed-out`.
3. Applies a sign-in policy that **requires MFA**.
4. Assigns only the intended test users.

Put the private values in ignored files, never in tracked files or on the command line:

- `.env`: `DAHUB_OKTA_ISSUER`, the exact issuer from Okta's metadata, and `DAHUB_OKTA_CLIENT_ID`. Use [.env.example](.env.example) as the template.
- `.secrets/okta-client-secret`: the client secret on a single line, readable only by your account.

Then, as your standard account, store the database and Okta settings in the API's .NET User Secrets:

```powershell
./scripts/configure-dev-settings.ps1
```

Missing Okta inputs disable sign-in in User Secrets, even if it was previously enabled. Use `-DisableOkta` for database-only setup.

[Configure a development tenant](docs/authentication.md#configure-a-development-tenant)

### 7. Start DaHub and bootstrap the first admin

1. Start the services as described in [Daily startup](#daily-startup).
2. Check that `https://localhost:4200/api/health/ready` returns 200.
3. Independently verify the first administrator's Okta subject. Save it with the issuer, display name and your verification reference in `.secrets/first-admin.json`. The fields are listed in `scripts/bootstrap-first-admin.ps1`.
4. As a SQL sysadmin, run the bootstrap once, then delete the JSON file:

   ```powershell
   ./scripts/bootstrap-first-admin.ps1
   ```

   Bootstrap only works on an empty identity registry and then retires itself permanently. To check the result later without changing anything, run `./scripts/bootstrap-first-admin.ps1 -VerifyOnly`.
5. Enroll later users through the authorized enrollment API. [Controlled bootstrap and enrollment](docs/authentication.md#controlled-bootstrap-and-authorized-enrollment)

### 8. Local IIS site

Build as your standard account, then publish from an **elevated** window:

```powershell
dotnet publish src/DaHub.API -c Release -o artifacts/publish/api
npm.cmd --prefix src/dahub-web run build
```

```powershell
./scripts/publish-iis-site.ps1 -HostName <iis-host> -TrustCertificate -EnableOkta -WhatIf
./scripts/publish-iis-site.ps1 -HostName <iis-host> -TrustCertificate -EnableOkta
```

The script does the following:

- creates or updates a dedicated `DaHub` app pool and site under `%ProgramData%\DaHub\iis`, readable only by SYSTEM, Administrators and the pool identity;
- binds HTTP as redirect-only and HTTPS with a non-exportable lab certificate, or with `-CertificateThumbprint`;
- copies the runtime connection and the Okta secret into the protected site settings;
- grants the pool identity the restricted runtime role;
- requires site-level IIS logging with `-EnableOkta` and removes query strings, cookies, referrers and custom fields from the site's logs;
- checks the 301 redirect and both health endpoints.

`-HostName` defaults to `DAHUB_IIS_HOSTNAME` in `.env`, then to `localhost`. Publishing requires the HTTP redirect and trusted HTTPS health probes to pass. A lab certificate must already be trusted on the publishing client or be installed there with `-TrustCertificate`. Then complete the HSTS and TLS checks in [IIS deployment](docs/iis-deployment.md).

### 9. Worker and notifications

Start the worker against the migrated database with `dotnet run --project src/DaHub.API --launch-profile Development -- --worker`. Notifications use mock transport by default. [Background worker](docs/background-worker.md) · [Notifications](docs/notifications.md)

### 10. Verify the setup

1. Run `./scripts/verify.ps1`, `./scripts/verify-security.ps1` and `./scripts/test-e2e.ps1`.
2. Complete the live checks in [Verification and release checks](docs/authentication.md#verification-and-release-checks):
   - an MFA sign-in, and a sign-in denied by policy;
   - unknown and revoked identities rejected;
   - logout, including logout during a provider outage;
   - a session expiring and returning to the original route.
3. Note the commit you tested and the result of each check.

Passing local and mock checks doesn't show that a hosted, live-provider or production setup works.

## Daily startup

After setup, start each service in its own PowerShell 7 terminal from the repository root:

```powershell
./scripts/start-local.ps1 -Service Api
./scripts/start-local.ps1 -Service Web
```

Open `https://localhost:4200`. Angular forwards `/api/**` to `https://localhost:5081` and verifies the API certificate and hostname. Check `https://localhost:4200/api/health/live` to verify the proxy. Use Ctrl+C in each terminal to stop the services.

For SQL-backed development, `./scripts/configure-dev-settings.ps1` points the API to the protected runtime connection file (step 6). Check `https://localhost:4200/api/health/ready` for HTTP 200 after configuring SQL. Without SQL configuration, liveness remains available and readiness returns 503. [Windows SQL setup and data transfer](docs/database-foundation.md#windows-sql-setup-and-data-transfer) · [Same-origin IIS setup](docs/iis-deployment.md)

## Certificate maintenance

The development certificate lasts 90 days and is stored in the ACL-protected, ignored `.certs` directory. Check it with `./scripts/check-dev-https.ps1`. Stop the API and frontend before renewing or removing it, then restart them. The [scripts index](scripts/README.md#maintain) lists the certificate scripts.

## Native verification and security checks

```powershell
./scripts/verify.ps1 -InstallBrowsers  # First run: install Chromium, Firefox and WebKit
./scripts/verify.ps1                   # Builds, migration checks, tests, coverage and formatting
./scripts/verify-security.ps1          # Redacted Git/source scans and dependency audits (requires Gitleaks 8.30.1)
./scripts/format.ps1                   # Explicit source formatting
```

EF tools generate idempotent SQL under the ignored `artifacts/migrations` directory. The ordinary verification run is credential-free. Run [disposable SQL verification](docs/database-foundation.md#native-sql-verification) separately. The security gate fails on secret findings, audited NuGet advisories, npm high or critical findings, or scanner errors. The native npm verification copy retains the pinned Undici and picomatch fixes.

GitHub Actions runs these native scripts. The security job provisions a disposable, loopback-only SQL Server 2022 instance. Repository administrators can inspect existing branch protection with `./scripts/configure-github-security.ps1 -Owner YOUR_OWNER -Repository YOUR_REPOSITORY`.

A weekly `Stale branch report` workflow lists branches with no commits for 14 days in its run summary. It skips main, develop, protected branches and branches with an open pull request, and it deletes nothing. Scheduled runs and manual runs start only after the workflow reaches the default branch.

## Configure and use DaHub

- Set up development sign-in, MFA, first-admin bootstrap and authorized identity enrollment. DaHub uses direct Okta OIDC with a server-side session store for a single API instance. [Authentication and local permissions](docs/authentication.md)
- Prepare a private organization catalog using the [synthetic seed package](examples/organization-seeds.example.json) or the [single-catalog samples](docs/open-source.md#sample-import-files). In Administration, preview and apply the package with an account that has both `templates.manage` and `users.manage`. [Organization seed upload](docs/open-source.md)
- Maintain locations, departments, job titles and specialties in Administration > Reference data with an account that has `templates.manage`. Entries are deactivated rather than deleted, inactive entries stay on existing records, and catalog keys (site code, department name, job title and specialty name) stay unique across active and inactive rows. Every change writes an audit record with the acting user.
- Maintain access templates in Administration > Access templates with an account that has `templates.manage`. Create, edit, clone, activate and deactivate templates, manage their AD and Entra group assignments, and export or import them as CSV. Edits increment the template version. Saved required groups cannot be removed. Two active templates cannot share the exact same criteria, and partial overlaps are shown as warnings. Use the preview panel to choose a hypothetical department, location, job title and specialty and see which active templates match, the combined groups, the resulting license and whether EHR access is required. [Access template administration](docs/api-foundation.md#access-template-administration)
- Import existing staff in Worker import with an account that has `workers.import`, then confirm each record in Worker verification with an account that has `workers.verify`. Import links existing directory accounts by their stable AD and Entra IDs and never creates or changes an account. Repeat imports do not duplicate people, and username, email or ID conflicts stay in review. Imported workers cannot enter lifecycle requests until HR verifies them. In Development, set `DirectoryImport__Mode=Mock` to use a synthetic directory, and apply the `WorkerImportPermissions` migration first. [Existing-worker import](docs/api-foundation.md#existing-worker-import)
- Submit a new hire in Onboarding with an account that has `requests.submit` and `workers.verify` (HR or Admin). Enter the employee details and manager, choose departments, locations, job titles and specialties with one primary each, then review the matched access templates and submit. Submitting records you as the worker's HR verifier and stores revision 1 of the request for manager approval. Set `Onboarding__EmailDomain` to the domain for suggested email addresses. [New-hire onboarding requests](docs/api-foundation.md#new-hire-onboarding-requests)
- Decide pending requests in Approvals with an account that has `approvals.action` (Manager or Admin). You see the requests routed to you as the worker's manager, or as that manager's current delegate. Each card shows the revision's worker details, templates, groups, license and EHR flag. Approve or reject with an optional comment. Unanswered approvals remind at 48 hours and escalate at 72 up the original manager's reporting line (4 and 8 hours for urgent requests); the worker process sends reminders and escalates. Set `Notifications__ApprovalFallback` so HR and IT hear about approvals nobody can decide. [Approval routing and decisions](docs/api-foundation.md#approval-routing-and-decisions)
- Assign a dated approval delegate in Approval delegation as a manager, or for any manager in Delegation backup as HR or Admin. Delegates must be active app users who can approve. A manager's delegations cannot overlap, and times are entered and shown in Honolulu time. To change dates, revoke the delegation and assign a new one. Assignments and revocations are audited. [Approval delegation](docs/api-foundation.md#approval-delegation)
- Rehire an offboarded or disabled worker in Rehire with an account that has `workers.verify`. HR confirms the worker type, dates, manager and primary assignments for the new employment period, and access is evaluated again from them. IT then records in Rehire accounts, with `workers.import`, whether the period reuses one of the person's own accounts or needs a replacement, with a reason. Earlier periods and accounts are kept unchanged. [Rehire and account history](docs/api-foundation.md#rehire-and-account-history)
- Start the optional worker against a configured development database after applying the required migrations, including `MockProvisioningActions`. Notification delivery defaults to mock transport. [Background worker](docs/background-worker.md) · [Notification configuration](docs/notifications.md)
- Configure logging, dependency health and HTTPS for your hosting environment. [API configuration](docs/api-foundation.md) · [Windows IIS setup](docs/iis-deployment.md)

## Project layout

| Path | Contents |
| --- | --- |
| `src/DaHub.API` | API endpoints, authentication, local authorization and worker entry point |
| `src/DaHub.Core` | Domain entities and contracts |
| `src/DaHub.Infrastructure` | SQL Server persistence, migrations, jobs and notifications |
| `src/dahub-web` | Angular frontend and browser tests |
| `tests` | Backend unit and integration tests |
| `scripts` | Host setup, prerequisite checks, formatting and verification commands. [Scripts index](scripts/README.md) |
| `docs` | Setup, architecture and integration guides for each area |
| `docs/history` | Dated PR and security verification records for this project; not needed to set up or use DaHub |

## API documentation and quality checks

Swagger UI is available at https://localhost:5081/swagger and its OpenAPI document at https://localhost:5081/openapi/v1.json when the API runs in Development. Documentation is disabled in Staging and Production. The document describes process liveness and SQL readiness, including readiness failure responses.

Run ./scripts/verify.ps1 for Release builds and .NET analyzers, backend tests with merged coverage, dotnet format, Angular ESLint, the production frontend build, Vitest coverage, Prettier and Chromium, Firefox and WebKit browser tests.

Run ./scripts/test-e2e.ps1 to run just browser tests. Playwright starts Angular on loopback and checks it against a separate loopback API that uses isolated development configuration. Use -InstallBrowsers to install binaries with the lockfile's Playwright version. SQL integration tests run separately.

The verification gate requires at least 80% coverage.

- Backend: at least 80% line coverage in every DaHub application assembly, using merged unit and integration results. The minimum assembly result controls the gate. EF-generated migrations, SDK-generated sources and compiler-generated automatic properties are excluded; handwritten configuration, database validation and API code remain included. Migration behavior is checked separately against SQL Server.
- Frontend: statements, branches, functions and lines, each at 80%, including untested src/app TypeScript files. Test files and the main.ts bootstrap entry point are outside this application-code scope.

Reports are stored in artifacts/coverage, src/dahub-web/coverage, src/dahub-web/playwright-report, and src/dahub-web/test-results. Backend validation discards old coverage before merging the current run. Browser reports retain failure traces and screenshots.

Tool documentation includes [Angular coverage](https://angular.dev/guide/testing/code-coverage), [Coverlet MSBuild](https://github.com/coverlet-coverage/coverlet/blob/master/Documentation/MSBuildIntegration.md), [ASP.NET OpenAPI](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0), and [Playwright browsers](https://playwright.dev/docs/browsers).

Browser coverage uses desktop Chromium, Firefox and WebKit. Native Safari on macOS remains a separate release check.

For application behavior, follow TDD: write a test that fails for the intended behavior, implement the smallest change that passes, refactor while tests remain green, run the relevant checks, and commit. Backend tests use xUnit; component tests use Angular TestBed/Vitest; browser workflows use Playwright. See [Contributing](CONTRIBUTING.md) for security and synthetic-data conventions.

DaHub includes the [GNU General Public License v3 text](LICENSE).
