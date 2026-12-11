# IIS deployment

This procedure publishes and verifies DaHub on IIS on Windows 11, Windows Server 2022 or Windows Server 2025. It was verified on a local Windows 11 site on loopback; Windows Server 2022 is the deployment baseline. IIS installation and site configuration require an elevated Windows session.

## Prepare the local site

`./scripts/publish-iis-site.ps1` automates steps 1–5 below (after `./scripts/setup-windows-host.ps1`); this section records what it must satisfy.

1. In an elevated Windows session, enable IIS Web Server and its management
   console. Install the matching .NET 10 Hosting Bundle **after** IIS so the
   ASP.NET Core Module is registered. Use [Microsoft's IIS hosting guidance](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/?view=aspnetcore-10.0).
   This is full IIS, not IIS Express. Do not enable Windows Authentication or
   install an application-local-password path. `./scripts/setup-windows-host.ps1`
   performs this step on Windows 11, Server 2022 or Server 2025, and also disables
   server TLS 1.0 and 1.1. [Set up DaHub on a new machine](../README.md#set-up-dahub-on-a-new-machine)
2. Select a dedicated local test hostname. Inspect existing port 80/443 bindings
   before adding a site; do not replace an existing site or expose the site to
   the public network. Keep host firewall access limited to the test client.
3. Provision a certificate valid for that hostname and trusted by that client.
   A dedicated lab CA is acceptable for local evidence; do not bypass certificate
   validation or treat a lab CA as production trust. Keep keys in the protected
   certificate store or ignored secret storage, with only necessary ACLs.
4. Publish the exact application revision in Release for Windows and build the
   Angular production output using the existing pinned tooling. Use a dedicated
   app pool/site with narrowly scoped filesystem/log permissions and protected
   configuration. Host the frontend/API on the intended same HTTPS origin.
   Okta publishing requires site-level IIS logging. The publisher configures
   W3C logging for the site and clears query, cookie, referrer and custom fields.
   Follow the [API foundation checklist](api-foundation.md) and authentication
   boundaries; do not use the Angular development server for this verification.
5. Bind HTTP 80 and HTTPS 443 for the test hostname. Under IIS, TLS terminates at
   the IIS listener, so Kestrel protocol settings alone do not prove IIS policy.
   Keep HTTP for redirect only. Record any IIS handling of redirects/errors so
   application error responses retain the intended contract.
6. Use only synthetic lab data and, if database access is exercised, a dedicated
   isolated SQL database with encrypted connectivity and a restricted runtime
   identity. Do not migrate a persistent development database for this check.
   Keep Okta disabled unless a separate authorized tenant test is being performed;
   unauthenticated/503 outcomes can verify redirect and error transport behavior.

## Verify and record

Use a client with automatic redirects disabled for the first request. Check HTTP
port 80 on `/`, `/api/health/live`, an unknown path and a synthetic query string:
each must return **301**, preserve the equivalent HTTPS path/query, and not serve
plaintext application content. Follow the HTTPS URL separately with normal
hostname/certificate validation; require port **443** and trusted certificate
validation without bypass flags.

Record the exact source revision, Windows build, IIS/Hosting Bundle versions,
hostname, certificate validity/trust result and response status/Location values.
Do not capture private keys, cookies, authentication callback queries or tokens.
Verify HTTPS errors as well as successful responses, HSTS of at least one year
with `includeSubDomains`, TLS 1.2 success and TLS 1.0/1.1 rejection at the actual
IIS listener, and the published frontend with no mixed-content/certificate
warnings. Use a controlled lab hostname whose subdomains are safe for HSTS.

Keep local evidence in ignored tool output, never in tracked files. Treat the
local site as verified only after every check above passes. Tests that use an
in-memory test server do not substitute for this IIS run.

## Deployment handoff

A Windows Server 2022 deployment repeats these checks on the real host:
certificate and bindings, redirect, HSTS and TLS, same-origin frontend, and
certificate replacement and recovery. It also confirms that the web app and
worker restart cleanly and connect to SQL. A local Windows 11 run does not stand
in for the deployment checks.
