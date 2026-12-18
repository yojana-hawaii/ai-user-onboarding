using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.5 employee API on disposable SQL Server under the restricted runtime login.</summary>
internal static class EmployeeApiSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        // Departments and job titles only: the migration test counts locations across its rollback.
        var departments = new[]
        {
            new Department { Name = "Synthetic employee API A", OUPath = "OU=EmployeeA,DC=example,DC=test" },
            new Department { Name = "Synthetic employee API B", OUPath = "OU=EmployeeB,DC=example,DC=test" }
        };
        db.Departments.AddRange(departments);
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
        const string root = "/api/employees";
        static object Person(string username, string email) => new
        {
            legalFirstName = "Synthetic",
            legalLastName = "Sqlworker",
            username,
            email,
            employmentType = "FT",
            startDate = "2027-01-04"
        };

        // Concurrent creates with one username leave one employee; the rest conflict.
        var creates = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            using var response = await client.PostAsJsonAsync(root, Person("synthetic.sqlapi", $"synthetic.sqlapi{i}@example.test"));
            return response.StatusCode;
        }));
        Assert.Single(creates, HttpStatusCode.Created);
        Assert.All(creates.Where(x => x != HttpStatusCode.Created), x => Assert.Equal(HttpStatusCode.Conflict, x));
        var id = await db.Employees.Where(x => x.Username == "synthetic.sqlapi").Select(x => x.Id).SingleAsync();
        var email = await db.Employees.Where(x => x.Id == id).Select(x => x.Email).SingleAsync();
        using (var duplicate = await client.PostAsJsonAsync(root, Person("synthetic.sqlapi.other", email.ToUpperInvariant())))
        {
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Contains("duplicate-email", await duplicate.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Name search and the status filter translate to SQL.
        var found = await client.GetFromJsonAsync<JsonElement>($"{root}?search=Synthetic%20Sqlworker&status=PendingOnboard");
        Assert.Equal([id], found.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));
        var none = await client.GetFromJsonAsync<JsonElement>($"{root}?search=Sqlworker&status=Active");
        Assert.Equal(0, none.GetProperty("total").GetInt32());

        // Concurrent adds of one assignment leave one row.
        var adds = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var response = await client.PostAsJsonAsync($"{root}/{id}/departments", new { id = departments[0].Id, isPrimary = true });
            return response.StatusCode;
        }));
        Assert.Single(adds, HttpStatusCode.Created);
        Assert.All(adds.Where(x => x != HttpStatusCode.Created), x => Assert.Equal(HttpStatusCode.Conflict, x));
        using (var second = await client.PostAsJsonAsync($"{root}/{id}/departments", new { id = departments[1].Id }))
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        // Primary reassignment clears the old row first, so the filtered index never sees two primaries.
        using (var moved = await client.PatchAsync($"{root}/{id}/departments/{departments[1].Id}/primary", null))
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(departments[1].Id, await db.EmployeeDepartments.Where(x => x.EmployeeId == id && x.IsPrimary)
            .Select(x => x.DepartmentId).SingleAsync());

        // Concurrent reassignments succeed or conflict, and exactly one primary remains.
        for (var round = 0; round < 3; round++)
        {
            var statuses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
            {
                using var response = await client.PatchAsync($"{root}/{id}/departments/{departments[i % 2].Id}/primary", null);
                return response.StatusCode;
            }));
            Assert.All(statuses, x => Assert.True(x is HttpStatusCode.OK or HttpStatusCode.Conflict, $"Unexpected {x}"));
            Assert.Contains(HttpStatusCode.OK, statuses);
            Assert.Equal(1, await db.EmployeeDepartments.CountAsync(x => x.EmployeeId == id && x.IsPrimary));
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"{root}/{id}");
        Assert.Equal(2, view.GetProperty("departments").GetArrayLength());
        Assert.Equal(1, view.GetProperty("departments").EnumerateArray().Count(x => x.GetProperty("isPrimary").GetBoolean()));
        var auditDetails = await db.AuditLog.Where(x => x.ActionType == "EmployeePrimaryChanged" && x.NewValueJson != null)
            .Select(x => x.NewValueJson!).ToArrayAsync();
        Assert.Contains(auditDetails, json => JsonSerializer.Deserialize<JsonElement>(json)
            .GetProperty("EmployeeId").GetInt32() == id);

        // WBS 2.6 username preview: case-insensitive collision check in SQL, with no writes.
        using (var taken = await client.PostAsJsonAsync(root, Person("JSQLPREVIEW", "jsqlpreview@example.test")))
            Assert.Equal(HttpStatusCode.Created, taken.StatusCode);
        var employees = await db.Employees.CountAsync();
        var audits = await db.AuditLog.CountAsync();
        var preview = await client.GetFromJsonAsync<JsonElement>($"{root}/preview-username?firstName=Jo&lastName=Sqlpreview");
        Assert.Equal("josqlpreview", preview.GetProperty("username").GetString());
        Assert.Equal(employees, await db.Employees.CountAsync());
        Assert.Equal(audits, await db.AuditLog.CountAsync());
    }
}
