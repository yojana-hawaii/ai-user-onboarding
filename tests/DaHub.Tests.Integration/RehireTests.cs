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

/// <summary>WBS 2.9 worker types, rehire periods and IT account decisions on synthetic records.</summary>
public sealed class RehireTests
{
    private const int Returning = 300;
    private const int Working = 301;
    private const int Unverified = 302;
    private const int NoHistory = 303;
    private const int Other = 304;
    private const int FirstPeriod = 20;
    private const int RetiredAccount = 10;
    private const int CurrentAccount = 11;
    private const int ClaimedAccount = 12;
    private const int ForeignAccount = 13;

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        public HttpClient Client { get; }

        public Fixture(int role)
        {
            var name = Guid.NewGuid().ToString();
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<DaHubDbContext>>();
                services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<DaHubDbContext>>();
                services.AddDbContext<DaHubDbContext>(options => options.UseInMemoryDatabase(name)
                    .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
            }));
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Change(database =>
            {
                database.Database.EnsureCreated();
                database.AppUsers.Add(new AppUser { Id = 1, DisplayName = "Synthetic rehire actor" });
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
                    new Department { Id = 2, Name = "Synthetic former", OUPath = "OU=Former,DC=example,DC=test" },
                    new Department { Id = 3, Name = "Retired department", OUPath = "OU=Retired,DC=example,DC=test", IsActive = false });
                database.Locations.Add(new Location { Id = 1, SiteCode = "SYN-1", Name = "Synthetic clinic" });
                database.JobTitles.Add(new JobTitle { Id = 1, Title = "Synthetic nurse" });
                database.Specialties.Add(new Specialty { Id = 1, Name = "Synthetic pediatrics" });
                database.AccessTemplates.AddRange(
                    new AccessTemplate { Id = 1, Name = "Former department access", DepartmentId = 2, M365LicenseSku = "sku", CreatedByUPN = "AppUser:1" },
                    new AccessTemplate { Id = 2, Name = "Medical access", DepartmentId = 1, M365LicenseSku = "sku", CreatedByUPN = "AppUser:1" });

                database.Employees.AddRange(
                    Person(Returning, "sreturn", "Offboarded", "Verified"),
                    Person(Working, "sworking", "Active", "Verified"),
                    Person(Unverified, "sunverified", "Offboarded", "PendingHR"),
                    Person(NoHistory, "snohistory", "Offboarded", "Verified"),
                    // Holds the username a former account of the returning worker used.
                    Person(Other, "sreturnold", "Active", "Verified"));
                // Verified workers carry a complete primary profile; the returning worker's was in the former department.
                foreach (var id in new[] { Returning, Working, NoHistory, Other })
                {
                    database.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = id, DepartmentId = id == Returning ? 2 : 1, IsPrimary = true });
                    database.EmployeeLocations.Add(new EmployeeLocation { EmployeeId = id, LocationId = 1, IsPrimary = true });
                    database.EmployeeJobTitles.Add(new EmployeeJobTitle { EmployeeId = id, JobTitleId = 1, IsPrimary = true, AssignedBy = "AppUser:1" });
                }
                database.EmployeeAccounts.AddRange(
                    Account(RetiredAccount, Returning, "sreturnretired", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                    Account(CurrentAccount, Returning, "sreturn", null),
                    Account(ClaimedAccount, Returning, "sreturnold", null),
                    Account(ForeignAccount, Working, "sworking", null));
                database.EmploymentPeriods.AddRange(
                    new EmploymentPeriod { Id = FirstPeriod, EmployeeId = Returning, AccountId = CurrentAccount, EmploymentType = "FT", StartDate = new DateOnly(2024, 1, 2) },
                    new EmploymentPeriod { Id = 21, EmployeeId = Working, AccountId = ForeignAccount, EmploymentType = "PT", StartDate = new DateOnly(2024, 1, 2) },
                    new EmploymentPeriod { Id = 22, EmployeeId = Unverified, EmploymentType = "FT" });
            });
        }

        private static Employee Person(int id, string username, string status, string verification) => new()
        {
            Id = id,
            LegalFirstName = "Synthetic",
            LegalLastName = "Worker" + id,
            Username = username,
            Email = username + "@example.test",
            EmploymentType = "FT",
            Status = status,
            VerificationStatus = verification,
            StartDate = verification == "Verified" ? new DateOnly(2024, 1, 2) : null,
            VerifiedByUPN = verification == "Verified" ? "AppUser:1" : null,
            VerifiedAt = verification == "Verified" ? new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc) : null
        };

        private static EmployeeAccount Account(int id, int employee, string username, DateTime? retired) => new()
        {
            Id = id,
            EmployeeId = employee,
            ADObjectGuid = Guid.Parse($"50000000-0000-0000-0000-0000000000{id:D2}"),
            Username = username,
            Email = username + "@example.test",
            LinkedAt = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            RetiredAt = retired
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

        // Earlier periods and every account, serialized so any change to them is visible.
        public string History() => Read(db => JsonSerializer.Serialize(new
        {
            Periods = db.EmploymentPeriods.AsNoTracking().Where(x => x.Id == FirstPeriod).ToList(),
            Accounts = db.EmployeeAccounts.AsNoTracking().OrderBy(x => x.Id).ToList()
        }));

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
            return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }

        public Task<JsonElement> Rehire(int id, object body, HttpStatusCode expected) =>
            Json(HttpMethod.Post, $"/{id}/rehire", body, expected);

        public Task<JsonElement> Decide(int period, object body, HttpStatusCode expected) =>
            Json(HttpMethod.Post, $"/periods/{period}/account-decision", body, expected);

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
        }
    }

    private static object Rehire(string type = "Contractor", string? start = "2027-02-01", int department = 1, int? manager = null,
        bool noManager = true, string? end = null) =>
        new { employmentType = type, startDate = start, endDate = end, managerId = manager, noManager, departmentId = department, locationId = 1, jobTitleId = 1 };

    private static string Type(JsonElement problem) => problem.GetProperty("type").GetString()!;

    [Fact]
    public async Task HistoryRehireAndDecisionRequireTheirOwnPermissionsAndAntiforgery()
    {
        using (var anonymous = new Fixture(5))
        {
            using var history = await anonymous.Send(HttpMethod.Get, $"/{Returning}/history");
            Assert.Equal(HttpStatusCode.Unauthorized, history.StatusCode);
        }

        foreach (var role in new[] { 3, 4, 6, 7 })
        {
            using var fixture = new Fixture(role);
            await fixture.SignIn();
            using var history = await fixture.Send(HttpMethod.Get, $"/{Returning}/history");
            Assert.Equal(HttpStatusCode.Forbidden, history.StatusCode);
            using var list = await fixture.Send(HttpMethod.Get, "/rehires");
            Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        }

        // IT reads history and decides accounts but cannot open a period; HR is the reverse.
        using var it = new Fixture(2);
        await it.SignIn();
        await it.Json(HttpMethod.Get, $"/{Returning}/history", null, HttpStatusCode.OK);
        using (var rehire = await it.Send(HttpMethod.Post, $"/{Returning}/rehire", Rehire()))
            Assert.Equal(HttpStatusCode.Forbidden, rehire.StatusCode);
        using (var noToken = await it.Send(HttpMethod.Post, $"/periods/{FirstPeriod}/account-decision",
            new { decision = "Replace", reason = "Synthetic reason" }, csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);

        using var hr = new Fixture(1);
        await hr.SignIn();
        await hr.Json(HttpMethod.Get, "/rehires", null, HttpStatusCode.OK);
        using (var decide = await hr.Send(HttpMethod.Post, $"/periods/{FirstPeriod}/account-decision",
            new { decision = "Replace", reason = "Synthetic reason" }))
            Assert.Equal(HttpStatusCode.Forbidden, decide.StatusCode);
        using (var noToken = await hr.Send(HttpMethod.Post, $"/{Returning}/rehire", Rehire(), csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(3, hr.Read(db => db.EmploymentPeriods.Count()));
    }

    [Fact]
    public async Task RehireAddsAPeriodWithFreshAccessAndReuseRecordsTheOwnAccount()
    {
        using var fixture = new Fixture(5);
        await fixture.SignIn();
        var before = fixture.History();

        var candidates = await fixture.Json(HttpMethod.Get, "/rehires", null, HttpStatusCode.OK);
        Assert.Equal([Returning, NoHistory], candidates.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).Order());
        var initial = await fixture.Json(HttpMethod.Get, $"/{Returning}/history", null, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("pendingPeriodId").ValueKind);
        Assert.Equal(["Former department access"], initial.GetProperty("proposedAccess").GetProperty("templates")
            .EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        using (var search = await fixture.Send(HttpMethod.Get, "/rehires?search=" + new string('x', 101)))
            Assert.Equal(HttpStatusCode.BadRequest, search.StatusCode);
        await fixture.Json(HttpMethod.Get, "/999/history", null, HttpStatusCode.NotFound);

        // Validation and eligibility leave everything unchanged.
        foreach (var invalid in new[]
        {
            Rehire(type: "Intern"), Rehire(start: null), Rehire(end: "2027-01-01"), Rehire(department: 3),
            Rehire(manager: Returning, noManager: false), Rehire(manager: 999, noManager: false), Rehire(noManager: false)
        })
            await fixture.Rehire(Returning, invalid, HttpStatusCode.BadRequest);
        await fixture.Rehire(Returning, new { }, HttpStatusCode.BadRequest);
        Assert.Equal("urn:dahub:worker:not-separated", Type(await fixture.Rehire(Working, Rehire(), HttpStatusCode.Conflict)));
        Assert.Equal("urn:dahub:worker:not-verified", Type(await fixture.Rehire(Unverified, Rehire(), HttpStatusCode.Conflict)));
        Assert.Equal("urn:dahub:worker:no-history", Type(await fixture.Rehire(NoHistory, Rehire(), HttpStatusCode.Conflict)));
        await fixture.Rehire(999, Rehire(), HttpStatusCode.NotFound);
        Assert.Equal(3, fixture.Read(db => db.EmploymentPeriods.Count()));

        var rehired = await fixture.Rehire(Returning, Rehire(manager: Working, noManager: false, end: "2027-08-31"), HttpStatusCode.Created);
        var periodId = rehired.GetProperty("pendingPeriodId").GetInt32();
        Assert.Equal([FirstPeriod, periodId], rehired.GetProperty("periods").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));
        Assert.True(rehired.GetProperty("periods")[1].GetProperty("rehire").GetBoolean());
        Assert.False(rehired.GetProperty("periods")[0].GetProperty("rehire").GetBoolean());
        // Access comes from the newly confirmed department only, not from the former period.
        Assert.Equal(["Medical access"], rehired.GetProperty("proposedAccess").GetProperty("templates")
            .EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var employee = fixture.Read(db => db.Employees.AsNoTracking().Single(x => x.Id == Returning));
        Assert.Equal(("PendingOnboard", "Contractor", new DateOnly(2027, 2, 1), new DateOnly(2027, 8, 31), Working, "sreturn"),
            (employee.Status, employee.EmploymentType, employee.StartDate, employee.EndDate, employee.ManagerId, employee.Username));
        var period = fixture.Read(db => db.EmploymentPeriods.AsNoTracking().Single(x => x.Id == periodId));
        Assert.Equal(("Contractor", (int?)null, (string?)null), (period.EmploymentType, period.AccountId, period.AccountDecision));
        Assert.Equal([1], fixture.Read(db => db.EmployeeDepartments.Where(x => x.EmployeeId == Returning).Select(x => x.DepartmentId).ToList()));
        Assert.Equal(before, fixture.History());
        Assert.Equal(1, fixture.Read(db => db.AuditLog.Count(x => x.ActionType == "EmploymentPeriodCreated" && x.ActorUPN == "AppUser:1"
            && x.NewValueJson!.Contains($"\"EmploymentPeriodId\":{periodId},"))));
        Assert.Equal("urn:dahub:worker:not-separated", Type(await fixture.Rehire(Returning, Rehire(), HttpStatusCode.Conflict)));
        var pending = (await fixture.Json(HttpMethod.Get, "/rehires?search=sreturn", null, HttpStatusCode.OK)).EnumerateArray().Single();
        Assert.Equal((Returning, periodId), (pending.GetProperty("id").GetInt32(), pending.GetProperty("pendingPeriodId").GetInt32()));

        // IT decision validation, ownership and stale-period checks.
        foreach (var invalid in new object[]
        {
            new { decision = "Restore", reason = "Synthetic reason" },
            new { decision = "Reuse", reason = "Synthetic reason" },
            new { decision = "Replace", accountId = CurrentAccount, reason = "Synthetic reason" },
            new { decision = "Replace", reason = " " },
            new { decision = "Replace", reason = new string('x', 501) },
            new { decision = "Reuse", accountId = ForeignAccount, reason = "Synthetic reason" },
            new { decision = "Reuse", accountId = RetiredAccount, reason = "Synthetic reason" }
        })
            await fixture.Decide(periodId, invalid, HttpStatusCode.BadRequest);
        Assert.Equal("urn:dahub:worker:not-rehire", Type(await fixture.Decide(FirstPeriod,
            new { decision = "Replace", reason = "Synthetic reason" }, HttpStatusCode.Conflict)));
        Assert.Equal("urn:dahub:worker:account-in-use", Type(await fixture.Decide(periodId,
            new { decision = "Reuse", accountId = ClaimedAccount, reason = "Synthetic reason" }, HttpStatusCode.Conflict)));
        await fixture.Decide(999, new { decision = "Replace", reason = "Synthetic reason" }, HttpStatusCode.NotFound);
        Assert.Null(fixture.Read(db => db.EmploymentPeriods.Single(x => x.Id == periodId).AccountDecision));

        var decided = await fixture.Decide(periodId, new { decision = "Reuse", accountId = CurrentAccount, reason = "Returning within a year" },
            HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, decided.GetProperty("pendingPeriodId").ValueKind);
        var view = decided.GetProperty("periods")[1];
        Assert.Equal(("Reuse", CurrentAccount, "AppUser:1", "Returning within a year"), (view.GetProperty("accountDecision").GetString(),
            view.GetProperty("accountId").GetInt32(), view.GetProperty("accountDecisionByUPN").GetString(),
            view.GetProperty("accountDecisionReason").GetString()));
        Assert.EndsWith("Z", view.GetProperty("accountDecisionAt").GetString(), StringComparison.Ordinal);
        Assert.Equal(3, decided.GetProperty("accounts").GetArrayLength());
        Assert.Equal(before, fixture.History());
        Assert.Equal(1, fixture.Read(db => db.AuditLog.Count(x => x.ActionType == "RehireAccountDecided" && x.ActorUserId == 1)));
        Assert.Equal("urn:dahub:worker:decided", Type(await fixture.Decide(periodId,
            new { decision = "Replace", reason = "Synthetic reason" }, HttpStatusCode.Conflict)));
        Assert.Empty((await fixture.Json(HttpMethod.Get, "/rehires?search=sreturn", null, HttpStatusCode.OK)).EnumerateArray());
    }

    [Fact]
    public async Task ReplaceLeavesAccountsForProvisioningAndRejectsSupersededPeriods()
    {
        using var fixture = new Fixture(5);
        await fixture.SignIn();
        var before = fixture.History();
        var older = (await fixture.Rehire(Returning, Rehire(), HttpStatusCode.Created)).GetProperty("pendingPeriodId").GetInt32();

        // A later period replaces the earlier rehire before IT decided it.
        fixture.Change(db => db.EmploymentPeriods.Add(new EmploymentPeriod { EmployeeId = Returning, EmploymentType = "Temporary", StartDate = new DateOnly(2027, 3, 1) }));
        var newer = fixture.Read(db => db.EmploymentPeriods.Where(x => x.EmployeeId == Returning).Max(x => x.Id));
        Assert.Equal("urn:dahub:worker:superseded", Type(await fixture.Decide(older,
            new { decision = "Replace", reason = "Synthetic reason" }, HttpStatusCode.Conflict)));

        var decided = await fixture.Decide(newer, new { decision = "Replace", reason = "Former account was compromised" }, HttpStatusCode.OK);
        var view = decided.GetProperty("periods").EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == newer);
        Assert.Equal(("Replace", JsonValueKind.Null), (view.GetProperty("accountDecision").GetString(), view.GetProperty("accountId").ValueKind));
        // The new account comes from provisioning; the current-account cache and every account row stay as they were.
        Assert.Equal("sreturn", fixture.Read(db => db.Employees.Single(x => x.Id == Returning).Username));
        Assert.Equal(before, fixture.History());
    }

    [Theory]
    [InlineData("Offboarded")]
    [InlineData("Disabled")]
    [InlineData("Active")]
    public async Task NoAccountDecisionAfterWorkerLeavesPendingOnboard(string status)
    {
        using var fixture = new Fixture(5);
        await fixture.SignIn();
        var rehired = await fixture.Rehire(Returning, Rehire(), HttpStatusCode.Created);
        var periodId = rehired.GetProperty("pendingPeriodId").GetInt32();

        fixture.Change(db => db.Employees.Single(x => x.Id == Returning).Status = status);

        var history = await fixture.Json(HttpMethod.Get, $"/{Returning}/history", null, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, history.GetProperty("pendingPeriodId").ValueKind);
        var candidates = await fixture.Json(HttpMethod.Get, "/rehires?search=sreturn", null, HttpStatusCode.OK);
        Assert.All(candidates.EnumerateArray(), worker =>
            Assert.Equal(JsonValueKind.Null, worker.GetProperty("pendingPeriodId").ValueKind));
        Assert.Equal("urn:dahub:worker:not-pending-rehire", Type(await fixture.Decide(periodId,
            new { decision = "Reuse", accountId = CurrentAccount, reason = "Synthetic reason" }, HttpStatusCode.Conflict)));
        var period = fixture.Read(db => db.EmploymentPeriods.Single(x => x.Id == periodId));
        Assert.Null(period.AccountDecision);
        Assert.Null(period.AccountId);
        Assert.Equal(0, fixture.Read(db => db.AuditLog.Count(x => x.ActionType == "RehireAccountDecided")));
    }

    [Theory]
    [InlineData("FT")]
    [InlineData("PT")]
    [InlineData("Contractor")]
    [InlineData("Volunteer")]
    [InlineData("Student")]
    [InlineData("Temporary")]
    public async Task EverySupportedWorkerTypeCanStartARehirePeriod(string type)
    {
        using var fixture = new Fixture(1);
        await fixture.SignIn();
        var history = await fixture.Rehire(Returning, Rehire(type: type), HttpStatusCode.Created);
        Assert.Equal(type, history.GetProperty("employmentType").GetString());
        Assert.Equal(type, history.GetProperty("periods")[1].GetProperty("employmentType").GetString());
        Assert.Equal("FT", fixture.Read(db => db.EmploymentPeriods.Single(x => x.Id == FirstPeriod).EmploymentType));
    }
}
