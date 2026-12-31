using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DaHub.Tests.Integration;

public sealed class LookupTests
{
    private sealed class Fixture : IDisposable
    {
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        public Fixture(int role = 5)
        {
            var name = Guid.NewGuid().ToString();
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<DaHubDbContext>>();
                services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<DaHubDbContext>>();
                services.AddDbContext<DaHubDbContext>(options => options.UseInMemoryDatabase(name)
                    .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
            }));
            Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Change(database =>
            {
                database.Database.EnsureCreated();
                database.AppUsers.Add(new AppUser { Id = 1, DisplayName = "Synthetic catalog admin" });
                database.AppExternalIdentities.Add(new AppExternalIdentity
                {
                    Id = 1,
                    AppUserId = 1,
                    ProviderKey = "Okta",
                    Issuer = "https://synthetic.okta.com",
                    Subject = "seed-subject",
                    LinkMethod = "Bootstrap"
                });
                database.AppUserRoles.Add(new AppUserRole { UserId = 1, RoleId = role, AssignedBy = "system:test" });
            });
        }

        public void Change(Action<DaHubDbContext> action)
        {
            using var scope = Factory.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<DaHubDbContext>();
            action(database);
            database.SaveChanges();
        }

        public async Task SignIn() { using var login = await Client.GetAsync("/test/seed-login"); }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string route, object? body = null, bool csrf = true)
        {
            using var request = new HttpRequestMessage(method, "/api/admin/" + route);
            if (body is not null)
                request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            if (csrf && method != HttpMethod.Get)
            {
                var token = await Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
                request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
            }
            return await Client.SendAsync(request);
        }

        public async Task<JsonElement[]> List(string route)
        {
            using var response = await Send(HttpMethod.Get, route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement[]>())!;
        }

        public void Dispose() { Client.Dispose(); Factory.Dispose(); }
    }

    public static TheoryData<string, string> Catalogs => new()
    {
        { "locations", """{"siteCode":"SYN-1","name":"Synthetic clinic","address":"Example address","phone":"000"}""" },
        { "departments", """{"name":"Synthetic department","ouPath":"OU=Example,DC=example,DC=test"}""" },
        { "job-titles", """{"title":"Synthetic title","ehrAccessDefault":true}""" },
        { "specialties", """{"name":"Synthetic specialty","description":"Example"}""" }
    };

    [Fact]
    public async Task OnboardingLookupsRequireSubmissionPermission()
    {
        const string path = "/api/onboarding/lookups";
        using var anonymous = new Fixture();
        using var unauthenticated = await anonymous.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        using var it = new Fixture(role: 2);
        await it.SignIn();
        using var forbidden = await it.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var hr = new Fixture(role: 1);
        await hr.SignIn();
        using var adminCatalog = await hr.Send(HttpMethod.Get, "departments");
        Assert.Equal(HttpStatusCode.Forbidden, adminCatalog.StatusCode);
        using var adminWrite = await hr.Send(HttpMethod.Post, "departments",
            new { name = "Synthetic department", ouPath = "OU=Synthetic,DC=example,DC=test" });
        Assert.Equal(HttpStatusCode.Forbidden, adminWrite.StatusCode);
    }

    [Fact]
    public async Task OnboardingLookupsReturnOnlyActiveIdsAndLabelsDespiteQueryParameters()
    {
        using var hr = new Fixture(role: 1);
        await hr.SignIn();
        hr.Change(database =>
        {
            database.Locations.AddRange(
                new Location { Id = 1, SiteCode = "SYN-Z", Name = "Zeta site", Phone = "000" },
                new Location { Id = 2, SiteCode = "SYN-A", Name = "alpha site" },
                new Location { Id = 3, SiteCode = "SYN-OLD", Name = "Old site", IsActive = false });
            database.Departments.AddRange(
                new Department { Id = 1, Name = "Synthetic department", OUPath = "OU=Synthetic,DC=example,DC=test" },
                new Department { Id = 2, Name = "Old department", OUPath = "OU=Old,DC=example,DC=test", IsActive = false });
            database.JobTitles.AddRange(
                new JobTitle { Id = 1, Title = "Synthetic title", EHRAccessDefault = true },
                new JobTitle { Id = 2, Title = "Old title", IsActive = false });
            database.Specialties.AddRange(
                new Specialty { Id = 1, Name = "Synthetic specialty", Description = "Example" },
                new Specialty { Id = 2, Name = "Old specialty", IsActive = false });
        });

        using var response = await hr.Client.GetAsync("/api/onboarding/lookups?includeInactive=true");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["departments", "jobTitles", "locations", "specialties"],
            data.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));
        AssertOptions("locations", (2, "alpha site"), (1, "Zeta site"));
        AssertOptions("departments", (1, "Synthetic department"));
        AssertOptions("jobTitles", (1, "Synthetic title"));
        AssertOptions("specialties", (1, "Synthetic specialty"));

        void AssertOptions(string catalog, params (int Id, string? Label)[] expected)
        {
            var options = data.GetProperty(catalog).EnumerateArray().ToArray();
            Assert.Equal(expected, options.Select(x => (x.GetProperty("id").GetInt32(), x.GetProperty("label").GetString())));
            Assert.All(options, option => Assert.Equal(["id", "label"],
                option.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        }
    }

    [Theory]
    [MemberData(nameof(Catalogs))]
    public async Task RequiresSessionTemplatePermissionAndAntiforgery(string route, string body)
    {
        using var anonymous = new Fixture();
        using var unauthenticated = await anonymous.Send(HttpMethod.Get, route);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        foreach (var role in new[] { 1, 2, 3, 4, 6, 7 })
        {
            using var fixture = new Fixture(role);
            await fixture.SignIn();
            using var list = await fixture.Send(HttpMethod.Get, route);
            Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
            using var create = await fixture.Send(HttpMethod.Post, route, body);
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
            using var deactivate = await fixture.Send(HttpMethod.Patch, route + "/1/deactivate");
            Assert.Equal(HttpStatusCode.Forbidden, deactivate.StatusCode);
        }
        using var admin = new Fixture();
        await admin.SignIn();
        using var noCsrf = await admin.Send(HttpMethod.Post, route, body, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        admin.Change(database => Assert.DoesNotContain(database.AuditLog, x => x.ActionType.StartsWith("Lookup")));
    }

    [Theory]
    [MemberData(nameof(Catalogs))]
    public async Task CreatesUpdatesTogglesAndAuditsEachCatalog(string route, string body)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        using var created = await fixture.Send(HttpMethod.Post, route, body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("no-store", created.Headers.CacheControl!.ToString());
        var row = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = row.GetProperty("id").GetInt32();
        Assert.Equal($"/api/admin/{route}/{id}", created.Headers.Location!.ToString());
        Assert.True(row.GetProperty("isActive").GetBoolean());
        Assert.Single(await fixture.List(route));

        using var duplicate = await fixture.Send(HttpMethod.Post, route, body.Replace("Synthetic", "SYNTHETIC", StringComparison.Ordinal).Replace("SYN-1", "syn-1", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var edited = body.Replace("Synthetic", "Renamed", StringComparison.Ordinal);
        using var updated = await fixture.Send(HttpMethod.Put, $"{route}/{id}", edited);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        // Re-saving the row with its own key is not a duplicate.
        using var same = await fixture.Send(HttpMethod.Put, $"{route}/{id}", edited);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        using var missing = await fixture.Send(HttpMethod.Put, $"{route}/999", edited);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var deactivated = await fixture.Send(HttpMethod.Patch, $"{route}/{id}/deactivate");
        Assert.Equal(HttpStatusCode.NoContent, deactivated.StatusCode);
        Assert.Empty(await fixture.List(route));
        var all = await fixture.List(route + "?includeInactive=true");
        Assert.False(Assert.Single(all).GetProperty("isActive").GetBoolean());
        using var again = await fixture.Send(HttpMethod.Patch, $"{route}/{id}/deactivate");
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        using var unknown = await fixture.Send(HttpMethod.Patch, $"{route}/999/activate");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var activated = await fixture.Send(HttpMethod.Patch, $"{route}/{id}/activate");
        Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        Assert.Single(await fixture.List(route));

        fixture.Change(database =>
        {
            var audit = database.AuditLog.Where(x => x.ActionType.StartsWith("Lookup")).OrderBy(x => x.Id).ToArray();
            Assert.Equal(["LookupCreated", "LookupUpdated", "LookupUpdated", "LookupDeactivated", "LookupActivated"],
                audit.Select(x => x.ActionType));
            Assert.All(audit, entry =>
            {
                Assert.Equal(1, entry.ActorUserId);
                Assert.Equal("App", entry.AffectedSystem);
                Assert.Equal($$"""{"Catalog":"{{route}}","Id":{{id}}}""", entry.NewValueJson);
            });
        });
    }

    public static TheoryData<string, string> InvalidEntries => new()
    {
        { "locations", """{"siteCode":"","name":"Name"}""" },
        { "locations", """{"siteCode":"A","name":" Padded"}""" },
        { "locations", """{"siteCode":"ABCDEFGHIJKLMNOPQRSTU","name":"Name"}""" },
        { "locations", """{"siteCode":"A","name":"Name","phone":"bad\nphone"}""" },
        { "locations", """{"name":"Name"}""" },
        { "departments", """{"name":"Department"}""" },
        { "departments", """{"name":"Department","ouPath":"   "}""" },
        { "job-titles", """{"title":null}""" },
        { "specialties", """{"name":"Specialty","description":" padded"}""" },
        { "specialties", "null" }
    };

    [Theory]
    [MemberData(nameof(InvalidEntries))]
    public async Task RejectsInvalidEntriesWithoutChanges(string route, string body)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        using var response = await fixture.Send(HttpMethod.Post, route, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        fixture.Change(database => Assert.DoesNotContain(database.AuditLog, x => x.ActionType.StartsWith("Lookup")));
    }

    [Fact]
    public async Task EnforcesCatalogKeysAcrossInactiveRowsAndRoundTripsFields()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        fixture.Change(database =>
        {
            database.Locations.Add(new Location { Id = 1, SiteCode = "OLD", Name = "Retired site", IsActive = false });
            database.Locations.Add(new Location { Id = 2, SiteCode = "B", Name = "A site" });
            database.JobTitles.Add(new JobTitle { Id = 1, Title = "Retired title", IsActive = false });
        });
        using var retiredSite = await fixture.Send(HttpMethod.Post, "locations", new { siteCode = "old", name = "Reuse" });
        Assert.Equal(HttpStatusCode.Conflict, retiredSite.StatusCode);
        using var rename = await fixture.Send(HttpMethod.Put, "locations/2", new { siteCode = "OLD", name = "A site" });
        Assert.Equal(HttpStatusCode.Conflict, rename.StatusCode);
        using var retiredTitle = await fixture.Send(HttpMethod.Post, "job-titles", new { title = "RETIRED TITLE" });
        Assert.Equal(HttpStatusCode.Conflict, retiredTitle.StatusCode);
        Assert.Equal("B", Assert.Single(await fixture.List("locations")).GetProperty("siteCode").GetString());

        const string ouPath = "OU=Synthetic,OU=Departments,DC=example,DC=test";
        using var department = await fixture.Send(HttpMethod.Post, "departments", new { name = "Synthetic", ouPath });
        Assert.Equal(ouPath, (await department.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ouPath").GetString());
        using var title = await fixture.Send(HttpMethod.Post, "job-titles", new { title = "Synthetic title", ehrAccessDefault = true });
        Assert.Equal(HttpStatusCode.Created, title.StatusCode);
        var createdTitle = await title.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(createdTitle.GetProperty("ehrAccessDefault").GetBoolean());
        var titleId = createdTitle.GetProperty("id").GetInt32();
        using var cleared = await fixture.Send(HttpMethod.Put, $"job-titles/{titleId}", new { title = "Synthetic title", ehrAccessDefault = false });
        Assert.False((await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ehrAccessDefault").GetBoolean());
        fixture.Change(database =>
        {
            Assert.Equal(ouPath, database.Departments.Single().OUPath);
            Assert.False(database.JobTitles.Single(x => x.Id == titleId).EHRAccessDefault);
            // Audit records identify the row without copying directory paths.
            Assert.DoesNotContain(database.AuditLog, x => x.NewValueJson != null && x.NewValueJson.Contains("OU=", StringComparison.Ordinal));
        });
    }
}
