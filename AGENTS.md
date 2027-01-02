# AGENTS.md

Behavioral guidelines for the DaHub project. Apply these alongside the current project requirements and the user's instructions.

Tradeoff: These guidelines bias toward caution over speed. For trivial tasks, use judgment.

## Open-source objective and publication boundary

Keep DaHub reusable and organization-neutral. Use synthetic data in shared UI, migrations, examples, fixtures and documentation. Keep operational catalogs, private workspace links, real identities, PHI and credentials out of tracked files. Keep `requirements/`, `organization-data/`, `.secrets/`, `.certs/` and local audit/tool output private. Load deployment catalogs through the authorized seed-package importer.

Track open-source preparation in the separate Notion OS workstream. The repository was publicly visible at the November 15 audit. Review historical Git and PR surfaces, agree on publication and exposure handling, confirm ownership and intended GPL v3 licensing, establish private vulnerability-reporting guidance, and verify the final release revision. Preserve dated audit scope and keep identifying findings private. Obtain scope-specific authorization for visibility changes, history rewrites, remote cleanup, publication and production/provider actions.

## Current project status

This snapshot reflects the `develop` baseline at `35f8252` and environment checks recorded through December 8, 2026. Check the current branch and relevant Notion WBS criteria at the start of work. Update this section when the implementation, verified environments or acceptance blockers change.

- Local development uses native Windows tools. CI runs the verification scripts on Ubuntu. Protected `develop` requires **Build, test and format** and **Security checks**. Both passed on the reviewed baseline. The deployment baseline is Windows Server 2022 with IIS and SQL Server 2022. The local Windows 11 IIS readiness check and disposable native SQL checks passed on December 1. On December 8, WBS 1.5.5 passed on the Windows 11 IIS deployment of develop `35f8252`, including HTTP-to-HTTPS redirects, certificate trust, HSTS on application responses, the TLS minimum, and frontend transport. Keep the separate Windows Server 2022 deployment checks open under WBS 1.10.2 / 6.4.2. [December 1 verification record](docs/history/development-security.md#sqlexpress-and-iis-verification--december-1-2026) · [IIS acceptance criteria](docs/api-foundation.md#iis-verification-and-deployment-acceptance)
- Okta sign-in, first-admin bootstrap, authorized enrollment, login auditing, local RBAC, and the routed Angular shell are implemented. In the local environment, first-admin bootstrap, a successful Okta sign-in, and the resulting session and audit record were verified. The user reported completing MFA. On December 3, Edge verified live logout through the registered callback and local session revocation during a simulated browser-to-Okta outage on Windows 11 IIS (WBS 1.3.2.2). On December 4, Edge verified that after a 30-minute idle period on a protected page, live Okta reauthentication restored the exact path and query string while IIS stayed on the same worker (WBS 1.3.3 and 1.6.4.2). Temporary Requests access was revoked and the route denied access again. On December 4, the Okta System Log recorded an explicit Okta Verify Push denial for the development app, and the same Edge InPrivate window returned HTTP 401 from the DaHub session endpoint. The temporary test rule was removed and Push was restored to off (WBS 1.3.1.2). Edge also verified live Okta sign-in and sign-out on the internal IIS development hostname on December 4. The registered callback returned to the signed-out home page, and the same InPrivate session returned HTTP 401. On December 8, denied MFA, unknown and revoked identity rejection, provider logout, and provider-outage logout passed on the Windows 11 IIS deployment of develop `35f8252` (WBS 1.3.5.1–1.3.5.4). WBS 1.3.5.5 retains the accepted December 4 idle-expiry run on the earlier IIS build. Native Safari and multi-instance sessions remain open. Direct Entra ID and Auth0 sign-in are deferred. [Authentication](docs/authentication.md)
- Native Development uses .NET User Secrets for the Okta client secret. On December 4, a native API process obtained live Okta pushed authorization requests for the localhost and `https://localhost:4200` origins. The user signed in from Angular on port 4200 in Edge and reported completing MFA. The API returned HTTP 200 for the authenticated session and SQL recorded a successful login and `LastLoginAt`. The native API uses a dedicated `dahub_app_runtime` login over encrypted loopback TCP. After `MockProvisioningActions` was applied to local SQL Express, readiness returned HTTP 200 directly and through Angular. After a Windows reboot, the ignored local launcher started both services and reproduced readiness and the live Okta redirect. Production credential provisioning remains open (WBS 1.3.1.3). [Authentication](docs/authentication.md)
- Sprint 2 WBS 2.1 reference data administration covers locations, departments, job titles and specialties. The admin API and Angular page require `templates.manage`, and writes record the actor, catalog and row ID. The feature branch adds the `requests.submit` active lookup API. WBS 2.1 closes with verified API permission, filtering and freshness evidence, including disposable SQL Server checks. Sprint 3 WBS 3.1.3 depends on WBS 2.1 and owns onboarding dropdown integration and browser acceptance.
- Sprint 2 WBS 2.2 access template management is implemented. It covers the template and group admin API and Angular page, versioning, clone, soft deactivation, required-group protection, CSV import and export, and the exact-duplicate HTTP 409 rule. The rule is shared with ORG-01 seed apply under one SQL application lock. Disposable SQL assertions cover concurrency, audit rollback and stored-revision preservation, and hosted CI runs them. WBS 3.6.1 owns request snapshot capture. WBS 2.3 and 2.4 own matching and preview.
- Sprint 2 WBS 2.3 additive template matching is implemented. It is a read-only service with no endpoint or schema change. It matches active templates with null criteria as wildcards and returns a MatchedOn reason per template. It unions groups and applies the highest ranked M365 tier. Unranked mixed SKUs are flagged for IT review. The EHR flag is true when any template sets it. WBS 2.4 owns preview, WBS 3.6.1 owns request snapshot capture and WBS 3.4.5 owns the EHR ticket. [Matching](docs/database-foundation.md#additive-template-matching)
- Sprint 2 WBS 2.4 template preview is implemented. `POST /api/admin/access-templates/preview` requires `templates.manage` and antiforgery proof, validates active lookup IDs and returns the WBS 2.3 result without storing or auditing anything. An omitted field matches only templates without that criterion. The template page adds a preview panel with active-lookup dropdowns that refresh on each change. [Preview](docs/api-foundation.md#access-template-administration)
- Sprint 2 WBS 2.5 employee management APIs are on `feature/2.5-employee-management-apis` for review. `/api/employees` requires `requests.submit` through an active local HR or Admin role and covers create, read, edit, paginated name and status search, and add, remove and primary reassignment for the four assignment tables. Records start `PendingOnboard` and `PendingHR`. The API never sets status or HR verification, and HR-verified records return HTTP 409 for every write. Duplicate usernames, emails and assignments return HTTP 409. Disposable SQL assertions cover concurrent creates, assignment adds and primary reassignment. Sprint 3 WBS 3.1 owns the wizard UI. [Employee records](docs/api-foundation.md#employee-records)
- Sprint 2 WBS 2.6.1 implements the username generator. Sprint 3 WBS 3.1.2 tracks read-only username preview at `GET /api/employees/preview-username`. It converts names to lowercase ASCII and resolves app collisions as `jdoe`, then longer given-name prefixes, then `jdoe2` through `jdoe1000` within 20 characters. It reserves nothing. Sprint 3 owns wizard display (3.1.1.3) and the application and AD recheck before IT confirms the username (3.4.2). [Employee API](docs/api-foundation.md)
- Sprint 2 WBS 2.7 existing-worker import and HR verification are complete for the Development directory mock scope. PR #142 merged into develop as `599acd2`. `/api/workers` previews and imports selected directory accounts with `workers.import` (IT and Admin) and verifies them with `workers.verify` (HR and Admin). The `WorkerImportPermissions` migration adds both keys. Imports link stable AD and Entra IDs, never write to a directory, and never link by username or email. Conflicting, ambiguous and incomplete accounts stay in review, and repeat imports change nothing. HR verification records `VerifiedByUPN` and `VerifiedAt`, and the persistence guard rejects lifecycle requests for unverified workers. The only directory reader is a seeded mock limited to Development (`DirectoryImport__Mode=Mock`). Live AD and Entra read access remains open. Sprint 3 WBS 3.1.4.4 owns verification at the request-submission endpoint. [Existing-worker import](docs/api-foundation.md#existing-worker-import)
- Sprint 2 WBS 2.8 dated approval delegation is on `feature/2.8-approval-delegation` for review. `/api/delegations` lets a manager assign and revoke their own delegates (`approvals.delegate.own`) and lets HR and Admin assign backups for any manager (`approvals.delegate.manage`). There is no schema change. Delegates must be active app users whose active role grants `approvals.action`. Windows are half-open UTC ranges, and a serializable check rejects overlapping unrevoked ranges. Saved delegations are never edited; revoke and assign again. Assignment and revocation are audited with the acting user. `DelegationResolver` rechecks eligibility at decision time and rejects expired or revoked links and request-subject self-approval. It leaves deadlines and the escalation chain unchanged. Sprint 3 approval handling owns routing, decisions and recording the actual decider. [Approval delegation](docs/api-foundation.md#approval-delegation)
- Sprint 2 WBS 2.9 worker types and rehire history are on `feature/2.9-rehire-history` for review. There is no schema change. HR opens a new employment period for a verified `Offboarded` or `Disabled` worker with `workers.verify`, confirming type, dates, manager and primary assignments. IT records `Reuse` of one of the person's own unretired accounts or `Replace`, with a reason, using `workers.import`. Earlier periods and accounts are never changed, and proposed access is re-evaluated from the new assignments. `Replace` leaves the period without an account until Sprint 3 provisioning links the new one. Rehire and decision are audited and serializable. Sprint 4 owns the period's approved end time and stale expiry jobs. [Rehire and account history](docs/api-foundation.md#rehire-and-account-history)
- Sprint 3 WBS 3.1 new-hire onboarding wizard merged into develop as `5ab32d0` (PR #164). `/api/onboarding` requires `requests.submit` and `workers.verify` (HR and Admin). Preview returns the additive template match for a multi-assignment profile. Submission recomputes the username, derives the email from `Onboarding__EmailDomain`, and rejects a stale template review with HTTP 409. One serializable transaction creates the HR-verified employee, assignments, employment period, `Submitted` request, immutable revision 1 snapshot and matched templates, with audit. Requested end times wait in the snapshot until approval. Job-title specialty filtering (ONB-01b) stays open by decision because no mapping rule exists. WBS 3.6 owns later revisions and 3.2 owns approval. [New-hire onboarding requests](docs/api-foundation.md#new-hire-onboarding-requests)
- Sprint 3 WBS 3.2 approval and escalation is on `feature/3.2-approval-escalation` for review. There is no schema change.
  - **Routing:** submission routes revision 1 to the manager's eligible dated delegate in force, or else the manager's own app user with `approvals.action`. Each level records the original manager, the assigned approver and UTC deadlines: 48/72 hours ordinary, 4/8 urgent.
  - **Fallback:** with no manager, no eligible approver, a looping line or the top of the organization, HR and IT are notified through `Notifications:ApprovalFallback`. Levels are never skipped and nothing is approved.
  - **Decisions:** `/api/approvals` lists and decides only current-revision levels the caller may decide now, re-resolved at decision time, and records the actual decider. Approval sets the period's approved end time. Rejection after execution opens manual resolution.
  - **Worker:** the ApprovalReminder and ApprovalEscalation handlers remind once per level and escalate along the original manager's line.
  - **Open:** live notification delivery to approvers and HR/IT. WBS 3.7 owns urgent execution (ONB-12) and recording manual resolution. [Approval routing](docs/api-foundation.md#approval-routing-and-decisions)
- The SQL worker supports durable attempts, mock notification delivery, terminal IT-alert intent and a mock provisioning contract. Apply `MockProvisioningActions` after `NotificationChannels` before starting the current worker. Sprint 3 must wire the authorization snapshot, dependency graph and workflow handlers. Keep live provider and IT-recipient acceptance open until verified. [Worker](docs/background-worker.md) · [Notifications](docs/notifications.md)
- Keep operational catalog approval, deployment and backup/restore validation, and open-source release readiness visible in the tracker. Source visibility and acceptance status are tracked separately. Preserve the agreed sprint scope and estimates. [Organization seed and release guidance](docs/open-source.md)

Record agent progress in the body of the matching Notion WBS page. Use the WBS Status and Progress Notes for task acceptance. Check each task's criteria before marking it complete or advancing a dependent sprint.

## 1. Think Before Coding

Don't assume. Don't hide confusion. Surface tradeoffs.

Before implementing:

Inspect the repository, current requirements, and relevant implementation before asking questions that those sources can answer.
State assumptions that materially affect the result. Proceed with routine, reversible implementation choices within the authorized scope.
If multiple interpretations materially change security, scope, data, or external actions, present the tradeoffs and ask before doing dependent work.
If a simpler approach exists, say so. Push back when warranted.
When clarification is required, continue independent work that does not depend on the answer. Do not repeat permission requests for actions already authorized.

## 2. Simplicity First

Minimum code that solves the problem. Nothing speculative.

No features beyond what was asked.
Avoid speculative abstractions. Use an abstraction when required by an agreed integration boundary, security boundary, or meaningful duplication.
No "flexibility" or "configurability" that wasn't requested.
Handle realistic failures, including unavailable directories, expired credentials, API throttling, partial provisioning, and worker recovery. Avoid branches for scenarios ruled out by enforced invariants.
Prefer readable, maintainable code over a line-count target. Do not remove validation, authorization, audit evidence, retries, or idempotency to shorten an implementation.
The provider-neutral ticketing interface is an agreed requirement; the choice between SysAid and ServiceDesk Plus On-Premises is still deferred.

Ask yourself: "Would a senior engineer say this is overcomplicated?" If yes, simplify.

## 3. Surgical Changes

Touch only what you must. Clean up only your own mess.

When editing existing code:

Don't "improve" adjacent code, comments, or formatting.
Don't refactor things that aren't broken.
Match existing style, even if you'd do it differently.
If you notice unrelated dead code, mention it - don't delete it.

When your changes create orphans:

Remove imports/variables/functions that YOUR changes made unused.
Don't remove pre-existing dead code unless asked.

The test: Every changed line should trace directly to the user's request.

## 4. Goal-Driven Execution

Define success criteria. Loop until verified.

Transform tasks into verifiable goals:

"Add validation" → "Write tests for invalid inputs, then make them pass"
"Fix the bug" → "Write a test that reproduces it, then make it pass"
"Refactor X" → "Ensure tests pass before and after"

For multi-step tasks, state a brief plan:

1. [Step] → verify: [check]
2. [Step] → verify: [check]
3. [Step] → verify: [check]

Strong success criteria let you loop independently. Weak criteria ("make it work") require constant clarification.

Use tests appropriate to the change. Prioritize authorization failures, identity collisions, stale approvals, concurrent execution, partial failures, and recovery for security-sensitive behavior. Documentation-only changes require consistency checks rather than unrelated application tests.
Report what changed, what was verified, and any remaining limitation. Do not describe an unrun check, mocked integration, or illustrative schema as production validation.

## 5. Project Baseline

- Internal employee lifecycle application for a nonprofit community health center. Keep patient PHI out of application records, tickets, fixtures, and logs.
- Angular frontend and ASP.NET Core backend; on-premises Windows Server 2022 and SQL Server 2022. Confirm supported framework/runtime versions before scaffolding; do not assume an old version from historical WBS text.
- The current backend remains on .NET 10 LTS. SDK major upgrades require an explicit framework decision. Check the current Dependabot configuration and branch settings before changing update targets.
- Phase 1 uses direct Okta OIDC sign-in with MFA (AUTH-01). Direct Entra ID and Auth0 sign-in are deferred. AD, Entra ID, and Microsoft 365 provisioning/revocation remain in Phase 1.
- Application roles and permissions are local, provider-independent data. The confirmed requirements govern detailed approval, urgent execution, delegation, scheduling, retention, and completion behavior.
- Helpdesk choice remains SysAid or ManageEngine ServiceDesk Plus On-Premises. Use a mock provider until a provider and its integration configuration are confirmed. Equipment assignment and return tracking are deferred.

## 6. Security and Integration Boundaries

- Enforce permissions server-side for every protected operation. UI visibility and provider group claims are not authorization controls. Unknown identities receive no application access or automatic roles.
- Identify local users by stable AppUsers.Id. Link external identities using validated, exact OIDC issuer/subject pairs under authorized enrollment. Never automatically merge accounts or link employees by email or UPN alone.
- Preserve the documented server-side OIDC/session design: validate tokens and callbacks, protect cookies and state-changing requests against CSRF, and keep credentials and downstream tokens out of Angular and browser storage.
- Check local account and external identity activity and AuthorizationVersion on each protected request. Role revocation and account deactivation must not wait for another provider login. Recheck authorization before privileged side effects.
- Keep privileged directory/M365 actions behind a dedicated worker boundary and narrowly scoped service identities. Do not grant broad directory administration merely to make an integration work.
- Never commit, print, or place passwords, client secrets, private keys, access/refresh tokens, session cookies, or raw authentication responses in logs, fixtures, tickets, or documentation. Use synthetic identities and approved secret storage.
- Audit identity enrollment/linking, role changes, approvals, urgent execution, provisioning, manual resolution, and exports with stable actor attribution. Preserve append-only audit and immutable revision/urgent-authorization requirements.
- Bind approval and execution to the correct request revision and employment period. Required retries, stale-job checks, external-result reconciliation, and idempotency must prevent duplicate or obsolete actions.
- Urgent execution requires designated authority and mandatory justification; it does not grant approval. Execution completion cannot conceal pending approval, manual resolution, or unverified EHR work.
- Use mocks and isolated test environments by default. Do not mutate production accounts, groups, licenses, sessions, mailboxes, retention settings, or helpdesk tickets without explicit authorization for that environment and scope. Existing authorization remains valid within its stated scope.
- Do not claim that framework choice, on-premises hosting, encryption, or a retention period alone establishes HIPAA compliance. Record implementation evidence and unresolved security requirements accurately.

## 7. Requirements and Documentation Consistency

Read the current document contents and version metadata; filenames ending in v1.0 do not identify the current specification version.

- `product-requirements-document_v1_0.md`: product scope, release boundaries, and business outcomes.
- `software-requirements-specification v1.0.md`: functional/security behavior and acceptance criteria.
- `data-model v1.0.md`: entities, constraints, identity links, workflow state, and illustrative DDL.
- `entity-relation-diagram v1.0.html`: visual representation of the current data model.
- `all_sprints_wbs_tdd.csv`: implementation tasks, requirement references, dependencies, and provisional estimates.

Follow the user's latest explicit decisions. Investigate disagreements between documents; ask only when a material decision cannot be resolved from the recorded requirements. Do not silently choose a conflicting document or let historical tasks override an agreed requirement.

When a change affects multiple artifacts, reconcile only the affected sections across those artifacts. Update version metadata and cross-references when the specification changes. Preserve deferred scope rather than implementing it opportunistically.

Verify the affected requirement IDs and task coverage, schema columns/constraints and ERD relationships, and WBS parent/dependency links. Recalculate affected parent and sprint estimates from leaf tasks without double-counting. Label new estimates as provisional and distinguish effort from calendar duration. For documentation or schema design work, state clearly that no migration or external action was executed.


Keep README.md focused on what DaHub does and how to set up, use and verify it. Keep this guide focused on agent instructions and current project status. Update either file when its own content changes.

## 8. Before Each Pull Request

Before committing or opening or updating a PR, complete the required security checks. Record PR preparation, publication, merge and CI evidence in [the PR log](docs/history/pull-requests.md). Reconcile affected technical documentation and Notion WBS statuses and Progress Notes with actual evidence. Preserve acceptance criteria and deferred work; local/mock checks do not establish hosted or live-provider acceptance. A failing required gate or an unresolved required connected update must be reported before publication. Keep existing authorization in scope; this preparation does not authorize merging or production changes.

Use the branch and review conventions in CONTRIBUTING.md. Inspect the target branch and existing PRs so prerequisite commits and the final review scope are clear.

1. Run the security gate before every PR: ./scripts/verify-security.ps1. For implementation changes, run ./scripts/verify.ps1 as well. Documentation-only work still requires the consistency checks described in section 4; report the checks actually run.
2. Include Chromium, Firefox, and WebKit in browser integration/E2E testing through ./scripts/test-e2e.ps1. WebKit provides Safari engine coverage. Claim native Safari validation only after testing Safari on macOS.
   Install browser binaries with the lockfile version of Playwright and verify all three engines after updates.
3. Enforce at least 80% line coverage in every backend application assembly and 80% frontend lines, statements, branches, and functions. Backend results merge fresh unit/integration hits; keep generated-code exclusions explicit and documented. Include untested application files in frontend coverage.
4. Security checks cover working-tree/Git-history secrets, transitive NuGet dependencies, the frontend lockfile, and reviewed npm toolchain regressions. NuGet advisories, npm HIGH/CRITICAL findings, secret findings, and scanner errors fail the configured gates. Preserve these gates when resolving findings.
5. Run ./scripts/test-dev-sql-security.ps1 and ./scripts/test-dev-database.ps1 for SQL security, persistence, or database environment changes. Real SQL tests use a disposable database and synthetic data. The credential-free coverage run skips the SQL-only test, so report the separate SQL result explicitly.
6. Keep credentials limited to processes that need them. Browser tests use a loopback API with isolated configuration and temporary profiles. Keep scanner output redacted.
7. Record durable security guidance in the relevant technical document. Record PR-specific hardening actions, exact verification scope and remaining findings in the PR log and link to any detailed security evidence. Preserve lockfiles and review temporary package patches before replacing the native npm toolchain.
8. Update related Notion task statuses and Progress Notes as part of the authorized PR workflow. Link the PR, verified commit, and CI evidence. Preserve acceptance criteria, estimates, and deferred work. Mark a task Completed only when its own criteria are met.
9. Distinguish local checks, hosted checks on the current PR head, execution on main, and enforced branch protection. A workflow definition or successful local run does not prove hosted execution. Passing PR checks do not establish merge blocking on an unprotected target branch.

For connected writes, inspect every result. Stop the affected write batch on the first approval, access, or quota failure; preserve successful updates and report what remains unsaved. Resolve the cause or obtain user guidance before retrying. Continue independent authorized work, and do not switch tools to bypass an approval check.

## 9. Development Commands

Local API and frontend development can run directly on Windows with PowerShell 7, the .NET 10 SDK, and Node.js 26 with npm 11. Use SQL Server 2022 for persistence. Local and hosted verification use native tools. Consult the manifests, lockfile and README for setup.

- ./scripts/verify.ps1: Release builds, .NET analyzers, backend coverage, dotnet format, Angular ESLint, frontend build/coverage, Prettier, and three-engine browser tests.
- Backend verification also restores the pinned dotnet-ef CLI, lists migrations without a connection, checks pending model changes and generates idempotent SQL under the ignored artifacts/migrations directory. These offline checks do not apply migrations; disposable SQL CLI acceptance is recorded separately.
- ./scripts/verify-security.ps1: redacted source/history scans, transitive NuGet and npm dependency audits, and installed-copy npm regressions.
- ./scripts/test-e2e.ps1: browser smoke tests against the isolated Angular/API test environment.
- ./scripts/test-dev-sql-security.ps1: native SQL encryption and unsafe feature checks.
- ./scripts/test-dev-database.ps1: isolated migrations, constraints, rollback, readiness, and runtime-permission tests.
- Development UI: https://localhost:4200. API Swagger: https://localhost:5081/swagger. OpenAPI: https://localhost:5081/openapi/v1.json. Documentation is exposed only in Development.
