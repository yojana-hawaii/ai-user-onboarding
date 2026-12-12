# Development toolchain decision (historical)

Record of the November 2026 move to native Windows tooling, kept for reference. For current setup, follow [Set up DaHub on a new machine](../../README.md#set-up-dahub-on-a-new-machine) and the [scripts index](../../scripts/README.md).

DaHub runs directly on Windows for local development. The deployment baseline is Windows Server 2022 with IIS and SQL Server 2022. GitHub Actions runs the verification scripts with native tools on Ubuntu runners.

## Native Windows setup

1. Install Git, PowerShell 7.3 or newer, the .NET 10 SDK, and Node.js 26.x with npm 11.x. The repository's [SDK configuration](../../global.json) selects an installed .NET 10 feature band, and the [frontend lockfile](../../src/dahub-web/package-lock.json) pins frontend and browser-test dependencies. Run `./scripts/check-prerequisites.ps1` to confirm the installed versions. [Set up DaHub on a new machine](../../README.md#set-up-dahub-on-a-new-machine)
2. From the repository root, run `./scripts/setup-dev-https.ps1 -Trust` and `npm.cmd --prefix src/dahub-web ci`. [Windows startup instructions](../../README.md#daily-startup)
3. Start the API with `./scripts/start-local.ps1 -Service Api` and the frontend in a second PowerShell terminal with `./scripts/start-local.ps1 -Service Web`. Open [DaHub](https://localhost:4200). The Angular proxy forwards `/api/**` to `https://localhost:5081` with certificate and hostname verification.
4. Configure a SQL Server 2022 development instance for encrypted connections and point the API to a protected runtime connection file. [Windows SQL setup and data transfer](../database-foundation.md#windows-sql-setup-and-data-transfer)

## Verification evidence

For the first browser verification run, use `./scripts/verify.ps1 -InstallBrowsers`. Subsequent runs can use `./scripts/verify.ps1` for builds, tests, coverage, offline migration checks and formatting. The functional suite is credential-free. [Verification commands and scope](../../README.md#native-verification-and-security-checks)

Install Gitleaks 8.30.1 and run `./scripts/verify-security.ps1` for redacted source and Git-history scans, NuGet and npm audits, and the installed-copy npm regressions. Run the SQL security and disposable database suites separately with a protected connection file for an isolated SQL test instance. [Native SQL verification](../database-foundation.md#native-sql-verification)

The November 30 record documents the native development and CI transition. The December 1 entry records the local SQL and IIS verification. [Native development and CI record](development-security.md#native-windows-and-ci-tooling--november-30-2026) · [Local SQL and IIS record](development-security.md#sqlexpress-and-iis-verification--december-1-2026)

## Sprint coverage and remaining work

The repository provides offline migration verification, Development-only OpenAPI, Angular ESLint, .NET analyzers, formatting, and an 80% coverage gate for each backend application assembly and each frontend coverage metric. Browser smoke tests use Chromium, Firefox, and WebKit. Native Safari on macOS remains a separate acceptance check. Both frontend environments use the same relative `/api` base. [Quality checks and coverage](../../README.md#api-documentation-and-quality-checks)

## HTTPS development update

The development certificate is managed by the Windows scripts. Use `./scripts/check-dev-https.ps1` to check trust, key pairing and the renewal window. Keep the key in the ignored, ACL-protected `.certs` directory. For a published IIS site, follow the separate local verification procedure and use the deployment's approved certificate. [Certificate maintenance](../../README.md#certificate-maintenance) · [Local IIS verification](../iis-deployment.md)

On November 8, 2026, the historical local run passed 8 unit tests, 5 credential-free API integration tests, 3 component and routing tests, and 6 browser smoke tests. Merged backend line coverage was 94.91% and all four frontend metrics were 100%. Swagger UI and OpenAPI returned HTTPS 200 with certificate verification enabled. [Historical browser verification](development-security.md#cross-browser-test-image--november-8-2026)

## Dependency integration — November 14, 2026

The dated integration records preserve the versions and test scope of the November dependency candidates. Use the checked-out manifests and lockfile for the current versions. [November 14 integration record](development-security.md#dependabot-integration--november-14-2026) · [Final candidate verification](development-security.md#final-dependency-integration-candidate--november-17-2026)
