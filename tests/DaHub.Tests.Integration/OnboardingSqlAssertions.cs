using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 3.1 new-hire submission on disposable SQL Server under the restricted runtime login.</summary>
internal static class OnboardingSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        // Departments and job titles only: the migration test counts locations across its rollback.
        var department = new Department { Name = "Synthetic onboarding department", OUPath = "OU=Onboarding,DC=example,DC=test" };
        var jobTitle = new JobTitle { Title = "Synthetic onboarding title" };
        db.AddRange(department, jobTitle);
        await db.SaveChangesAsync();
        var template = new AccessTemplate
        {
            Name = "Synthetic onboarding template",
            DepartmentId = department.Id,
            M365LicenseSku = "O365_BUSINESS_PREMIUM",
            EHRAccessRequired = true,
            CreatedByUPN = "system:test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.AccessTemplates.Add(template);
        await db.SaveChangesAsync();
        db.AccessTemplateGroups.Add(new AccessTemplateGroup
        {
            TemplateId = template.Id,
            GroupType = "AD_Security",
            GroupName = "Synthetic onboarding group",
            GroupIdentifier = "CN=Onboarding,DC=example,DC=test"
        });
        // Differs from the first candidate only by case; SQL collation must still treat it as taken.
        db.Employees.Add(new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = "Taken",
            Username = "SONBOARD",
            Email = "sonboard.taken@example.test",
            EmploymentType = "FT"
        });
        await db.SaveChangesAsync();
        var locationId = await db.Locations.Where(x => x.IsActive).Select(x => x.Id).FirstAsync();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            // Program binds onboarding settings before the application configuration callback runs.
            builder.UseSetting("Onboarding:EmailDomain", "example.test");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DaHub"] = runtimeConnection,
                    ["Database:ConnectionStringFile"] = ""
                }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (var login = await client.GetAsync("/test/seed-login"))
            login.EnsureSuccessStatusCode();
        var actorId = await db.AppExternalIdentities
            .Where(x => x.ProviderKey == "Okta" && x.Issuer == "https://synthetic.okta.com" && x.Subject == "seed-subject")
            .Select(x => x.AppUserId).SingleAsync();
        var actor = FormattableString.Invariant($"AppUser:{actorId}");
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());

        var profile = new
        {
            departments = new[] { new { id = department.Id, isPrimary = true } },
            locations = new[] { new { id = locationId, isPrimary = true } },
            jobTitles = new[] { new { id = jobTitle.Id, isPrimary = true } }
        };
        using var previewResponse = await client.PostAsJsonAsync("/api/onboarding/preview", profile);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        var reviewed = preview.GetProperty("templates").EnumerateArray()
            .Select(x => new { id = x.GetProperty("id").GetInt32(), version = x.GetProperty("version").GetInt32() }).ToArray();
        Assert.Contains(reviewed, x => x.id == template.Id);
        var body = new
        {
            legalFirstName = "Sq",
            legalLastName = "Onboard",
            employmentType = "FT",
            startDate = "2027-02-01",
            noManager = true,
            profile.departments,
            profile.locations,
            profile.jobTitles,
            reviewedTemplates = reviewed
        };

        // Concurrent submissions for one name never share a username; losers store nothing.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await client.PostAsJsonAsync("/api/onboarding/requests", body);
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict });
            return response.StatusCode == HttpStatusCode.Created
                ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("username").GetString()
                : null;
        }));
        var created = outcomes.OfType<string>().ToArray();
        Assert.NotEmpty(created);
        Assert.DoesNotContain("sonboard", created);
        Assert.Equal(created.Length, created.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var employees = await db.Employees.AsNoTracking().Where(x => x.LegalLastName == "Onboard").ToListAsync();
        Assert.Equal(created.Order(), employees.Select(x => x.Username).Order());
        Assert.All(employees, x => Assert.Equal(("Verified", actor), (x.VerificationStatus, x.VerifiedByUPN)));
        var ids = employees.Select(x => x.Id).ToList();
        var requests = await db.Requests.AsNoTracking().Where(x => ids.Contains(x.EmployeeId)).ToListAsync();
        Assert.Equal(ids.Order(), requests.Select(x => x.EmployeeId).Order());
        Assert.All(requests, x => Assert.Equal(("Onboarding", "Submitted", 1, true), (x.RequestType, x.Status, x.Revision, x.EHRRequired)));
        var requestIds = requests.Select(x => x.Id).ToList();
        Assert.Equal(requests.Count, await db.RequestRevisions.CountAsync(x => requestIds.Contains(x.RequestId) && x.Revision == 1));
        Assert.Equal(requests.Count, await db.EmploymentPeriods.CountAsync(x => ids.Contains(x.EmployeeId)));
        Assert.Equal(requests.Count, await db.RequestAccessTemplates.CountAsync(x => requestIds.Contains(x.RequestId) && x.TemplateId == template.Id));
        Assert.Equal(requests.Count, await db.EmployeeDepartments.CountAsync(x => ids.Contains(x.EmployeeId) && x.IsPrimary));

        // Revision rows are append-only for the runtime login.
        var requestId = requestIds[0];
        var stored = await db.RequestRevisions.AsNoTracking().SingleAsync(x => x.RequestId == requestId);
        var denied = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE dahub_ita.RequestRevisions SET ChangeReason = N'Edited' WHERE RequestId = {requestId}"));
        Assert.Equal(229, Assert.IsType<SqlException>(denied.GetBaseException()).Number);

        // A later template edit leaves the stored snapshot unchanged.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE dahub_ita.AccessTemplates SET Name = N'Renamed onboarding template', Version = Version + 1 WHERE Id = {template.Id}");
        Assert.Equal(stored.SnapshotJson, (await db.RequestRevisions.AsNoTracking().SingleAsync(x => x.RequestId == requestId)).SnapshotJson);
        Assert.Contains("Synthetic onboarding template", stored.SnapshotJson, StringComparison.Ordinal);

        // Submitting against the earlier review now conflicts and writes nothing.
        using var stale = await client.PostAsJsonAsync("/api/onboarding/requests", body);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(employees.Count, await db.Employees.CountAsync(x => x.LegalLastName == "Onboard"));

        var audits = await db.AuditLog.AsNoTracking().Where(x => x.ActionType == "OnboardingSubmitted").ToListAsync();
        Assert.Equal(requests.Count, audits.Count(x => requestIds.Any(id => x.NewValueJson!.Contains($"\"RequestId\":{id},", StringComparison.Ordinal))));
        Assert.All(audits, x => Assert.Equal((actorId, actor), (x.ActorUserId!.Value, x.ActorUPN)));
    }
}
