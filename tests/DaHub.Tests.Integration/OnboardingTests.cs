using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.API.Onboarding;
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

/// <summary>WBS 3.1 new-hire wizard preview and submission with synthetic catalogs and templates.</summary>
public sealed class OnboardingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        public HttpClient Client { get; }

        public Fixture(int role = 1, string? emailDomain = "Example.test")
        {
            var name = Guid.NewGuid().ToString();
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                if (emailDomain is not null) builder.UseSetting("Onboarding:EmailDomain", emailDomain);
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<DaHubDbContext>>();
                    services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<DaHubDbContext>>();
                    services.AddDbContext<DaHubDbContext>(options => options.UseInMemoryDatabase(name)
                        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
                    services.AddSingleton<IStartupFilter, OrganizationSeedTests.Login>();
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new Clock()));
                });
            });
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            Change(database =>
            {
                database.Database.EnsureCreated();
                database.AppUsers.Add(new AppUser { Id = 1, DisplayName = "Synthetic HR" });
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
                    new Department { Id = 2, Name = "Synthetic dental", OUPath = "OU=Dental,DC=example,DC=test" },
                    new Department { Id = 3, Name = "Retired department", OUPath = "OU=Retired,DC=example,DC=test", IsActive = false });
                database.Locations.AddRange(
                    new Location { Id = 1, SiteCode = "SYN-1", Name = "Synthetic clinic" },
                    new Location { Id = 2, SiteCode = "SYN-2", Name = "Synthetic annex" });
                database.JobTitles.Add(new JobTitle { Id = 1, Title = "Synthetic nurse" });
                database.Specialties.AddRange(
                    new Specialty { Id = 1, Name = "Synthetic pediatrics" },
                    new Specialty { Id = 2, Name = "Retired specialty", IsActive = false });
                database.AccessTemplates.AddRange(
                    new AccessTemplate { Id = 1, Name = "All staff", M365LicenseSku = "O365_BUSINESS_ESSENTIALS", CreatedByUPN = "system:test" },
                    new AccessTemplate
                    {
                        Id = 2,
                        Name = "Medical nurses",
                        Description = "Synthetic clinical access",
                        DepartmentId = 1,
                        JobTitleId = 1,
                        M365LicenseSku = "O365_BUSINESS_PREMIUM",
                        EHRAccessRequired = true,
                        Version = 3,
                        CreatedByUPN = "system:test"
                    },
                    new AccessTemplate { Id = 3, Name = "Dental only", DepartmentId = 2, LocationId = 2, M365LicenseSku = "O365_BUSINESS_PREMIUM", CreatedByUPN = "system:test" });
                database.AccessTemplateGroups.AddRange(
                    new AccessTemplateGroup { Id = 1, TemplateId = 1, GroupType = "AD_Security", GroupName = "Synthetic staff", GroupIdentifier = "CN=Staff,DC=example,DC=test", IsRequired = true },
                    new AccessTemplateGroup { Id = 2, TemplateId = 2, GroupType = "Entra_Group", GroupName = "Synthetic nurses", GroupIdentifier = "00000000-0000-0000-0000-0000000000aa" });
                database.Employees.AddRange(
                    Existing(10, "Synthetic", "Manager", "smanager", "Active"),
                    Existing(11, "Synthetic", "Former", "sformer", "Offboarded"),
                    // Takes the first candidate for "Jane Doe", so the next one is used.
                    Existing(12, "Synthetic", "Taken", "jdoe", "Active"));
            });
        }

        private static Employee Existing(int id, string first, string last, string username, string status) => new()
        {
            Id = id,
            LegalFirstName = first,
            LegalLastName = last,
            Username = username,
            Email = username + "@example.test",
            EmploymentType = "FT",
            Status = status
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

        public (int Employees, int Requests, int Revisions, int Periods, int Audits) Counts() => Read(db =>
            (db.Employees.Count(), db.Requests.Count(), db.RequestRevisions.Count(), db.EmploymentPeriods.Count(), db.AuditLog.Count()));

        public async Task SignIn() { using var login = await Client.GetAsync("/test/seed-login"); }

        public async Task<HttpResponseMessage> Send(string route, object? body, bool csrf = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/onboarding" + route);
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            if (csrf)
            {
                var token = await Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
                request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
            }
            return await Client.SendAsync(request);
        }

        public async Task<JsonElement> Json(string route, object? body, HttpStatusCode expected)
        {
            using var response = await Send(route, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(expected == response.StatusCode, $"{route}: {(int)response.StatusCode} {text}");
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
        }
    }

    private static object[] One(int id) => [new { id, isPrimary = true }];

    private static readonly object Profile = new
    {
        departments = One(1),
        locations = new object[] { new { id = 1, isPrimary = true }, new { id = 2, isPrimary = false } },
        jobTitles = One(1),
        specialties = One(1)
    };

    private static Dictionary<string, object?> Submission(Action<Dictionary<string, object?>>? change = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["legalFirstName"] = "Jane",
            ["legalLastName"] = "Doe",
            ["preferredName"] = "JD",
            ["employmentType"] = "Contractor",
            ["startDate"] = "2027-01-11",
            ["endAt"] = "2027-06-30T17:00:00-10:00",
            ["managerId"] = 10,
            ["departments"] = One(1),
            ["locations"] = new object[] { new { id = 1, isPrimary = true }, new { id = 2, isPrimary = false } },
            ["jobTitles"] = One(1),
            ["specialties"] = One(1),
            ["reviewedTemplates"] = new object[] { new { id = 1, version = 1 }, new { id = 2, version = 3 } }
        };
        change?.Invoke(body);
        return body;
    }

    [Fact]
    public async Task OnlyHrAndAdminWithAntiforgeryMayPreviewOrSubmit()
    {
        using (var anonymous = new Fixture())
        {
            using var response = await anonymous.Send("/preview", Profile, csrf: false);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // IT, Manager (requests.submit without workers.verify), Executive and Compliance are refused.
        foreach (var role in new[] { 2, 3, 4, 6 })
        {
            using var fixture = new Fixture(role);
            await fixture.SignIn();
            using var preview = await fixture.Send("/preview", Profile);
            Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
            using var submit = await fixture.Send("/requests", Submission());
            Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
            Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());
        }

        foreach (var role in new[] { 1, 5 })
        {
            using var fixture = new Fixture(role);
            await fixture.SignIn();
            using var missing = await fixture.Send("/requests", Submission(), csrf: false);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());
            await fixture.Json("/preview", Profile, HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task PreviewReturnsEachMatchedTemplateWithItsReasonAndGroupsWithoutWriting()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var result = await fixture.Json("/preview", Profile, HttpStatusCode.OK);
        var templates = result.GetProperty("templates").EnumerateArray().ToArray();
        Assert.Equal([1, 2], templates.Select(x => x.GetProperty("id").GetInt32()));
        Assert.Equal("All employees (no criteria)", templates[0].GetProperty("matchedOn").GetString());
        Assert.Equal("Department: Synthetic medical, JobTitle: Synthetic nurse", templates[1].GetProperty("matchedOn").GetString());
        Assert.Equal(3, templates[1].GetProperty("version").GetInt32());
        Assert.Equal("Synthetic nurses", templates[1].GetProperty("groups")[0].GetProperty("groupName").GetString());
        Assert.Equal("O365_BUSINESS_PREMIUM", result.GetProperty("m365LicenseSku").GetString());
        Assert.True(result.GetProperty("ehrAccessRequired").GetBoolean());
        Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());

        // Dental at the annex adds the dental template; nothing else changes.
        var dental = await fixture.Json("/preview", new { departments = One(2), locations = One(2), jobTitles = One(1) }, HttpStatusCode.OK);
        Assert.Equal([1, 3], dental.GetProperty("templates").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));
    }

    [Theory]
    [InlineData("missing-department", "Choose at least one department.")]
    [InlineData("missing-job-title", "Choose at least one job title.")]
    [InlineData("no-primary", "Mark exactly one location as primary.")]
    [InlineData("two-primaries", "Mark exactly one location as primary.")]
    [InlineData("duplicate", "Choose each department once.")]
    [InlineData("inactive-department", "Choose an active department.")]
    [InlineData("inactive-specialty", "Choose an active specialty.")]
    [InlineData("unknown", "Choose an active job title.")]
    public async Task PreviewRejectsIncompleteOrInactiveProfiles(string scenario, string detail)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        object body = scenario switch
        {
            "missing-department" => new { departments = Array.Empty<object>(), locations = One(1), jobTitles = One(1) },
            "missing-job-title" => new { departments = One(1), locations = One(1) },
            "no-primary" => new { departments = One(1), locations = new[] { new { id = 1, isPrimary = false } }, jobTitles = One(1) },
            "two-primaries" => new { departments = One(1), locations = new[] { new { id = 1, isPrimary = true }, new { id = 2, isPrimary = true } }, jobTitles = One(1) },
            "duplicate" => new { departments = new[] { new { id = 1, isPrimary = true }, new { id = 1, isPrimary = false } }, locations = One(1), jobTitles = One(1) },
            "inactive-department" => new { departments = One(3), locations = One(1), jobTitles = One(1) },
            "inactive-specialty" => new { departments = One(1), locations = One(1), jobTitles = One(1), specialties = One(2) },
            _ => new { departments = One(1), locations = One(1), jobTitles = One(99) }
        };
        var problem = await fixture.Json("/preview", body, HttpStatusCode.BadRequest);
        Assert.Equal("urn:dahub:onboarding:invalid", problem.GetProperty("type").GetString());
        Assert.Equal(detail, problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task SubmissionCreatesAVerifiedWorkerRequestAndImmutableRevisionOne()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var result = await fixture.Json("/requests", Submission(), HttpStatusCode.Created);
        Assert.Equal("jadoe", result.GetProperty("username").GetString());
        Assert.Equal("jadoe@example.test", result.GetProperty("email").GetString());
        Assert.Equal(1, result.GetProperty("revision").GetInt32());
        Assert.Equal(("Submitted", "Pending"), (result.GetProperty("status").GetString(), result.GetProperty("approvalStatus").GetString()));
        var requestId = result.GetProperty("requestId").GetInt32();
        var employeeId = result.GetProperty("employeeId").GetInt32();

        fixture.Read(db =>
        {
            var employee = db.Employees.Single(x => x.Id == employeeId);
            Assert.Equal(("Jane", "Doe", "JD", "Contractor", 10), (employee.LegalFirstName, employee.LegalLastName,
                employee.PreferredName, employee.EmploymentType, employee.ManagerId!.Value));
            Assert.Equal(("Verified", "AppUser:1", Now.UtcDateTime), (employee.VerificationStatus, employee.VerifiedByUPN, employee.VerifiedAt!.Value));
            Assert.Equal("PendingOnboard", employee.Status);
            Assert.Equal(new DateOnly(2027, 1, 11), employee.StartDate);
            // The requested end time is not approved yet, so it stays in the revision only.
            Assert.Null(employee.EndDate);
            Assert.Equal([(1, true)], db.EmployeeDepartments.Where(x => x.EmployeeId == employeeId).Select(x => ValueTuple.Create(x.DepartmentId, x.IsPrimary)));
            Assert.Equal([(1, true), (2, false)], db.EmployeeLocations.Where(x => x.EmployeeId == employeeId).OrderBy(x => x.LocationId).Select(x => ValueTuple.Create(x.LocationId, x.IsPrimary)));
            Assert.Equal("AppUser:1", db.EmployeeJobTitles.Single(x => x.EmployeeId == employeeId).AssignedBy);
            Assert.True(db.EmployeeSpecialties.Single(x => x.EmployeeId == employeeId).IsPrimary);

            var period = db.EmploymentPeriods.Single(x => x.EmployeeId == employeeId);
            Assert.Equal(("Contractor", new DateOnly(2027, 1, 11)), (period.EmploymentType, period.StartDate!.Value));
            Assert.Null(period.EndAt);
            Assert.Null(period.ApprovedEndAt);

            var request = db.Requests.Single(x => x.Id == requestId);
            Assert.Equal(("Onboarding", employeeId, period.Id, "AppUser:1"), (request.RequestType, request.EmployeeId, request.EmploymentPeriodId!.Value, request.SubmittedByUPN));
            Assert.Equal(("Submitted", 1, "Pending", "NotStarted", "None"), (request.Status, request.Revision, request.ApprovalStatus, request.ExecutionStatus, request.ResolutionStatus));
            Assert.True(request.EHRRequired);
            Assert.False(request.IsUrgent);
            Assert.Equal(Now.UtcDateTime, request.SubmittedAt);

            var revision = db.RequestRevisions.Single(x => x.RequestId == requestId);
            Assert.Equal((1, "AppUser:1", "Submitted"), (revision.Revision, revision.CreatedByUPN, revision.ChangeReason));
            Assert.Equal(revision.SnapshotJson, request.SnapshotJson);
            using var snapshot = JsonDocument.Parse(revision.SnapshotJson);
            var worker = snapshot.RootElement.GetProperty("worker");
            Assert.Equal(("jadoe", "2027-07-01T03:00:00Z"), (worker.GetProperty("username").GetString(), worker.GetProperty("requestedEndAt").GetString()));
            Assert.Equal("Synthetic annex", snapshot.RootElement.GetProperty("assignments").GetProperty("locations")[1].GetProperty("name").GetString());
            var template = snapshot.RootElement.GetProperty("templates")[1];
            Assert.Equal(("Medical nurses", "Synthetic clinical access", 3, 1), (template.GetProperty("name").GetString(),
                template.GetProperty("description").GetString(), template.GetProperty("version").GetInt32(), template.GetProperty("departmentId").GetInt32()));
            Assert.Equal("CN=Staff,DC=example,DC=test", snapshot.RootElement.GetProperty("access").GetProperty("groups")[0].GetProperty("groupIdentifier").GetString());

            Assert.Equal([(1, "All employees (no criteria)"), (2, "Department: Synthetic medical, JobTitle: Synthetic nurse")],
                db.RequestAccessTemplates.Where(x => x.RequestId == requestId).OrderBy(x => x.TemplateId).Select(x => ValueTuple.Create(x.TemplateId, x.MatchedOn)));

            var audits = db.AuditLog.Where(x => x.ActionType != "Login").OrderBy(x => x.Id).ToArray();
            // The synthetic manager has no app user, so routing alerts HR and IT instead (WBS 3.2).
            Assert.Equal(["WorkerVerified", "OnboardingSubmitted", "ApprovalTopOfOrgReached"], audits.Select(x => x.ActionType));
            Assert.All(audits, x => Assert.Equal((1, "AppUser:1"), (x.ActorUserId!.Value, x.ActorUPN)));
            Assert.Contains($"\"RequestId\":{requestId}", audits[1].NewValueJson, StringComparison.Ordinal);
            // Audit rows carry identifiers only.
            Assert.All(audits, x => Assert.DoesNotContain("jadoe", x.NewValueJson, StringComparison.OrdinalIgnoreCase));
            Assert.All(audits, x => Assert.DoesNotContain("Doe", x.NewValueJson, StringComparison.Ordinal));
            return 0;
        });

        // Later template edits leave the stored revision unchanged.
        var stored = fixture.Read(db => db.RequestRevisions.Single(x => x.RequestId == requestId).SnapshotJson);
        fixture.Change(db =>
        {
            var template = db.AccessTemplates.Single(x => x.Id == 2);
            template.Name = "Renamed";
            template.Version = 4;
        });
        Assert.Equal(stored, fixture.Read(db => db.RequestRevisions.Single(x => x.RequestId == requestId).SnapshotJson));
    }

    [Fact]
    public async Task UsernameAndEmailAvoidExistingRecordsAndNoManagerNeedsAttestation()
    {
        using var fixture = new Fixture();
        // An email-only collision also moves the suggestion along.
        fixture.Change(db => db.Employees.Add(new Employee
        {
            Id = 13,
            LegalFirstName = "Synthetic",
            LegalLastName = "Mail",
            Username = "smail",
            Email = "JADOE@example.test",
            EmploymentType = "FT"
        }));
        await fixture.SignIn();
        var result = await fixture.Json("/requests", Submission(body =>
        {
            body["managerId"] = null;
            body["noManager"] = true;
            body["endAt"] = null;
            body["preferredName"] = null;
            body["specialties"] = null;
        }), HttpStatusCode.Created);
        Assert.Equal("jandoe", result.GetProperty("username").GetString());
        var employeeId = result.GetProperty("employeeId").GetInt32();
        Assert.Null(fixture.Read(db => db.Employees.Single(x => x.Id == employeeId).ManagerId));
        Assert.False(fixture.Read(db => db.EmployeeSpecialties.Any(x => x.EmployeeId == employeeId)));
        var snapshot = fixture.Read(db => db.Requests.Single().SnapshotJson!);
        Assert.Contains("\"noManager\":true", snapshot, StringComparison.Ordinal);
        Assert.Contains("\"requestedEndAt\":null", snapshot, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("first-name", "Legal first name must be nonblank")]
    [InlineData("type", "Worker type must be")]
    [InlineData("start", "A start date is required.")]
    [InlineData("manager-and-attestation", "Select a manager or confirm that the worker has none.")]
    [InlineData("neither", "Select a manager or confirm that the worker has none.")]
    [InlineData("inactive-manager", "Choose an active employee as manager.")]
    [InlineData("unknown-manager", "Choose an active employee as manager.")]
    [InlineData("past-end", "The end time must be in the future.")]
    [InlineData("end-before-start", "The end time cannot be before the start date.")]
    [InlineData("ascii", "Legal names must each contain an ASCII letter or digit")]
    [InlineData("no-review", "The reviewed template list is required.")]
    [InlineData("no-location", "Choose at least one location.")]
    public async Task SubmissionRejectsInvalidDetailsWithoutWriting(string scenario, string detail)
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        var body = Submission(body =>
        {
            switch (scenario)
            {
                case "first-name": body["legalFirstName"] = " Jane"; break;
                case "type": body["employmentType"] = "Intern"; break;
                case "start": body["startDate"] = null; break;
                case "manager-and-attestation": body["noManager"] = true; break;
                case "neither": body["managerId"] = null; break;
                case "inactive-manager": body["managerId"] = 11; break;
                case "unknown-manager": body["managerId"] = 99; break;
                case "past-end": body["endAt"] = "2026-12-30T09:59:59-10:00"; break;
                // 2027-01-10 at 23:00 in Honolulu is already 2027-01-11 in UTC.
                case "end-before-start": body["endAt"] = "2027-01-11T09:00:00Z"; break;
                case "ascii": body["legalLastName"] = "李"; break;
                case "no-review": body["reviewedTemplates"] = null; break;
                default: body["locations"] = Array.Empty<object>(); break;
            }
        });
        var problem = await fixture.Json("/requests", body, HttpStatusCode.BadRequest);
        Assert.StartsWith(detail, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());
    }

    [Fact]
    public async Task SubmissionNeedsAnotherReviewWhenMatchedAccessChanged()
    {
        using var fixture = new Fixture();
        await fixture.SignIn();
        // A template edited after the preview has a new version.
        fixture.Change(db => db.AccessTemplates.Single(x => x.Id == 2).Version = 4);
        var stale = await fixture.Json("/requests", Submission(), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:onboarding:access-changed", stale.GetProperty("type").GetString());
        // So does a template that no longer matches, or one HR never saw.
        var missing = await fixture.Json("/requests", Submission(body => body["reviewedTemplates"] = new object[] { new { id = 1, version = 1 } }), HttpStatusCode.Conflict);
        Assert.Equal("urn:dahub:onboarding:access-changed", missing.GetProperty("type").GetString());
        Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());

        await fixture.Json("/requests", Submission(body => body["reviewedTemplates"] = new object[] { new { id = 2, version = 4 }, new { id = 1, version = 1 } }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task SubmissionNeedsAConfiguredEmailDomain()
    {
        using var fixture = new Fixture(emailDomain: null);
        await fixture.SignIn();
        var problem = await fixture.Json("/requests", Submission(), HttpStatusCode.ServiceUnavailable);
        Assert.Equal("urn:dahub:onboarding:email-domain-unconfigured", problem.GetProperty("type").GetString());
        Assert.Equal((3, 0, 0, 0, 1), fixture.Counts());
    }

    [Theory]
    [InlineData("example")]
    [InlineData("-bad.example")]
    [InlineData("bad_name.example")]
    [InlineData("example..test")]
    public void EmailDomainSettingMustBeADnsName(string domain)
    {
        Assert.Throws<InvalidOperationException>(() => new OnboardingSettings { EmailDomain = domain }.Validate());
        new OnboardingSettings().Validate();
        new OnboardingSettings { EmailDomain = "example.test" }.Validate();
    }
}
