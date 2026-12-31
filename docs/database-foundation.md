# Database schema and API persistence

The schema, including the mock provisioning extension, has 33 tables in the dahub_ita schema on SQL Server 2022. EF Core SQL Server is pinned to 10.0.16; the separately pinned dotnet-ef CLI is 11.0.1 and runs on the .NET 10 toolchain. InitialLookups creates four lookup tables; CompleteFirstReleaseSchema adds 27 tables, WorkerAttempts adds BackgroundJobAttempts and the four-attempt default, and MockProvisioningActions adds the durable per-step action table. Operational catalogs are loaded separately, not seeded by these public migrations. See background-worker.md for the execution contract and migration prerequisites. Assets remains deferred. Operational OU configuration and application workflows remain separate work.

The model contains 321 columns across 33 tables after `MockProvisioningActions`, covering lookup data, additive access templates, employee profiles and primary assignments, account/employment history, local users and external identities, roles/permissions, dated delegations, requests and immutable revisions, approvals and urgent authorizations, provisioning steps/actions, audit records, helpdesk ticket records, background jobs, exports and notifications. The new action table adds 14 columns for immutable execution identity, ownership, one prerequisite and bounded result evidence; see [the mock integration boundary](background-worker.md#mock-provisioning-boundary). No employee records, app users, identity links or user-role assignments are seeded. No business HTTP endpoints or external provisioning actions are introduced.

## Constraints and catalog data

- All FKs use NO ACTION deletion, preserving referenced history. Composite request/revision FKs prevent approvals or urgent authorizations from targeting nonexistent revisions.
- EmploymentPeriods uses a composite account/employee FK and a supporting alternate key on EmployeeAccounts to enforce the documented account-ownership rule. This strengthens the illustrative single-column DDL without changing its columns.
- Exact issuer/subject keys use Latin1_General_100_BIN2 collation and a unique constraint. Duplicate keys remain reserved even after a link is revoked. Contacts such as UPN do not automatically link accounts or grant roles.
- The four employee-assignment junctions have composite primary keys and filtered unique indexes permitting at most one primary assignment. The application persistence guard below enforces required primaries before HR verification and on subsequent profile/assignment writes.
- Worker types, workflow states, delegation date ranges, positive revisions, JSON revision/action payloads and nonblank urgent reasons use CHECK constraints. Approval, execution and resolution states remain independent. Scheduling fields preserve datetime2 UTC instants.
- Filtered unique indexes protect non-null historical AD and Entra identifiers while allowing unknown values during import.
- Seeds define seven roles, 21 permissions and 43 role-permission grants. An earlier plan listed 16 permissions; the current permission list and matrix govern. `WorkerImportPermissions` (WBS 2.7) adds `workers.import` for IT and Admin and `workers.verify` for HR and Admin; it changes no tables or columns. UrgentOperator grants only provisioning.urgent; no base role receives it, and approvals.bypass is absent.
- Organization locations are no longer inserted by public migrations. Existing installed lookup IDs and edits remain untouched. Load approved locations, departments/OU paths, job titles, specialties and access templates through the explicit [organization seed upload](open-source.md); operational confirmation remains required. SQL tests create synthetic catalogs explicitly.

## Additive template matching

`TemplateMatcher` implements TPL-05 and TPL-06 as a read-only service for template preview and Sprint 3 request creation. It adds no schema change, migration or write.

- **Matching:** `MatchEmployeeAsync` reads the employee's department, location, job title and specialty assignments. `MatchAsync` accepts the same four ID sets for a hypothetical profile. An active template matches when each non-null criterion is among the profile's IDs for that dimension. A null criterion matches any value, including a profile with no assignment in that dimension. Inactive templates never match. A single SQL query selects the matching templates. An unknown employee ID throws `KeyNotFoundException`.
- **Match reasons:** each matched template returns its ID, name, version and a `MatchedOn` reason such as `Department: Medical, JobTitle: Physician`. A template with no criteria reports `All employees (no criteria)`. Reasons are truncated to the 300-character `RequestAccessTemplates.MatchedOn` column.
- **Groups:** groups from all matched templates are unioned and never suppressed. Duplicates are merged by group type and identifier, ignoring case. A merged group is required if any matching template requires it, and it lists every template that grants it. Merging by type as well as identifier keeps a same-named AD and Entra group distinct.
- **License:** the highest tier wins, using the Data Model §7.3 order: `O365_BUSINESS_ESSENTIALS` (Business Basic), then `O365_BUSINESS_PREMIUM` (Business Standard), then `ENTERPRISEPACK` (E3). When every matched template has the same SKU, that SKU applies. F1 (`DESKLESSPACK`) and any other SKU outside the tier list cannot be ranked. If such a SKU is mixed with a different one, the result has no license, lists the candidate SKUs and sets `LicenseRequiresReview`. IT then chooses during the ONB-03 customization step.
- **EHR flag:** `EHRAccessRequired` is true when any matched template sets it. Creating the EHR helpdesk ticket remains with Sprint 3 WBS 3.4.5, and the ticketing provider is still undecided.

Request snapshot capture (WBS 3.6.1), IT deselection (ONB-03) and [template preview](api-foundation.md#access-template-administration) (WBS 2.4) consume this result.

## Verified-worker profile guard

`EmployeeProfile.ValidateVerified` requires nonblank legal names, username and email; FT/PT/Contractor/Volunteer/Student/Temporary; a start date; an optional end date no earlier than the start; and HR verification evidence. A null manager with the HR attestation represents the explicitly confirmed no-manager case. A selected manager must exist (SQL FK) and cannot be the worker. Exactly one primary department, location and job title is required. Specialties are optional, with exactly one primary when selected. No end date is mandatory for a particular worker type.

Both synchronous and asynchronous `DaHubDbContext.SaveChanges` validate the resulting stored profile, including assignments not loaded into the tracker. PendingHR imports may retain missing dates and assignments; lifecycle request writes require Verified. Verification, later profile edits and assignment additions/removals are checked within a serializable transaction before commit. Caller-owned transactions must be serializable with savepoints; failures roll back the save without accepting tracked changes. Discard/reload the attempted tracker state after a failure. Callers retry a deadlocked transaction as a whole; the guard never retries a partial write. Null manager confirmation is covered by VerifiedByUPN/VerifiedAt rather than a new schema field.

These gates protect tracked application writes. Raw SQL, `ExecuteUpdate` and `ExecuteDelete` bypass SaveChanges and must not be used for profile/workflow mutations. Controlled migrations/maintenance must enforce the same rules. HR authorization endpoints, stable-actor WorkerVerified audit generation, import and provisioning workflows remain separate work; the guard grants no authority to verify a worker. Schema, columns, relationships and migrations are unchanged. No persistent database migration or external action was executed.

## Windows SQL setup and data transfer

For a new database, `./scripts/setup-sql-server.ps1` (elevated) performs the instance hardening, migrations and runtime grant below and writes the connection files to `.secrets/sql/`. [Set up DaHub on a new machine](../README.md#set-up-dahub-on-a-new-machine)

The Windows API can connect directly to a local SQL Server 2022 Developer instance or an approved development instance. Configure SQL Server for encrypted connections. Use a trusted SQL certificate, with `TrustServerCertificate=true` reserved for a self-signed local development instance.

1. To retain data from the old computer, take a SQL Server full backup of `DaHub` while the old instance is available. Transfer the `.bak` through approved private storage and restore it to the destination SQL Server. Point the restore at the destination's data and log paths. Keep the original until readiness and the expected data are verified. [SQL Server backup and restore](https://learn.microsoft.com/en-us/sql/relational-databases/databases/copy-databases-with-backup-and-restore?view=sql-server-ver16)
2. For a new database, or to bring a restored database up to the checked-out schema, run the pinned EF tool explicitly. Set `DAHUB_MIGRATION_CONNECTION_FILE` to the absolute path of a protected file containing the migration identity's connection string for the destination `DaHub` database. Run from the repository root, then remove the migration connection file when it is no longer needed.

   ```powershell
   dotnet tool restore
   dotnet ef database update --project src/DaHub.Infrastructure
   Remove-Item Env:DAHUB_MIGRATION_CONNECTION_FILE
   ```

3. Provision a dedicated application login and map its database user to `dahub_app_runtime`. On restored databases, re-create the destination login and remap the existing database user to it if the login SID changed. Keep the runtime account out of server and database administrator roles. [SQL Server login mapping](https://learn.microsoft.com/en-us/sql/sql-server/failover-clusters/troubleshoot-orphaned-users-sql-server?view=sql-server-ver16)
4. In the API terminal, set `Database__ConnectionStringFile` to the absolute path of a protected file containing the runtime connection string and run `./scripts/start-local.ps1 -Service Api`. Use the destination SQL Server address. Check `https://localhost:5081/api/health/ready` for HTTP 200. For optional worker development with the same protected connection configuration, run `dotnet run --project src/DaHub.API --launch-profile Development -- --worker` in a separate terminal and use development-only provider settings.

## Native SQL verification

Set `DAHUB_TEST_SQL_CONNECTION_FILE` to the absolute path of an ignored, ACL-protected connection file for a local SQL Server 2022 test administrator. Use `Server=tcp:127.0.0.1,1433`, `Database=master`, and verified TLS for workstation use. The administrator needs permission to create and remove a disposable database and login. Use an isolated test instance configured for SQL logins so the suite can exercise the restricted application login.

```powershell
./scripts/test-dev-sql-security.ps1
./scripts/test-dev-database.ps1
```

The first command verifies encrypted TCP even when a client requests optional encryption, and checks that unsafe server features are disabled. The second verifies migrations, rollback and runtime permissions using a uniquely named synthetic database and login. Both share the native SQL Server connection configuration. The application uses its own restricted `dahub_app_runtime` identity and runs migrations only when explicitly directed.

## Migrations and rollback

The checked-in C# migrations and model snapshot are the schema source of truth. Apply all outstanding migrations before deploying the API, including `InvalidatePermissionKeyChanges`, which corrects permission-name invalidation for trailing-space edits without changing the EF model. To scaffold a later migration from the workspace root:

```powershell
dotnet tool restore
dotnet ef migrations add MigrationName --project src/DaHub.Infrastructure --output-dir Persistence/Migrations
```

Use dotnet ef migrations script --idempotent --project src/DaHub.Infrastructure from the repository root for reviewable forward SQL. Use dotnet ef migrations script CompleteFirstReleaseSchema InitialLookups --project src/DaHub.Infrastructure for SQL that rolls back the 27-table increment. Both commands work offline through the credential-free design-time factory. Database updates require the explicit migration connection file.

Down removes runtime-role memberships and the role, then drops the 27 new tables in reverse dependency order. It retains the four original lookup tables and their data, including inserted site seeds, because existing sites may predate this migration and must not be deleted on a partial rollback. Upgrade again recreates the role; restore runtime membership explicitly. Rollback to zero also drops the original four tables. Test rollback only in disposable databases: it destroys the removed tables and their data.

The SQL integration test upgrades a populated lookup baseline, validates every table/column, primary key, specified index, trusted check and FK, exercises invalid worker/status/group/JSON/revision/date/identity/account/primary-assignment inputs, verifies the full access seed matrix, and tests actual runtime grants on all tables. It proves append-only insert/read and denied update/delete, read-only migration history, API readiness, partial rollback/data preservation, full rollback and reapplication. Ordinary verification skips this real-SQL test; test-dev-database.ps1 and security CI execute it. Test databases and logins use unique DaHub_Test_* / dahub_test_* names and are removed in finally.

## Windows Server and SQL inventory

This read-only preflight can run before IIS setup. Use an approved Windows Server
2022 and SQL Server 2022 test instance. Keep host names, service account names and
certificate inventory in restricted deployment records.

1. Record the Windows release/build, instance owner and SQL edition/build. Confirm
   the edition and licensing entitlement with the owner. Keep the SQL engine,
   API, worker, migration and backup identities in the inventory with their roles
   and owners. Verify that the API and worker use separate restricted runtime
   identities and that schema and backup permissions stay with the designated
   operators.
2. From the intended runtime host, test TCP connectivity as each runtime identity
   with `Encrypt=True` and `TrustServerCertificate=False`. Check the SQL certificate
   hostname, expiry and issuing chain. A DBA can confirm encryption for each
   runtime connection through SQL Server's connection DMV. [Microsoft SQL Server
   TLS configuration](https://learn.microsoft.com/en-us/sql/database-engine/configure-windows/configure-sql-server-encryption?view=sql-server-ver16)
3. From a DBA-approved session connected to the application database, run the
   queries below. Check for SQL Server major version 16, encrypted TCP, TDE
   state 3 and a recent full backup encrypted with the approved certificate.
   Confirm backup scheduling and separate, recoverable custody of the backup and
   TDE certificates and private keys. Record evidence and any missing control.
   Run a restore drill as part of deployment. [TDE](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/transparent-data-encryption?view=sql-server-ver16)
   [Backup encryption](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/backup-encryption?view=sql-server-ver16)

```sql
SELECT SERVERPROPERTY('ProductVersion') AS product_version,
       SERVERPROPERTY('Edition') AS edition;

SELECT net_transport, encrypt_option
FROM sys.dm_exec_connections
WHERE session_id = @@SPID;

SELECT encryption_state
FROM sys.dm_database_encryption_keys
WHERE database_id = DB_ID();

SELECT TOP (1) backup_finish_date, key_algorithm, encryptor_type, is_copy_only
FROM msdb.dbo.backupset
WHERE database_name = DB_NAME() AND type = 'D'
ORDER BY backup_finish_date DESC, backup_set_id DESC;
```

## Remaining service work

Schema constraints do not implement authorization, OIDC/session validation, authorization-version invalidation, delegation-overlap transactions, HR verification, revision creation/supersession transactions, request completion rules, immutable audit-event generation, job claims/idempotency, provisioning, notifications, helpdesk integration or retention policy enforcement. Those services must enforce the application rules in the requirements before employee workflows are enabled. No production database or external employee account is changed by this work.

The SQL provider dependency graph initially selected vulnerable System.Security.Cryptography.Pkcs 9.0.11. A direct 10.0.14 reference keeps the existing NuGet audit gate passing without advisory suppression. See [Microsoft migration guidance](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying) and the [Microsoft advisory](https://github.com/advisories/GHSA-846f-f764-76mx).

## Validation — November 7, 2026

The real SQL Server test passed against all 31 tables and 300 columns, including the complete seed matrix, filtered primary assignments, exact-case identity keys, account ownership, revision/JSON/date/status constraints, runtime permissions, partial rollback with data preservation, full rollback and reapplication. The normal verification script passed backend/frontend builds, seven unit cases, two API integration tests, one frontend component test and formatting. The separate SQL test is deliberately skipped in the ordinary test run and executed by test-dev-database.ps1.

Local setup applied CompleteFirstReleaseSchema successfully, then ran again with no migrations pending. The runtime credential was preserved and the temporary administrator migration file was removed. The source secret scan found no leaks. Hosted CI evidence is available on the current pull request; local checks alone do not establish a hosted result.
