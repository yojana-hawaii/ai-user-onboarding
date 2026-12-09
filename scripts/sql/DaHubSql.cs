#:package Microsoft.Data.SqlClient@6.1.7
// Same patched transitive pin as src/DaHub.Infrastructure; keep both in step.
#:package System.Security.Cryptography.Pkcs@10.0.14

// SQL helper for the DaHub setup scripts. Run through scripts/setup-sql-server.ps1 or
// scripts/bootstrap-first-admin.ps1; it is not part of the application.
// Every connection uses integrated Windows authentication, mandatory encryption and the
// pinned SQL Server certificate. No credentials are read, printed or stored.
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

try
{
    switch (args)
    {
        case ["prepare", var server, var certificate, var database]:
            await PrepareAsync(Connect(server, certificate, "master"), database);
            return 0;
        case ["grant", var server, var certificate, var database, .. var accounts] when accounts.Length > 0:
            await GrantAsync(Connect(server, certificate, database), accounts);
            return 0;
        case ["bootstrap", var server, var certificate, var database, var input, var batch, var issuer]:
            await BootstrapAsync(Connect(server, certificate, database), input, batch, issuer, execute: true);
            return 0;
        case ["verify-admin", var server, var certificate, var database, var input, var issuer]:
            await BootstrapAsync(Connect(server, certificate, database), input, null, issuer, execute: false);
            return 0;
        default:
            await Console.Error.WriteLineAsync("Usage: prepare|grant|bootstrap|verify-admin <server> <certificate> <database> ...");
            return 2;
    }
}
catch (Exception error) when (error is SqlException or InvalidOperationException or IOException or JsonException or KeyNotFoundException)
{
    // SQL errors can echo object names but never credentials; keep only the message and number.
    var number = error is SqlException sql ? $" (SQL error {sql.Number})" : "";
    await Console.Error.WriteLineAsync(error.Message + number);
    return 1;
}

static SqlConnectionStringBuilder Connect(string server, string certificate, string database)
{
    if (!File.Exists(certificate))
    {
        throw new InvalidOperationException("The pinned SQL Server certificate file was not found.");
    }

    return new SqlConnectionStringBuilder
    {
        DataSource = server,
        InitialCatalog = database,
        IntegratedSecurity = true,
        Encrypt = SqlConnectionEncryptOption.Mandatory,
        TrustServerCertificate = false,
        ServerCertificate = certificate,
        Pooling = false,
        ConnectTimeout = 10,
    };
}

static async Task PrepareAsync(SqlConnectionStringBuilder builder, string database)
{
    await using var connection = new SqlConnection(builder.ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = """
        IF ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 0) <> 1
            THROW 51000, 'The Windows account running setup is not a SQL Server sysadmin.', 1;
        IF NOT EXISTS (SELECT 1 FROM sys.dm_exec_connections
                       WHERE session_id = @@SPID AND net_transport = 'TCP' AND encrypt_option = 'TRUE')
            THROW 51000, 'Setup requires an encrypted TCP connection.', 1;
        IF CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) < 16
            THROW 51000, 'SQL Server 2022 or newer is required.', 1;
        DECLARE @sa sysname = (SELECT name FROM sys.server_principals WHERE sid = 0x01 AND is_disabled = 0);
        IF @sa IS NOT NULL
        BEGIN
            DECLARE @disable nvarchar(400) = N'ALTER LOGIN ' + QUOTENAME(@sa) + N' DISABLE;';
            EXEC (@disable);
        END
        IF DB_ID(@database) IS NULL
        BEGIN
            DECLARE @create nvarchar(400) = N'CREATE DATABASE ' + QUOTENAME(@database) + N' COLLATE SQL_Latin1_General_CP1_CI_AS;';
            EXEC (@create);
            SELECT N'created';
        END
        ELSE
            SELECT N'exists';
        """;
    command.Parameters.Add("@database", SqlDbType.NVarChar, 128).Value = database;
    var state = (string?)await command.ExecuteScalarAsync();
    Console.WriteLine($"Encrypted sysadmin connection verified; built-in sa login disabled; database {state}.");
}

static async Task GrantAsync(SqlConnectionStringBuilder builder, string[] accounts)
{
    await using var connection = new SqlConnection(builder.ConnectionString);
    await connection.OpenAsync();
    foreach (var account in accounts)
    {
        if (account.Length is 0 or > 128 || !account.Contains('\\', StringComparison.Ordinal) || account.Any(char.IsControl))
        {
            throw new InvalidOperationException("Runtime accounts must be Windows accounts such as DOMAIN\\user or IIS APPPOOL\\DaHub.");
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF OBJECT_ID(N'dahub_ita.__EFMigrationsHistory') IS NULL OR DATABASE_PRINCIPAL_ID(N'dahub_app_runtime') IS NULL
                THROW 51000, 'Apply the DaHub migrations before granting runtime access.', 1;
            DECLARE @sql nvarchar(max);
            IF SUSER_ID(@account) IS NULL
            BEGIN
                SET @sql = N'CREATE LOGIN ' + QUOTENAME(@account) + N' FROM WINDOWS;';
                EXEC (@sql);
            END
            IF DATABASE_PRINCIPAL_ID(@account) IS NULL
            BEGIN
                SET @sql = N'CREATE USER ' + QUOTENAME(@account) + N' FOR LOGIN ' + QUOTENAME(@account) + N';';
                EXEC (@sql);
            END
            IF IS_ROLEMEMBER(N'dahub_app_runtime', @account) = 0
            BEGIN
                SET @sql = N'ALTER ROLE [dahub_app_runtime] ADD MEMBER ' + QUOTENAME(@account) + N';';
                EXEC (@sql);
            END
            EXECUTE AS LOGIN = @account;
            SELECT CASE WHEN IS_SRVROLEMEMBER(N'sysadmin') = 0
                            AND IS_ROLEMEMBER(N'db_owner') = 0
                            AND IS_ROLEMEMBER(N'dahub_app_runtime') = 1
                            AND HAS_PERMS_BY_NAME(N'dahub_ita.__EFMigrationsHistory', 'OBJECT', 'SELECT') = 1
                            AND HAS_PERMS_BY_NAME(N'dahub_ita.AuditLog', 'OBJECT', 'UPDATE') = 0
                            AND HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER') = 0
                        THEN 1 ELSE 0 END;
            REVERT;
            """;
        command.Parameters.Add("@account", SqlDbType.NVarChar, 128).Value = account;
        if (await command.ExecuteScalarAsync() is not 1)
        {
            throw new InvalidOperationException($"{account} does not have the expected restricted runtime permissions. Remove any broader SQL roles from it.");
        }

        Console.WriteLine($"{account}: restricted dahub_app_runtime access verified.");
    }
}

static async Task BootstrapAsync(SqlConnectionStringBuilder builder, string inputPath, string? batchPath, string expectedIssuer, bool execute)
{
    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(inputPath));
    string Required(string name, int size)
    {
        var value = document.RootElement.GetProperty(name).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > size || value != value.Trim() || value.Any(char.IsControl))
        {
            throw new InvalidOperationException($"Invalid first-admin field: {name}.");
        }

        return value;
    }

    var issuer = Required("Issuer", 400);
    var subject = Required("Subject", 255);
    if (!StringComparer.Ordinal.Equals(issuer, expectedIssuer))
    {
        throw new InvalidOperationException("The first-admin issuer does not exactly match DAHUB_OKTA_ISSUER.");
    }

    await using var connection = new SqlConnection(builder.ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.Parameters.Add("@Issuer", SqlDbType.NVarChar, 400).Value = issuer;
    command.Parameters.Add("@Subject", SqlDbType.NVarChar, 255).Value = subject;
    if (execute)
    {
        command.Parameters.Add("@DisplayName", SqlDbType.NVarChar, 200).Value = Required("DisplayName", 200);
        command.Parameters.Add("@VerificationReference", SqlDbType.NVarChar, 200).Value = Required("VerificationReference", 200);
        command.CommandText = await File.ReadAllTextAsync(batchPath!);
        await command.ExecuteNonQueryAsync();
        command.Parameters.RemoveAt("@DisplayName");
        command.Parameters.RemoveAt("@VerificationReference");
    }

    command.CommandText = """
        SELECT account.Id,
               (SELECT COUNT(*) FROM dahub_ita.AuditLog AS login
                WHERE login.ActionType = N'Login' AND login.Result = N'Success' AND login.ActorUserId = account.Id)
        FROM dahub_ita.AppExternalIdentities AS link
        JOIN dahub_ita.AppUsers AS account ON account.Id = link.AppUserId
        JOIN dahub_ita.AppUserRoles AS assigned ON assigned.UserId = account.Id
        JOIN dahub_ita.AppRoles AS role ON role.Id = assigned.RoleId
        JOIN dahub_ita.AuditLog AS bootstrap ON bootstrap.ActionType = N'AdminBootstrapped'
            AND TRY_CONVERT(int, JSON_VALUE(bootstrap.NewValueJson, '$.AppUserId')) = account.Id
        WHERE link.ProviderKey = N'Okta' AND link.LinkMethod = N'Bootstrap'
            AND CONVERT(varbinary(800), link.Issuer) = CONVERT(varbinary(800), @Issuer)
            AND CONVERT(varbinary(510), link.Subject) = CONVERT(varbinary(510), @Subject)
            AND link.IsActive = 1 AND link.RevokedAt IS NULL AND account.IsActive = 1
            AND role.Name = N'Admin' AND role.IsActive = 1;
        """;
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        throw new InvalidOperationException("Could not verify an active first-admin link, Admin assignment and bootstrap audit record.");
    }

    var logins = reader.GetInt32(1);
    if (await reader.ReadAsync())
    {
        throw new InvalidOperationException("The first-admin verification matched more than one record.");
    }

    Console.WriteLine(execute ? "First admin enrolled and verified." : "First admin verified.");
    Console.WriteLine($"Successful DaHub sign-ins for the first admin: {logins}.");
}
