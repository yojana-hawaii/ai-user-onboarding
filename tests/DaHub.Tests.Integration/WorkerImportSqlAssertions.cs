using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Directory;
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

/// <summary>WBS 2.7 import and HR verification on disposable SQL Server under the restricted runtime login.</summary>
internal static class WorkerImportSqlAssertions
{
    private sealed class Directory(IReadOnlyList<DirectoryUser> users) : IDirectoryReader
    {
        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string? term, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>(users.Take(limit).ToArray());

        public Task<IReadOnlyList<DirectoryUser>> GetAsync(IReadOnlyCollection<Guid> objectGuids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>(users.Where(x => objectGuids.Contains(x.ObjectGuid)).ToArray());
    }

    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        // Departments and job titles only: the migration test counts locations across its rollback.
        var department = new Department { Name = "Synthetic import department", OUPath = "OU=Import,DC=example,DC=test" };
        var jobTitle = new JobTitle { Title = "Synthetic import title" };
        db.AddRange(department, jobTitle);
        await db.SaveChangesAsync();
        var locationId = await db.Locations.Where(x => x.IsActive).Select(x => x.Id).FirstAsync();

        var clean = Guid.NewGuid();
        var mixedCase = Guid.NewGuid();
        var users = new[]
        {
            new DirectoryUser(clean, Guid.NewGuid().ToString("D").ToUpperInvariant(), "Synthetic", "Sqlimport", "ssqlimport",
                "ssqlimport@example.test", "FT", true),
            // Matches an existing app username only by case; SQL collation must still report it.
            new DirectoryUser(mixedCase, null, "Synthetic", "Sqlcase", "SSQLCASE", "ssqlcase.dir@example.test", "PT", true)
        };
        db.Employees.Add(new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = "Sqlcase",
            Username = "ssqlcase",
            Email = "ssqlcase@example.test",
            EmploymentType = "FT"
        });
        await db.SaveChangesAsync();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:DaHub"] = runtimeConnection, ["Database:ConnectionStringFile"] = "" }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
                services.AddSingleton<IDirectoryReader>(new Directory(users));
            });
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

        var preview = await client.GetFromJsonAsync<JsonElement>("/api/workers/directory");
        var review = preview.EnumerateArray().Single(x => x.GetProperty("objectGuid").GetGuid() == mixedCase);
        Assert.Equal("person-match", review.GetProperty("reasons")[0].GetString());

        // Concurrent imports of one account create one person, one account and one employment period.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await client.PostAsJsonAsync("/api/workers/import", new { objectGuids = new[] { clean } });
            if (response.StatusCode == HttpStatusCode.Conflict) return "Conflict";
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("outcome").GetString()!;
        }));
        Assert.Single(outcomes, "Created");
        Assert.All(outcomes.Where(x => x != "Created"), x => Assert.Contains(x, new[] { "AlreadyImported", "Conflict" }));
        var account = await db.EmployeeAccounts.AsNoTracking().SingleAsync(x => x.ADObjectGuid == clean);
        Assert.Equal(users[0].EntraObjectId!.ToLowerInvariant(), account.EntraObjectId);
        Assert.Equal(1, await db.Employees.CountAsync(x => x.ADObjectGuid == clean));
        Assert.Equal(1, await db.EmploymentPeriods.CountAsync(x => x.AccountId == account.Id));
        var id = account.EmployeeId;

        // A repeat import is a no-op, and the case-only username match stays in review.
        var repeat = await (await client.PostAsJsonAsync("/api/workers/import", new { objectGuids = new[] { clean, mixedCase } }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["AlreadyImported", "Review"], repeat.EnumerateArray().Select(x => x.GetProperty("outcome").GetString()));
        Assert.Equal(1, await db.EmployeeAccounts.CountAsync(x => x.ADObjectGuid == clean));
        Assert.False(await db.EmployeeAccounts.AnyAsync(x => x.ADObjectGuid == mixedCase));

        // The persistence guard rejects lifecycle requests for the unverified import and stores nothing.
        db.Requests.Add(new WorkflowRequest { RequestType = "Transfer", EmployeeId = id, SubmittedByUPN = actor });
        await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.False(await db.Requests.AnyAsync(x => x.EmployeeId == id));

        // Concurrent verifications: one succeeds, the rest conflict, and one primary of each kind remains.
        var body = new
        {
            legalFirstName = "Synthetic",
            legalLastName = "Sqlimport",
            employmentType = "FT",
            noManager = true,
            startDate = "2018-07-02",
            departmentId = department.Id,
            locationId,
            jobTitleId = jobTitle.Id
        };
        var verifications = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await client.PostAsJsonAsync($"/api/workers/{id}/verify", body);
            return response.StatusCode;
        }));
        Assert.Single(verifications, HttpStatusCode.OK);
        Assert.All(verifications.Where(x => x != HttpStatusCode.OK), x => Assert.Equal(HttpStatusCode.Conflict, x));
        var verified = await db.Employees.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(("Verified", actor), (verified.VerificationStatus, verified.VerifiedByUPN));
        Assert.NotNull(verified.VerifiedAt);
        Assert.Equal(1, await db.EmployeeDepartments.CountAsync(x => x.EmployeeId == id && x.IsPrimary));
        Assert.Equal(1, await db.EmployeeLocations.CountAsync(x => x.EmployeeId == id && x.IsPrimary));
        Assert.Equal(1, await db.EmployeeJobTitles.CountAsync(x => x.EmployeeId == id && x.IsPrimary));
        Assert.Equal(new DateOnly(2018, 7, 2), (await db.EmploymentPeriods.AsNoTracking().SingleAsync(x => x.EmployeeId == id)).StartDate);
        var audit = await db.AuditLog.SingleAsync(x => x.ActionType == "WorkerVerified" && x.NewValueJson == $"{{\"EmployeeId\":{id}}}");
        Assert.Equal((actorId, actor), (audit.ActorUserId, audit.ActorUPN));
    }
}
