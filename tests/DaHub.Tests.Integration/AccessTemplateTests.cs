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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DaHub.Tests.Integration;

public sealed class AccessTemplateTests
{
    internal sealed class Fixture : IDisposable
    {
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        public Fixture(int role = 5, bool lookups = true)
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
                database.AppUsers.Add(new AppUser { Id = 1, DisplayName = "Synthetic template admin" });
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
                if (!lookups) return;
                database.Departments.AddRange(
                    new Department { Id = 1, Name = "Synthetic medical", OUPath = "OU=Medical,DC=example,DC=test" },
                    new Department { Id = 2, Name = "Synthetic dental", OUPath = "OU=Dental,DC=example,DC=test" },
                    new Department { Id = 3, Name = "Retired department", OUPath = "OU=Retired,DC=example,DC=test", IsActive = false });
                database.Locations.AddRange(
                    new Location { Id = 1, SiteCode = "SYN-1", Name = "Synthetic clinic" },
                    new Location { Id = 2, SiteCode = "SYN-2", Name = "Second clinic" });
                database.JobTitles.Add(new JobTitle { Id = 1, Title = "Synthetic nurse" });
                database.Specialties.Add(new Specialty { Id = 1, Name = "Synthetic pediatrics" });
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

        public async Task<HttpResponseMessage> Send(HttpMethod method, string route, object? body = null, bool csrf = true,
            string contentType = "application/json")
        {
            using var request = new HttpRequestMessage(method, "/api/admin/access-templates" + route);
            if (body is not null)
                request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, contentType);
            if (csrf && method != HttpMethod.Get)
            {
                var token = await Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
                request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
            }
            return await Client.SendAsync(request);
        }

        public async Task<JsonElement> Json(HttpMethod method, string route, object? body, HttpStatusCode expected)
        {
            using var response = await Send(method, route, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(expected == response.StatusCode, $"{method} {route}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }

        public async Task<JsonElement> Create(object body) =>
            (await Json(HttpMethod.Post, "", body, HttpStatusCode.Created)).GetProperty("template");

        public async Task<string> Export(bool includeInactive = true)
        {
            using var response = await Send(HttpMethod.Get, "/export" + (includeInactive ? "?includeInactive=true" : ""));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            return await response.Content.ReadAsStringAsync();
        }

        public async Task<JsonElement> Import(string csv, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await Send(HttpMethod.Post, "/import", csv, contentType: "text/csv");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(expected == response.StatusCode, $"import: {(int)response.StatusCode} {text}");
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        public AuditLogEntry[] TemplateAudit()
        {
            AuditLogEntry[] entries = [];
            Change(database => entries = database.AuditLog.Where(x => x.ActionType.StartsWith("AccessTemplate"))
                .OrderBy(x => x.Id).ToArray());
            return entries;
        }

        public void Dispose() { Client.Dispose(); Factory.Dispose(); }
    }

    private static object Template(string name, int? department = null, int? location = null, int? jobTitle = null,
        int? specialty = null, object[]? groups = null, int? version = null, string sku = "synthetic-e3",
        string? description = null, bool ehr = false) => new
        {
            name,
            description,
            departmentId = department,
            locationId = location,
            jobTitleId = jobTitle,
            specialtyId = specialty,
            m365LicenseSku = sku,
            ehrAccessRequired = ehr,
            groups,
            version
        };

    private static object Group(string identifier, bool required = false, string type = "AD_Security", int? id = null,
        string? name = null) => new { id, groupType = type, groupName = name ?? "Group " + identifier, groupIdentifier = identifier, isRequired = required };

    private static int Id(JsonElement template) => template.GetProperty("id").GetInt32();
    private static int Version(JsonElement template) => template.GetProperty("version").GetInt32();

    [Fact]
    public async Task RequiresSessionTemplatePermissionAndAntiforgery()
    {
        using var anonymous = new Fixture();
        using var unauthenticated = await anonymous.Send(HttpMethod.Get, "");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        foreach (var role in new[] { 1, 2, 3, 4, 6, 7 })
        {
            using var fixture = new Fixture(role);
            await fixture.SignIn();
            foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Get, "", null), (HttpMethod.Get, "/1", null), (HttpMethod.Get, "/export", null),
                (HttpMethod.Post, "", Template("Forbidden")), (HttpMethod.Put, "/1", Template("Forbidden", version: 1)),
                (HttpMethod.Post, "/1/clone", null), (HttpMethod.Patch, "/1/activate", null),
                (HttpMethod.Patch, "/1/deactivate", null), (HttpMethod.Post, "/1/groups?version=1", Group("forbidden")),
                (HttpMethod.Delete, "/1/groups/1?version=1", null), (HttpMethod.Post, "/preview", new { departmentId = 1 })
            })
            {
                using var response = await fixture.Send(method, route, body);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
            using var import = await fixture.Send(HttpMethod.Post, "/import", string.Join(',', TemplateCsv.Header), contentType: "text/csv");
            Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        }
        using var admin = new Fixture();
        await admin.SignIn();
        using var noCsrf = await admin.Send(HttpMethod.Post, "", Template("No proof"), csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        admin.Change(database => Assert.Empty(database.AccessTemplates));
        Assert.Empty(admin.TemplateAudit());
    }

    [Fact]
    public async Task CreatesEditsVersionsAndAuditsTemplates()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        using (var created = await fixture.Send(HttpMethod.Post, "", Template("Synthetic nurses", 1, 1, 1, 1,
            [Group("nurses", required: true)], description: "Example", ehr: true)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal("no-store", created.Headers.CacheControl!.ToString());
            var result = await created.Content.ReadFromJsonAsync<JsonElement>();
            var template = result.GetProperty("template");
            Assert.Equal($"/api/admin/access-templates/{Id(template)}", created.Headers.Location!.ToString());
            Assert.Equal(1, Version(template));
            Assert.True(template.GetProperty("isActive").GetBoolean());
            Assert.True(template.GetProperty("ehrAccessRequired").GetBoolean());
            Assert.Equal("synthetic-e3", template.GetProperty("m365LicenseSku").GetString());
            Assert.Equal(1, template.GetProperty("specialtyId").GetInt32());
            Assert.Empty(result.GetProperty("overlaps").EnumerateArray());
        }
        var id = Id((await fixture.Json(HttpMethod.Get, "", null, HttpStatusCode.OK))[0]);

        var edited = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Synthetic nurses", 1, null, 1, null,
            [Group("nurses", required: true)], version: 1, sku: "synthetic-e5", description: "Example", ehr: true), HttpStatusCode.OK);
        Assert.Equal(2, Version(edited.GetProperty("template")));
        var detail = await fixture.Json(HttpMethod.Get, $"/{id}", null, HttpStatusCode.OK);
        Assert.Equal(2, Version(detail));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("locationId").ValueKind);
        Assert.Equal("synthetic-e5", detail.GetProperty("m365LicenseSku").GetString());
        Assert.Equal("Example", detail.GetProperty("description").GetString());

        // A save without changes is not an edit, and a stale form cannot overwrite a newer version.
        var same = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Synthetic nurses", 1, null, 1, null,
            [Group("nurses", required: true)], version: 2, sku: "synthetic-e5", description: "Example", ehr: true), HttpStatusCode.OK);
        Assert.Equal(2, Version(same.GetProperty("template")));
        var stale = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Stale", version: 1), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:template:stale-version", stale.GetProperty("type").GetString());
        await fixture.Json(HttpMethod.Put, $"/{id}", Template("No version"), HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Put, "/999", Template("Missing", version: 1), HttpStatusCode.NotFound);
        await fixture.Json(HttpMethod.Get, "/999", null, HttpStatusCode.NotFound);

        Assert.Equal(["AccessTemplateCreated", "AccessTemplateUpdated"], fixture.TemplateAudit().Select(x => x.ActionType));
        Assert.All(fixture.TemplateAudit(), entry =>
        {
            Assert.Equal(1, entry.ActorUserId);
            Assert.Equal("AppUser:1", entry.ActorUPN);
            Assert.Equal("App", entry.AffectedSystem);
            Assert.DoesNotContain("nurses", entry.NewValueJson, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal($$"""{"TemplateId":{{id}},"Version":2,"IsActive":true}""", fixture.TemplateAudit()[1].NewValueJson);
        fixture.Change(database => Assert.Equal("AppUser:1", database.AccessTemplates.Single().CreatedByUPN));
    }

    public static TheoryData<string> InvalidTemplates => new()
    {
        "null",
        """{"name":"","m365LicenseSku":"sku"}""",
        """{"name":" Padded","m365LicenseSku":"sku"}""",
        """{"name":"Template","m365LicenseSku":"sku","description":"bad\nline"}""",
        $$"""{"name":"{{new string('x', 151)}}","m365LicenseSku":"sku"}""",
        """{"name":"Template"}""",
        """{"name":"Template","m365LicenseSku":"sku","departmentId":99}""",
        """{"name":"Template","m365LicenseSku":"sku","departmentId":3}""",
        """{"name":"Template","m365LicenseSku":"sku","groups":[{"groupType":"Local","groupName":"G","groupIdentifier":"g"}]}""",
        """{"name":"Template","m365LicenseSku":"sku","groups":[{"groupType":"AD_Security","groupName":"G","groupIdentifier":""}]}""",
        """{"name":"Template","m365LicenseSku":"sku","groups":[null]}""",
        """{"name":"Template","m365LicenseSku":"sku","groups":[{"groupType":"AD_Security","groupName":"G","groupIdentifier":"g"},{"groupType":"AD_Security","groupName":"H","groupIdentifier":"G"}]}"""
    };

    [Theory]
    [MemberData(nameof(InvalidTemplates))]
    public async Task RejectsInvalidTemplatesWithoutChanges(string body)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        using var response = await fixture.Send(HttpMethod.Post, "", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        fixture.Change(database => Assert.Empty(database.AccessTemplates));
        Assert.Empty(fixture.TemplateAudit());
    }

    [Fact]
    public async Task RejectsTooManyGroupsAndKeepsRetiredReferencesOnEdit()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var many = Enumerable.Range(0, 101).Select(i => Group("g" + i)).ToArray();
        await fixture.Json(HttpMethod.Post, "", Template("Too many", groups: many), HttpStatusCode.BadRequest);

        var template = await fixture.Create(Template("Medical", 1));
        fixture.Change(database => database.Departments.Single(x => x.Id == 1).IsActive = false);
        // The stored reference may stay after its lookup retires; switching to another retired one may not.
        var kept = await fixture.Json(HttpMethod.Put, $"/{Id(template)}", Template("Medical renamed", 1, version: 1), HttpStatusCode.OK);
        Assert.Equal(2, Version(kept.GetProperty("template")));
        await fixture.Json(HttpMethod.Put, $"/{Id(template)}", Template("Medical renamed", 3, version: 2), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BlocksExactActiveDuplicatesAndWarnsOnPartialOverlaps()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var everyone = await fixture.Create(Template("Everyone"));
        var duplicate = await fixture.Json(HttpMethod.Post, "", Template("Everyone again"), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:template:duplicate-criteria", duplicate.GetProperty("type").GetString());
        Assert.Contains("'Everyone'", duplicate.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("Everyone", duplicate.GetProperty("conflictingTemplate").GetProperty("name").GetString());
        Assert.Equal(Id(everyone), duplicate.GetProperty("conflictingTemplate").GetProperty("id").GetInt32());

        // Partial overlaps save with an informational warning.
        var medical = await fixture.Json(HttpMethod.Post, "", Template("Medical", 1), HttpStatusCode.Created);
        Assert.Equal(["Everyone"], medical.GetProperty("overlaps").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var clinic = await fixture.Json(HttpMethod.Post, "", Template("Medical clinic", 1, 1), HttpStatusCode.Created);
        Assert.Equal(["Everyone", "Medical"], clinic.GetProperty("overlaps").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var dental = await fixture.Json(HttpMethod.Post, "", Template("Dental clinic", 2, 1), HttpStatusCode.Created);
        Assert.Equal(["Everyone"], dental.GetProperty("overlaps").EnumerateArray().Select(x => x.GetProperty("name").GetString()));

        // Nulls compare as equal values; non-null criteria must also match exactly.
        var conflict = await fixture.Json(HttpMethod.Post, "", Template("Medical copy", 1), HttpStatusCode.Conflict);
        Assert.Equal("Medical", conflict.GetProperty("conflictingTemplate").GetProperty("name").GetString());

        // The edited row never conflicts with itself, but an edit cannot become another template's duplicate.
        var medicalId = Id(medical.GetProperty("template"));
        await fixture.Json(HttpMethod.Put, $"/{medicalId}", Template("Medical", 1, version: 1, description: "Self"), HttpStatusCode.OK);
        var edit = await fixture.Json(HttpMethod.Put, $"/{medicalId}", Template("Medical", 1, 1, version: 2), HttpStatusCode.Conflict);
        Assert.Equal("Medical clinic", edit.GetProperty("conflictingTemplate").GetProperty("name").GetString());

        // Inactive candidates do not block a write, and reactivation is checked again.
        await fixture.Json(HttpMethod.Patch, $"/{Id(everyone)}/deactivate", null, HttpStatusCode.OK);
        var replacement = await fixture.Create(Template("Everyone v2"));
        var reactivate = await fixture.Json(HttpMethod.Patch, $"/{Id(everyone)}/activate", null, HttpStatusCode.Conflict);
        Assert.Equal("Everyone v2", reactivate.GetProperty("conflictingTemplate").GetProperty("name").GetString());
        await fixture.Json(HttpMethod.Patch, $"/{Id(replacement)}/deactivate", null, HttpStatusCode.OK);
        var activated = await fixture.Json(HttpMethod.Patch, $"/{Id(everyone)}/activate", null, HttpStatusCode.OK);
        Assert.Equal(3, activated.GetProperty("overlaps").GetArrayLength());

        // Names stay unique across inactive templates because ORG-01 seeds use them as keys.
        var name = await fixture.Json(HttpMethod.Post, "", Template("EVERYONE V2", 2), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:template:duplicate-name", name.GetProperty("type").GetString());
        fixture.Change(database => Assert.Equal(5, database.AccessTemplates.Count()));
    }

    [Fact]
    public async Task ClonesInactiveAtVersionOneWithCopiedGroups()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var source = await fixture.Create(Template("Medical nurses", 1, null, 1, null,
            [Group("nurses", required: true), Group("ehr-users", type: "Entra_Group")]));
        await fixture.Json(HttpMethod.Put, $"/{Id(source)}", Template("Medical nurses", 1, null, 1, null,
            [Group("nurses", required: true), Group("ehr-users", type: "Entra_Group"), Group("printers")], version: 1), HttpStatusCode.OK);

        var cloned = await fixture.Json(HttpMethod.Post, $"/{Id(source)}/clone", null, HttpStatusCode.Created);
        var clone = cloned.GetProperty("template");
        Assert.NotEqual(Id(source), Id(clone));
        Assert.Equal(1, Version(clone));
        Assert.False(clone.GetProperty("isActive").GetBoolean());
        Assert.Equal("Medical nurses (copy)", clone.GetProperty("name").GetString());
        Assert.Equal(1, clone.GetProperty("departmentId").GetInt32());
        // The inactive clone duplicates its source's criteria, which is reported as an overlap.
        Assert.Equal(["Medical nurses"], cloned.GetProperty("overlaps").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var sourceGroups = (await fixture.Json(HttpMethod.Get, $"/{Id(source)}", null, HttpStatusCode.OK)).GetProperty("groups").EnumerateArray().ToArray();
        var cloneGroups = clone.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(sourceGroups.Select(x => (x.GetProperty("groupType").GetString(), x.GetProperty("groupIdentifier").GetString(), x.GetProperty("isRequired").GetBoolean())),
            cloneGroups.Select(x => (x.GetProperty("groupType").GetString(), x.GetProperty("groupIdentifier").GetString(), x.GetProperty("isRequired").GetBoolean())));
        Assert.Empty(cloneGroups.Select(x => x.GetProperty("id").GetInt32()).Intersect(sourceGroups.Select(x => x.GetProperty("id").GetInt32())));

        var second = await fixture.Json(HttpMethod.Post, $"/{Id(source)}/clone", null, HttpStatusCode.Created);
        Assert.Equal("Medical nurses (copy 2)", second.GetProperty("template").GetProperty("name").GetString());
        await fixture.Json(HttpMethod.Post, "/999/clone", null, HttpStatusCode.NotFound);

        // Activation is blocked until the admin adjusts the clone's criteria.
        var blocked = await fixture.Json(HttpMethod.Patch, $"/{Id(clone)}/activate", null, HttpStatusCode.Conflict);
        Assert.Equal("Medical nurses", blocked.GetProperty("conflictingTemplate").GetProperty("name").GetString());
        var groups = cloneGroups.Select(x => JsonSerializer.Deserialize<object>(x.GetRawText())!).ToArray();
        var adjusted = await fixture.Json(HttpMethod.Put, $"/{Id(clone)}", Template("Dental nurses", 2, null, 1, null, groups, version: 1), HttpStatusCode.OK);
        Assert.Equal(2, Version(adjusted.GetProperty("template")));
        var active = await fixture.Json(HttpMethod.Patch, $"/{Id(clone)}/activate", null, HttpStatusCode.OK);
        Assert.True(active.GetProperty("template").GetProperty("isActive").GetBoolean());
        Assert.Equal(2, Version(active.GetProperty("template")));
        // Repeated state changes are idempotent and missing templates are reported.
        await fixture.Json(HttpMethod.Patch, $"/{Id(clone)}/activate", null, HttpStatusCode.OK);
        await fixture.Json(HttpMethod.Patch, "/999/deactivate", null, HttpStatusCode.NotFound);

        Assert.Equal(2, (await fixture.Json(HttpMethod.Get, "", null, HttpStatusCode.OK)).GetArrayLength());
        Assert.Equal(3, (await fixture.Json(HttpMethod.Get, "?includeInactive=true", null, HttpStatusCode.OK)).GetArrayLength());
        var audit = fixture.TemplateAudit();
        Assert.Equal(["AccessTemplateCreated", "AccessTemplateUpdated", "AccessTemplateCloned", "AccessTemplateCloned",
            "AccessTemplateUpdated", "AccessTemplateActivated"], audit.Select(x => x.ActionType));
        Assert.Equal($$"""{"TemplateId":{{Id(clone)}},"Version":1,"IsActive":false,"SourceTemplateId":{{Id(source)}}}""", audit[2].NewValueJson);
    }

    [Fact]
    public async Task ManagesGroupsAndProtectsRequiredAssignments()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var template = await fixture.Create(Template("Medical", 1, groups: [Group("required", required: true), Group("optional")]));
        var id = Id(template);
        int GroupId(JsonElement view, string identifier) => view.GetProperty("groups").EnumerateArray()
            .Single(x => x.GetProperty("groupIdentifier").GetString() == identifier).GetProperty("id").GetInt32();
        var required = GroupId(template, "required");
        var optional = GroupId(template, "optional");

        var added = await fixture.Json(HttpMethod.Post, $"/{id}/groups?version=1", Group("entra", type: "Entra_Group"), HttpStatusCode.OK);
        Assert.Equal(2, Version(added.GetProperty("template")));
        Assert.Equal(3, added.GetProperty("template").GetProperty("groups").GetArrayLength());
        var renamed = await fixture.Json(HttpMethod.Put, $"/{id}/groups/{optional}?version=2", Group("optional", name: "Renamed"), HttpStatusCode.OK);
        Assert.Equal(3, Version(renamed.GetProperty("template")));
        var removed = await fixture.Json(HttpMethod.Delete, $"/{id}/groups/{optional}?version=3", null, HttpStatusCode.OK);
        Assert.Equal(4, Version(removed.GetProperty("template")));
        Assert.DoesNotContain(removed.GetProperty("template").GetProperty("groups").EnumerateArray(), x => x.GetProperty("id").GetInt32() == optional);

        foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Delete, $"/{id}/groups/{required}?version=4", null),
            (HttpMethod.Put, $"/{id}/groups/{required}?version=4", Group("required", required: false)),
            (HttpMethod.Put, $"/{id}/groups/{required}?version=4", Group("repointed", required: true)),
            (HttpMethod.Put, $"/{id}/groups/{required}?version=4", Group("required", required: true, type: "Entra_Group")),
            (HttpMethod.Put, $"/{id}", Template("Medical", 1, groups: [Group("entra", type: "Entra_Group")], version: 4)),
            (HttpMethod.Put, $"/{id}", Template("Medical", 1, groups: [], version: 4))
        })
        {
            var problem = await fixture.Json(method, route, body, HttpStatusCode.BadRequest);
            Assert.Equal("urn:dahub:template:required-group", problem.GetProperty("type").GetString());
        }
        // Required groups keep their place, while their display name can be corrected.
        var display = await fixture.Json(HttpMethod.Put, $"/{id}/groups/{required}?version=4", Group("required", required: true, name: "Display"), HttpStatusCode.OK);
        Assert.Equal(5, Version(display.GetProperty("template")));

        await fixture.Json(HttpMethod.Post, $"/{id}/groups", Group("no-version"), HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Post, $"/{id}/groups?version=5", Group("bad", type: "Local"), HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Post, $"/{id}/groups?version=5", Group("REQUIRED"), HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Post, $"/{id}/groups?version=5", "null", HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Put, $"/{id}/groups/{required}?version=5", "null", HttpStatusCode.BadRequest);
        await fixture.Json(HttpMethod.Post, $"/{id}/groups?version=4", Group("stale"), HttpStatusCode.Conflict);
        await fixture.Json(HttpMethod.Delete, $"/{id}/groups/999?version=5", null, HttpStatusCode.NotFound);
        await fixture.Json(HttpMethod.Put, $"/{id}/groups/999?version=5", Group("missing"), HttpStatusCode.NotFound);
        await fixture.Json(HttpMethod.Delete, $"/999/groups/1?version=1", null, HttpStatusCode.NotFound);

        // Another template's group cannot be claimed, and a null group set leaves groups unchanged.
        var other = await fixture.Create(Template("Dental", 2, groups: [Group("dental")]));
        await fixture.Json(HttpMethod.Put, $"/{id}", Template("Medical", 1, groups: [Group("x", id: GroupId(other, "dental"))], version: 5), HttpStatusCode.BadRequest);
        var unchanged = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Medical", 1, version: 5, description: "Groups unchanged"), HttpStatusCode.OK);
        Assert.Equal(2, unchanged.GetProperty("template").GetProperty("groups").GetArrayLength());
        // Saving a group without its ID matches the existing type and identifier, so required groups survive.
        var matched = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Medical", 1, groups:
            [Group("REQUIRED", required: true, name: "Display"), Group("entra", type: "Entra_Group")], version: 6, description: "Groups unchanged"), HttpStatusCode.BadRequest);
        Assert.Equal("urn:dahub:template:required-group", matched.GetProperty("type").GetString());
        var exact = await fixture.Json(HttpMethod.Put, $"/{id}", Template("Medical", 1, groups:
            [Group("required", required: true, name: "Display"), Group("entra", type: "Entra_Group", name: "Group entra")], version: 6, description: "Groups unchanged"), HttpStatusCode.OK);
        Assert.Equal(6, Version(exact.GetProperty("template")));
        Assert.Equal(required, GroupId(exact.GetProperty("template"), "required"));
        fixture.Change(database => Assert.Equal(3, database.AccessTemplateGroups.Count()));
    }

    [Fact]
    public async Task ExportsAndReimportsTemplateFieldsAndGroups()
    {
        using var source = new Fixture();
        await source.SignIn();
        await source.Create(Template("Medical, \"quoted\"", 1, 1, 1, 1,
            [Group("=SUM(1)", required: true, name: "Formula, \"group\""), Group("entra-id", type: "Entra_Group")],
            description: "Line one, \"line two\"", sku: "-synthetic", ehr: true));
        await source.Create(Template("@Everyone", description: "'apostrophe"));
        var retired = await source.Create(Template("Retired dental", 2, groups: [Group("dental", type: "AD_Distribution")]));
        await source.Json(HttpMethod.Patch, $"/{Id(retired)}/deactivate", null, HttpStatusCode.OK);

        var export = await source.Export();
        var lines = TemplateCsv.Read(export);
        Assert.Equal(TemplateCsv.Header, lines[0].Fields);
        Assert.Equal(4, lines.Count);
        // Formula-like cells are neutralized for spreadsheets and restored on import.
        Assert.Contains("'@Everyone", export, StringComparison.Ordinal);
        Assert.Contains("'-synthetic", export, StringComparison.Ordinal);
        Assert.Contains("''apostrophe", export, StringComparison.Ordinal);
        Assert.Equal(3, TemplateCsv.Read(await source.Export(includeInactive: false)).Count);

        using var target = new Fixture();
        await target.SignIn();
        var result = await target.Import(export);
        Assert.Empty(result.GetProperty("rejected").EnumerateArray());
        Assert.Equal([2, 3, 4], result.GetProperty("imported").EnumerateArray().Select(x => x.GetProperty("line").GetInt32()));
        Assert.Equal(export, await target.Export());
        var templates = await target.Json(HttpMethod.Get, "?includeInactive=true", null, HttpStatusCode.OK);
        Assert.All(templates.EnumerateArray(), x => Assert.Equal(1, Version(x)));
        var medical = templates.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Medical, \"quoted\"");
        Assert.Equal("Line one, \"line two\"", medical.GetProperty("description").GetString());
        Assert.Equal("-synthetic", medical.GetProperty("m365LicenseSku").GetString());
        Assert.True(medical.GetProperty("groups")[0].GetProperty("isRequired").GetBoolean());
        Assert.Equal("=SUM(1)", medical.GetProperty("groups")[0].GetProperty("groupIdentifier").GetString());
        Assert.False(templates.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Retired dental").GetProperty("isActive").GetBoolean());
        Assert.Equal(3, target.TemplateAudit().Count(x => x.ActionType == "AccessTemplateImported"));
    }

    [Fact]
    public async Task ImportsValidRowsAndReportsEachInvalidRow()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        await fixture.Create(Template("Existing medical", 1));
        var header = string.Join(',', TemplateCsv.Header);
        var csv = string.Join("\r\n",
            header,
            "Dental,,Synthetic dental,SYN-1,,,sku,true,,\"[{\"\"groupType\"\":\"\"AD_Security\"\",\"\"groupName\"\":\"\"Dental\"\",\"\"groupIdentifier\"\":\"\"dental\"\",\"\"isRequired\"\":true}]\"",
            "Unknown,,Missing department,,,,sku,false,true,",
            "Duplicate,,synthetic medical,,,,sku,false,true,",
            "Duplicate in file,,Synthetic dental,syn-1,,,sku,false,true,",
            "Inactive duplicate,,Synthetic dental,SYN-1,,,sku,false,false,",
            "Bad flag,,,,,,sku,maybe,,",
            "Bad groups,,,,,,sku,,,not-json",
            "Bad group type,,,,,,sku,,,\"[{\"\"groupType\"\":\"\"Local\"\",\"\"groupName\"\":\"\"G\"\",\"\"groupIdentifier\"\":\"\"g\"\"}]\"",
            "Short row,sku",
            "existing MEDICAL,,Synthetic dental,,,,sku,,,",
            "Retired,,Retired department,,,,sku,,,",
            ",,,,,,sku,,,",
            "Everyone,,,,,,sku,,,",
            "");
        var result = await fixture.Import(csv);
        Assert.Equal([(2, "Dental"), (6, "Inactive duplicate"), (14, "Everyone")],
            result.GetProperty("imported").EnumerateArray().Select(x => (x.GetProperty("line").GetInt32(), x.GetProperty("name").GetString())));
        var rejected = result.GetProperty("rejected").EnumerateArray().ToDictionary(x => x.GetProperty("line").GetInt32());
        Assert.Equal([3, 4, 5, 7, 8, 9, 10, 11, 12, 13], rejected.Keys.Order());
        Assert.Contains("'Missing department' does not exist", rejected[3].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal("Existing medical", rejected[4].GetProperty("conflictingTemplate").GetProperty("name").GetString());
        Assert.Equal("Dental", rejected[5].GetProperty("conflictingTemplate").GetProperty("name").GetString());
        Assert.Contains("already exists", rejected[11].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("inactive", rejected[12].GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, rejected[7].GetProperty("conflictingTemplate").ValueKind);
        var everyone = result.GetProperty("imported")[2];
        Assert.Equal(["Existing medical", "Dental"], everyone.GetProperty("overlaps").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        fixture.Change(database =>
        {
            Assert.Equal(4, database.AccessTemplates.Count());
            Assert.All(database.AccessTemplates.Where(x => x.Name != "Existing medical"), x => Assert.Equal(1, x.Version));
            Assert.True(database.AccessTemplateGroups.Single().IsRequired);
        });
    }

    [Theory]
    [InlineData("Name,Description\r\nA,B")]
    [InlineData("")]
    [InlineData("Name,Description,Department,Location,JobTitle,Specialty,M365LicenseSku,EHRAccessRequired,IsActive,Groups")]
    [InlineData("Name,Description,Department,Location,JobTitle,Specialty,M365LicenseSku,EHRAccessRequired,IsActive,Groups\r\n\"open,,,,,,sku,,,")]
    [InlineData("Name,Description,Department,Location,JobTitle,Specialty,M365LicenseSku,EHRAccessRequired,IsActive,Groups\r\nA\"B,,,,,,sku,,,")]
    [InlineData("Name,Description,Department,Location,JobTitle,Specialty,M365LicenseSku,EHRAccessRequired,IsActive,Groups\r\n\"A\"B,,,,,,sku,,,")]
    public async Task RejectsMalformedImportFiles(string csv)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var problem = await fixture.Import(csv, HttpStatusCode.BadRequest);
        Assert.Equal("Invalid template file", problem.GetProperty("title").GetString());
        fixture.Change(database => Assert.Empty(database.AccessTemplates));
    }

    [Fact]
    public async Task ImportRequiresCsvUtf8AndSizeLimits()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        using (var json = await fixture.Send(HttpMethod.Post, "/import", "{}"))
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        var large = string.Join(',', TemplateCsv.Header) + "\r\n" + new string('x', AccessTemplateEndpoints.MaxImportBytes);
        using (var tooLarge = await fixture.Send(HttpMethod.Post, "/import", large, contentType: "text/csv"))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        var rows = string.Join("\r\n", Enumerable.Range(0, AccessTemplateEndpoints.MaxImportRows + 1).Select(i => $"T{i},,,,,,sku,,,"));
        await fixture.Import(string.Join(',', TemplateCsv.Header) + "\r\n" + rows, HttpStatusCode.BadRequest);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/access-templates/import");
        var token = await fixture.Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
        request.Content = new ByteArrayContent([0xC3, 0x28]);
        request.Content.Headers.ContentType = new("text/csv");
        using var invalid = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // A byte-order mark from spreadsheet tools is accepted.
        var bom = await fixture.Import("﻿" + string.Join(',', TemplateCsv.Header) + "\nBOM,,,,,,sku,,,\n");
        Assert.Single(bom.GetProperty("imported").EnumerateArray());
    }

    [Fact]
    public void CsvRoundTripsQuotedFieldsAndLineEndings()
    {
        var text = TemplateCsv.Write([["a,b", "say \"hi\"", "line\r\nbreak", null, "", "=1", "+1", "'x", "plain", "[]"]]);
        var record = Assert.Single(TemplateCsv.Read(text).Skip(1));
        Assert.Equal(2, record.Line);
        Assert.Equal(["a,b", "say \"hi\"", "line\r\nbreak", "", "", "=1", "+1", "'x", "plain", "[]"], record.Fields.Select(TemplateCsv.Unescape));
        Assert.Equal(6, TemplateCsv.Read("h\r\n\r\na\n\"b\nc\"\rd").Last().Line);
        Assert.Throws<TemplateCsvFormatException>(() => TemplateCsv.Read("\"open"));
    }

    [Fact]
    public async Task SeedImportsRejectExactActiveDuplicatesWithoutChanges()
    {
        var protection = new EphemeralDataProtectionProvider();
        var options = new DbContextOptionsBuilder<DaHubDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        await using var database = new DaHubDbContext(options);
        database.Departments.Add(new Department { Id = 1, Name = "Synthetic medical", OUPath = "OU=Medical,DC=example,DC=test" });
        database.AccessTemplates.AddRange(
            new AccessTemplate { Id = 1, Name = "Existing medical", DepartmentId = 1, M365LicenseSku = "sku", CreatedByUPN = "AppUser:1" },
            new AccessTemplate { Id = 2, Name = "Retired everyone", M365LicenseSku = "sku", CreatedByUPN = "AppUser:1", IsActive = false });
        await database.SaveChangesAsync();
        var importer = new SeedImporter(database, protection, TimeProvider.System);
        const string departments = "\"departments\":[{\"name\":\"New A\",\"ouPath\":\"OU=A,DC=example,DC=test\"},{\"name\":\"New B\",\"ouPath\":\"OU=B,DC=example,DC=test\"}]";
        SeedPackage Package(string templates) => SeedPackage.Parse("{\"schemaVersion\":1," + departments + ",\"templates\":[" + templates + "]}");

        var existing = await Assert.ThrowsAsync<SeedTemplateConflictException>(() => importer.PreviewAsync(
            Package("{\"name\":\"Seed medical\",\"m365LicenseSku\":\"sku\",\"department\":\"SYNTHETIC MEDICAL\"}"), 1, default));
        Assert.Equal((0, "Existing medical"), (existing.Index, existing.ConflictingTemplate));
        var inPackage = await Assert.ThrowsAsync<SeedTemplateConflictException>(() => importer.PreviewAsync(Package(
            "{\"name\":\"A one\",\"m365LicenseSku\":\"sku\",\"department\":\"New A\"},{\"name\":\"A two\",\"m365LicenseSku\":\"sku\",\"department\":\"new a\"}"), 1, default));
        Assert.Equal((1, "A one"), (inPackage.Index, inPackage.ConflictingTemplate));

        // New lookups are distinct criteria, and inactive templates never block a seed template.
        var valid = Package("{\"name\":\"A\",\"m365LicenseSku\":\"sku\",\"department\":\"New A\"},{\"name\":\"B\",\"m365LicenseSku\":\"sku\",\"department\":\"New B\"},{\"name\":\"Everyone\",\"m365LicenseSku\":\"sku\"}");
        var preview = await importer.PreviewAsync(valid, 1, default);
        Assert.Equal(new SeedSummary(5, 0), await importer.ApplyAsync(valid, preview.PreviewToken, 1, () => Task.FromResult(true), default));
        Assert.Equal(5, await database.AccessTemplates.CountAsync());

        // A template that already exists by name is unchanged, not a duplicate of itself.
        var repeat = await importer.PreviewAsync(valid, 1, default);
        Assert.Equal(new SeedSummary(0, 5), repeat.Summary);
    }

    [Fact]
    public async Task SeedEndpointReportsDuplicateCriteriaAsConflict()
    {
        using var fixture = new Fixture(lookups: false);
        await fixture.SignIn();
        await fixture.Create(Template("Everyone"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/organization-seeds/preview");
        var token = await fixture.Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
        request.Content = new StringContent("{\"schemaVersion\":1,\"templates\":[{\"name\":\"Seed everyone\",\"m365LicenseSku\":\"sku\"}]}",
            Encoding.UTF8, "application/json");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("urn:dahub:template:duplicate-criteria", problem.GetProperty("type").GetString());
        Assert.Contains("templates[0]", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("Everyone", problem.GetProperty("conflictingTemplate").GetProperty("name").GetString());
    }
}
