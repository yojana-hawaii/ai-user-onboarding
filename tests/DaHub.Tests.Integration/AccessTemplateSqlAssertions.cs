using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.API.AccessTemplates;
using DaHub.API.OrganizationSeeds;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>Template admin checks on disposable SQL Server under the restricted runtime login.</summary>
internal static class AccessTemplateSqlAssertions
{
    public static async Task VerifyAsync(SqlConnection administrator, string runtimeConnection)
    {
        DaHubDbContext Open() => new(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        await using var db = Open();
        // SeedSqlAssertions already enrolls the synthetic admin used by this login fixture.
        var actorId = await db.AppExternalIdentities.Where(x => x.Subject == "seed-subject").Select(x => x.AppUserId).SingleAsync();
        // Vary job titles, not locations: the migration test counts locations across its rollback.
        var titles = Enumerable.Range(1, 8).Select(i => new JobTitle { Title = $"Synthetic template title {i}" }).ToArray();
        var department = new Department { Name = "Synthetic template department", OUPath = "OU=Templates,DC=example,DC=test" };
        db.JobTitles.AddRange(titles);
        db.Departments.Add(department);
        await db.SaveChangesAsync();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:DaHub"] = runtimeConnection, ["Database:ConnectionStringFile"] = "" }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (var login = await client.GetAsync("/test/seed-login")) { }
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());
        const string root = "/api/admin/access-templates";
        object Template(string name, int jobTitle, object[]? groups = null, int? version = null, string sku = "synthetic-e3") =>
            new { name, m365LicenseSku = sku, departmentId = department.Id, jobTitleId = jobTitle, groups, version };

        // A failed audit write must roll back the template and its groups.
        await Execute(administrator, "ALTER TABLE dahub_ita.AuditLog ADD CONSTRAINT CK_TestRejectTemplateCreate CHECK (ActionType <> N'AccessTemplateCreated');");
        try
        {
            using var rejected = await client.PostAsJsonAsync(root, Template("Synthetic rollback", titles[0].Id,
                [new { groupType = "AD_Security", groupName = "Rollback", groupIdentifier = "rollback" }]));
            Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
            Assert.False(await db.AccessTemplates.AnyAsync(x => x.Name == "Synthetic rollback"));
            Assert.False(await db.AccessTemplateGroups.AnyAsync(x => x.GroupIdentifier == "rollback"));
        }
        finally
        {
            await Execute(administrator, "ALTER TABLE dahub_ita.AuditLog DROP CONSTRAINT CK_TestRejectTemplateCreate;");
        }

        // Concurrent creates with identical criteria leave exactly one active template.
        for (var round = 1; round <= 3; round++)
        {
            var title = titles[round].Id;
            var statuses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
            {
                using var response = await client.PostAsJsonAsync(root, Template($"Concurrent {round}-{i}", title));
                return response.StatusCode;
            }));
            Assert.Single(statuses, HttpStatusCode.Created);
            Assert.All(statuses.Where(x => x != HttpStatusCode.Created), x => Assert.Equal(HttpStatusCode.Conflict, x));
            Assert.Equal(1, await db.AccessTemplates.CountAsync(x => x.IsActive && x.JobTitleId == title && x.DepartmentId == department.Id
                && x.LocationId == null && x.SpecialtyId == null));
        }

        // Concurrent activation of inactive clones cannot create an active duplicate.
        var source = await Created(await client.PostAsJsonAsync(root, Template("Clone source", titles[4].Id)));
        var clones = new List<int>();
        for (var i = 0; i < 3; i++)
            clones.Add(await Created(await client.PostAsync($"{root}/{source}/clone", null)));
        using (var deactivated = await client.PatchAsync($"{root}/{source}/deactivate", null))
            Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        var activations = await Task.WhenAll(clones.Select(async id =>
        {
            using var response = await client.PatchAsync($"{root}/{id}/activate", null);
            return response.StatusCode;
        }));
        Assert.Single(activations, HttpStatusCode.OK);
        Assert.Equal(1, await db.AccessTemplates.CountAsync(x => x.IsActive && x.JobTitleId == titles[4].Id));

        // Admin, CSV import and ORG-01 seed apply share the duplicate rule and lock.
        var protection = new EphemeralDataProtectionProvider();
        var package = SeedPackage.Parse($$"""
            {"schemaVersion":1,"templates":[{"name":"Seed race","m365LicenseSku":"sku",
              "department":"{{department.Name}}","jobTitle":"{{titles[5].Title}}"}]}
            """);
        await using (var seedContext = Open())
        {
            var importer = new SeedImporter(seedContext, protection, TimeProvider.System);
            var preview = await importer.PreviewAsync(package, actorId, default);
            var csv = string.Join(',', TemplateCsv.Header) + $"\r\nCSV race,,{department.Name},,{titles[5].Title},,sku,,,\r\n";
            var seed = Task.Run(async () =>
            {
                try
                {
                    await importer.ApplyAsync(package, preview.PreviewToken, actorId, () => Task.FromResult(true), default);
                    return true;
                }
                catch (SeedTemplateConflictException) { return false; }
                catch (SeedConflictException) { return false; }
            });
            var admin = Task.Run(async () =>
            {
                using var response = await client.PostAsJsonAsync(root, Template("Admin race", titles[5].Id));
                return response.StatusCode == HttpStatusCode.Created;
            });
            var import = Task.Run(async () =>
            {
                using var response = await client.PostAsync($"{root}/import", new StringContent(csv, Encoding.UTF8, "text/csv"));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<ImportResult>())!.Imported.Length == 1;
            });
            Assert.Single(await Task.WhenAll(seed, admin, import), x => x);
        }
        Assert.Equal(1, await db.AccessTemplates.CountAsync(x => x.IsActive && x.JobTitleId == titles[5].Id));

        await VerifyRevisionPreservationAsync(db, client, actorId, department.Id, titles[6].Id);
    }

    /// <summary>
    /// WBS 3.6.1 owns snapshot capture. This seeds a stored synthetic revision with exact template
    /// contents and confirms template and group maintenance leaves it unchanged.
    /// </summary>
    private static async Task VerifyRevisionPreservationAsync(DaHubDbContext db, HttpClient client, int actorId, int departmentId, int jobTitleId)
    {
        const string root = "/api/admin/access-templates";
        using var created = await client.PostAsJsonAsync(root, new
        {
            name = "Revision template",
            m365LicenseSku = "synthetic-e3",
            departmentId,
            jobTitleId,
            ehrAccessRequired = true,
            groups = new[]
            {
                new { groupType = "AD_Security", groupName = "Revision required", groupIdentifier = "revision-required", isRequired = true },
                new { groupType = "Entra_Group", groupName = "Revision optional", groupIdentifier = "revision-optional", isRequired = false }
            }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = (await created.Content.ReadFromJsonAsync<TemplateResult>())!.Template;

        var employee = new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = "Revision",
            Username = "synthetic-template-revision",
            Email = "synthetic-template-revision@example.test",
            EmploymentType = "Student",
            StartDate = new(2026, 12, 1)
        };
        db.Employees.Add(employee);
        await db.SaveChangesAsync();
        employee.VerificationStatus = "Verified";
        employee.VerifiedByUPN = "synthetic.hr@example.test";
        employee.VerifiedAt = DateTime.UtcNow;
        var locationId = await db.Locations.OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
        db.AddRange(
            new EmployeeDepartment { EmployeeId = employee.Id, DepartmentId = departmentId, IsPrimary = true },
            new EmployeeLocation { EmployeeId = employee.Id, LocationId = locationId, IsPrimary = true },
            new EmployeeJobTitle { EmployeeId = employee.Id, JobTitleId = jobTitleId, IsPrimary = true, AssignedBy = employee.VerifiedByUPN });
        await db.SaveChangesAsync();
        var request = new WorkflowRequest { RequestType = "Onboarding", EmployeeId = employee.Id, SubmittedByUPN = "synthetic@example.test" };
        db.Requests.Add(request);
        await db.SaveChangesAsync();
        var snapshot = JsonSerializer.Serialize(new
        {
            Employee = new { employee.Id, employee.Username },
            Templates = new[] { view },
            ResolvedAccess = new
            {
                M365LicenseSku = view.M365LicenseSku,
                EHRAccessRequired = view.EHRAccessRequired,
                Groups = view.Groups.Select(x => new { x.GroupType, x.GroupIdentifier })
            }
        });
        db.RequestRevisions.Add(new RequestRevision
        {
            RequestId = request.Id,
            Revision = 1,
            SnapshotJson = snapshot,
            CreatedByUPN = $"AppUser:{actorId}",
            ChangeReason = "Synthetic stored revision"
        });
        db.RequestAccessTemplates.Add(new RequestAccessTemplate { RequestId = request.Id, TemplateId = view.Id, MatchedOn = "Synthetic department and job title" });
        await db.SaveChangesAsync();
        var revisionBefore = await ReadRevisionAsync(db, request.Id);
        var linkBefore = JsonSerializer.Serialize(await db.RequestAccessTemplates.AsNoTracking().SingleAsync(x => x.RequestId == request.Id));

        var required = view.Groups.Single(x => x.IsRequired);
        var optional = view.Groups.Single(x => !x.IsRequired);
        await Ok(client.PutAsJsonAsync($"{root}/{view.Id}", new
        {
            name = "Revision template renamed",
            m365LicenseSku = "synthetic-e5",
            departmentId,
            jobTitleId,
            ehrAccessRequired = false,
            version = 1,
            groups = new object[]
            {
                new { id = required.Id, groupType = required.GroupType, groupName = "Renamed required", groupIdentifier = required.GroupIdentifier, isRequired = true },
                new { groupType = "AD_Distribution", groupName = "Revision added", groupIdentifier = "revision-added", isRequired = false }
            }
        }));
        await Ok(client.PostAsJsonAsync($"{root}/{view.Id}/groups?version=2",
            new { groupType = "Entra_Group", groupName = "Revision later", groupIdentifier = "revision-later" }));
        var current = await db.AccessTemplates.AsNoTracking().SingleAsync(x => x.Id == view.Id);
        var later = await db.AccessTemplateGroups.AsNoTracking().SingleAsync(x => x.TemplateId == view.Id && x.GroupIdentifier == "revision-later");
        await Ok(client.DeleteAsync($"{root}/{view.Id}/groups/{later.Id}?version={current.Version}"));
        await Ok(client.PatchAsync($"{root}/{view.Id}/deactivate", null));

        current = await db.AccessTemplates.AsNoTracking().SingleAsync(x => x.Id == view.Id);
        Assert.Equal(4, current.Version);
        Assert.False(await db.AccessTemplateGroups.AnyAsync(x => x.Id == optional.Id));
        Assert.Equal(revisionBefore, await ReadRevisionAsync(db, request.Id));
        Assert.Equal(linkBefore, JsonSerializer.Serialize(await db.RequestAccessTemplates.AsNoTracking().SingleAsync(x => x.RequestId == request.Id)));
        Assert.Equal(snapshot, (await db.RequestRevisions.AsNoTracking().SingleAsync(x => x.RequestId == request.Id)).SnapshotJson);
        using var stored = JsonDocument.Parse(snapshot);
        var storedTemplate = stored.RootElement.GetProperty("Templates")[0];
        Assert.Equal(1, storedTemplate.GetProperty("Version").GetInt32());
        Assert.Equal("synthetic-e3", storedTemplate.GetProperty("M365LicenseSku").GetString());
        Assert.Contains(storedTemplate.GetProperty("Groups").EnumerateArray(), x => x.GetProperty("GroupIdentifier").GetString() == "revision-optional");
        Assert.Equal(1, await db.RequestRevisions.CountAsync(x => x.RequestId == request.Id));
    }

    private static async Task<string> ReadRevisionAsync(DaHubDbContext db, int requestId) => JsonSerializer.Serialize(
        await db.RequestRevisions.AsNoTracking().SingleAsync(x => x.RequestId == requestId));

    private static async Task<int> Created(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TemplateResult>())!.Template.Id;
        }
    }

    private static async Task Ok(Task<HttpResponseMessage> send)
    {
        using var response = await send;
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
