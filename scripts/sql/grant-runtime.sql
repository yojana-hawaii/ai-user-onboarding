-- The deployment operator supplies @account (nvarchar(128)). Database grants are atomic.
SET XACT_ABORT ON;
DECLARE @impersonationCookie varbinary(8000);
DECLARE @createdLogin bit = 0;
DECLARE @sql nvarchar(max);
BEGIN TRY
    DECLARE @runtimeRole int = DATABASE_PRINCIPAL_ID(N'dahub_app_runtime');
    IF OBJECT_ID(N'dahub_ita.__EFMigrationsHistory') IS NULL OR @runtimeRole IS NULL
        THROW 51000, 'Apply the DaHub migrations before granting runtime access.', 1;

    -- SQL Server must commit a new login before it can be impersonated.
    IF SUSER_ID(@account) IS NULL
    BEGIN
        SET @sql = N'CREATE LOGIN ' + QUOTENAME(@account) + N' FROM WINDOWS;';
        EXEC (@sql);
        SET @createdLogin = 1;
    END
    BEGIN TRANSACTION;
    IF DATABASE_PRINCIPAL_ID(@account) IS NULL
    BEGIN
        SET @sql = N'CREATE USER ' + QUOTENAME(@account) + N' FOR LOGIN ' + QUOTENAME(@account) + N';';
        EXEC (@sql);
    END
    IF NOT EXISTS (SELECT 1 FROM sys.database_role_members
                   WHERE role_principal_id = @runtimeRole AND member_principal_id = DATABASE_PRINCIPAL_ID(@account))
    BEGIN
        SET @sql = N'ALTER ROLE [dahub_app_runtime] ADD MEMBER ' + QUOTENAME(@account) + N';';
        EXEC (@sql);
    END

    -- Capture effective principals under the runtime login, then inspect their grants as admin.
    DECLARE @dbToken table (id int, name sysname, principal_type nvarchar(128));
    DECLARE @serverToken table (id int, name sysname, principal_type nvarchar(128));
    EXECUTE AS LOGIN = @account WITH COOKIE INTO @impersonationCookie;
    INSERT @dbToken SELECT principal_id, name, type FROM sys.user_token WHERE usage = N'GRANT OR DENY';
    INSERT @serverToken SELECT principal_id, name, type FROM sys.login_token WHERE usage = N'GRANT OR DENY';
    DECLARE @restricted bit = CASE WHEN USER_NAME() <> N'dbo'
        AND IS_SRVROLEMEMBER(N'sysadmin') = 0
        AND IS_ROLEMEMBER(N'dahub_app_runtime') = 1
        AND HAS_PERMS_BY_NAME(N'dahub_ita.__EFMigrationsHistory', 'OBJECT', 'SELECT') = 1
        AND HAS_PERMS_BY_NAME(N'dahub_ita.AuditLog', 'OBJECT', 'UPDATE') = 0
        AND HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER') = 0 THEN 1 ELSE 0 END;
    REVERT WITH COOKIE = @impersonationCookie;
    SET @impersonationCookie = NULL;

    IF @restricted <> 1
        OR EXISTS (SELECT 1 FROM @serverToken WHERE principal_type = N'SERVER ROLE' AND name <> N'public')
        OR EXISTS (SELECT 1 FROM @dbToken WHERE principal_type = N'DATABASE ROLE' AND name NOT IN (N'public', N'dahub_app_runtime'))
        OR EXISTS (
            SELECT 1 FROM sys.server_permissions AS p JOIN @serverToken AS t ON t.id = p.grantee_principal_id
            WHERE p.state IN ('G', 'W')
              AND NOT (p.state = 'G' AND (p.permission_name = N'CONNECT SQL' OR
                   (t.name = N'public' AND (p.permission_name = N'VIEW ANY DATABASE' OR
                    (p.class_desc = N'ENDPOINT' AND p.permission_name = N'CONNECT'))))))
        OR EXISTS (
            SELECT 1 FROM sys.database_permissions AS p JOIN @dbToken AS t ON t.id = p.grantee_principal_id
            WHERE t.id <> @runtimeRole AND p.state IN ('G', 'W')
              AND NOT (p.state = 'G' AND (
                   (p.class = 0 AND p.permission_name = N'CONNECT') OR
                   (t.name = N'public' AND ((p.class = 1 AND p.major_id < 0) OR
                    (p.class = 0 AND p.permission_name IN (N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION',
                                                           N'VIEW ANY COLUMN MASTER KEY DEFINITION')))))))
        OR EXISTS (SELECT 1 FROM sys.schemas AS s JOIN @dbToken AS t ON t.id = s.principal_id)
        OR EXISTS (SELECT 1 FROM sys.objects AS o JOIN @dbToken AS t ON t.id = o.principal_id)
        OR EXISTS (SELECT 1 FROM sys.database_principals AS p JOIN @dbToken AS t ON t.id = p.owning_principal_id)
        THROW 51000, 'Runtime login has permissions outside the approved DaHub runtime role.', 1;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @impersonationCookie IS NOT NULL REVERT WITH COOKIE = @impersonationCookie;
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    IF @createdLogin = 1
    BEGIN
        SET @sql = N'DROP LOGIN ' + QUOTENAME(@account) + N';';
        EXEC (@sql);
    END;
    THROW;
END CATCH;
