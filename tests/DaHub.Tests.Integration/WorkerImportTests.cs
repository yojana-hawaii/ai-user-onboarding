using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.API.Workers;
using DaHub.Core.Directory;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Directory;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.7 existing-worker import and HR verification against a synthetic directory.</summary>
public sealed class WorkerImportTests
{
    private static readonly Guid Clean = new("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Disabled = new("10000000-0000-0000-0000-000000000002");
    private static readonly Guid NoMail = new("10000000-0000-0000-0000-000000000003");
    private static readonly Guid Intern = new("10000000-0000-0000-0000-000000000004");
    private static readonly Guid SharedA = new("10000000-0000-0000-0000-000000000005");
    private static readonly Guid SharedB = new("10000000-0000-0000-0000-000000000006");
    private static readonly Guid Existing = new("10000000-0000-0000-0000-000000000007");
    private static readonly Guid EntraTaken = new("10000000-0000-0000-0000-000000000008");
    private static readonly Guid BadEntra = new("10000000-0000-0000-0000-000000000009");
    private static readonly Guid Second = new("10000000-0000-0000-0000-00000000000a");
    private const string LinkedEntra = "20000000-0000-0000-0000-000000000001";

    private sealed class Directory(params DirectoryUser[] initial) : IDirectoryReader
    {
        public List<DirectoryUser> Users { get; } = [.. initial];

        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string? term, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>(Users.Where(x => term is null
                || (x.SamAccountName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)).Take(limit).ToArray());

        public Task<IReadOnlyList<DirectoryUser>> GetAsync(IReadOnlyCollection<Guid> objectGuids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>(Users.Where(x => objectGuids.Contains(x.ObjectGuid)).ToArray());
    }

    private static DirectoryUser User(Guid id, string username, string? entra = null) =>
        new(id, entra, "Synthetic", "Worker", username, username + "@example.test", "FT", true);

    private static Directory Standard() => new(
        User(Clean, "sclean", "30000000-0000-0000-0000-000000000001"),
        User(Disabled, "sdisabled") with { Enabled = false },
        User(NoMail, "snomail") with { Mail = null },
        User(Intern, "sintern") with { EmployeeType = "Intern" },
        User(SharedA, "ssharea") with { Mail = "shared@example.test" },
        User(SharedB, "sshareb") with { Mail = "SHARED@example.test" },
        User(Existing, "SEXISTING"),
        User(EntraTaken, "sentra", LinkedEntra.ToUpperInvariant()),
        User(BadEntra, "sbadentra", "not-a-guid"),
        User(Second, "ssecond"));

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        public HttpClient Client { get; }

        public Fixture(int role, Directory? directory)
        {
            var name = Guid.NewGuid().ToString();
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<DaHubDbContext>>();
                services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<DaHubDbContext>>();
                services.AddDbContext<DaHubDbContext>(options => options.UseInMemoryDatabase(name)
                    .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
                if (directory is not null) services.AddSingleton<IDirectoryReader>(directory);
            }));
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Change(database =>
            {
                database.Database.EnsureCreated();
                database.AppUsers.Add(new AppUser { Id = 1, DisplayName = "Synthetic worker admin" });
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
                database.Departments.AddRange(
                    new Department { Id = 1, Name = "Synthetic medical", OUPath = "OU=Medical,DC=example,DC=test" },
                    new Department { Id = 2, Name = "Retired department", OUPath = "OU=Retired,DC=example,DC=test", IsActive = false });
                database.Locations.Add(new Location { Id = 1, SiteCode = "SYN-1", Name = "Synthetic clinic" });
                database.JobTitles.Add(new JobTitle { Id = 1, Title = "Synthetic nurse" });
                database.Specialties.Add(new Specialty { Id = 1, Name = "Synthetic pediatrics" });
                // An app record that shares a username with a directory account but has no stable link.
                database.Employees.Add(Employee(100, "sexisting"));
                // An account already linked to an Entra ID that a different AD account now reports.
                database.Employees.Add(Employee(101, "slinked"));
                database.EmployeeAccounts.Add(new EmployeeAccount
                {
                    Id = 1,
                    EmployeeId = 101,
                    ADObjectGuid = Guid.Parse("40000000-0000-0000-0000-000000000001"),
                    EntraObjectId = LinkedEntra,
                    Username = "slinked",
                    Email = "slinked@example.test"
                });
            });
        }

        public static Employee Employee(int id, string username, DateTime? importedAt = null) => new()
        {
            Id = id,
            LegalFirstName = "Synthetic",
            LegalLastName = "Existing",
            Username = username,
            Email = username + "@example.test",
            EmploymentType = "FT",
            ImportedAt = importedAt
        };

        public void Change(Action<DaHubDbContext> action)
        {
            using var scope = factory.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<DaHubDbContext>();
            action(database);
            database.SaveChanges();
        }

        public T Read<T>(Func<DaHubDbContext, T> query)
        {
            using var scope = factory.Services.CreateScope();
            return query(scope.ServiceProvider.GetRequiredService<DaHubDbContext>());
        }

        public (int Employees, int Accounts, int Periods, int Audits) Counts() => Read(db =>
            (db.Employees.Count(), db.EmployeeAccounts.Count(), db.EmploymentPeriods.Count(), db.AuditLog.Count()));

        public async Task SignIn() { using var login = await Client.GetAsync("/test/seed-login"); }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string route, object? body = null, bool csrf = true)
        {
            using var request = new HttpRequestMessage(method, "/api/workers" + route);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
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
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        public Task<JsonElement> Import(params Guid[] ids) =>
            Json(HttpMethod.Post, "/import", new { objectGuids = ids }, HttpStatusCode.OK);

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
        }
    }

    private static Dictionary<Guid, JsonElement> ByGuid(JsonElement array) =>
        array.EnumerateArray().ToDictionary(x => x.GetProperty("objectGuid").GetGuid());

    private static string[] Reasons(JsonElement item) =>
        [.. item.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public async Task ImportAndVerificationRequireTheirOwnPermissionsAndAntiforgery()
    {
        using (var anonymous = new Fixture(5, Standard()))
        {
            using var directory = await anonymous.Send(HttpMethod.Get, "/directory");
            Assert.Equal(HttpStatusCode.Unauthorized, directory.StatusCode);
        }

        foreach (var role in new[] { 1, 3, 4, 6 })
        {
            using var fixture = new Fixture(role, Standard());
            await fixture.SignIn();
            using var directory = await fixture.Send(HttpMethod.Get, "/directory");
            Assert.Equal(HttpStatusCode.Forbidden, directory.StatusCode);
            using var import = await fixture.Send(HttpMethod.Post, "/import", new { objectGuids = new[] { Clean } });
            Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        }

        foreach (var role in new[] { 2, 3, 4, 6 })
        {
            using var fixture = new Fixture(role, Standard());
            await fixture.SignIn();
            using var pending = await fixture.Send(HttpMethod.Get, "/pending");
            Assert.Equal(HttpStatusCode.Forbidden, pending.StatusCode);
            using var verify = await fixture.Send(HttpMethod.Post, "/100/verify", new { });
            Assert.Equal(HttpStatusCode.Forbidden, verify.StatusCode);
        }

        using var it = new Fixture(2, Standard());
        await it.SignIn();
        using (var noToken = await it.Send(HttpMethod.Post, "/import", new { objectGuids = new[] { Clean } }, csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(3, it.Counts().Employees + it.Counts().Accounts);

        using var hr = new Fixture(1, Standard());
        await hr.SignIn();
        using (var noToken = await hr.Send(HttpMethod.Post, "/100/verify", new { }, csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
    }

    [Fact]
    public async Task PreviewKeepsAmbiguousAndConflictingAccountsInReviewWithoutWriting()
    {
        using var fixture = new Fixture(2, Standard());
        await fixture.SignIn();
        var before = fixture.Counts();
        var preview = ByGuid(await fixture.Json(HttpMethod.Get, "/directory", null, HttpStatusCode.OK));

        Assert.Equal("New", preview[Clean].GetProperty("outcome").GetString());
        Assert.Equal("New", preview[Second].GetProperty("outcome").GetString());
        Assert.Equal(["disabled"], Reasons(preview[Disabled]));
        Assert.Equal(["email"], Reasons(preview[NoMail]));
        Assert.Equal(["worker-type"], Reasons(preview[Intern]));
        Assert.Equal(["duplicate-in-selection"], Reasons(preview[SharedA]));
        Assert.Equal(["duplicate-in-selection"], Reasons(preview[SharedB]));
        // Username matches are case-insensitive and never link automatically.
        Assert.Equal(["person-match"], Reasons(preview[Existing]));
        Assert.Equal(100, preview[Existing].GetProperty("employeeId").GetInt32());
        Assert.Equal(["entra-conflict"], Reasons(preview[EntraTaken]));
        Assert.Equal(101, preview[EntraTaken].GetProperty("employeeId").GetInt32());
        Assert.Equal(["entra-id"], Reasons(preview[BadEntra]));
        Assert.All(preview.Values.Where(x => x.GetProperty("outcome").GetString() == "Review"),
            x => Assert.NotEmpty(Reasons(x)));
        Assert.Equal(before, fixture.Counts());

        var filtered = await fixture.Json(HttpMethod.Get, "/directory?search=clean", null, HttpStatusCode.OK);
        Assert.Equal([Clean], filtered.EnumerateArray().Select(x => x.GetProperty("objectGuid").GetGuid()));
        using (var tooLong = await fixture.Send(HttpMethod.Get, "/directory?search=" + new string('x', 101)))
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task DuplicateEntraLinksStayInReviewWithoutWriting()
    {
        const string entraId = "30000000-0000-0000-0000-00000000000a";
        using var fixture = new Fixture(2, new Directory(
            User(Clean, "sclean", entraId),
            User(Second, "ssecond", entraId.ToUpperInvariant())));
        await fixture.SignIn();
        var before = fixture.Counts();

        var preview = await fixture.Json(HttpMethod.Get, "/directory", null, HttpStatusCode.OK);
        var imported = await fixture.Import(Clean, Second);

        foreach (var result in new[] { preview, imported })
        {
            Assert.Equal(2, result.GetArrayLength());
            Assert.All(result.EnumerateArray(), item =>
            {
                Assert.Equal("Review", item.GetProperty("outcome").GetString());
                Assert.Equal(["duplicate-in-selection"], Reasons(item));
            });
        }
        Assert.Equal(before, fixture.Counts());
    }

    [Fact]
    public async Task ImportLinksStableIdsAndRepeatImportsDoNotDuplicate()
    {
        var directory = Standard();
        using var fixture = new Fixture(2, directory);
        await fixture.SignIn();
        var before = fixture.Counts();
        var unknown = Guid.NewGuid();

        var first = ByGuid(await fixture.Import(Clean, Existing, unknown, Disabled));
        Assert.Equal("Created", first[Clean].GetProperty("outcome").GetString());
        Assert.Equal("Review", first[Existing].GetProperty("outcome").GetString());
        Assert.Equal(["person-match"], Reasons(first[Existing]));
        Assert.Equal("NotFound", first[unknown].GetProperty("outcome").GetString());
        Assert.Equal(["disabled"], Reasons(first[Disabled]));
        var id = first[Clean].GetProperty("employeeId").GetInt32();

        var (employee, account, period, audit) = fixture.Read(db => (db.Employees.Single(x => x.Id == id),
            db.EmployeeAccounts.Single(x => x.EmployeeId == id), db.EmploymentPeriods.Single(x => x.EmployeeId == id),
            db.AuditLog.Single(x => x.ActionType == "WorkerImported")));
        Assert.Equal(("PendingHR", "Active", "sclean", "sclean@example.test"), (employee.VerificationStatus, employee.Status, employee.Username, employee.Email));
        Assert.Equal(Clean, employee.ADObjectGuid);
        Assert.Equal("30000000-0000-0000-0000-000000000001", employee.EntraObjectId);
        Assert.NotNull(employee.ImportedAt);
        Assert.Null(employee.StartDate);
        Assert.Null(employee.VerifiedAt);
        Assert.Equal((Clean, employee.EntraObjectId, "sclean"), (account.ADObjectGuid, account.EntraObjectId, account.Username));
        Assert.Equal((account.Id, "FT", (DateOnly?)null), (period.AccountId, period.EmploymentType, period.StartDate));
        Assert.Equal("AppUser:1", audit.ActorUPN);
        Assert.Equal(1, audit.ActorUserId);
        Assert.DoesNotContain("sclean", audit.NewValueJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(id, JsonSerializer.Deserialize<JsonElement>(audit.NewValueJson!).GetProperty("EmployeeId").GetInt32());
        Assert.Equal((before.Employees + 1, before.Accounts + 1, before.Periods + 1, before.Audits + 1), fixture.Counts());

        // Repeating the import, or renaming the account in the directory, matches the stable ID instead.
        var after = fixture.Counts();
        var repeat = ByGuid(await fixture.Import(Clean));
        Assert.Equal("AlreadyImported", repeat[Clean].GetProperty("outcome").GetString());
        Assert.Equal(id, repeat[Clean].GetProperty("employeeId").GetInt32());
        directory.Users[0] = directory.Users[0] with { SamAccountName = "srenamed", Mail = "srenamed@example.test" };
        Assert.Equal("AlreadyImported", ByGuid(await fixture.Import(Clean))[Clean].GetProperty("outcome").GetString());
        Assert.Equal("AlreadyImported", ByGuid(await fixture.Json(HttpMethod.Get, "/directory", null, HttpStatusCode.OK))[Clean]
            .GetProperty("outcome").GetString());
        Assert.Equal(after, fixture.Counts());

        // A changed Entra link on an imported account goes to review rather than relinking.
        directory.Users[0] = directory.Users[0] with { EntraObjectId = "30000000-0000-0000-0000-000000000099" };
        var changed = ByGuid(await fixture.Import(Clean));
        Assert.Equal(["entra-conflict"], Reasons(changed[Clean]));
        Assert.Equal(after, fixture.Counts());

        foreach (var invalid in new object[] { new { }, new { objectGuids = Array.Empty<Guid>() },
            new { objectGuids = new[] { Clean, Clean } }, new { objectGuids = new[] { Guid.Empty } },
            new { objectGuids = Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray() } })
        {
            using var response = await fixture.Send(HttpMethod.Post, "/import", invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(after, fixture.Counts());
    }

    [Fact]
    public async Task UnverifiedImportsCannotEnterLifecycleWorkflows()
    {
        using var fixture = new Fixture(2, Standard());
        await fixture.SignIn();
        var id = ByGuid(await fixture.Import(Clean))[Clean].GetProperty("employeeId").GetInt32();
        var rejected = Assert.Throws<ValidationException>(() => fixture.Change(db => db.Requests.Add(new WorkflowRequest
        {
            RequestType = "Transfer",
            EmployeeId = id,
            SubmittedByUPN = "AppUser:1"
        })));
        Assert.Contains("HR-verified", rejected.Message, StringComparison.Ordinal);
        // The in-memory provider cannot roll back; the SQL assertions verify that the rejected request is not stored.
    }

    private static object Verification(int? managerId = 100, bool noManager = false, string? startDate = "2019-03-04",
        int departmentId = 1, int? specialtyId = 1, string employmentType = "PT") => new
        {
            legalFirstName = "Synthetic",
            legalLastName = "Verified",
            preferredName = "Syn",
            employmentType,
            managerId,
            noManager,
            startDate,
            endDate = (string?)null,
            departmentId,
            locationId = 1,
            jobTitleId = 1,
            specialtyId
        };

    [Fact]
    public async Task HrVerificationRecordsVerifierAndTimeOnce()
    {
        using var fixture = new Fixture(1, null);
        await fixture.SignIn();
        fixture.Change(db =>
        {
            db.Employees.Add(Fixture.Employee(200, "simported", new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc)));
            db.Employees.Add(Fixture.Employee(201, "swizard"));
            db.EmployeeAccounts.Add(new EmployeeAccount { Id = 2, EmployeeId = 200, ADObjectGuid = Clean, Username = "simported", Email = "simported@example.test" });
            db.EmploymentPeriods.Add(new EmploymentPeriod { Id = 1, EmployeeId = 200, AccountId = 2, EmploymentType = "FT" });
            db.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = 200, DepartmentId = 1 });
        });

        var pending = await fixture.Json(HttpMethod.Get, "/pending", null, HttpStatusCode.OK);
        Assert.Equal([200], pending.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));

        foreach (var (body, detail) in new (object, string)[]
        {
            (Verification(startDate: null), "Start date"),
            (Verification(managerId: null), "manager"),
            (Verification(noManager: true), "manager"),
            (Verification(managerId: 200), "own manager"),
            (Verification(managerId: 999), "manager does not exist"),
            (Verification(departmentId: 2), "active department"),
            (Verification(specialtyId: 9), "active department"),
            (Verification(employmentType: "Intern"), "Employment type"),
            (new { legalFirstName = " Synthetic", legalLastName = "Verified", employmentType = "FT", departmentId = 1, locationId = 1, jobTitleId = 1, noManager = true, startDate = "2019-03-04" }, "Legal first name"),
            (new { legalFirstName = "Synthetic", legalLastName = "Verified", employmentType = "FT", departmentId = 1, locationId = 1, jobTitleId = 1, noManager = true, startDate = "2019-03-04", endDate = "2019-03-03" }, "End date")
        })
        {
            var problem = await fixture.Json(HttpMethod.Post, "/200/verify", body, HttpStatusCode.BadRequest);
            Assert.Contains(detail, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal("PendingHR", fixture.Read(db => db.Employees.Single(x => x.Id == 200).VerificationStatus));
        Assert.Equal(0, fixture.Read(db => db.AuditLog.Count(x => x.ActionType == "WorkerVerified")));

        var started = DateTime.UtcNow;
        var result = await fixture.Json(HttpMethod.Post, "/200/verify", Verification(), HttpStatusCode.OK);
        Assert.Equal("Verified", result.GetProperty("verificationStatus").GetString());
        var (employee, period, primaries, audit) = fixture.Read(db => (db.Employees.Single(x => x.Id == 200),
            db.EmploymentPeriods.Single(x => x.EmployeeId == 200),
            (string.Join(',', db.EmployeeDepartments.Where(x => x.EmployeeId == 200).Select(x => x.IsPrimary)),
                db.EmployeeLocations.Count(x => x.EmployeeId == 200 && x.IsPrimary),
                db.EmployeeJobTitles.Count(x => x.EmployeeId == 200 && x.IsPrimary),
                db.EmployeeSpecialties.Count(x => x.EmployeeId == 200 && x.IsPrimary)),
            db.AuditLog.Single(x => x.ActionType == "WorkerVerified")));
        Assert.Equal(("Verified", "AppUser:1", "Verified", "Syn", "PT", 100), (employee.VerificationStatus, employee.VerifiedByUPN,
            employee.LegalLastName, employee.PreferredName, employee.EmploymentType, employee.ManagerId));
        Assert.InRange(employee.VerifiedAt!.Value, started.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(new DateOnly(2019, 3, 4), employee.StartDate);
        Assert.Equal(("PT", (DateOnly?)new DateOnly(2019, 3, 4)), (period.EmploymentType, period.StartDate));
        Assert.Equal(("True", 1, 1, 1), primaries);
        Assert.Equal(("WorkerVerified", "AppUser:1"), (audit.ActionType, audit.ActorUPN));
        Assert.Equal("""{"EmployeeId":200}""", audit.NewValueJson);
        Assert.Empty((await fixture.Json(HttpMethod.Get, "/pending", null, HttpStatusCode.OK)).EnumerateArray());

        // Once verified, the record is no longer pending and cannot be verified again.
        var again = await fixture.Json(HttpMethod.Post, "/200/verify", Verification(), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:worker:verified", again.GetProperty("type").GetString());
        var wizard = await fixture.Json(HttpMethod.Post, "/201/verify", Verification(), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:worker:not-imported", wizard.GetProperty("type").GetString());
        using (var missing = await fixture.Send(HttpMethod.Post, "/999/verify", Verification()))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(1, fixture.Read(db => db.AuditLog.Count(x => x.ActionType == "WorkerVerified")));

        // HR may confirm that a worker has no manager.
        fixture.Change(db => db.Employees.Add(Fixture.Employee(202, "snomanager", DateTime.UtcNow)));
        await fixture.Json(HttpMethod.Post, "/202/verify", Verification(managerId: null, noManager: true, specialtyId: null), HttpStatusCode.OK);
        Assert.Null(fixture.Read(db => db.Employees.Single(x => x.Id == 202).ManagerId));
        Assert.Equal(0, fixture.Read(db => db.EmployeeSpecialties.Count(x => x.EmployeeId == 202)));
    }

    [Fact]
    public async Task DirectoryImportNeedsAConfiguredReaderAndTheMockIsDevelopmentOnly()
    {
        using var fixture = new Fixture(2, null);
        await fixture.SignIn();
        var problem = await fixture.Json(HttpMethod.Get, "/directory", null, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("urn:dahub:worker:directory-unconfigured", problem.GetProperty("type").GetString());
        using (var import = await fixture.Send(HttpMethod.Post, "/import", new { objectGuids = new[] { Clean } }))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, import.StatusCode);

        new DirectoryImportSettings().Validate(false);
        new DirectoryImportSettings { Mode = "Mock" }.Validate(true);
        Assert.Throws<InvalidOperationException>(() => new DirectoryImportSettings { Mode = "Mock" }.Validate(false));
        Assert.Throws<InvalidOperationException>(() => new DirectoryImportSettings { Mode = "Live" }.Validate(true));
    }

    [Fact]
    public async Task MockDirectoryModeServesTheSyntheticDirectoryInDevelopment()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("DirectoryImport:Mode", "Mock");
            builder.UseSetting("DirectoryImport:MockSeed", "7");
        });
        var reader = Assert.IsType<MockDirectoryReader>(factory.Services.GetRequiredService<IDirectoryReader>());
        Assert.Equal(new MockDirectoryReader(7).All, reader.All);
        await Task.CompletedTask;
    }
}
