using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.9 rehire on disposable SQL Server under the restricted runtime login.</summary>
internal static class RehireSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        // Departments and job titles only: the migration test counts locations across its rollback.
        var former = new Department { Name = "Synthetic rehire former", OUPath = "OU=RehireFormer,DC=example,DC=test" };
        var current = new Department { Name = "Synthetic rehire current", OUPath = "OU=RehireCurrent,DC=example,DC=test" };
        var jobTitle = new JobTitle { Title = "Synthetic rehire title" };
        db.Departments.AddRange(former, current);
        db.JobTitles.Add(jobTitle);
        await db.SaveChangesAsync();
        var locationId = await db.Locations.Where(x => x.IsActive).Select(x => x.Id).FirstAsync();

        var worker = new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = "Returning",
            Username = "srehiresql",
            Email = "srehiresql@example.test",
            EmploymentType = "FT",
            StartDate = new DateOnly(2024, 1, 2),
            Status = "Offboarded",
            VerificationStatus = "Verified",
            VerifiedByUPN = "AppUser:1",
            VerifiedAt = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc)
        };
        await using (var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            db.Employees.Add(worker);
            await db.SaveChangesAsync();
            db.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = worker.Id, DepartmentId = former.Id, IsPrimary = true });
            db.EmployeeLocations.Add(new EmployeeLocation { EmployeeId = worker.Id, LocationId = locationId, IsPrimary = true });
            db.EmployeeJobTitles.Add(new EmployeeJobTitle { EmployeeId = worker.Id, JobTitleId = jobTitle.Id, IsPrimary = true, AssignedBy = "AppUser:1" });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        var account = new EmployeeAccount { EmployeeId = worker.Id, ADObjectGuid = Guid.NewGuid(), Username = worker.Username, Email = worker.Email };
        db.EmployeeAccounts.Add(account);
        await db.SaveChangesAsync();
        var first = new EmploymentPeriod { EmployeeId = worker.Id, AccountId = account.Id, EmploymentType = "FT", StartDate = worker.StartDate };
        db.EmploymentPeriods.Add(first);
        await db.SaveChangesAsync();
        string Snapshot() => JsonSerializer.Serialize(new
        {
            Period = db.EmploymentPeriods.AsNoTracking().Single(x => x.Id == first.Id),
            Accounts = db.EmployeeAccounts.AsNoTracking().Where(x => x.EmployeeId == worker.Id).OrderBy(x => x.Id).ToList()
        });
        var before = Snapshot();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:DaHub"] = runtimeConnection, ["Database:ConnectionStringFile"] = "" }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using (var login = await client.GetAsync("/test/seed-login"))
            login.EnsureSuccessStatusCode();
        var actorId = await db.AppExternalIdentities
            .Where(x => x.ProviderKey == "Okta" && x.Issuer == "https://synthetic.okta.com" && x.Subject == "seed-subject")
            .Select(x => x.AppUserId).SingleAsync();
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());

        // Concurrent rehires of one separated worker: exactly one new period, and the primary department swaps
        // under the real one-primary filtered indexes.
        var rehires = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await client.PostAsJsonAsync($"/api/workers/{worker.Id}/rehire", new
            {
                employmentType = "Contractor",
                startDate = "2027-02-01",
                noManager = true,
                departmentId = current.Id,
                locationId,
                jobTitleId = jobTitle.Id
            });
            return response.StatusCode;
        }));
        Assert.Single(rehires, HttpStatusCode.Created);
        Assert.All(rehires.Where(x => x != HttpStatusCode.Created), x => Assert.Equal(HttpStatusCode.Conflict, x));
        var period = await db.EmploymentPeriods.AsNoTracking().SingleAsync(x => x.EmployeeId == worker.Id && x.Id != first.Id);
        Assert.Equal(("Contractor", (int?)null), (period.EmploymentType, period.AccountId));
        Assert.Equal([current.Id], await db.EmployeeDepartments.Where(x => x.EmployeeId == worker.Id && x.IsPrimary).Select(x => x.DepartmentId).ToListAsync());
        Assert.Equal(1, await db.EmployeeDepartments.CountAsync(x => x.EmployeeId == worker.Id));
        Assert.Equal("PendingOnboard", await db.Employees.Where(x => x.Id == worker.Id).Select(x => x.Status).SingleAsync());
        Assert.Equal(1, await db.AuditLog.CountAsync(x => x.ActionType == "EmploymentPeriodCreated" && x.ActorUserId == actorId
            && x.NewValueJson!.StartsWith($"{{\"EmploymentPeriodId\":{period.Id},")));

        // Concurrent IT decisions on the rehire period: exactly one is recorded.
        var decisions = await Task.WhenAll(Enumerable.Range(0, 4).Select(async offset =>
        {
            using var response = await client.PostAsJsonAsync($"/api/workers/periods/{period.Id}/account-decision",
                new { decision = offset % 2 == 0 ? "Reuse" : "Replace", accountId = offset % 2 == 0 ? account.Id : (int?)null, reason = "Synthetic SQL reason " + offset });
            return response.StatusCode;
        }));
        Assert.Single(decisions, HttpStatusCode.OK);
        Assert.All(decisions.Where(x => x != HttpStatusCode.OK), x => Assert.Equal(HttpStatusCode.Conflict, x));
        Assert.Equal(1, await db.AuditLog.CountAsync(x => x.ActionType == "RehireAccountDecided" && x.ActorUserId == actorId
            && x.NewValueJson!.StartsWith($"{{\"EmploymentPeriodId\":{period.Id},")));

        var history = await client.GetFromJsonAsync<JsonElement>($"/api/workers/{worker.Id}/history");
        var view = history.GetProperty("periods")[1];
        Assert.StartsWith("Synthetic SQL reason ", view.GetProperty("accountDecisionReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(FormattableString.Invariant($"AppUser:{actorId}"), view.GetProperty("accountDecisionByUPN").GetString());
        // SQL Server datetime2 returns timestamps without a kind; the API labels them UTC.
        Assert.EndsWith("Z", view.GetProperty("accountDecisionAt").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("Z", history.GetProperty("accounts")[0].GetProperty("linkedAt").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, history.GetProperty("pendingPeriodId").ValueKind);
        Assert.Equal(before, Snapshot());
    }
}
