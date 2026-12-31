using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

internal static class LookupSqlAssertions
{
    public static async Task VerifyAsync(SqlConnection administrator, string runtimeConnection)
    {
        var options = new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options;
        await using var db = new DaHubDbContext(options);
        // SeedSqlAssertions already enrolls the synthetic admin used by this login fixture.
        var actorId = await db.AppExternalIdentities.Where(x => x.Subject == "seed-subject")
            .Select(x => x.AppUserId).SingleAsync();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:DaHub"] = runtimeConnection, ["Database:ConnectionStringFile"] = "" }));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>());
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.GetAsync("/test/seed-login");
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());

        // Reject the second save at the database, after the insert has run inside the transaction.
        await using (var rejectAudit = new SqlCommand(
            "ALTER TABLE dahub_ita.AuditLog ADD CONSTRAINT CK_TestRejectLookupCreate CHECK (ActionType <> N'LookupCreated');", administrator))
        {
            await rejectAudit.ExecuteNonQueryAsync();
        }
        try
        {
            using var rejected = await client.PostAsJsonAsync("/api/admin/locations",
                new { siteCode = "LOOKUP-ROLLBACK", name = "Synthetic rollback" });
            Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
            Assert.False(await db.Locations.AnyAsync(x => x.SiteCode == "LOOKUP-ROLLBACK"));
            Assert.False(await db.AuditLog.AnyAsync(x => x.ActionType == "LookupCreated"));
        }
        finally
        {
            await using var restoreAudit = new SqlCommand(
                "ALTER TABLE dahub_ita.AuditLog DROP CONSTRAINT CK_TestRejectLookupCreate;", administrator);
            await restoreAudit.ExecuteNonQueryAsync();
        }

        var catalogs = new (string Path, string OptionsKey, string Json)[]
        {
            ("locations", "locations", """{"siteCode":"LOOKUP-SQL","name":"Synthetic SQL lookup"}"""),
            ("departments", "departments", """{"name":"Synthetic SQL lookup","ouPath":"OU=Synthetic,DC=example,DC=test"}"""),
            ("job-titles", "jobTitles", """{"title":"Synthetic SQL lookup","ehrAccessDefault":true}"""),
            ("specialties", "specialties", """{"name":"Synthetic SQL lookup","description":"Example"}""")
        };
        foreach (var (path, optionsKey, json) in catalogs)
        {
            var collection = "/api/admin/" + path;
            using var created = await client.PostAsync(collection, new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
            var createdOptions = await GetOnboardingOptionsAsync(optionsKey);
            Assert.Contains(createdOptions, option => option.GetProperty("id").GetInt32() == id
                && option.GetProperty("label").GetString() == "Synthetic SQL lookup");
            var item = $"{collection}/{id}";
            using var duplicate = await client.PostAsync(collection, new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            var problem = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("urn:dahub:lookup:duplicate-key", problem.GetProperty("type").GetString());
            using var updated = await client.PutAsync(item,
                new StringContent(json.Replace("Synthetic SQL lookup", "Renamed SQL lookup", StringComparison.Ordinal), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var updatedOptions = await GetOnboardingOptionsAsync(optionsKey);
            Assert.Contains(updatedOptions, option => option.GetProperty("id").GetInt32() == id
                && option.GetProperty("label").GetString() == "Renamed SQL lookup");
            using var deactivated = await client.PatchAsync(item + "/deactivate", null);
            Assert.Equal(HttpStatusCode.NoContent, deactivated.StatusCode);
            var active = await client.GetFromJsonAsync<JsonElement[]>(collection);
            Assert.DoesNotContain(active!, row => row.GetProperty("id").GetInt32() == id);
            Assert.DoesNotContain(await GetOnboardingOptionsAsync(optionsKey), option => option.GetProperty("id").GetInt32() == id);
            using var reactivated = await client.PatchAsync(item + "/activate", null);
            Assert.Equal(HttpStatusCode.NoContent, reactivated.StatusCode);
            var records = await client.GetFromJsonAsync<JsonElement[]>(collection);
            Assert.Contains(records!, row => row.GetProperty("id").GetInt32() == id);
            var reactivatedOptions = await GetOnboardingOptionsAsync(optionsKey);
            Assert.Contains(reactivatedOptions, option => option.GetProperty("id").GetInt32() == id
                && option.GetProperty("label").GetString() == "Renamed SQL lookup");
            var auditKey = $$"""{"Catalog":"{{path}}","Id":{{id}}}""";
            var audit = await db.AuditLog.Where(x => x.NewValueJson == auditKey).OrderBy(x => x.Id).ToArrayAsync();
            Assert.Equal(["LookupCreated", "LookupUpdated", "LookupDeactivated", "LookupActivated"], audit.Select(x => x.ActionType));
            Assert.All(audit, row => Assert.Equal(actorId, row.ActorUserId));
        }

        async Task<JsonElement[]> GetOnboardingOptionsAsync(string key)
        {
            var lookups = await client.GetFromJsonAsync<JsonElement>("/api/onboarding/lookups");
            return lookups.GetProperty(key).EnumerateArray().ToArray();
        }
    }
}
