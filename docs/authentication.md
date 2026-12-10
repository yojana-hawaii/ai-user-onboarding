# Okta sign-in and application sessions

Phase 1 uses direct Okta OIDC sign-in with MFA (AUTH-01). Direct Entra ID and Auth0 sign-in are deferred.

DaHub uses the ASP.NET Core OpenID Connect handler with authorization code flow and PKCE. Only the configured Okta issuer is trusted. The handler validates signed ID tokens, audience, lifetime, state, correlation and nonce. Application access requires an existing active `AppExternalIdentities` row with `ProviderKey = 'Okta'`, an exact issuer/subject pair, no revocation timestamp, and an active linked `AppUser`. Email, UPN, provider groups and provider roles cannot enroll users or grant privileges.

After complete protocol validation, login updates `LastLoginAt` and appends a `Login` audit event with stable `ActorUserId`. The session principal contains local user ID, local identity-link ID, display name, local UPN snapshot, authorization version and locally resolved permission keys. Each authenticated request rechecks account/link activity and `AuthorizationVersion` in SQL. Inactive or revoked accounts/links invalidate the session. A version mismatch on an active account reloads its local permission union and verifies the version again before replacing/renewing the server-side principal. Concurrent changes during refresh fail closed. Database failures deny access through the exception handler; no cached authorization fallback is used. Local permission and resource policies are implemented for WBS 1.4; authorized enrollment APIs and a deployment-only first-Admin batch are implemented below; enrollment UI and role administration remain separate work; an authenticated session alone must never authorize employee provisioning.

## Deferred providers

Future Entra ID and Auth0 connections must validate a trusted issuer, enforce MFA equivalent to the Okta policy (AUTH-05), and use explicit, audited issuer and subject links to existing `AppUsers.Id` values. Preserve local roles, session protections, and audit history. Verify login and logout for each provider before enabling it.

## Configure a development tenant

1. An Okta administrator creates an **OIDC Web Application** using authorization code flow and a client secret. Assign only intended users. Configure its application sign-in policy to **require MFA**; do not create a password-only policy exception. MFA enforcement is an Okta policy requirement and must be verified in that tenant before release.
2. Register exactly `https://localhost:4200/api/auth/callback` as sign-in redirect URI and `https://localhost:4200/api/auth/signed-out` as sign-out redirect URI. These are frontend-origin URLs: Angular proxies `/api/**` to the backend, including callbacks. Use the deployment's HTTPS origin in other environments.
3. For native Development, store `Okta:ClientSecret` in the DaHub API project’s .NET User Secrets. To use an existing ignored development credential file, run the following from the repository root. The credential is passed through standard input.

   ```powershell
   $project = 'src/DaHub.API/DaHub.API.csproj'
   $secret = (Get-Content -Raw -LiteralPath '.secrets/okta-client-secret' -ErrorAction Stop).Trim()
   try {
       if (-not $secret) { throw 'The Okta client secret file is empty.' }
       @{ 'Okta:ClientSecret' = $secret } | ConvertTo-Json -Compress |
           dotnet user-secrets set --project $project
       if ($LASTEXITCODE -ne 0) { throw 'Could not store the Okta client secret in User Secrets.' }
       dotnet user-secrets remove 'Okta:ClientSecretFile' --project $project
       if ($LASTEXITCODE -ne 0) { throw 'Could not remove the old Okta secret file setting from User Secrets.' }
   } finally {
       Remove-Variable secret
   }
   ```

   The command removes the old file setting from the API project's User Secrets. Set the non-secret settings below in the native API process. Use the exact issuer from trusted Okta metadata, the application client ID, and the registered frontend origin. Clear any `Okta__ClientSecretFile` or `Okta__ClientSecret` override from that native process so User Secrets is the sole credential source.

   ```text
   Okta__Enabled=true
   Okta__Issuer=<verified issuer>
   Okta__ClientId=<application client ID>
   Okta__PublicOrigin=https://localhost:4200
   ```

   For the localhost IIS site, set the public origin to `https://localhost` and register `https://localhost/api/auth/callback` and `https://localhost/api/auth/signed-out` in Okta. IIS can supply its credential through `Okta__ClientSecretFile` pointing to an ignored, ACL-protected file readable by the API identity.
4. Enroll the independently verified issuer and subject through the controlled bootstrap or authorized enrollment process below.
5. After HTTPS and database setup, use the native startup commands in [the README](../README.md#first-setup-and-daily-startup) or start the IIS site. Unconfigured login returns 503. Enabling sign-in with missing secrets or invalid settings fails startup. Set `AllowedHosts` to the deployment hostname and keep the API and frontend on the same HTTPS origin.

## Session and CSRF boundaries

- `__Host-DaHub.Session` is Secure, HttpOnly, SameSite=Lax, path `/`, without a Domain or persistent expiry. It holds a protected random session reference. ID tokens used for Okta logout remain in the server-side ticket; access and refresh tokens are discarded. Angular receives no OAuth tokens and uses no browser token storage.
- The bounded session store is **process-local**, supports **one API instance**, and deliberately invalidates all sessions on process restart or eviction. This deployment does not support multiple replicas or sessions surviving restarts. A shared store with atomic renewal/revocation and shared protected Data Protection keys must replace it before introducing multiple API instances. Do not add sticky routing as a substitute for shared revocation.
- Expiry slides on each authenticated request, with rejection at 30 minutes of inactivity. Closing the browser does not provide a revocation guarantee; use logout. Logout removes the server ticket before attempting Okta logout, so local revocation survives provider failure and a copied old cookie cannot restore it. Concurrent renewal cannot recreate a removed session.
- `GET /api/auth/session` returns local ID, display name and permission keys, or 401. API challenges return 401/403 without redirecting XHR to Okta. The Angular interceptor sends expired protected requests to `/api/auth/login` with the current local route. Login return URLs must be rooted local paths, excluding network paths, backslashes and control characters.
- `GET /api/auth/antiforgery` requires a valid session and returns a request proof paired with a Secure, HttpOnly, SameSite=Strict antiforgery cookie. Mutating `/api/**` requests require `X-XSRF-TOKEN` or the standard hidden form field. The OIDC middleware consumes its callbacks before application CSRF middleware and validates its own state/nonce/correlation. Logout is a POST form with this proof; GET cannot sign out. All auth responses use `no-store`.
- Provider logout returns only through the registered signed-out callback and a protected state containing the fixed application origin. Unsolicited provider front-channel logout is disabled; local account/link revocation is checked on the next request.

Never log HTTP bodies/cookies, authorization headers, callback query parameters or raw provider responses. Protocol-handler logging is disabled because provider error descriptions and protocol exceptions may contain sensitive response data. Preserve this filter, the configured ASP.NET request logging level and default IdentityModel PII suppression. Production TLS termination, protected secret/key storage and log retention need deployment validation.

## Verification and release checks

`scripts/verify.ps1` runs signed synthetic OIDC protocol tests (including issuer, audience, signature, expiry, nonce and state rejection), local identity/revocation tests, cookie/CSRF/logout replay tests, session-store time tests, UI/interceptor tests and three-engine browser smoke tests. These use an isolated in-memory test database and a simulated provider; they do not contact Okta or establish live MFA enforcement. Existing SQL schema tests separately validate the binary issuer/subject collation.

Before release, an administrator must validate a permitted MFA sign-in and denied policy outcome in the configured Okta tenant, unknown and revoked identity rejection, actual redirect/logout registration, logout after provider outage, expiry/return routing and production TLS/secret controls. No tenant registration, real credentials, production enrollment or live MFA validation is performed by this implementation.

Framework reference: [ASP.NET Core OIDC web authentication](https://learn.microsoft.com/aspnet/core/security/authentication/configure-oidc-web-authentication). The implementation retains the framework's state, nonce and token validation rather than implementing a custom OAuth protocol.

## Controlled bootstrap and authorized enrollment — WBS 1.3.4

`scripts/bootstrap-admin.sql` is a deployment-only, parameterized SQL batch. It is never called by the API, sign-in flow or organization importer. A deployment operator must independently verify the intended person's exact Okta subject and the configured trusted issuer, obtain environment-specific setup authorization, and retain an approved verification reference. An email/UPN lookup or a provider group is not that verification. The batch does not contact Okta or validate MFA.

Use a restricted deployment connection against the intended migrated database. Bind `@Issuer` (nvarchar(400)), `@Subject` (nvarchar(255)), `@DisplayName` and `@VerificationReference` (nvarchar(200)) to the reviewed values. SQL tooling that does not support parameters can prepend equivalent typed declarations in a private, ACL-restricted invocation under ignored `organization-data/`. Never put populated invocations, real subjects or connection credentials in source control, public artifacts or command-line arguments. The verification reference must identify the approved verification record without including credentials, tokens or raw provider responses.

The serializable batch obtains a transaction-owned application lock, requires an empty local user/identity/assignment registry and an active local Admin grant containing `users.manage`, then creates only the verified local user, Okta link, Admin assignment and audit record. The audit identifies `system:bootstrap` as the deployment actor, with null ActorUserId and a stable target user/role ID plus verification reference in JSON. The first user is not impersonated as the deployment operator. All writes roll back together. The `AdminBootstrapped` audit permanently retires this path, including after deactivation or loss of the original account. This is not an account-recovery mechanism.

After setup, remove the populated invocation and temporary deployment access; never include them in the runtime API environment. The read-only reusable batch remains available for fresh installations; the database latch permanently disables it on an initialized installation. Recovery requires a separately authorized, audited procedure. This implementation runs bootstrap only against disposable synthetic databases during verification; it does not initialize any persistent environment.

Subsequent operations require the local `users.manage` permission, a current account/identity/authorization version and antiforgery proof. Each service rechecks authority inside a serializable transaction that includes the change and stable-actor audit:

| Endpoint | Operation |
| --- | --- |
| `POST /api/admin/identities/` | Accept `appUserId` (null for a new local user), `displayName`, optional `upn`, exact configured `issuer`, verified `subject` and `verificationReference`. Existing identity keys, including inactive/revoked keys, conflict. Existing users are selected only by stable ID; their contact fields, employee link and roles remain unchanged. A new user receives no roles. Only Okta enrollment is enabled. |
| `POST /api/admin/identities/{identityId}/revoke` | Revoke the exact link and audit the stable target IDs; existing sessions fail on their next protected request. This does not revoke the provider session or modify the employee's accounts. |
| `POST /api/admin/identities/users/{userId}/employee` | Accept an explicit `employeeId` (or null to unlink) and `verificationReference`. Independently verify that local user and employee represent the same person. The employee must already be HR-Verified and unlinked to another local user. Record old/new IDs and the verification reference; email never establishes this link. |

Verification references attest an administrator's independent review; these APIs do not perform provider-directory identity proofing. Concurrent collisions or stale authority fail closed; SQL deadlocks return 409 for review/retry, with no partial enrollment. A failed audit prevents committing the identity or employee-link change. Enrollment/role-management UI remains WBS 5.6 work. Failed protocol/identity sign-ins append `LoginFailed` with anonymous attribution and a fixed `ProtocolRejected` or `IdentityNotEnrolled` category; no raw subject, email, exception, token or protocol response is retained. Audit-storage failures deny sign-in.

## Local RBAC — WBS 1.4

Login resolves a DISTINCT union through active `AppUsers`, `AppUserRoles`, active `AppRoles`, `AppRolePermissions` and active `AppPermissions`, keyed only by `AppUsers.Id`. The permission claims live in the existing server-side ticket. Requests use that cached union after validating the current account, identity link and authorization version; unchanged versions do not repeat the role-table join. A changed version reloads permissions without another Okta login and performs a second account/link/version check before accepting the refreshed claims. Refresh preserves the existing authentication properties, ID token for logout, idle timeout and logout replay boundary; it creates no new Login audit event or LastLoginAt update. The session response exposes permission names for presentation, never provider credentials or tokens.

Apply `[RequirePermission("requests.submit")]` to an API action, or `.RequireAuthorization("Permission:requests.submit")` to a minimal endpoint. Permission keys are exact and additive; Admin has no implicit wildcard. Authorization middleware returns ProblemDetails with 401 for missing/currently invalid sessions and 403 for missing permission. Existing anonymous health and Development documentation endpoints remain anonymous.

Resource-aware policies are invoked through `IAuthorizationService.AuthorizeAsync(user, resource, policyName)`:

- `Urgent` takes `UrgentAction(requestId, revision, justification)`. It requires both `provisioning.execute` and `provisioning.urgent`, a nonblank reason and an existing immutable current revision of a pending urgent onboarding/offboarding request awaiting execution. Ordinary IT/Admin and UrgentOperator alone fail. Authorization does not approve or execute the request.
- `Delegation` takes `DelegateAssignment(managerEmployeeId)`. `approvals.delegate.manage` permits backup assignment; `approvals.delegate.own` requires the caller's verified local employee link to match the manager. No UPN/email match grants scope.
- `Retention` requires `retention.manage`, assigned to IT in the default matrix; Admin alone does not receive it.

Resource policies recheck local session authority. Future workflow handlers/workers must call the appropriate policy immediately before a privileged side effect and bind their transactional execution to the same immutable revision/employment period. Urgent execution must additionally persist actor/time/reason and audit evidence and send notifications without changing approval to Approved. The enrollment APIs below add local identity and employee-link administration. Broader role-administration UI, workflow mutation and provider execution retain their own audit and recovery requirements.

Migration `InvalidateAuthorization` adds transactional SQL triggers. Assignment insert/update/delete, role-grant insert/update/delete, role activity, permission activity/name, account activity/employee link and identity update/delete advance affected users' authorization versions. The update uses `AuthorizationVersion + 1` under SQL locking, so concurrent updates cannot overwrite increments. A rollback also rolls back invalidation. Direct SQL maintenance receives the same invalidation; authorized maintenance must still record stable-actor audit evidence. EF disables its direct SQL OUTPUT clause on the six trigger-bearing tables. Versions held by already tracked EF entities can be stale after trigger-bearing writes: reload before establishing a new session or returning a version.

Apply the follow-up `InvalidatePermissionKeyChanges` migration too. SQL comparisons pad trailing spaces, including under binary collation; the permission-name trigger now compares DATALENGTH as well as the binary value. Session refresh and current-authority checks also compare returned issuer/subject keys exactly in the application, as sign-in already does. Neither identity keys nor permission keys are trimmed to conceal a changed binding or grant.

Apply the checked-in migration through the established database migration process before deploying this API. The implementation task does not migrate the developer's persistent database or configure a tenant. Tests migrate only a disposable synthetic database. WBS 1.4.2.2 is implemented by next-request permission refresh for active users/links; revocations and unstable refreshes still deny access. The server-side principal also retains the originally validated issuer/subject; updating either on the identity record denies the old session, even when the same local user remains linked. Resource/service authorization retains strict current-version checks immediately before privileged operations; it cannot refresh an old principal in the middle of an operation. The Angular session endpoint returns the refreshed union when the route guard next checks access.

Angular fetches the current session when entering a permission route, directs anonymous visitors to sign-in with their local target, sends denied users to `/forbidden`, and filters home navigation by returned permission keys. Requests, Provisioning and Audit pages are explicitly workflow placeholders. These UI checks never replace API authorization.
