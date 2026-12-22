using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.8 dated approval delegation: assignment, revocation and decision-time resolution.</summary>
public sealed class DelegationTests
{
    // Employees: two managers, a request subject and the delegate's own record.
    private const int ManagerA = 200, ManagerB = 201, Subject = 202, DelegateEmployee = 203;
    // App users besides the signed-in actor (1).
    private const int Delegate = 2, ItUser = 3, Inactive = 4, SubjectUser = 5, ManagerAUser = 7;

    private static void Seed(DaHubDbContext database, int role, int? actorEmployee)
    {
        database.Database.EnsureCreated();
        foreach (var (id, name) in new[] { (ManagerA, "Alpha"), (ManagerB, "Bravo"), (Subject, "Subject"), (DelegateEmployee, "Delegate") })
            database.Employees.Add(new Employee
            {
                Id = id,
                LegalFirstName = "Synthetic",
                LegalLastName = name,
                Username = "s" + name.ToLowerInvariant(),
                Email = "s" + name.ToLowerInvariant() + "@example.test",
                EmploymentType = "FT"
            });
        database.AppUsers.AddRange(
            new AppUser { Id = 1, DisplayName = "Synthetic actor", EmployeeId = actorEmployee },
            new AppUser { Id = Delegate, DisplayName = "Synthetic delegate", EmployeeId = DelegateEmployee },
            new AppUser { Id = ItUser, DisplayName = "Synthetic technician" },
            new AppUser { Id = Inactive, DisplayName = "Synthetic former manager", IsActive = false },
            new AppUser { Id = SubjectUser, DisplayName = "Synthetic subject", EmployeeId = Subject });
        if (actorEmployee != ManagerA)
            database.AppUsers.Add(new AppUser { Id = ManagerAUser, DisplayName = "Synthetic alpha", EmployeeId = ManagerA });
        database.AppExternalIdentities.Add(new AppExternalIdentity
        {
            Id = 1,
            AppUserId = 1,
            ProviderKey = "Okta",
            Issuer = "https://synthetic.okta.com",
            Subject = "seed-subject",
            LinkMethod = "Bootstrap"
        });
        database.AppUserRoles.AddRange(
            new AppUserRole { UserId = 1, RoleId = role, AssignedBy = "system:test" },
            new AppUserRole { UserId = Delegate, RoleId = 3, AssignedBy = "system:test" },
            new AppUserRole { UserId = ItUser, RoleId = 2, AssignedBy = "system:test" },
            new AppUserRole { UserId = Inactive, RoleId = 3, AssignedBy = "system:test" },
            new AppUserRole { UserId = SubjectUser, RoleId = 3, AssignedBy = "system:test" });
        if (actorEmployee != ManagerA)
            database.AppUserRoles.Add(new AppUserRole { UserId = ManagerAUser, RoleId = 3, AssignedBy = "system:test" });
    }

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        public HttpClient Client { get; }

        public Fixture(int role, int? actorEmployee = null)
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
            Change(database => Seed(database, role, actorEmployee));
        }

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

        public async Task SignIn() { using var login = await Client.GetAsync("/test/seed-login"); }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string route, object? body = null, bool csrf = true)
        {
            using var request = new HttpRequestMessage(method, "/api/delegations" + route);
            if (body is not null)
                request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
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

        public async Task<HttpStatusCode> Status(HttpMethod method, string route, object? body = null, bool csrf = true)
        {
            using var response = await Send(method, route, body, csrf);
            return response.StatusCode;
        }

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
        }
    }

    private static object Assign(int delegateUser, DateTime startsAt, DateTime endsAt, int? manager = null) =>
        new { managerEmployeeId = manager, delegateUserId = delegateUser, startsAt, endsAt };

    private static DateTime Now => DateTime.UtcNow;

    [Fact]
    public async Task OnlyTheManagerOrHrAdminMayManageADelegation()
    {
        using (var anonymous = new Fixture(5))
            Assert.Equal(HttpStatusCode.Unauthorized, await anonymous.Status(HttpMethod.Get, $"?managerId={ManagerA}"));

        // IT, Executive and Compliance hold neither delegation permission.
        foreach (var role in new[] { 2, 4, 6 })
        {
            using var fixture = new Fixture(role, ManagerA);
            await fixture.SignIn();
            Assert.Equal(HttpStatusCode.Forbidden, await fixture.Status(HttpMethod.Get, ""));
            Assert.Equal(HttpStatusCode.Forbidden, await fixture.Status(HttpMethod.Get, $"?managerId={ManagerA}"));
            Assert.Equal(HttpStatusCode.Forbidden, await fixture.Status(HttpMethod.Get, $"/delegates?managerId={ManagerA}"));
            Assert.Equal(HttpStatusCode.Forbidden, await fixture.Status(HttpMethod.Post, "",
                Assign(Delegate, Now.AddHours(1), Now.AddDays(1), ManagerA)));
            Assert.Equal(0, fixture.Read(db => db.ApprovalDelegations.Count()));
        }

        // A manager cannot see or change another manager's delegations, nor search managers.
        using var manager = new Fixture(3, ManagerA);
        await manager.SignIn();
        Assert.Equal(HttpStatusCode.Forbidden, await manager.Status(HttpMethod.Get, $"?managerId={ManagerB}"));
        Assert.Equal(HttpStatusCode.Forbidden, await manager.Status(HttpMethod.Post, "",
            Assign(Delegate, Now.AddHours(1), Now.AddDays(1), ManagerB)));
        Assert.Equal(HttpStatusCode.Forbidden, await manager.Status(HttpMethod.Get, "/managers"));
        manager.Change(db => db.ApprovalDelegations.Add(new ApprovalDelegation
        {
            Id = 50,
            ManagerEmployeeId = ManagerB,
            DelegateUserId = Delegate,
            AssignedByUPN = "AppUser:9",
            StartsAt = Now.AddHours(1),
            EndsAt = Now.AddDays(1)
        }));
        Assert.Equal(HttpStatusCode.Forbidden, await manager.Status(HttpMethod.Post, "/50/revoke"));
        Assert.Null(manager.Read(db => db.ApprovalDelegations.Single(x => x.Id == 50).RevokedAt));
        Assert.Equal(HttpStatusCode.NotFound, await manager.Status(HttpMethod.Post, "/999/revoke"));
        Assert.Equal(HttpStatusCode.BadRequest, await manager.Status(HttpMethod.Post, "",
            Assign(Delegate, Now.AddHours(1), Now.AddDays(1)), csrf: false));

        // A manager whose account is not linked to an employee record has nothing to delegate.
        using var unlinked = new Fixture(3);
        await unlinked.SignIn();
        Assert.Equal(HttpStatusCode.Forbidden, await unlinked.Status(HttpMethod.Get, ""));

        // HR must name the manager; an unknown manager is not found.
        using var hr = new Fixture(1);
        await hr.SignIn();
        Assert.Equal(HttpStatusCode.BadRequest, await hr.Status(HttpMethod.Get, ""));
        Assert.Equal(HttpStatusCode.NotFound, await hr.Status(HttpMethod.Get, "?managerId=999"));
    }

    [Fact]
    public async Task ManagerAssignsListsAndRevokesOwnDelegationWithAudit()
    {
        using var fixture = new Fixture(3, ManagerA);
        await fixture.SignIn();
        var empty = await fixture.Json(HttpMethod.Get, "", null, HttpStatusCode.OK);
        Assert.Equal(ManagerA, empty.GetProperty("managerEmployeeId").GetInt32());
        Assert.Equal("Synthetic Alpha", empty.GetProperty("managerName").GetString());
        Assert.Empty(empty.GetProperty("delegations").EnumerateArray());

        var delegates = await fixture.Json(HttpMethod.Get, "/delegates", null, HttpStatusCode.OK);
        Assert.Equal([Delegate, SubjectUser], delegates.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).Order());
        var searched = await fixture.Json(HttpMethod.Get, "/delegates?search=subject", null, HttpStatusCode.OK);
        Assert.Equal(SubjectUser, Assert.Single(searched.EnumerateArray()).GetProperty("id").GetInt32());

        var start = Now.AddHours(1);
        var end = start.AddDays(3);
        var created = await fixture.Json(HttpMethod.Post, "", Assign(Delegate, start, end), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt32();
        var stored = fixture.Read(db => db.ApprovalDelegations.Single(x => x.Id == id));
        Assert.Equal((ManagerA, Delegate, "AppUser:1"), (stored.ManagerEmployeeId, stored.DelegateUserId, stored.AssignedByUPN));
        Assert.Equal((start, end), (stored.StartsAt, stored.EndsAt));
        var assigned = fixture.Read(db => db.AuditLog.Single(x => x.ActionType == "ApprovalDelegateAssigned"));
        Assert.Equal((1, "AppUser:1"), (assigned.ActorUserId, assigned.ActorUPN));
        var detail = JsonSerializer.Deserialize<JsonElement>(assigned.NewValueJson!);
        Assert.Equal((id, ManagerA, Delegate), (detail.GetProperty("DelegationId").GetInt32(),
            detail.GetProperty("ManagerEmployeeId").GetInt32(), detail.GetProperty("DelegateUserId").GetInt32()));

        // Overlapping windows conflict; a window starting exactly at the previous end does not.
        using (var overlap = await fixture.Send(HttpMethod.Post, "", Assign(SubjectUser, start.AddDays(1), end.AddDays(1))))
        {
            Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
            Assert.Contains("urn:dahub:delegation:overlap", await overlap.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.Conflict, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, start.AddMinutes(-30), start.AddMinutes(1))));
        var next = (await fixture.Json(HttpMethod.Post, "", Assign(SubjectUser, end, end.AddDays(1)), HttpStatusCode.Created))
            .GetProperty("id").GetInt32();

        var list = await fixture.Json(HttpMethod.Get, "", null, HttpStatusCode.OK);
        var rows = list.GetProperty("delegations").EnumerateArray().ToArray();
        Assert.Equal([next, id], rows.Select(x => x.GetProperty("id").GetInt32()));
        Assert.All(rows, x => Assert.Equal("Scheduled", x.GetProperty("status").GetString()));
        Assert.Equal("Synthetic delegate", rows[1].GetProperty("delegateName").GetString());

        // Revocation keeps the row as history, records who revoked it and frees the window.
        var revoked = await fixture.Json(HttpMethod.Post, $"/{id}/revoke", null, HttpStatusCode.OK);
        Assert.Equal(id, revoked.GetProperty("id").GetInt32());
        stored = fixture.Read(db => db.ApprovalDelegations.Single(x => x.Id == id));
        Assert.Equal("AppUser:1", stored.RevokedByUPN);
        Assert.NotNull(stored.RevokedAt);
        var audit = fixture.Read(db => db.AuditLog.Single(x => x.ActionType == "ApprovalDelegateRevoked"));
        Assert.Equal(id, JsonSerializer.Deserialize<JsonElement>(audit.NewValueJson!).GetProperty("DelegationId").GetInt32());
        using (var again = await fixture.Send(HttpMethod.Post, $"/{id}/revoke"))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Contains("urn:dahub:delegation:revoked", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        list = await fixture.Json(HttpMethod.Get, $"?managerId={ManagerA}", null, HttpStatusCode.OK);
        Assert.Equal("Revoked", list.GetProperty("delegations").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == id).GetProperty("status").GetString());
        await fixture.Json(HttpMethod.Post, "", Assign(Delegate, start, end), HttpStatusCode.Created);

        // An ended delegation cannot be revoked; statuses reflect the clock.
        fixture.Change(db => db.ApprovalDelegations.AddRange(
            new ApprovalDelegation
            {
                Id = 60,
                ManagerEmployeeId = ManagerA,
                DelegateUserId = Delegate,
                AssignedByUPN = "AppUser:1",
                StartsAt = Now.AddDays(-3),
                EndsAt = Now.AddDays(-2)
            },
            new ApprovalDelegation
            {
                Id = 61,
                ManagerEmployeeId = ManagerA,
                DelegateUserId = Delegate,
                AssignedByUPN = "AppUser:1",
                StartsAt = Now.AddMinutes(-10),
                EndsAt = Now.AddMinutes(30)
            }));
        using (var expired = await fixture.Send(HttpMethod.Post, "/60/revoke"))
        {
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
            Assert.Contains("urn:dahub:delegation:expired", await expired.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        list = await fixture.Json(HttpMethod.Get, "", null, HttpStatusCode.OK);
        string StatusOf(int row) => list.GetProperty("delegations").EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == row).GetProperty("status").GetString()!;
        Assert.Equal(("Expired", "Active"), (StatusOf(60), StatusOf(61)));
    }

    [Fact]
    public async Task HrAssignsBackupsAndInvalidDelegatesOrWindowsAreRejected()
    {
        using var fixture = new Fixture(1);
        await fixture.SignIn();
        var managers = await fixture.Json(HttpMethod.Get, "/managers?search=alpha", null, HttpStatusCode.OK);
        Assert.Equal(ManagerA, Assert.Single(managers.EnumerateArray()).GetProperty("id").GetInt32());
        Assert.Equal(4, (await fixture.Json(HttpMethod.Get, "/managers", null, HttpStatusCode.OK)).GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Get, "/managers?search=" + new string('a', 101)));

        // Only active approvers other than the manager are offered or accepted.
        var offered = await fixture.Json(HttpMethod.Get, $"/delegates?managerId={ManagerA}", null, HttpStatusCode.OK);
        Assert.Equal([Delegate, SubjectUser], offered.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).Order());
        var start = Now.AddHours(1);
        foreach (var invalid in new[] { ItUser, Inactive, ManagerAUser, 99 })
            Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", Assign(invalid, start, start.AddDays(1), ManagerA)));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, start, start, ManagerA)));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, start, start.AddHours(-1), ManagerA)));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, Now.AddHours(-1), start, ManagerA)));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, Now.AddMinutes(-2), Now, ManagerA)));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "",
            $$"""{"managerEmployeeId":{{ManagerA}},"delegateUserId":{{Delegate}},"startsAt":"2099-01-01T00:00:00","endsAt":"2099-01-02T00:00:00"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, await fixture.Status(HttpMethod.Post, "", "null"));
        Assert.Equal(HttpStatusCode.NotFound, await fixture.Status(HttpMethod.Post, "", Assign(Delegate, start, start.AddDays(1), 999)));
        Assert.Equal(0, fixture.Read(db => db.ApprovalDelegations.Count()));

        // A start entered as "now" is accepted within the skew tolerance; offsets are normalized to UTC.
        var backup = await fixture.Json(HttpMethod.Post, "", new
        {
            managerEmployeeId = ManagerB,
            delegateUserId = Delegate,
            startsAt = new DateTimeOffset(Now.AddMinutes(-1)).ToOffset(TimeSpan.FromHours(-10)),
            endsAt = new DateTimeOffset(Now.AddDays(2)).ToOffset(TimeSpan.FromHours(-10))
        }, HttpStatusCode.Created);
        var stored = fixture.Read(db => db.ApprovalDelegations.Single(x => x.Id == backup.GetProperty("id").GetInt32()));
        Assert.Equal((ManagerB, "AppUser:1"), (stored.ManagerEmployeeId, stored.AssignedByUPN));
        Assert.InRange(stored.EndsAt - Now, TimeSpan.FromDays(2) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(2));
        var row = Assert.Single((await fixture.Json(HttpMethod.Get, $"?managerId={ManagerB}", null, HttpStatusCode.OK))
            .GetProperty("delegations").EnumerateArray());
        Assert.Equal("Active", row.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, await fixture.Status(HttpMethod.Post, $"/{stored.Id}/revoke"));
    }

    private static DaHubDbContext Database()
    {
        var database = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        Seed(database, 3, ManagerA);
        database.SaveChanges();
        return database;
    }

    [Fact]
    public async Task ResolverHonorsHalfOpenWindowsRevocationAndCurrentEligibility()
    {
        await using var database = Database();
        var resolver = new DelegationResolver(database);
        var start = new DateTime(2030, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(2);
        database.ApprovalDelegations.Add(new ApprovalDelegation
        {
            Id = 10,
            ManagerEmployeeId = ManagerA,
            DelegateUserId = Delegate,
            AssignedByUPN = "AppUser:1",
            StartsAt = start,
            EndsAt = end
        });
        await database.SaveChangesAsync();

        Assert.Null(await resolver.CurrentAsync(ManagerA, start.AddTicks(-1), default));
        Assert.Equal(((int, int)?)(10, Delegate), await resolver.CurrentAsync(ManagerA, start, default));
        Assert.Equal(((int, int)?)(10, Delegate), await resolver.CurrentAsync(ManagerA, end.AddTicks(-1), default));
        Assert.Null(await resolver.CurrentAsync(ManagerA, end, default));
        Assert.Null(await resolver.CurrentAsync(ManagerB, start, default));

        // Losing approvals.action or being deactivated ends delegate authority without touching the delegation.
        var role = await database.AppUserRoles.SingleAsync(x => x.UserId == Delegate);
        database.AppUserRoles.Remove(role);
        await database.SaveChangesAsync();
        Assert.Null(await resolver.CurrentAsync(ManagerA, start, default));
        database.AppUserRoles.Add(new AppUserRole { UserId = Delegate, RoleId = 3, AssignedBy = "system:test" });
        var user = await database.AppUsers.SingleAsync(x => x.Id == Delegate);
        user.IsActive = false;
        await database.SaveChangesAsync();
        Assert.Null(await resolver.CurrentAsync(ManagerA, start, default));
        user.IsActive = true;
        await database.SaveChangesAsync();
        Assert.NotNull(await resolver.CurrentAsync(ManagerA, start, default));

        // A delegate later linked to the manager's own record is not a separate approver.
        user.EmployeeId = ManagerA;
        await database.SaveChangesAsync();
        Assert.Null(await resolver.CurrentAsync(ManagerA, start, default));
        user.EmployeeId = DelegateEmployee;

        var delegation = await database.ApprovalDelegations.SingleAsync();
        delegation.RevokedAt = start.AddHours(1);
        await database.SaveChangesAsync();
        Assert.Null(await resolver.CurrentAsync(ManagerA, start, default));
    }

    [Fact]
    public async Task ResolverReportsTheActualDeciderAndRejectsSelfApprovalAndStaleLinks()
    {
        await using var database = Database();
        var resolver = new DelegationResolver(database);
        var start = new DateTime(2030, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        database.ApprovalDelegations.AddRange(
            new ApprovalDelegation
            {
                Id = 10,
                ManagerEmployeeId = ManagerA,
                DelegateUserId = Delegate,
                AssignedByUPN = "AppUser:1",
                StartsAt = start,
                EndsAt = start.AddDays(1)
            },
            new ApprovalDelegation
            {
                Id = 11,
                ManagerEmployeeId = ManagerA,
                DelegateUserId = SubjectUser,
                AssignedByUPN = "AppUser:1",
                StartsAt = start.AddDays(1),
                EndsAt = start.AddDays(2)
            });
        await database.SaveChangesAsync();
        var during = start.AddHours(1);

        Assert.Equal(new ApproverResolution(true, "Manager", null, null), await resolver.ResolveAsync(1, ManagerA, Subject, during, default));
        Assert.Equal(new ApproverResolution(true, "Delegate", 10, null), await resolver.ResolveAsync(Delegate, ManagerA, Subject, during, default));
        Assert.Equal("not-assigned", (await resolver.ResolveAsync(Delegate, ManagerA, Subject, start.AddDays(1), default)).Reason);
        Assert.Equal("not-assigned", (await resolver.ResolveAsync(Delegate, ManagerB, Subject, during, default)).Reason);
        Assert.Equal("not-assigned", (await resolver.ResolveAsync(SubjectUser, ManagerA, DelegateEmployee, during, default)).Reason);
        Assert.Equal("ineligible", (await resolver.ResolveAsync(ItUser, ManagerA, Subject, during, default)).Reason);
        Assert.Equal("ineligible", (await resolver.ResolveAsync(Inactive, ManagerA, Subject, during, default)).Reason);
        Assert.Equal("ineligible", (await resolver.ResolveAsync(99, ManagerA, Subject, during, default)).Reason);

        // The request subject cannot decide their own request, even while holding a valid delegation.
        Assert.Equal("self-approval", (await resolver.ResolveAsync(SubjectUser, ManagerA, Subject, start.AddDays(1), default)).Reason);
        Assert.Equal("self-approval", (await resolver.ResolveAsync(1, ManagerA, ManagerA, during, default)).Reason);
        Assert.Equal(new ApproverResolution(true, "Delegate", 11, null),
            await resolver.ResolveAsync(SubjectUser, ManagerA, DelegateEmployee, start.AddDays(1), default));

        // Resolution reads only; it never changes delegations, deadlines or any other row.
        Assert.DoesNotContain(database.ChangeTracker.Entries(), x => x.State != EntityState.Unchanged);
    }
}
