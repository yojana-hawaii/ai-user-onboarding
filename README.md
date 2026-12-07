# DaHub

DaHub is an employee lifecycle application for organizations that manage onboarding, offboarding and access to internal systems. It uses an Angular frontend, an ASP.NET Core API, SQL Server persistence and a separate background worker. The current development baseline provides sign-in, local permissions, an administrative seed importer, and the job and notification infrastructure. Employee workflow screens have navigation placeholders while workflow execution and live provisioning are under development.

## Prerequisites

Install Git, **PowerShell 7.3 or newer**, the **.NET 10 SDK** (`global.json`), and **Node.js 26.x with npm 11.x**. Use SQL Server 2022 for persistence and the native security checks. Windows Server 2022 and IIS remain the deployment baseline.

## First setup and daily startup

On a new Windows workstation, generate and trust a development certificate and install frontend dependencies from the lockfile:

```powershell
./scripts/setup-dev-https.ps1 -Trust
npm.cmd --prefix src/dahub-web ci
```

From the repository root, start each service in its own PowerShell 7 terminal:

```powershell
./scripts/start-local.ps1 -Service Api
./scripts/start-local.ps1 -Service Web
```

Open `https://localhost:4200`. Angular forwards `/api/**` to `https://localhost:5081` and verifies the API certificate and hostname. Check `https://localhost:4200/api/health/live` to verify the proxy. Use Ctrl+C in each terminal to stop the services.

For SQL-backed development, point `Database__ConnectionStringFile` to the absolute path of a protected runtime connection file in the API terminal before starting the service. Check `https://localhost:4200/api/health/ready` for HTTP 200 after configuring SQL. Without SQL configuration, liveness remains available and readiness returns 503. [Windows SQL setup and data transfer](docs/database-foundation.md#windows-sql-setup-and-data-transfer) · [Same-origin IIS setup](docs/windows-11-iis-verification.md)

## Certificate maintenance

```powershell
./scripts/check-dev-https.ps1   # Check trust, key pairing and the 14-day renewal window
./scripts/test-dev-https.ps1    # Windows-only isolated ownership and rollback tests
```

Stop the native API and frontend before running `./scripts/renew-dev-https.ps1` or `./scripts/remove-dev-https.ps1`. These commands only manage the Windows user's own DaHub development certificate. The 90-day certificate and key are stored in the ACL-protected, ignored `.certs` directory. Renewal stages replacements, preserves the old pair on failure, and removes obsolete trust and private keys. Restart the development services after renewal.

## Native verification and security checks

```powershell
./scripts/verify.ps1 -InstallBrowsers  # First run: install Chromium, Firefox and WebKit
./scripts/verify.ps1                   # Builds, migration checks, tests, coverage and formatting
./scripts/verify-security.ps1          # Redacted Git/source scans and dependency audits (requires Gitleaks 8.30.1)
./scripts/format.ps1                   # Explicit source formatting
```

EF tools generate idempotent SQL under the ignored `artifacts/migrations` directory. The ordinary verification run is credential-free. Run [disposable SQL verification](docs/database-foundation.md#native-sql-verification) separately. The security gate fails on secret findings, audited NuGet advisories, npm high or critical findings, or scanner errors. The native npm verification copy retains the pinned Undici and picomatch fixes.

GitHub Actions runs these native scripts. The security job provisions a disposable, loopback-only SQL Server 2022 instance. Repository administrators can inspect existing branch protection with `./scripts/configure-github-security.ps1 -Owner YOUR_OWNER -Repository YOUR_REPOSITORY`.

## Configure and use DaHub

- Set up development sign-in, MFA, first-admin bootstrap and authorized identity enrollment. DaHub uses direct Okta OIDC with a server-side session store for a single API instance. [Authentication and local permissions](docs/authentication.md)
- Prepare a private organization catalog using the [synthetic seed package](examples/organization-seeds.example.json). In Administration, preview and apply the package with an account that has both `templates.manage` and `users.manage`. [Organization seed upload](docs/open-source.md)
- Maintain locations, departments, job titles and specialties in Administration > Reference data with an account that has `templates.manage`. Entries are deactivated rather than deleted, inactive entries stay on existing records, and catalog keys (site code, department name, job title and specialty name) stay unique across active and inactive rows. Every change writes an audit record with the acting user.
- Start the optional worker against a configured development database after applying the required migrations, including `MockProvisioningActions`. Notification delivery defaults to mock transport. [Background worker](docs/background-worker.md) · [Notification configuration](docs/notifications.md)
- Configure logging, dependency health and HTTPS for your hosting environment. [API configuration](docs/api-foundation.md) · [Windows IIS setup](docs/windows-11-iis-verification.md)

## Project layout

| Path | Contents |
| --- | --- |
| `src/DaHub.API` | API endpoints, authentication, local authorization and worker entry point |
| `src/DaHub.Core` | Domain entities and contracts |
| `src/DaHub.Infrastructure` | SQL Server persistence, migrations, jobs and notifications |
| `src/dahub-web` | Angular frontend and browser tests |
| `tests` | Backend unit and integration tests |
| `scripts` | Setup, formatting and verification commands |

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
