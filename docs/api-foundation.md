# API foundation

The API uses .NET 10 and its existing server-side Okta session boundary. This foundation adds no employee workflow, role administration, directory mutation or production deployment.

## IIS verification and deployment acceptance

For a local IIS site (verified on Windows 11), verify that HTTP port 80 returns a 301 redirect to the equivalent HTTPS URL with the path and query preserved, HTTPS port 443 presents a trusted certificate valid for the hostname, and the API serves no plaintext responses. Also check HSTS, the TLS minimum, and frontend mixed content. [Local IIS verification procedure](iis-deployment.md)

For a Windows Server 2022 deployment, verify IIS bindings, certificate trust and recovery, HTTP redirects, HSTS on HTTPS responses including errors, TLS 1.2 or later, and same-origin frontend and API traffic without mixed content. Also confirm that the web app and worker restart cleanly and connect to SQL.

## Errors and input validation

Unhandled exceptions, malformed minimal-API parameters, FluentValidation `ValidationException`, and empty 4xx/5xx responses return `application/problem+json` with `type`, `title`, `status`, a safe `detail`, and `correlationId`. Authentication/authorization keep their 401/403 semantics. Antiforgery failures return 400. Validation exceptions map to 400 without reflecting attempted input, validator messages or exception details. Future form endpoints must explicitly invoke their validators before side effects; this foundation does not claim form validation for unimplemented workflows.

Every response returns `X-Correlation-ID`. A single supplied value of 1–64 ASCII letters, digits, hyphens or underscores is accepted; other values are replaced. This identifier supports diagnostics only and never grants trust or access.

## Onboarding lookup choices

`GET /api/onboarding/lookups` requires a current session with `requests.submit`. It returns `locations`, `departments`, `jobTitles` and `specialties` as arrays of active `{ id, label }` options, ordered by label. The response uses `Cache-Control: no-store`, and each read reflects committed catalog changes. The onboarding wizard reloads these catalogs each time its role and access step opens. Job-title-specific specialty filtering (ONB-01b) is not implemented yet because no job-title-to-specialty rule exists, so the wizard lists every active specialty. Catalog maintenance remains under `/api/admin` with `templates.manage`.

## New-hire onboarding requests

`/api/onboarding` implements the ONB-01, ONB-01b and ONB-01c wizard (WBS 3.1). Both requests require `requests.submit` and `workers.verify` (seeded for HR and Admin) and the `X-XSRF-TOKEN` antiforgery proof, and every response uses `Cache-Control: no-store`. Managers have `requests.submit` but not `workers.verify`, so they receive HTTP 403. Nothing here writes to AD, Entra ID, Microsoft 365, groups, licenses or a helpdesk.

| Request | Behavior |
| --- | --- |
| `POST /preview` | Takes `{ departments, locations, jobTitles, specialties }` as arrays of `{ id, isPrimary }` and returns the [additive template match](database-foundation.md#additive-template-matching) for every assignment. Nothing is stored or audited. |
| `POST /requests` | Submits the new hire and returns HTTP 201 with `{ requestId, employeeId, revision, username, email, status, approvalStatus }`. |

A profile needs at least one active department, location and job title, each with exactly one primary. Specialties are optional, with exactly one primary when any are chosen. Each dimension accepts at most 20 distinct entries. A submission also needs legal names, a worker type (`FT`, `PT`, `Contractor`, `Volunteer`, `Student` or `Temporary`), a start date, and either an `Active` employee as `managerId` or `noManager: true`. An optional `endAt` must include an offset and fall in the future, and its Honolulu date cannot be before the start date. It also needs `reviewedTemplates`, the `{ id, version }` list from the preview that HR reviewed. If the server's match differs in any template or version, the request returns HTTP 409 `urn:dahub:onboarding:access-changed` and HR must preview again. Validation failures return HTTP 400 `urn:dahub:onboarding:invalid`.

The server generates the username with the [username rules](#employee-records) and skips any candidate already used by an app username or email address. The email is `{username}@{Onboarding__EmailDomain}`. Without that setting, submission returns HTTP 503 `urn:dahub:onboarding:email-domain-unconfigured`. Both values are suggestions: provisioning must recheck the app and directory and present the final username to IT before it creates the account.

One serializable transaction creates the employee, the assignments, an employment period and the `Onboarding` request. The employee starts `PendingOnboard` and is HR-verified by the submitter, with `VerifiedByUPN` set to `AppUser:{id}` and `VerifiedAt`. The request starts `Submitted` at revision 1, with approval `Pending`, execution `NotStarted` and resolution `None`. `EHRRequired` comes from the match. The same transaction writes immutable `RequestRevisions` revision 1 (change reason `Submitted`) and stores the identical snapshot as the `Requests.SnapshotJson` cache. The snapshot holds the worker details, the named assignments, the resolved access, and each matched template's exact contents and version (TPL-03). Later template edits leave it unchanged. `RequestAccessTemplates` records each matched template with its MatchedOn reason. A requested end time stays in the snapshot only. `EmploymentPeriods.EndAt` and `ApprovedEndAt` and the employee's `EndDate` stay empty until the current revision is [approved](#approval-routing-and-decisions). The same transaction routes revision 1 to the manager or alerts HR and IT. `WorkerVerified` and `OnboardingSubmitted` audit events hold identifiers only. If concurrent submissions collide, the one that loses returns HTTP 409 `urn:dahub:onboarding:concurrent-change` and stores nothing. Material access changes, new revisions and IT customization belong to WBS 3.6 and 3.3.

The Angular wizard is at `/onboarding`. Step 1 previews the username as names are typed and searches active employees for the manager. Step 2 reloads active catalogs whenever it opens and drops any selection that is no longer offered. Step 3 shows each matched template with its MatchedOn reason and groups, or an empty state, before submission.

## Access template administration

`/api/admin/access-templates` requires a current session with `templates.manage`. State-changing requests also require the `X-XSRF-TOKEN` antiforgery proof. Every response uses `Cache-Control: no-store`.

| Request | Behavior |
| --- | --- |
| `GET ?includeInactive=true` and `GET /{id}` | Return templates with their groups. Without `includeInactive`, the list contains active templates only. |
| `POST` | Creates an active template at version 1. |
| `PUT /{id}` | Replaces fields and, when `groups` is supplied, the group set. `version` must equal the stored version. |
| `POST /{id}/groups?version=`, `PUT /{id}/groups/{groupId}?version=`, `DELETE /{id}/groups/{groupId}?version=` | Add, edit and remove one group assignment. |
| `POST /{id}/clone` | Creates an inactive version 1 copy with a new ID, a generated `(copy)` name and copied groups. |
| `PATCH /{id}/activate` and `PATCH /{id}/deactivate` | Change the active state without deleting the template or changing its version. |
| `GET /export?includeInactive=true` and `POST /import` | Export and import CSV. |
| `POST /preview` | Returns the matching result for a hypothetical profile without storing or auditing anything. |

Templates have a name (150 characters, unique ignoring case across active and inactive templates), an optional description (500), four nullable criteria (department, location, job title and specialty IDs), a Microsoft 365 license SKU (100), the EHR-access flag, the active state and the version. A null criterion matches any value. New references must identify existing active lookup rows. An edit can keep a reference whose lookup has since been deactivated. A committed field or group change increments the version once. A save without changes leaves the version and the audit trail unchanged. A stale version returns HTTP 409 with type `urn:dahub:template:stale-version`.

Each template allows up to 100 groups, unique by type and identifier ignoring case. Group types are `AD_Security`, `AD_Distribution` and `Entra_Group`. A full-template save matches groups by `id`, or by type and identifier when `id` is omitted. A saved required group cannot be removed, retyped, repointed or made optional, through either the group endpoints or a template save. Those attempts return HTTP 400 with type `urn:dahub:template:required-group`. Its display name can change.

An active template cannot repeat the exact criteria of another active template, with nulls compared as equal values. The template's own row and inactive templates are excluded from the comparison. Create, edit, activation, CSV import and ORG-01 seed apply all return HTTP 409 with type `urn:dahub:template:duplicate-criteria` and a `conflictingTemplate` value that names the existing template. No override is available. Partial overlaps are informational: successful writes return `{ template, overlaps }`, where `overlaps` lists the other active templates that could match the same employee. All template writers run in a serializable transaction under the transaction-owned `sp_getapplock` resource `DaHub.AccessTemplates`, so concurrent writes cannot commit a duplicate. A lock timeout or deadlock returns HTTP 409 with type `urn:dahub:template:concurrent-change`.

The CSV header is `Name,Description,Department,Location,JobTitle,Specialty,M365LicenseSku,EHRAccessRequired,IsActive,Groups`. Criteria use the ORG-01 catalog keys: department name, location site code, job title and specialty name. Booleans are `true` or `false`, and empty flags default to `false` and `true` respectively. `Groups` is the JSON array of `{ groupType, groupName, groupIdentifier, isRequired }`. Export prefixes values that begin with `=`, `+`, `-`, `@` or an apostrophe with an apostrophe. Import removes one leading apostrophe, so exported values round-trip exactly. Import accepts UTF-8 `text/csv` up to 512 KiB and 1000 rows. Each valid row becomes a version 1 template in the same transaction. The response is `{ imported: [{ line, id, name, overlaps }], rejected: [{ line, message, conflictingTemplate }] }`. A malformed file or header returns HTTP 400 and imports nothing. See the [synthetic CSV sample](../examples/access-templates.example.csv).

Each committed create, edit, clone, import row, activation and deactivation writes an `AccessTemplate*` audit event with the stable actor ID, template ID, version and active state, in the same transaction as the change. Audit events omit group identifiers. Template maintenance never changes stored request revisions or `RequestAccessTemplates` rows. WBS 3.6.1 owns capturing template contents and versions into request snapshots.

Template preview (TPL-08) accepts `{ departmentId, locationId, jobTitleId, specialtyId }`, each optional. A supplied ID must identify an active lookup row, or the request returns HTTP 400. An omitted field is a profile with no value in that dimension, so only templates without that criterion match, as for a real employee. The response is the [additive matching](database-foundation.md#additive-template-matching) result: `templates` with `matchedOn`, the combined `groups` with `templateIds`, `m365LicenseSku`, `candidateLicenseSkus`, `licenseRequiresReview` and `ehrAccessRequired`. Preview reads active templates only. The template page shows a preview panel whose dropdowns offer active lookups and refresh the result on each change.

## Employee records

`/api/employees` serves the onboarding wizard (ONB-01, ONB-01b) and requires a current session with `requests.submit` granted by an active local HR or Admin role. The Manager grant covers other request operations and confers no employee-record access. State-changing requests also require the `X-XSRF-TOKEN` antiforgery proof. Every response uses `Cache-Control: no-store`.

| Request | Behavior |
| --- | --- |
| `GET ?search=&status=&page=&pageSize=` | Returns `{ items, page, pageSize, total }`. `search` matches legal first, last or full name and preferred name. `status` must be `Active`, `PendingOnboard`, `Offboarded`, `Disabled` or `OnLeave`. Pages are 1-based; `pageSize` defaults to 25 and allows 1–100. Results sort by last name, first name and ID. |
| `GET /{id}` | Returns the employee with its department, location, job title and specialty assignments as `{ id, isPrimary }`. |
| `GET /preview-username?firstName=&lastName=` | Returns `{ username }` using the current employee username catalog. |
| `POST` | Creates an employee and returns HTTP 201 with the record. |
| `PUT /{id}` | Replaces the employee's fields. |
| `POST /{id}/{departments,locations,job-titles,specialties}` | Adds an assignment from `{ id, isPrimary }`. |
| `DELETE /{id}/{kind}/{lookupId}` | Removes an assignment. |
| `PATCH /{id}/{kind}/{lookupId}/primary` | Makes that assignment the only primary row in its table. |

Input covers legal first and last names (100 characters), an optional preferred name (100), username (100), email (200, one address), employment type (`FT`, `PT`, `Contractor`, `Volunteer`, `Student` or `Temporary`), an optional manager and optional start and end dates, with the end no earlier than the start. A manager must be an existing employee other than the record itself. Usernames and emails are unique ignoring case and return HTTP 409 with type `urn:dahub:employee:duplicate-username` or `urn:dahub:employee:duplicate-email`. The unique indexes decide concurrent creates. New assignments must reference active lookup rows. A repeated assignment returns HTTP 409 with type `urn:dahub:employee:duplicate-assignment`.

New records start as `PendingOnboard` and `PendingHR`. The API never sets status, HR verification or directory identifiers, and it does not return directory identifiers. Writes are allowed only while a record is pending HR verification. An HR-verified record returns HTTP 409 with type `urn:dahub:employee:verified` for every write, because its name, manager and assignments change through lifecycle requests. Primary reassignment clears the previous primary and saves before setting the new one, so the filtered one-primary indexes never see two primary rows. Each write runs in a serializable transaction with the [verified-worker profile guard](database-foundation.md#verified-worker-profile-guard). A deadlock or a concurrent primary change returns HTTP 409 with type `urn:dahub:employee:concurrent-change`.

Each committed create, changed edit, assignment add or removal and primary change writes an `Employee*` audit event with the stable actor ID and the employee, assignment table and lookup IDs, in the same transaction. Audit events omit names, usernames and emails. Job title and specialty assignments record `AppUser:{id}` as `AssignedBy`. The Sprint 3 wizard is described under [new-hire onboarding requests](#new-hire-onboarding-requests); specialty filtering by job title remains open.

Username preview (WBS 3.1.2) removes accents and keeps lowercase ASCII letters, digits and internal hyphens, so `Léa D’Ávila` becomes `ldavila`. Other characters are dropped. It tries a first initial plus surname (`jdoe`), then longer given-name prefixes (`jodoe`, `johdoe`, `johndoe`), then the first-initial form with a numeric suffix from 2 through 1000 (`jdoe2`, `jdoe3`). Candidates fit the [20-character sAMAccountName limit](https://learn.microsoft.com/en-us/windows/win32/ad/naming-properties) by shortening the surname, and a shortened surname never ends with a hyphen. Missing names, or names with no ASCII letter or digit after normalization, return HTTP 400. If the sequence is exhausted, the API returns HTTP 409. Preview checks existing app usernames without reserving a name or creating records. The onboarding wizard uses this as a suggestion. The provisioning workflow must recheck the app and directory and present the final username to IT before creating the account.

## Existing-worker import

`/api/workers` implements WRK-02 (WBS 2.7). IT links selected existing directory accounts to new app records, and HR verifies them before they can enter lifecycle workflows. Directory search, preview and import require `workers.import` (seeded for IT and Admin). The pending list and verification require `workers.verify` (seeded for HR and Admin). State-changing requests require the `X-XSRF-TOKEN` antiforgery proof, and every response uses `Cache-Control: no-store`. Nothing here writes to AD, Entra ID, Microsoft 365, groups or licenses.

| Request | Behavior |
| --- | --- |
| `GET /directory?search=` | Searches the directory reader (up to 50 accounts) and classifies each account without writing: `New`, `AlreadyImported` with its `employeeId`, or `Review` with `reasons`. |
| `POST /import` | Imports `{ objectGuids }` (1–50 distinct). Re-reads each account from the directory and returns, per GUID, `Created`, `AlreadyImported`, `Review` or `NotFound`. |
| `GET /pending` | Lists imported records still pending HR verification. |
| `POST /{id}/verify` | Confirms legal names, an optional preferred name, worker type, start date, an optional end date, a manager or `noManager: true`, and active primary department, location, job title and optional specialty. |

Stable directory IDs decide matches. An account whose AD object GUID is already linked in `EmployeeAccounts` is `AlreadyImported`, even after a directory rename. Usernames and emails never link records automatically. These cases stay in `Review` and are not saved:

- `person-match`: an app record already uses the account's username, email or a stable ID, ignoring case.
- `entra-conflict`: the Entra object ID is linked to a different account, or an imported account now reports a different Entra ID.
- `duplicate-in-selection`: another account in the same result shares the username or email.
- `disabled`, `given-name`, `surname`, `username`, `email`, `worker-type` or `entra-id`: the account is disabled, or that attribute is missing or invalid.

Resolving a review case means correcting the directory or the existing app record and running the import again. Manual linking and overrides are not implemented.

Import runs in one serializable transaction. Each new account creates a `PendingHR` employee with status `Active`, `ImportedAt`, its AD and Entra IDs, and no start date. It also creates an `EmployeeAccounts` row and an open `EmploymentPeriods` row linked to that account. Each import writes a `WorkerImported` audit event with the employee and account IDs. A repeat import changes nothing. The unique AD and Entra indexes and serializable locks settle concurrent imports. A loser gets HTTP 409 with type `urn:dahub:worker:concurrent-change`, or reports `AlreadyImported` once the winner has committed.

Verification applies only to imported records still pending HR. A record created through onboarding returns HTTP 409 `urn:dahub:worker:not-imported`, and a verified record returns HTTP 409 `urn:dahub:worker:verified`. A verification replaces any provisional assignments with the confirmed primary set. It records `VerifiedByUPN` as `AppUser:{id}` with `VerifiedAt` in UTC, and copies the type and start date onto the open employment period. It writes a `WorkerVerified` audit event with the employee ID. The [verified-worker profile guard](database-foundation.md#verified-worker-profile-guard) rejects lifecycle request rows for any worker who is not verified.

`DirectoryImport__Mode` is `Unconfigured` by default, and directory requests then return HTTP 503 `urn:dahub:worker:directory-unconfigured`. `Mock` is accepted only in Development. It serves a synthetic directory generated from `DirectoryImport__MockSeed` (default 2026). The same seed always produces the same accounts, and the directory always includes one disabled account, one without an email, one without an Entra link, one with an unsupported worker type and two sharing an email. No live AD or Entra reader exists yet. Live directory read access, its service identity and acceptance remain open. The Angular pages are at `/workers/import` and `/workers/verification`. The verification page also uses the onboarding lookups and employee search, which need `requests.submit`; the seeded HR and Admin roles have it.

## Rehire and account history

`/api/workers` also implements WRK-01 and WRK-03 (WBS 2.9). One person keeps one employee record across rehires. HR opens a new employment period with `workers.verify`, and IT then records the account decision with `workers.import`. History reads accept either permission. State-changing requests require the `X-XSRF-TOKEN` antiforgery proof, and every response uses `Cache-Control: no-store`. Nothing here writes to AD, Entra ID, Microsoft 365, groups or licenses.

| Request | Behavior |
| --- | --- |
| `GET /rehires?search=` | Up to 50 verified workers who are `Offboarded` or `Disabled`, or whose latest rehire period still needs an account decision (`pendingPeriodId`). |
| `GET /{id}/history` | Every employment period and account for the worker, each period's IT decision and reason, and the proposed access evaluated now from the current assignments. |
| `POST /{id}/rehire` | Opens a period with worker type (`FT`, `PT`, `Contractor`, `Volunteer`, `Student` or `Temporary`), start date, an optional end date, a manager or `noManager: true`, and active primary department, location, job title and optional specialty. Returns HTTP 201 with the history. |
| `POST /periods/{periodId}/account-decision` | Records `{ decision, accountId, reason }`. `Reuse` names one of the worker's own unretired accounts; `Replace` names none. The reason is required, at most 500 characters. |

Only a verified worker who is `Offboarded` or `Disabled` and already has an employment period can be rehired. Otherwise the request returns HTTP 409 `urn:dahub:worker:not-verified`, `not-separated` or `no-history`. A rehire adds a period without an account and never changes earlier periods, accounts or their audit trail. It replaces the worker's assignments with the confirmed primary set. It also moves the current-employment fields on the employee record (worker type, dates, manager) to the new period and sets status `PendingOnboard`, which blocks a second rehire. The swap keeps a primary in place after every save, so the [verified-worker profile guard](database-foundation.md#verified-worker-profile-guard) holds throughout. Proposed access is recalculated by [additive template matching](database-foundation.md#additive-template-matching) from the new assignments; former entitlements are never restored. Each rehire writes an `EmploymentPeriodCreated` audit event with the period, employee and worker type.

Decisions apply only to a rehire period, meaning any period after the worker's first, that is still the latest and undecided for an HR-verified worker in `PendingOnboard`. Otherwise the request returns HTTP 409 `urn:dahub:worker:not-rehire`, `superseded`, `decided` or `not-pending-rehire`. Candidate and history responses show a pending account decision only while these conditions hold. An account that belongs to someone else or is retired returns HTTP 400. The composite foreign key from `EmploymentPeriods` to `EmployeeAccounts` also enforces ownership. `Reuse` links the account to the period and moves the employee record's current username, email and directory IDs to it. If another worker now uses any of those, the request returns HTTP 409 `urn:dahub:worker:account-in-use`. `Replace` leaves the period without an account until Sprint 3 provisioning creates and links the new one, and leaves earlier account rows untouched. The period records `AccountDecisionByUPN` as `AppUser:{id}` and `AccountDecisionAt` in UTC. A `RehireAccountDecided` audit event holds the period, employee, decision, account and reason. Enter reasons without patient information. Rehire and decision each run in one serializable transaction, so concurrent attempts store one result and the others get HTTP 409.

The Angular pages are `/workers/rehire` for HR and `/workers/rehire-accounts` for IT. Sprint 3 onboarding owns provisioning the new period's access and account. Sprint 4 owns the period's approved end time and expiry jobs, including rejecting an old period's jobs after a rehire.

## Approval delegation

`/api/delegations` implements APR-01 (WBS 2.8). A manager assigns a dated delegate for their own approvals with `approvals.delegate.own` (seeded for Manager). HR and Admin assign backups for any manager with `approvals.delegate.manage`. The existing `Delegation` authority policy decides each request: the manager acts only for the employee record linked to their app user, and backup authority covers every manager. State-changing requests require the `X-XSRF-TOKEN` antiforgery proof, and every response uses `Cache-Control: no-store`.

| Request | Behavior |
| --- | --- |
| `GET ?managerId=` | Lists the manager's delegations, newest first, with status `Scheduled`, `Active`, `Expired` or `Revoked`. Without `managerId`, a manager gets their own list. HR and Admin must name the manager. |
| `GET /delegates?managerId=&search=` | Up to 25 eligible delegates: active app users whose active role grants `approvals.action`, excluding the manager. |
| `GET /managers?search=` | Up to 25 employees to choose a manager from. Requires `approvals.delegate.manage`. |
| `POST` | Assigns `{ managerEmployeeId, delegateUserId, startsAt, endsAt }`. Returns HTTP 201. |
| `POST /{id}/revoke` | Revokes a scheduled or active delegation. |

Times are UTC instants and must include an offset. Windows are half-open: a delegation applies from `startsAt` until just before `endsAt`, so one may end exactly when the next starts. The end must follow both the start and the current time. The start cannot be more than five minutes in the past. Assignment rejects ineligible delegates, delegation to the manager's own app user, and any overlap with another unrevoked delegation for that manager (HTTP 409 `urn:dahub:delegation:overlap`). Authorization and overlap checks run within the serializable assignment transaction, so concurrent assignments store at most one. The loser gets HTTP 409 `urn:dahub:delegation:concurrent-change`. Saved delegations are never edited: to change dates, revoke and assign again. Revocation keeps the row as history with `RevokedAt` and `RevokedByUPN`. A second revocation returns HTTP 409 `urn:dahub:delegation:revoked`, and an ended delegation returns HTTP 409 `urn:dahub:delegation:expired`. Assignment records `AssignedByUPN` as `AppUser:{id}`. Assignment and revocation write `ApprovalDelegateAssigned` and `ApprovalDelegateRevoked` audit events with the delegation, manager and delegate IDs. Assignment events also record the validity window.

`DelegationResolver` answers who may decide an approval routed to a manager at a given instant. It reads only. The manager decides as `Manager`. A delegate decides as `Delegate`, with the delegation ID, only while the delegation is unrevoked and its window contains the instant. Eligibility is re-read at decision time, so a delegate who is deactivated or loses `approvals.action` can no longer decide. The request subject can never decide their own request, as manager or delegate. Routing deadlines and the original manager's escalation chain belong to the approval row, and delegation never changes them. [Approval routing and decisions](#approval-routing-and-decisions) use the resolver and record the actual decider.

The Angular pages are `/approvals/delegation` for a manager's own delegations and `/admin/delegations` for HR and Admin backups. Both show and accept times in Honolulu time (UTC−10, no daylight saving time).

## Approval routing and decisions

WBS 3.2 implements ONB-04 and ONB-05 routing, decisions, reminders and escalation for the current request revision, with APR-01 delegation. There is no schema change. `ApprovalRouter` is shared by the API and the worker, and callers run it inside their serializable transaction.

**Routing.** Onboarding submission routes revision 1 in its own transaction. Each level is one `RequestApprovals` row for one revision, with:

- `OriginalManagerEmployeeId`: the manager at that level.
- The assigned approver (`ApproverUserId` and role): that manager's eligible dated delegate in force at routing time (`Delegate`, with `DelegationId`), or else the manager's own active app user with `approvals.action` (`Manager`).
- `RoutedAt`, `ReminderAt` and `ExpiresAt`: ordinary requests remind at 48 and escalate at 72 elapsed hours; `IsUrgent` requests use 4 and 8.
- `ApproverUPN`: a contact snapshot only. It is the linked employee's email, or an email-form UPN, or `AppUser:{id}` when neither exists.

The same save queues `ApprovalReminder` and `ApprovalEscalation` jobs at those deadlines. Their payload holds only `{ approvalId, requestId, revision }`. It also queues an `ApprovalRequested` email when a contact address exists, and writes an `ApprovalRouted` audit event. Notices name the request and revision and carry no approval link or token. An approver decides only after signing in.

**When nobody can approve.** HR and IT are notified instead of assigning a level when any of these hold:

- the worker has no manager;
- the manager is not `Active`, or is the request subject;
- neither a valid delegate nor the manager's own app user can approve;
- the reporting line reaches its top, loops back to an earlier manager, or exceeds 20 levels.

Levels are never skipped and nothing is approved. The `ApprovalTopOfOrgReached` audit event records the reason (`no-manager`, `no-approver` or `top-of-org`). Notices go to the [approval fallback destinations](notifications.md#approval-fallback-alerts). With none configured, the event is audited only and both the API and the worker log a startup warning.

**Reminders and escalation.** The worker runs both jobs in a serializable transaction. A job acts only while its row is undecided, unsuperseded and for the request's current revision; otherwise it ends `Cancelled` with `StaleExecution`. Malformed or mismatched payloads fail with `PermanentFailure`.

- A reminder is sent once per level, to whoever can decide at that moment: the current valid delegate, else the manager. If nobody can, HR and IT are alerted instead. It increments `RemindersSent` and writes `ApprovalReminderSent`. Deadlines do not move when a delegation changes.
- Escalation reads the original manager's own `ManagerId`, never the delegate's. It supersedes the level, routes the next manager with `EscalationLevel + 1`, `DelegatedFromId` set to the prior row and fresh deadlines, and writes `ApprovalEscalated`. At the top of the organization the current level stays decidable and HR and IT are alerted.
- A deadlock with a concurrent decision rolls back and retries.

**API.** `/api/approvals` requires `approvals.action` (seeded for Manager and Admin), and every endpoint response uses `Cache-Control: no-store`.

| Request | Behavior |
| --- | --- |
| `GET` | Up to 100 pending approvals the caller may decide now. Each includes routing times, `actingAs` (`Manager` or `Delegate`) and the revision's immutable snapshot. |
| `POST /{id}/decision` | Records `{ decision: "Approved" or "Rejected", comments }` with the `X-XSRF-TOKEN` antiforgery proof. Comments are optional, trimmed, at most 1000 characters, and may contain line breaks but no other control characters. |

A decision re-reads authority through `DelegationResolver` at that moment. The caller must be the original manager for that level, or that manager's unrevoked, unexpired delegate. The request subject is always refused. Other callers get HTTP 403, and a missing approval gets HTTP 404. An already decided, superseded or older-revision row returns HTTP 409 `urn:dahub:approval:decided`, `superseded` or `stale-revision`. A concurrent loser gets HTTP 409 `urn:dahub:approval:concurrent-change`.

The decision stores `ActedByUserId`, `ActedByUPN` (`AppUser:{id}`), `DecidedAt` and the comment, and updates the request's `ApprovalStatus`. The `RequestApproved` and `RequestRejected` audit events record the capacity and delegation used.

- **Approval** sets the request to `Approved`. If the revision requested an end time, approval also sets the period's `EndAt` and `ApprovedEndAt` to it, with `EndApprovedByUPN` and `EndApprovedAt`. Sprint 4 schedules expiry jobs.
- **Rejection** before execution sets the request to `Rejected`.
- **Rejection after execution** began sets the request to `NeedsResolution` with resolution `Required`, alerts HR and IT, and writes `PostExecutionRejected`. Nothing is undone automatically.

The Angular page `/approvals` lists each pending revision with its worker details, primary assignments, templates, groups, license, EHR flag and routing. It offers Approve and Reject with an optional comment. After a conflict or refusal it reloads the list.

## Operational logging

Serilog writes JSON to console and daily/size-rolled `api-*.jsonl` files. Each request completion records `CorrelationId`, stable local `ActorUserId`, local `ActorUPN` snapshot, HTTP method, route template (`RequestPath`) and status. Anonymous requests use `anonymous`. Unknown paths are `(unmatched)`; route templates avoid putting employee IDs or arbitrary URL text into logs.

Only events explicitly marked `DaHubSafeEvent` are emitted. Framework, SQL and OIDC diagnostic events are excluded because they can contain SQL, credentials, callback queries or raw provider errors. The exception handler suppresses its raw exception diagnostics. Request bodies, query strings, authorization headers, cookies, tokens and exception text are not recorded. New operational events must deliberately supply safe fields; do not mark raw framework events safe. Operational request logs are separate from the append-only business audit log.

`Logging__Directory` selects a service-writable directory. Startup checks write access and fails if unavailable. Development and test hosts default to the temporary `dahub-logs` directory with 10 MiB rolls and at most 14 files. These limits are operational defaults, not the business audit retention policy. Production must override the path to restricted, persistent storage and monitor disk space, sink failures and centralized collection; the file sink cannot guarantee durable audit delivery.

## Dependency health

- `/api/health/live`: anonymous process liveness, independent of external services.
- `/api/health/ready`: anonymous SQL connectivity **and migration readiness**; 503 ProblemDetails when unavailable.
- `/health` and `/api/health`: aggregate SQL, AD and Entra status. All dependencies must pass for 200. Unavailable/unconfigured dependencies return 503 ProblemDetails with only the named check statuses. Responses are `no-store`; hostnames, connection strings and exception details are excluded.

`DirectoryHealth__Mode` is `Unconfigured` by default (unhealthy), `Mock` for isolated Development (reported as `Mock`, never proof of connectivity), or `Live`. Mock mode is rejected outside Development. Local Compose explicitly selects Mock. Live mode requires `DirectoryHealth__AdHost`, optional `DirectoryHealth__AdPort` (636), and a GUID `DirectoryHealth__EntraTenantId`. Each probe has a five-second deadline and honors shutdown/request cancellation. The AD probe validates an LDAPS TLS handshake, hostname, certificate trust and revocation; it does not bind, query employees or prove provisioning rights. The Entra probe sends a credential-free HTTPS GET to the tenant's OIDC metadata endpoint, without redirects or cookies. It proves metadata reachability, not Microsoft Graph authorization or M365 provisioning. Worker-specific authenticated health remains part of the future integrations.

No real directory endpoints are configured by this implementation. Validate live connectivity, certificate trust, firewall access and failures in the authorized environment before release.

## Secrets and deployment checklist

Standard ASP.NET configuration loads Development user secrets for ID `dahub-api-development` and environment variables. Never run `user-secrets list` on real credentials in captured output. Native Development stores the Okta client secret in user secrets, as described in [Authentication](authentication.md#configure-a-development-tenant). For IIS and deployment, prefer ignored, ACL-protected secret files with read access limited to the intended process identity. User secrets are a local development convenience and are stored without encryption.

| Configuration/environment name | Purpose |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Development` locally; `Production` for deployment |
| `AllowedHosts` | Exact deployment host allowlist |
| `Database__ConnectionStringFile` | Preferred protected SQL connection file |
| `ConnectionStrings__DaHub` | SQL connection alternative from injected environment/user secrets; no tracked credentials |
| `Okta__Enabled`, `Okta__Issuer`, `Okta__ClientId`, `Okta__PublicOrigin` | Trusted tenant and HTTPS callback origin |
| `Okta__ClientSecretFile` **or** `Okta__ClientSecret` | Exactly one protected file or injected configuration secret; ambiguous sources fail startup |
| `Logging__Directory` | Restricted persistent production operational log directory |
| `DirectoryHealth__Mode`, `DirectoryHealth__AdHost`, `DirectoryHealth__AdPort`, `DirectoryHealth__EntraTenantId` | Read-only directory probes described above |
| `DirectoryImport__Mode`, `DirectoryImport__MockSeed` | Existing-worker import directory reader; `Unconfigured` outside Development |
| `Onboarding__EmailDomain` | DNS domain for suggested new-hire email addresses; startup rejects an invalid value and submission returns HTTP 503 without one |
| `Notifications__ApprovalFallback__{HR\|IT}__{Email\|Teams\|Slack}` | HR and IT destinations for approvals nobody can decide and for rejection after execution; see [notifications](notifications.md#approval-fallback-alerts) |
| `Kestrel__Certificates__Default__Path`, `Kestrel__Certificates__Default__KeyPath` | Provisioned TLS certificate and private-key paths |
| `Https__Port` | Redirect destination port; 443 by default, 5081 for local API Compose |

1. Provision the dedicated runtime DB identity, verified SQL TLS, required migrations, secret-file ACLs and trusted Okta enrollment through the existing controlled processes. This task does not apply a persistent migration or configure a tenant. See [authentication](authentication.md) and [database foundation](database-foundation.md).
2. For native Windows hosting, the checked-in Production configuration binds HTTP 80 for a 301 redirect and HTTPS 443 for application traffic. Provision a valid certificate through the environment variables above and restrict private-key access to the service identity. When using IIS, configure its HTTPS binding, HTTP redirect and Windows TLS policy too; Kestrel settings do not establish IIS TLS policy. No IIS/site/binding is created by this change.
3. Keep same-origin HTTPS frontend/API hosting, exact `AllowedHosts`, trusted callback origins and a production frontend host. Kestrel permits only TLS 1.2/1.3. HTTPS responses, including errors, include `Strict-Transport-Security: max-age=31536000; includeSubDomains`. Verify subdomains are ready before deployment. Do not trust arbitrary forwarded headers; configure any reverse proxy and its trust boundary explicitly before use.
4. `Https__AllowDevelopmentHttp=true` bypasses redirection only in Development for the unpublished isolated E2E API. It has no effect outside Development. Normal local development remains HTTPS. Never deploy the E2E overlay or Angular development server.
5. Verify actual HTTP→HTTPS behavior, certificates, rejection of TLS 1.0/1.1, HSTS, no mixed content, live MFA/logout/session expiry, and directory outage recovery on the deployment host. Synthetic and in-process tests do not establish Windows/IIS, native Safari or production acceptance.

The API explicitly references System.Text.Json 11.0.1 to keep the Serilog dependency graph on the patched version. [Serilog ASP.NET integration](https://www.nuget.org/packages/Serilog.AspNetCore/11.0.1) · [Rolling file sink](https://www.nuget.org/packages/Serilog.Sinks.File/8.0.0) · [FluentValidation](https://www.nuget.org/packages/FluentValidation/12.2.0) · [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) · [CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89)
