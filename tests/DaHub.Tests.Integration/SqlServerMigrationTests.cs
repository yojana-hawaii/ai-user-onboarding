using System.Net;
using DaHub.API.Authentication;
using DaHub.API.Authorization;
using Microsoft.EntityFrameworkCore.Diagnostics;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DaHub.Tests.Integration;

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DAHUB_TEST_SQL_CONNECTION_FILE")))
        {
            Skip = "Run scripts/test-dev-database.ps1 for isolated SQL Server checks.";
        }
    }
}

public sealed class SqlServerMigrationTests
{
    private static SqlConnectionStringBuilder LocalSqlAdministrator()
    {
        var path = Environment.GetEnvironmentVariable("DAHUB_TEST_SQL_CONNECTION_FILE")!;
        Assert.True(Path.IsPathFullyQualified(path), "Use an absolute path to the protected test connection file.");
        var connection = new SqlConnectionStringBuilder(File.ReadAllText(path));
        const string loopback = "tcp:127.0.0.1,";
        Assert.True(connection.DataSource.StartsWith(loopback, StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(connection.DataSource.AsSpan(loopback.Length), out var port) && port != 0,
            "The SQL tests require an explicit IPv4 loopback TCP port.");
        Assert.True(string.Equals(connection.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase),
            "The test administrator must connect to master. The tests create their own database.");
        Assert.NotEqual(SqlConnectionEncryptOption.Optional, connection.Encrypt);
        return connection;
    }

    [SqlServerFact]
    public async Task NativeSqlEnforcesEncryptionAndDisablesUnsafeFeatures()
    {
        var admin = LocalSqlAdministrator();
        admin.Encrypt = SqlConnectionEncryptOption.Optional;
        await using var server = new SqlConnection(admin.ConnectionString);
        await server.OpenAsync();
        await ExecuteAsync(server, """
            IF CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) <> 16
                THROW 51000, 'SQL Server 2022 is required.', 1;
            IF NOT EXISTS (SELECT 1 FROM sys.dm_exec_connections WHERE session_id = @@SPID
                AND net_transport = 'TCP' AND encrypt_option = 'TRUE')
                THROW 51000, 'Server must require encryption when the client requests optional encryption.', 1;
            IF EXISTS (SELECT 1 FROM sys.configurations
                WHERE name IN ('external scripts enabled', 'xp_cmdshell', 'Ole Automation Procedures',
                    'clr enabled', 'Ad Hoc Distributed Queries', 'cross db ownership chaining')
                    AND CONVERT(int, value_in_use) <> 0)
                THROW 51000, 'Unsafe SQL feature is enabled.', 1;
            IF EXISTS (SELECT 1 FROM sys.databases WHERE name = 'DaHub'
                AND (is_trustworthy_on = 1 OR is_db_chaining_on = 1))
                THROW 51000, 'DaHub database security settings are unsafe.', 1;
            """);
    }

    [SqlServerFact]
    public async Task MigrationsConstraintsRollbackAndRestrictedApiIdentityWorkOnRealSqlServer()
    {
        // Only a unique disposable database may receive test writes.
        var suffix = Guid.NewGuid().ToString("N");
        var databaseName = "DaHub_Test_" + suffix;
        var login = "dahub_test_" + suffix;
        var password = "Aa1!" + Guid.NewGuid().ToString("N");
        var admin = LocalSqlAdministrator();
        await using var server = new SqlConnection(admin.ConnectionString);
        await server.OpenAsync();
        await ExecuteAsync(server, """
            IF CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly')) = 1
                THROW 51000, 'Use a separate SQL test instance with SQL logins enabled for the runtime-permission check.', 1;
            """);
        try
        {
            await ExecuteAsync(server, $"CREATE DATABASE [{databaseName}]");
            admin.InitialCatalog = databaseName;
            await using var context = CreateContext(admin.ConnectionString);
            var baseline = context.Database.GetMigrations().First();
            await context.GetService<IMigrator>().MigrateAsync(baseline);
            var location = new Location { Name = "Synthetic clinic", SiteCode = "TEST" };
            context.Locations.Add(location);
            await context.SaveChangesAsync();
            await context.Database.MigrateAsync();
            await context.Database.MigrateAsync();
            Assert.False(context.Database.HasPendingModelChanges());
            Assert.Equal(8, (await context.Database.GetAppliedMigrationsAsync()).Count());

            await using var connection = new SqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using (var tables = new SqlCommand(
                "SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('dahub_ita') AND name<>'__EFMigrationsHistory'", connection))
            {
                Assert.Equal(33, Convert.ToInt32(await tables.ExecuteScalarAsync()));
            }

            Assert.Equal("Synthetic clinic", (await context.Locations.SingleAsync(x => x.SiteCode == "TEST")).Name);
            Assert.Single(await context.Locations.ToArrayAsync());
            // The public migrations must not install any organization's operational catalogs.
            await ExecuteAsync(connection, "INSERT dahub_ita.Locations (Name,SiteCode) VALUES (N'Synthetic main',N'MAIN'),(N'Synthetic second',N'SECOND')");
            await EnrollmentSqlAssertions.BootstrapAsync(admin.ConnectionString);
            await FirstReleaseSchemaAssertions.VerifyAsync(connection);
            await VerifyAuthorizationInvalidationAsync(connection);
            Assert.True(location.Id > 0);
            Assert.True(location.IsActive);
            Assert.True(location.CreatedAt > DateTime.UtcNow.AddMinutes(-5));
            context.Locations.Add(new Location { Name = "Duplicate", SiteCode = "test" });
            var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.IsType<SqlException>(duplicate.InnerException);
            context.ChangeTracker.Clear();

            await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection,
                "INSERT dahub_ita.Departments (Name,OUPath) VALUES (N'Synthetic',NULL)"));
            await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection,
                "INSERT dahub_ita.Locations (Name,SiteCode) VALUES (REPLICATE(N'x',151),N'LONG')"));
            await ExecuteAsync(connection, "INSERT dahub_ita.JobTitles (Title) VALUES (N'Synthetic job')");
            await ExecuteAsync(connection, "INSERT dahub_ita.Specialties (Name) VALUES (N'Synthetic specialty')");
            await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection,
                "INSERT dahub_ita.JobTitles (Title) VALUES (N'Synthetic job')"));
            await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection,
                "INSERT dahub_ita.Specialties (Name) VALUES (N'Synthetic specialty')"));

            await ExecuteAsync(server, $"CREATE LOGIN [{login}] WITH PASSWORD=N'{password}', CHECK_POLICY=ON");
            await ExecuteAsync(connection, $"CREATE USER [{login}] FOR LOGIN [{login}]; GRANT CONNECT TO [{login}];");
            await VerifySetupRuntimeGrantAsync(connection, login);
            var runtime = new SqlConnectionStringBuilder(admin.ConnectionString)
            {
                IntegratedSecurity = false,
                UserID = login,
                Password = password
            };
            await using (var runtimeContext = CreateContext(DatabaseConnection.Validate(runtime.ConnectionString, true)))
            {
                Assert.Equal(3, await runtimeContext.Locations.CountAsync());
                await FirstReleaseSchemaAssertions.VerifyRuntimePermissionsAsync(runtimeContext);
                runtimeContext.Departments.Add(new Department { Name = "Synthetic IT", OUPath = "OU=Synthetic,DC=example,DC=test" });
                await runtimeContext.SaveChangesAsync();
                await Assert.ThrowsAsync<SqlException>(() => runtimeContext.Database.ExecuteSqlRawAsync(
                    "CREATE TABLE dahub_ita.Forbidden (Id int NOT NULL)"));
            }

            await WorkerSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await ProvisioningSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await NotificationSqlAssertions.VerifyAsync(admin.ConnectionString);
            await EmployeeProfileSqlAssertions.VerifyAsync(runtime.ConnectionString);

            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DaHub"] = runtime.ConnectionString,
                        ["Database:ConnectionStringFile"] = ""
                    }));
            });
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            using (var ready = await client.GetAsync("/api/health/ready"))
            {
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            }

            await SeedSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await LookupSqlAssertions.VerifyAsync(connection, runtime.ConnectionString);
            await TemplateMatcherSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await AccessTemplateSqlAssertions.VerifyAsync(connection, runtime.ConnectionString);
            await EmployeeApiSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await WorkerImportSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await DelegationSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await RehireSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await OnboardingSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await ApprovalSqlAssertions.VerifyAsync(runtime.ConnectionString);
            await EnrollmentSqlAssertions.VerifyAsync(runtime.ConnectionString);

            // Partial rollback must preserve operator data without installing any site seeds on upgrade.
            await context.GetService<IMigrator>().MigrateAsync(baseline);
            Assert.Equal("Synthetic clinic", (await context.Locations.AsNoTracking().SingleAsync(x => x.SiteCode == "TEST")).Name);
            await context.Database.MigrateAsync();
            Assert.Equal(7, await context.Locations.CountAsync());

            // Exercise Down on this disposable database, never the developer's DaHub database.
            await context.GetService<IMigrator>().MigrateAsync("0");
            using (var ready = await client.GetAsync("/api/health/ready"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            }
            using (var live = await client.GetAsync("/api/health/live"))
            {
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            }
            await context.Database.MigrateAsync();
            Assert.Empty(await context.Locations.ToArrayAsync());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync(server, $"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}]");
            await ExecuteAsync(server, $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]");
        }
    }

    private static async Task VerifyAuthorizationInvalidationAsync(SqlConnection connection)
    {
        // Roll back fixtures so the established schema/runtime assertions keep their own data.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        async Task Execute(string sql)
        {
            await using var command = new SqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        async Task<int> Version()
        {
            await using var command = new SqlCommand("SELECT AuthorizationVersion FROM dahub_ita.AppUsers WHERE DisplayName=N'RBAC synthetic'", connection, transaction);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        await Execute("INSERT dahub_ita.AppUsers(DisplayName) VALUES(N'RBAC synthetic')");
        var version = await Version();
        await Execute("INSERT dahub_ita.AppUserRoles(UserId,RoleId,AssignedBy) SELECT Id,2,N'synthetic' FROM dahub_ita.AppUsers WHERE DisplayName=N'RBAC synthetic'");
        Assert.Equal(++version, await Version());
        await Execute("INSERT dahub_ita.AppExternalIdentities(AppUserId,ProviderKey,Issuer,Subject,LinkMethod) SELECT Id,N'Okta',N'https://synthetic.okta.com',N'rbac',N'Bootstrap' FROM dahub_ita.AppUsers WHERE DisplayName=N'RBAC synthetic'");
        var commands = new List<string>();
        await using var database = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>()
            .UseSqlServer(connection).LogTo(commands.Add, [RelationalEventId.CommandExecuted]).Options);
        await database.Database.UseTransactionAsync(transaction);
        var identities = new LocalIdentity(database, TimeProvider.System, new PermissionResolver(database));
        var principal = await identities.SignInAsync("https://synthetic.okta.com", "rbac", default);
        Assert.NotNull(principal);
        Assert.Contains("provisioning.execute", PermissionResolver.Cached(principal));
        Assert.True(await identities.IsCurrentAsync(principal, default));
        Assert.Single(commands, command => command.Contains("AppRolePermissions", StringComparison.Ordinal));
        // SQL string equality pads trailing spaces even under BIN2 collation.
        foreach (var claimType in new[] { LocalIdentity.IssuerClaim, LocalIdentity.SubjectClaim })
        {
            var padded = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(principal.Identity));
            var identity = (System.Security.Claims.ClaimsIdentity)padded.Identity!;
            var original = identity.FindFirst(claimType)!;
            identity.RemoveClaim(original);
            identity.AddClaim(new System.Security.Claims.Claim(claimType, original.Value + " "));
            Assert.False(await identities.IsCurrentAsync(padded, default));
            Assert.Null(await identities.RefreshAsync(padded, default));
        }
        // Direct maintenance can change alternate-key values even though EF forbids tracked key edits.
        foreach (var edit in new[]
        {
            "UPDATE dahub_ita.AppExternalIdentities SET Issuer=N'https://other-synthetic.okta.com' WHERE Subject=N'rbac'",
            "UPDATE dahub_ita.AppExternalIdentities SET Issuer=N'https://synthetic.okta.com' WHERE Subject=N'rbac'",
            "UPDATE dahub_ita.AppExternalIdentities SET Subject=N'RBAC' WHERE Subject=N'rbac'",
            "UPDATE dahub_ita.AppExternalIdentities SET Subject=N'rbac' WHERE Subject=N'RBAC'",
            "UPDATE dahub_ita.AppExternalIdentities SET Subject=N'rbac ' WHERE Subject=N'rbac'",
            "UPDATE dahub_ita.AppExternalIdentities SET Subject=N'rbac' WHERE Subject=N'rbac '",
            "UPDATE dahub_ita.AppExternalIdentities SET Issuer=N'https://synthetic.okta.com ' WHERE Subject=N'rbac'",
            "UPDATE dahub_ita.AppExternalIdentities SET Issuer=N'https://synthetic.okta.com' WHERE Subject=N'rbac'"
        })
        {
            await Execute(edit);
            Assert.Equal(++version, await Version());
            if (edit.Contains("other-synthetic", StringComparison.Ordinal) || edit.Contains("SET Subject=N'RBAC'", StringComparison.Ordinal)
                || edit.Contains("SET Subject=N'rbac '", StringComparison.Ordinal) || edit.Contains("SET Issuer=N'https://synthetic.okta.com '", StringComparison.Ordinal))
                Assert.Null(await identities.RefreshAsync(principal, default));
        }
        Assert.Single(commands, command => command.Contains("AppRolePermissions", StringComparison.Ordinal));
        await Execute("UPDATE dahub_ita.AppRoles SET IsActive=0 WHERE Id=2");
        Assert.False(await identities.IsCurrentAsync(principal, default));
        Assert.Single(commands, command => command.Contains("AppRolePermissions", StringComparison.Ordinal));
        var refreshed = await identities.RefreshAsync(principal, default);
        Assert.NotNull(refreshed);
        Assert.Empty(PermissionResolver.Cached(refreshed));
        Assert.True(await identities.IsCurrentAsync(refreshed, default));
        Assert.Equal(2, commands.Count(command => command.Contains("AppRolePermissions", StringComparison.Ordinal)));
        Assert.Same(refreshed, await identities.RefreshAsync(refreshed, default));
        Assert.Equal(2, commands.Count(command => command.Contains("AppRolePermissions", StringComparison.Ordinal)));
        Assert.Equal(++version, await Version());
        foreach (var name in new[] { "provisioning.execute ", "provisioning.execute" })
        {
            await Execute($"UPDATE dahub_ita.AppPermissions SET Name=N'{name}' WHERE Name=N'provisioning.execute'");
            Assert.Equal(++version, await Version());
            Assert.False(await identities.IsCurrentAsync(refreshed, default));
        }
        await Execute("UPDATE dahub_ita.AppRoles SET IsActive=1 WHERE Id=2");
        Assert.Equal(++version, await Version());
        await Execute("UPDATE dahub_ita.AppPermissions SET IsActive=0 WHERE Name=N'provisioning.execute'");
        Assert.Equal(++version, await Version());
        await Execute("DELETE dahub_ita.AppRolePermissions WHERE RoleId=2 AND PermissionId=5");
        Assert.Equal(++version, await Version());
        await Execute("UPDATE dahub_ita.AppUsers SET IsActive=0 WHERE DisplayName=N'RBAC synthetic'");
        Assert.Equal(++version, await Version());
        await Execute("UPDATE dahub_ita.AppExternalIdentities SET IsActive=0 WHERE Subject=N'rbac'");
        Assert.Equal(++version, await Version());
        await Execute("DELETE dahub_ita.AppUserRoles WHERE UserId=(SELECT Id FROM dahub_ita.AppUsers WHERE DisplayName=N'RBAC synthetic')");
        Assert.Equal(++version, await Version());
        await transaction.RollbackAsync();
        await using var rolledBack = new SqlCommand("SELECT COUNT(*) FROM dahub_ita.AppUsers WHERE DisplayName=N'RBAC synthetic'", connection);
        Assert.Equal(0, Convert.ToInt32(await rolledBack.ExecuteScalarAsync()));
    }
    private static DaHubDbContext CreateContext(string connection) => new(
        new DbContextOptionsBuilder<DaHubDbContext>()
            .UseSqlServer(connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", DaHubDbContext.Schema)).Options);

    private static async Task VerifySetupRuntimeGrantAsync(SqlConnection connection, string login)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "grant-runtime.sql"));
        await using var grant = new SqlCommand(sql, connection);
        grant.Parameters.Add("@account", System.Data.SqlDbType.NVarChar, 128).Value = login;
        await using var membership = new SqlCommand("SELECT IS_ROLEMEMBER(N'dahub_app_runtime', @account);", connection);
        membership.Parameters.Add("@account", System.Data.SqlDbType.NVarChar, 128).Value = login;

        foreach (var (assign, remove) in new (string, string)[]
        {
            ($"ALTER ROLE db_datareader ADD MEMBER [{login}]", $"ALTER ROLE db_datareader DROP MEMBER [{login}]"),
            ($"GRANT SELECT ON SCHEMA::dbo TO [{login}]", $"REVOKE SELECT ON SCHEMA::dbo FROM [{login}]")
        })
        {
            await ExecuteAsync(connection, assign);
            var error = await Assert.ThrowsAsync<SqlException>(() => grant.ExecuteNonQueryAsync());
            Assert.Contains("outside the approved DaHub runtime role", error.Message);
            Assert.Equal(51000, error.Number);
            Assert.Equal(0, (int)(await membership.ExecuteScalarAsync())!);
            await ExecuteAsync(connection, remove);
        }

        await grant.ExecuteNonQueryAsync();
        await grant.ExecuteNonQueryAsync();
        Assert.Equal(1, (int)(await membership.ExecuteScalarAsync())!);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
