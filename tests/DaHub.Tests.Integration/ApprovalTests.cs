using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Jobs;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 3.2 approval routing, decisions, reminders and escalation with synthetic people.</summary>
public sealed class ApprovalTests
{
    private static readonly DateTime Start = new(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc);
    // Reporting line: Manager -> Director -> Chief (top of organization). Peer has no app user.
    private const int Manager = 10, Director = 20, Chief = 30, Peer = 40, DelegateEmployee = 50;
    // App users: HR (1), the managers' own accounts, a delegate, IT and a spare approver.
    private const int Hr = 1, ManagerUser = 2, DirectorUser = 3, ChiefUser = 4, DelegateUser = 5, ItUser = 6, SpareUser = 7;

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        public Clock Time { get; } = new();
        public HttpClient Client { get; }

        public Fixture(bool fallback = true)
        {
            var name = Guid.NewGuid().ToString();
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Onboarding:EmailDomain", "example.test");
                if (fallback)
                {
                    builder.UseSetting("Notifications:ApprovalFallback:HR:Email", "hr-alerts@example.test");
                    builder.UseSetting("Notifications:ApprovalFallback:IT:Teams", "IT");
                }
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<DaHubDbContext>>();
                    services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<DaHubDbContext>>();
                    services.AddDbContext<DaHubDbContext>(options => options.UseInMemoryDatabase(name)
                        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                    services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
                });
            });
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Change(Seed);
        }

        private static void Seed(DaHubDbContext database)
        {
            database.Database.EnsureCreated();
            database.Employees.AddRange(
                Person(Chief, "Chief", null), Person(Director, "Director", Chief), Person(Manager, "Manager", Director),
                Person(Peer, "Peer", Director), Person(DelegateEmployee, "Delegate", Director));
            database.AppUsers.AddRange(
                new AppUser { Id = Hr, DisplayName = "Synthetic HR" },
                new AppUser { Id = ManagerUser, DisplayName = "Synthetic manager", EmployeeId = Manager },
                new AppUser { Id = DirectorUser, DisplayName = "Synthetic director", EmployeeId = Director },
                new AppUser { Id = ChiefUser, DisplayName = "Synthetic chief", EmployeeId = Chief, UPN = "chief.upn@example.test" },
                new AppUser { Id = DelegateUser, DisplayName = "Synthetic delegate", EmployeeId = DelegateEmployee },
                new AppUser { Id = ItUser, DisplayName = "Synthetic technician" },
                new AppUser { Id = SpareUser, DisplayName = "Synthetic spare approver" });
            database.AppExternalIdentities.Add(new AppExternalIdentity
            {
                Id = 1,
                AppUserId = Hr,
                ProviderKey = "Okta",
                Issuer = "https://synthetic.okta.com",
                Subject = "seed-subject",
                LinkMethod = "Bootstrap"
            });
            database.AppUserRoles.AddRange(
                Role(Hr, 1), Role(ManagerUser, 3), Role(DirectorUser, 3), Role(ChiefUser, 3), Role(DelegateUser, 3),
                Role(ItUser, 2), Role(SpareUser, 3));
            database.Departments.Add(new Department { Id = 1, Name = "Synthetic medical", OUPath = "OU=Medical,DC=example,DC=test" });
            database.Locations.Add(new Location { Id = 1, SiteCode = "SYN-1", Name = "Synthetic clinic" });
            database.JobTitles.Add(new JobTitle { Id = 1, Title = "Synthetic nurse" });
            database.AccessTemplates.Add(new AccessTemplate { Id = 1, Name = "All staff", M365LicenseSku = "O365_BUSINESS_ESSENTIALS", CreatedByUPN = "system:test" });
            database.AccessTemplateGroups.Add(new AccessTemplateGroup
            {
                Id = 1,
                TemplateId = 1,
                GroupType = "AD_Security",
                GroupName = "Synthetic staff",
                GroupIdentifier = "CN=Staff,DC=example,DC=test",
                IsRequired = true
            });
        }

        private static Employee Person(int id, string name, int? manager) => new()
        {
            Id = id,
            LegalFirstName = "Synthetic",
            LegalLastName = name,
            Username = "s" + name.ToLowerInvariant(),
            Email = "s" + name.ToLowerInvariant() + "@example.test",
            EmploymentType = "FT",
            Status = "Active",
            ManagerId = manager
        };

        private static AppUserRole Role(int user, int role) => new() { UserId = user, RoleId = role, AssignedBy = "system:test" };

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

        /// <summary>Signs in as an app user by moving the synthetic identity link to them.</summary>
        public async Task As(int user)
        {
            Change(database => database.AppExternalIdentities.Single().AppUserId = user);
            using var login = await Client.GetAsync("/test/seed-login");
        }

        public async Task<HttpResponseMessage> Post(string route, object? body, bool csrf = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route);
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            if (csrf)
            {
                var token = await Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
                request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
            }
            return await Client.SendAsync(request);
        }

        public async Task<HttpStatusCode> Decide(int approval, string decision = "Approved", string? comments = null)
        {
            using var response = await Post($"/api/approvals/{approval}/decision", new { decision, comments });
            // A permission-policy refusal never reaches the endpoint, so only its own answers carry no-store.
            if (response.StatusCode != HttpStatusCode.Forbidden)
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return response.StatusCode;
        }

        public async Task<JsonElement[]> Pending()
        {
            using var response = await Client.GetAsync("/api/approvals");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()];
        }

        /// <summary>HR submits a new hire through the wizard endpoint; returns the request ID.</summary>
        public async Task<int> Submit(int? manager = Manager, string first = "Jane")
        {
            await As(Hr);
            using var response = await Post("/api/onboarding/requests", new
            {
                legalFirstName = first,
                legalLastName = "Doe",
                employmentType = "Contractor",
                startDate = "2027-01-11",
                endAt = "2027-06-30T17:00:00-10:00",
                managerId = manager,
                noManager = manager is null,
                departments = new[] { new { id = 1, isPrimary = true } },
                locations = new[] { new { id = 1, isPrimary = true } },
                jobTitles = new[] { new { id = 1, isPrimary = true } },
                reviewedTemplates = new[] { new { id = 1, version = 1 } }
            });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Created, text);
            return JsonSerializer.Deserialize<JsonElement>(text).GetProperty("requestId").GetInt32();
        }

        public RequestApproval Current(int request) => Read(db => db.RequestApprovals.AsNoTracking()
            .Single(x => x.RequestId == request && x.SupersededAt == null));

        /// <summary>Runs the queued reminder or escalation job for an approval as the worker would.</summary>
        public async Task<JobResult> Run(string jobType, int approval)
        {
            using var scope = factory.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<DaHubDbContext>();
            var job = database.BackgroundJobs.AsNoTracking().AsEnumerable().Single(x => x.JobType == jobType
                && JsonSerializer.Deserialize<ApprovalJobPayload>(x.Payload!)!.ApprovalId == approval);
            return await RunJob(job);
        }

        public async Task<JobResult> RunJob(BackgroundJob job)
        {
            using var scope = factory.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<DaHubDbContext>();
            var router = scope.ServiceProvider.GetRequiredService<ApprovalRouter>();
            IJobHandler handler = job.JobType == "ApprovalReminder"
                ? new ApprovalReminderHandler(database, router, Time)
                : new ApprovalEscalationHandler(database, router, Time);
            return await handler.ExecuteAsync(job, default);
        }

        public (string Channel, string Recipient, string Type)[] Notices(int request) => Read(db => db.BackgroundJobs
            .AsNoTracking().Where(x => x.JobType == "NotificationRetry" && x.RequestId == request).OrderBy(x => x.Id).ToList()
            .Select(x => JsonSerializer.Deserialize<JsonElement>(x.Payload!))
            .Select(x => (x.GetProperty("Channel").GetString()!, x.GetProperty("Recipient").GetString()!,
                x.GetProperty("NotificationType").GetString()!)).ToArray());

        public string[] Audits(int request) => Read(db => db.AuditLog.AsNoTracking().Where(x => x.RequestId == request)
            .OrderBy(x => x.Id).Select(x => x.ActionType).ToArray());

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
        }
    }

    private static readonly (string, string, string)[] HrAndIt =
        [("Email", "hr-alerts@example.test", "ApprovalFallback"), ("Teams", "IT", "ApprovalFallback")];

    [Fact]
    public async Task SubmissionRoutesRevisionOneToTheDirectManagerWithOrdinaryDeadlines()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();

        var approval = fixture.Current(request);
        Assert.Equal((1, Manager, ManagerUser, "Manager", 0, (int?)null, (int?)null, "smanager@example.test"),
            (approval.Revision, approval.OriginalManagerEmployeeId, approval.ApproverUserId, approval.ApproverRole,
             approval.EscalationLevel, approval.DelegationId, approval.DelegatedFromId, approval.ApproverUPN));
        Assert.Equal((Start, Start.AddHours(48), Start.AddHours(72)), (approval.RoutedAt, approval.ReminderAt, approval.ExpiresAt));
        Assert.Null(approval.Decision);
        var jobs = fixture.Read(db => db.BackgroundJobs.AsNoTracking().Where(x => x.JobType != "NotificationRetry")
            .OrderBy(x => x.Id).ToList());
        Assert.Equal([("ApprovalReminder", Start.AddHours(48)), ("ApprovalEscalation", Start.AddHours(72))],
            jobs.Select(x => (x.JobType, x.ScheduledAt)));
        Assert.All(jobs, x => Assert.Equal(new ApprovalJobPayload(approval.Id, request, 1),
            JsonSerializer.Deserialize<ApprovalJobPayload>(x.Payload!)));
        Assert.Equal([("Email", "smanager@example.test", "ApprovalRequested")], fixture.Notices(request));
        Assert.Contains("ApprovalRouted", fixture.Audits(request));
        // Routing is never approval.
        Assert.Equal(("Submitted", "Pending"), fixture.Read(db => db.Requests.Where(x => x.Id == request)
            .Select(x => new { x.Status, x.ApprovalStatus }).AsEnumerable().Select(x => (x.Status, x.ApprovalStatus)).Single()));
    }

    [Fact]
    public async Task UrgentRequestsUseFourAndEightHourDeadlines()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit(manager: null);
        fixture.Change(db =>
        {
            var row = db.Requests.Single(x => x.Id == request);
            row.IsUrgent = true;
        });
        fixture.Time.Now = Start.AddMinutes(30);
        fixture.Change(db =>
        {
            var router = new ApprovalRouter(db, new DelegationResolver(db), new ApprovalFallback([]));
            router.RouteAsync(db.Requests.Single(x => x.Id == request), Manager, null, fixture.Time.Now, ApprovalActor.Worker, default)
                .GetAwaiter().GetResult();
        });
        var approval = fixture.Current(request);
        Assert.Equal((fixture.Time.Now.AddHours(4), fixture.Time.Now.AddHours(8)), (approval.ReminderAt, approval.ExpiresAt));
        Assert.Equal((new TimeSpan(4, 0, 0), new TimeSpan(8, 0, 0)), ApprovalTiming.For(true));
        Assert.Equal((new TimeSpan(48, 0, 0), new TimeSpan(72, 0, 0)), ApprovalTiming.For(false));
    }

    [Fact]
    public async Task AnEligibleDelegateInForceReceivesTheLevelAndTheManagerMayStillDecide()
    {
        using var fixture = new Fixture();
        fixture.Change(db => db.ApprovalDelegations.Add(new ApprovalDelegation
        {
            Id = 1,
            ManagerEmployeeId = Manager,
            DelegateUserId = DelegateUser,
            AssignedByUPN = "AppUser:2",
            StartsAt = Start.AddDays(-1),
            EndsAt = Start.AddDays(7),
            CreatedAt = Start.AddDays(-1)
        }));
        var request = await fixture.Submit();
        var approval = fixture.Current(request);
        Assert.Equal((Manager, DelegateUser, "Delegate", (int?)1, "sdelegate@example.test"),
            (approval.OriginalManagerEmployeeId, approval.ApproverUserId, approval.ApproverRole, approval.DelegationId, approval.ApproverUPN));

        await fixture.As(DelegateUser);
        var listed = Assert.Single(await fixture.Pending());
        Assert.Equal("Delegate", listed.GetProperty("actingAs").GetString());
        await fixture.As(ManagerUser);
        Assert.Equal("Manager", Assert.Single(await fixture.Pending()).GetProperty("actingAs").GetString());
        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(approval.Id, comments: "  Looks right  "));
        var decided = fixture.Read(db => db.RequestApprovals.AsNoTracking().Single(x => x.Id == approval.Id));
        Assert.Equal(("Approved", (int?)ManagerUser, "AppUser:2", "Looks right", (DateTime?)Start),
            (decided.Decision, decided.ActedByUserId, decided.ActedByUPN, decided.Comments, decided.DecidedAt));
    }

    [Fact]
    public async Task ApprovalRecordsTheDeciderAndMakesTheRequestedEndTimeTheApprovedEnd()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request);
        await fixture.As(ManagerUser);
        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(approval.Id));

        var (status, approvalStatus, periodId) = fixture.Read(db => db.Requests.Where(x => x.Id == request)
            .Select(x => new { x.Status, x.ApprovalStatus, x.EmploymentPeriodId }).AsEnumerable()
            .Select(x => (x.Status, x.ApprovalStatus, x.EmploymentPeriodId)).Single());
        Assert.Equal(("Approved", "Approved"), (status, approvalStatus));
        var period = fixture.Read(db => db.EmploymentPeriods.AsNoTracking().Single(x => x.Id == periodId));
        var end = new DateTime(2027, 7, 1, 3, 0, 0, DateTimeKind.Utc);
        Assert.Equal(((DateTime?)end, (DateTime?)end, "AppUser:2", (DateTime?)Start),
            (period.EndAt, period.ApprovedEndAt, period.EndApprovedByUPN, period.EndApprovedAt));
        var audit = fixture.Read(db => db.AuditLog.AsNoTracking().Single(x => x.RequestId == request && x.ActionType == "RequestApproved"));
        Assert.Equal(((int?)ManagerUser, "AppUser:2"), (audit.ActorUserId, audit.ActorUPN));
        Assert.Contains("\"ActingAs\":\"Manager\"", audit.NewValueJson, StringComparison.Ordinal);
        Assert.Empty(await fixture.Pending());
        // A second decision on the same assignment is refused.
        Assert.Equal(HttpStatusCode.Conflict, await fixture.Decide(approval.Id, "Rejected"));
    }

    [Fact]
    public async Task RejectionBeforeExecutionRejectsAndAfterExecutionRequiresManualResolution()
    {
        using var fixture = new Fixture();
        var first = await fixture.Submit();
        var second = await fixture.Submit(first: "John");
        fixture.Change(db => db.Requests.Single(x => x.Id == second).ExecutionStatus = "InProgress");
        await fixture.As(ManagerUser);

        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(fixture.Current(first).Id, "Rejected", "Wrong start date"));
        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(fixture.Current(second).Id, "Rejected"));
        var states = fixture.Read(db => db.Requests.AsNoTracking().OrderBy(x => x.Id).ToList()
            .Select(x => (x.Status, x.ApprovalStatus, x.ResolutionStatus)).ToArray());
        Assert.Equal([("Rejected", "Rejected", "None"), ("NeedsResolution", "Rejected", "Required")], states);
        Assert.DoesNotContain(fixture.Notices(first), x => x.Type == "ApprovalFallback");
        Assert.Equal(HrAndIt, fixture.Notices(second).Where(x => x.Type == "ApprovalFallback"));
        Assert.Contains("PostExecutionRejected", fixture.Audits(second));
        // Nothing approves the period's end time on rejection.
        Assert.All(fixture.Read(db => db.EmploymentPeriods.AsNoTracking().ToList()), x => Assert.Null(x.ApprovedEndAt));
    }

    [Fact]
    public async Task OnlyTheCurrentManagerOrTheirDelegateMayDecide()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request).Id;

        // IT lacks approvals.action; another manager and HR are not assigned.
        await fixture.As(ItUser);
        using (var it = await fixture.Client.GetAsync("/api/approvals")) Assert.Equal(HttpStatusCode.Forbidden, it.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));
        await fixture.As(SpareUser);
        Assert.Empty(await fixture.Pending());
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));
        await fixture.As(Hr);
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));

        // A delegation revoked after routing no longer decides; an expired one neither.
        fixture.Change(db => db.ApprovalDelegations.AddRange(
            new ApprovalDelegation { Id = 1, ManagerEmployeeId = Manager, DelegateUserId = DelegateUser, AssignedByUPN = "AppUser:2", StartsAt = Start.AddDays(-1), EndsAt = Start.AddDays(1), CreatedAt = Start.AddDays(-1), RevokedAt = Start },
            new ApprovalDelegation { Id = 2, ManagerEmployeeId = Manager, DelegateUserId = SpareUser, AssignedByUPN = "AppUser:2", StartsAt = Start.AddDays(-2), EndsAt = Start, CreatedAt = Start.AddDays(-2) }));
        await fixture.As(DelegateUser);
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));
        await fixture.As(SpareUser);
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));

        // The request subject can never decide, even as a dated delegate.
        var subject = fixture.Read(db => db.Requests.Single(x => x.Id == request).EmployeeId);
        fixture.Change(db =>
        {
            db.AppUsers.Single(x => x.Id == SpareUser).EmployeeId = subject;
            db.ApprovalDelegations.Add(new ApprovalDelegation { Id = 3, ManagerEmployeeId = Manager, DelegateUserId = SpareUser, AssignedByUPN = "AppUser:2", StartsAt = Start, EndsAt = Start.AddDays(1), CreatedAt = Start });
        });
        await fixture.As(SpareUser);
        Assert.Empty(await fixture.Pending());
        Assert.Equal(HttpStatusCode.Forbidden, await fixture.Decide(approval));

        // Missing approvals are not found; nothing changed.
        Assert.Equal(HttpStatusCode.NotFound, await fixture.Decide(999));
        Assert.Null(fixture.Current(request).Decision);
    }

    [Theory]
    [InlineData("Maybe", null)]
    [InlineData(null, null)]
    [InlineData("Approved", "bad\u0001comment")]
    public async Task InvalidDecisionsAreRejectedWithoutChanges(string? decision, string? comments)
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        await fixture.As(ManagerUser);
        using var response = await fixture.Post($"/api/approvals/{fixture.Current(request).Id}/decision", new { decision, comments });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var tooLong = await fixture.Post($"/api/approvals/{fixture.Current(request).Id}/decision",
            new { decision = "Approved", comments = new string('x', 1001) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        using var noToken = await fixture.Post($"/api/approvals/{fixture.Current(request).Id}/decision",
            new { decision = "Approved" }, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Null(fixture.Current(request).Decision);
    }

    [Fact]
    public async Task AStaleRevisionCannotBeApproved()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request).Id;
        fixture.Change(db =>
        {
            var row = db.Requests.Single(x => x.Id == request);
            row.Revision = 2;
            db.RequestRevisions.Add(new RequestRevision
            {
                RequestId = request,
                Revision = 2,
                SnapshotJson = db.RequestRevisions.Single(x => x.RequestId == request).SnapshotJson,
                CreatedByUPN = "AppUser:6",
                CreatedAt = Start,
                ChangeReason = "Synthetic access change"
            });
        });
        await fixture.As(ManagerUser);
        Assert.Empty(await fixture.Pending());
        using var response = await fixture.Post($"/api/approvals/{approval}/decision", new { decision = "Approved" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("stale-revision", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(new JobResult(JobOutcome.Cancelled, "StaleExecution"), await fixture.Run("ApprovalEscalation", approval));
    }

    [Fact]
    public async Task NoManagerOrNoEligibleApproverAlertsHrAndItAndStaysPending()
    {
        using var fixture = new Fixture();
        var none = await fixture.Submit(manager: null);
        var peer = await fixture.Submit(manager: Peer, first: "John");

        foreach (var (request, reason) in new[] { (none, "no-manager"), (peer, "no-approver") })
        {
            Assert.False(fixture.Read(db => db.RequestApprovals.Any(x => x.RequestId == request)));
            Assert.Equal(HrAndIt, fixture.Notices(request));
            var audit = fixture.Read(db => db.AuditLog.AsNoTracking().Single(x => x.RequestId == request && x.ActionType == "ApprovalTopOfOrgReached"));
            Assert.Contains($"\"Reason\":\"{reason}\"", audit.NewValueJson, StringComparison.Ordinal);
            Assert.Equal("Pending", fixture.Read(db => db.Requests.Single(x => x.Id == request).ApprovalStatus));
        }

        // Without configured destinations the event is still audited.
        using var quiet = new Fixture(fallback: false);
        var unrouted = await quiet.Submit(manager: null);
        Assert.Empty(quiet.Notices(unrouted));
        Assert.Contains("ApprovalTopOfOrgReached", quiet.Audits(unrouted));
    }

    [Fact]
    public async Task RemindersGoOnceToWhoeverCanDecideWithoutMovingTheDeadlines()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request);
        // A delegation starting after routing receives the reminder; the clock is not restarted.
        fixture.Change(db => db.ApprovalDelegations.Add(new ApprovalDelegation { Id = 1, ManagerEmployeeId = Manager, DelegateUserId = DelegateUser, AssignedByUPN = "AppUser:2", StartsAt = Start.AddHours(24), EndsAt = Start.AddDays(7), CreatedAt = Start }));
        fixture.Time.Now = Start.AddHours(48);

        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalReminder", approval.Id));
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalReminder", approval.Id));
        var reminded = fixture.Current(request);
        Assert.Equal((1, approval.ReminderAt, approval.ExpiresAt, approval.ApproverUserId),
            (reminded.RemindersSent, reminded.ReminderAt, reminded.ExpiresAt, reminded.ApproverUserId));
        Assert.Equal(("Email", "sdelegate@example.test", "ApprovalReminder"), fixture.Notices(request).Last());
        Assert.Single(fixture.Audits(request), "ApprovalReminderSent");

        // Decided assignments never remind.
        var other = await fixture.Submit(first: "John");
        var decided = fixture.Current(other).Id;
        await fixture.As(ManagerUser);
        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(decided));
        Assert.Equal(new JobResult(JobOutcome.Cancelled, "StaleExecution"), await fixture.Run("ApprovalReminder", decided));
        Assert.DoesNotContain(fixture.Notices(other), x => x.Type == "ApprovalReminder");
    }

    [Fact]
    public async Task ReminderWithNobodyEligibleAlertsHrAndIt()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request).Id;
        fixture.Change(db => db.AppUsers.Single(x => x.Id == ManagerUser).IsActive = false);
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalReminder", approval));
        Assert.Equal(HrAndIt, fixture.Notices(request).Where(x => x.Type == "ApprovalFallback"));
        Assert.Equal(1, fixture.Current(request).RemindersSent);
    }

    [Fact]
    public async Task EscalationWalksTheOriginalManagersLineWithFreshDeadlinesUntilTheTop()
    {
        using var fixture = new Fixture();
        // The delegate reports elsewhere; escalation must follow the manager, not the delegate.
        fixture.Change(db =>
        {
            db.Employees.Single(x => x.Id == DelegateEmployee).ManagerId = Peer;
            db.ApprovalDelegations.Add(new ApprovalDelegation { Id = 1, ManagerEmployeeId = Manager, DelegateUserId = DelegateUser, AssignedByUPN = "AppUser:2", StartsAt = Start.AddDays(-1), EndsAt = Start.AddHours(1), CreatedAt = Start.AddDays(-1) });
        });
        var request = await fixture.Submit();
        var first = fixture.Current(request);
        Assert.Equal("Delegate", first.ApproverRole);

        fixture.Time.Now = Start.AddHours(72);
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalEscalation", first.Id));
        var second = fixture.Current(request);
        Assert.Equal((Director, DirectorUser, "Manager", 1, (int?)first.Id, fixture.Time.Now.AddHours(48), fixture.Time.Now.AddHours(72)),
            (second.OriginalManagerEmployeeId, second.ApproverUserId, second.ApproverRole, second.EscalationLevel,
             second.DelegatedFromId, second.ReminderAt!.Value, second.ExpiresAt!.Value));
        Assert.Equal(fixture.Time.Now, fixture.Read(db => db.RequestApprovals.Single(x => x.Id == first.Id).SupersededAt));

        // The superseded level cannot decide, and its own jobs no longer act.
        await fixture.As(ManagerUser);
        Assert.Empty(await fixture.Pending());
        Assert.Equal(HttpStatusCode.Conflict, await fixture.Decide(first.Id));
        Assert.Equal(new JobResult(JobOutcome.Cancelled, "StaleExecution"), await fixture.Run("ApprovalReminder", first.Id));

        fixture.Time.Now = Start.AddHours(144);
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalEscalation", second.Id));
        var third = fixture.Current(request);
        Assert.Equal((Chief, ChiefUser, 2, "schief@example.test"), (third.OriginalManagerEmployeeId, third.ApproverUserId, third.EscalationLevel, third.ApproverUPN));

        // Top of organization: the last level stays decidable and HR and IT are alerted.
        fixture.Time.Now = Start.AddHours(216);
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalEscalation", third.Id));
        Assert.Equal(third.Id, fixture.Current(request).Id);
        Assert.Equal(HrAndIt, fixture.Notices(request).Where(x => x.Type == "ApprovalFallback"));
        Assert.Equal(2, fixture.Audits(request).Count(x => x == "ApprovalEscalated"));
        Assert.Contains("ApprovalTopOfOrgReached", fixture.Audits(request));
        await fixture.As(ChiefUser);
        Assert.Equal(HttpStatusCode.OK, await fixture.Decide(third.Id));
        Assert.Equal("Approved", fixture.Read(db => db.Requests.Single(x => x.Id == request).ApprovalStatus));
    }

    [Fact]
    public async Task ALoopingReportingLineStopsAtHrAndIt()
    {
        using var fixture = new Fixture();
        fixture.Change(db => db.Employees.Single(x => x.Id == Director).ManagerId = Manager);
        var request = await fixture.Submit();
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalEscalation", fixture.Current(request).Id));
        var second = fixture.Current(request);
        Assert.Equal(Director, second.OriginalManagerEmployeeId);
        Assert.Equal(JobResult.Success, await fixture.Run("ApprovalEscalation", second.Id));
        Assert.Equal(second.Id, fixture.Current(request).Id);
        Assert.Contains("ApprovalTopOfOrgReached", fixture.Audits(request));
    }

    [Fact]
    public async Task MalformedJobsFailWithoutSideEffects()
    {
        using var fixture = new Fixture();
        var request = await fixture.Submit();
        var approval = fixture.Current(request).Id;
        var results = new List<JobResult>();
        foreach (var payload in new[] { "not json", JsonSerializer.Serialize(new ApprovalJobPayload(approval, request + 1, 1)),
                     JsonSerializer.Serialize(new ApprovalJobPayload(approval + 100, request, 1)) })
        {
            var job = new BackgroundJob { JobType = "ApprovalEscalation", RequestId = request, Payload = payload };
            results.Add(await fixture.RunJob(job));
        }
        Assert.All(results, x => Assert.Equal(new JobResult(JobOutcome.Failed, "PermanentFailure"), x));
        Assert.Equal(approval, fixture.Current(request).Id);
    }

    [Theory]
    [InlineData("Notifications:ApprovalFallback:Finance:Email", "finance@example.test")]
    [InlineData("Notifications:ApprovalFallback:HR:SMS", "15555550100")]
    [InlineData("Notifications:ApprovalFallback:HR:Email", "not an address")]
    [InlineData("Notifications:ApprovalFallback:IT:Teams", "https://example.test/hook")]
    public void FallbackDestinationsAreValidated(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => ApprovalFallback.From(configuration));
    }
}
