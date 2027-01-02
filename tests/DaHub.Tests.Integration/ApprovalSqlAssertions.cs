using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Jobs;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 3.2 routing, decisions and escalation on disposable SQL Server under the restricted runtime login.</summary>
internal static class ApprovalSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        DaHubDbContext Context() => new(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        await using var db = Context();
        var actorId = await db.AppExternalIdentities
            .Where(x => x.ProviderKey == "Okta" && x.Issuer == "https://synthetic.okta.com" && x.Subject == "seed-subject")
            .Select(x => x.AppUserId).SingleAsync();
        var actor = await db.AppUsers.SingleAsync(x => x.Id == actorId);
        var originalEmployee = actor.EmployeeId;

        // The seed Admin submits as HR and decides as the direct manager; a Manager-role user is the next level.
        var director = Person("Director");
        db.Employees.Add(director);
        await db.SaveChangesAsync();
        var manager = Person("Manager");
        manager.ManagerId = director.Id;
        var department = new Department { Name = "Synthetic approval department", OUPath = "OU=Approvals,DC=example,DC=test" };
        var jobTitle = new JobTitle { Title = "Synthetic approval title" };
        db.AddRange(manager, department, jobTitle);
        await db.SaveChangesAsync();
        var directorUser = new AppUser { DisplayName = "Synthetic approval director", EmployeeId = director.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.AppUsers.Add(directorUser);
        actor.EmployeeId = manager.Id;
        await db.SaveChangesAsync();
        db.AppUserRoles.Add(new AppUserRole { UserId = directorUser.Id, RoleId = 3, AssignedBy = "system:test" });
        var template = new AccessTemplate
        {
            Name = "Synthetic approval template",
            DepartmentId = department.Id,
            M365LicenseSku = "O365_BUSINESS_PREMIUM",
            CreatedByUPN = "system:test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.AccessTemplates.Add(template);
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
                    ["Database:ConnectionStringFile"] = "",
                    ["Notifications:ApprovalFallback:HR:Email"] = "hr-alerts@example.test"
                }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (var login = await client.GetAsync("/test/seed-login"))
            login.EnsureSuccessStatusCode();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());

        var profile = new
        {
            departments = new[] { new { id = department.Id, isPrimary = true } },
            locations = new[] { new { id = locationId, isPrimary = true } },
            jobTitles = new[] { new { id = jobTitle.Id, isPrimary = true } }
        };
        // Earlier assertions leave other active templates; review exactly what the server matches.
        using var previewResponse = await client.PostAsJsonAsync("/api/onboarding/preview", profile);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var reviewed = (await previewResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("templates").EnumerateArray()
            .Select(x => new { id = x.GetProperty("id").GetInt32(), version = x.GetProperty("version").GetInt32() }).ToArray();
        Assert.Contains(reviewed, x => x.id == template.Id);

        async Task<int> Submit(string last)
        {
            using var response = await client.PostAsJsonAsync("/api/onboarding/requests", new
            {
                legalFirstName = "Sq",
                legalLastName = last,
                employmentType = "FT",
                startDate = "2027-02-01",
                managerId = manager.Id,
                profile.departments,
                profile.locations,
                profile.jobTitles,
                reviewedTemplates = reviewed
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();
        }
        async Task<HttpStatusCode> Decide(int approval)
        {
            using var response = await client.PostAsJsonAsync($"/api/approvals/{approval}/decision", new { decision = "Approved" });
            return response.StatusCode;
        }

        // Routing persists a revision-bound level with its jobs and notice, all under the runtime login.
        var first = await Submit("Approvalone");
        var routed = await db.RequestApprovals.AsNoTracking().SingleAsync(x => x.RequestId == first);
        Assert.Equal((1, manager.Id, actorId, "Manager", 0), (routed.Revision, routed.OriginalManagerEmployeeId!.Value,
            routed.ApproverUserId, routed.ApproverRole, routed.EscalationLevel));
        Assert.Equal(TimeSpan.FromHours(72), routed.ExpiresAt!.Value - routed.RoutedAt);
        Assert.Equal(2, await db.BackgroundJobs.CountAsync(x => x.RequestId == first
            && (x.JobType == "ApprovalReminder" || x.JobType == "ApprovalEscalation")));

        // Two decisions at once: exactly one is recorded.
        var decisions = await Task.WhenAll(Decide(routed.Id), Decide(routed.Id));
        Assert.Single(decisions, HttpStatusCode.OK);
        Assert.Contains(decisions, x => x == HttpStatusCode.Conflict);
        var decided = await db.RequestApprovals.AsNoTracking().SingleAsync(x => x.Id == routed.Id);
        Assert.Equal(("Approved", (int?)actorId), (decided.Decision, decided.ActedByUserId));
        Assert.Single(await db.AuditLog.AsNoTracking().Where(x => x.RequestId == first && x.ActionType == "RequestApproved").ToListAsync());

        // A decision racing an escalation leaves one consistent outcome, never both.
        var second = await Submit("Approvaltwo");
        var level0 = await db.RequestApprovals.AsNoTracking().SingleAsync(x => x.RequestId == second);
        var job = await db.BackgroundJobs.AsNoTracking().SingleAsync(x => x.RequestId == second && x.JobType == "ApprovalEscalation");
        await using var workerDb = Context();
        var escalation = new ApprovalEscalationHandler(workerDb,
            new ApprovalRouter(workerDb, new DelegationResolver(workerDb), new ApprovalFallback([])), TimeProvider.System);
        var raced = await Task.WhenAll(Decide(level0.Id).ContinueWith(x => (object)x.Result),
            escalation.ExecuteAsync(job, default).ContinueWith(x => (object)x.Result));
        var rows = await db.RequestApprovals.AsNoTracking().Where(x => x.RequestId == second).OrderBy(x => x.Id).ToListAsync();
        var request = await db.Requests.AsNoTracking().SingleAsync(x => x.Id == second);
        if ((HttpStatusCode)raced[0] == HttpStatusCode.OK)
        {
            Assert.Equal(("Approved", (DateTime?)null), (rows[0].Decision, rows[0].SupersededAt));
            Assert.Single(rows);
            Assert.Contains(((JobResult)raced[1]).Outcome, new[] { JobOutcome.Cancelled, JobOutcome.Retry });
            Assert.Equal("Approved", request.ApprovalStatus);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, (HttpStatusCode)raced[0]);
            Assert.Equal(JobResult.Success, (JobResult)raced[1]);
            Assert.Equal((null, true), (rows[0].Decision, rows[0].SupersededAt is not null));
            Assert.Equal((director.Id, directorUser.Id, 1, (int?)rows[0].Id),
                (rows[1].OriginalManagerEmployeeId!.Value, rows[1].ApproverUserId, rows[1].EscalationLevel, rows[1].DelegatedFromId));
            Assert.Equal("Pending", request.ApprovalStatus);
        }
        Assert.True(rows.Count(x => x.Decision == null && x.SupersededAt == null) <= 1);

        actor.EmployeeId = originalEmployee;
        await db.SaveChangesAsync();
    }

    private static Employee Person(string name) => new()
    {
        LegalFirstName = "Synthetic",
        LegalLastName = "Approval " + name,
        Username = "sapproval" + name.ToLowerInvariant(),
        Email = "sapproval" + name.ToLowerInvariant() + "@example.test",
        EmploymentType = "FT",
        Status = "Active"
    };
}
