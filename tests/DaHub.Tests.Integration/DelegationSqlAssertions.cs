using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.8 delegation on disposable SQL Server under the restricted runtime login.</summary>
internal static class DelegationSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        Employee Person(string name) => new()
        {
            LegalFirstName = "Synthetic",
            LegalLastName = name,
            Username = "sdeleg" + name.ToLowerInvariant(),
            Email = "sdeleg" + name.ToLowerInvariant() + "@example.test",
            EmploymentType = "FT"
        };
        var manager = Person("Manager");
        var subject = Person("Subject");
        var delegatePerson = Person("Delegate");
        db.Employees.AddRange(manager, subject, delegatePerson);
        await db.SaveChangesAsync();
        var delegateUser = new AppUser { DisplayName = "Synthetic SQL delegate", EmployeeId = delegatePerson.Id };
        db.AppUsers.Add(delegateUser);
        await db.SaveChangesAsync();
        db.AppUserRoles.Add(new AppUserRole { UserId = delegateUser.Id, RoleId = 3, AssignedBy = "system:test" });
        await db.SaveChangesAsync();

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
        var actor = FormattableString.Invariant($"AppUser:{actorId}");
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", csrf.GetProperty("requestToken").GetString());

        // Concurrent overlapping backup assignments for one manager: exactly one is stored.
        var start = DateTime.UtcNow.AddHours(1);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(async offset =>
        {
            using var response = await client.PostAsJsonAsync("/api/delegations", new
            {
                managerEmployeeId = manager.Id,
                delegateUserId = delegateUser.Id,
                startsAt = start.AddMinutes(offset),
                endsAt = start.AddDays(2)
            });
            return response.StatusCode;
        }));
        Assert.Single(outcomes, HttpStatusCode.Created);
        Assert.All(outcomes.Where(x => x != HttpStatusCode.Created), x => Assert.Equal(HttpStatusCode.Conflict, x));
        var stored = await db.ApprovalDelegations.AsNoTracking().SingleAsync(x => x.ManagerEmployeeId == manager.Id);
        Assert.Equal((delegateUser.Id, actor), (stored.DelegateUserId, stored.AssignedByUPN));
        Assert.Equal(1, await db.AuditLog.CountAsync(x => x.ActionType == "ApprovalDelegateAssigned" && x.ActorUserId == actorId
            && x.NewValueJson!.Contains($"\"DelegationId\":{stored.Id},")));

        // SQL Server datetime2 returns timestamps without a kind. The API requires an explicit offset.
        var adjacentStart = DateTime.SpecifyKind(stored.EndsAt, DateTimeKind.Utc);
        using (var adjacent = await client.PostAsJsonAsync("/api/delegations", new
        {
            managerEmployeeId = manager.Id,
            delegateUserId = delegateUser.Id,
            startsAt = adjacentStart,
            endsAt = adjacentStart.AddDays(1)
        }))
            Assert.Equal(HttpStatusCode.Created, adjacent.StatusCode);
        // Times read back from SQL Server serialize as UTC so the browser can show Honolulu time.
        var list = await client.GetFromJsonAsync<JsonElement>($"/api/delegations?managerId={manager.Id}");
        Assert.All(list.GetProperty("delegations").EnumerateArray(), row =>
        {
            Assert.EndsWith("Z", row.GetProperty("startsAt").GetString(), StringComparison.Ordinal);
            Assert.EndsWith("Z", row.GetProperty("endsAt").GetString(), StringComparison.Ordinal);
        });
        var resolver = new DelegationResolver(db);
        Assert.Equal(new ApproverResolution(true, "Delegate", stored.Id, null),
            await resolver.ResolveAsync(delegateUser.Id, manager.Id, subject.Id, stored.StartsAt, default));
        Assert.Equal("not-assigned", (await resolver.ResolveAsync(delegateUser.Id, manager.Id, subject.Id, stored.StartsAt.AddTicks(-1), default)).Reason);
        Assert.Equal("self-approval", (await resolver.ResolveAsync(delegateUser.Id, manager.Id, delegatePerson.Id, stored.StartsAt, default)).Reason);

        // Concurrent revocations: one succeeds, the rest conflict, and revoked delegations no longer resolve.
        var revocations = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            using var response = await client.PostAsync($"/api/delegations/{stored.Id}/revoke", null);
            return response.StatusCode;
        }));
        Assert.Single(revocations, HttpStatusCode.OK);
        Assert.All(revocations.Where(x => x != HttpStatusCode.OK), x => Assert.Equal(HttpStatusCode.Conflict, x));
        var revoked = await db.ApprovalDelegations.AsNoTracking().SingleAsync(x => x.Id == stored.Id);
        Assert.Equal(actor, revoked.RevokedByUPN);
        Assert.NotNull(revoked.RevokedAt);
        Assert.Equal(1, await db.AuditLog.CountAsync(x => x.ActionType == "ApprovalDelegateRevoked"
            && x.NewValueJson!.Contains($"\"DelegationId\":{stored.Id},")));
        Assert.Null(await resolver.CurrentAsync(manager.Id, stored.StartsAt, default));
    }
}
