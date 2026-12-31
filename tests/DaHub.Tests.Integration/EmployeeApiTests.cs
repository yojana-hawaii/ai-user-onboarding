using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaHub.Core.Entities;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>WBS 2.5 employee and assignment API. Real SQL constraints are covered by EmployeeApiSqlAssertions.</summary>
public sealed class EmployeeApiTests
{
    private static async Task<HttpResponseMessage> Send(AccessTemplateTests.Fixture fixture, HttpMethod method, string route,
        object? body = null, bool csrf = true)
    {
        using var request = new HttpRequestMessage(method, "/api/employees" + route);
        if (body is not null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (csrf && method != HttpMethod.Get)
        {
            var token = await fixture.Client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
            request.Headers.Add("X-XSRF-TOKEN", token.GetProperty("requestToken").GetString());
        }
        return await fixture.Client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(AccessTemplateTests.Fixture fixture, HttpMethod method, string route, object? body,
        HttpStatusCode expected)
    {
        using var response = await Send(fixture, method, route, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{method} {route}: {(int)response.StatusCode} {text}");
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<string?> Problem(AccessTemplateTests.Fixture fixture, HttpMethod method, string route, object? body,
        HttpStatusCode expected) =>
        (await Json(fixture, method, route, body, expected)).TryGetProperty("type", out var type) ? type.GetString() : null;

    private static object Person(string username, string? email = null, int? manager = null, string type = "FT",
        string first = "Synthetic", string last = "Worker", string? start = "2027-01-04", string? end = null) => new
        {
            legalFirstName = first,
            legalLastName = last,
            username,
            email = email ?? username + "@example.test",
            employmentType = type,
            managerId = manager,
            startDate = start,
            endDate = end
        };

    private static int Id(JsonElement employee) => employee.GetProperty("id").GetInt32();

    private static AuditLogEntry[] EmployeeAudit(AccessTemplateTests.Fixture fixture)
    {
        AuditLogEntry[] entries = [];
        fixture.Change(database => entries = database.AuditLog.Where(x => x.ActionType.StartsWith("Employee")).OrderBy(x => x.Id).ToArray());
        return entries;
    }

    [Fact]
    public async Task RequiresSessionSubmitPermissionAndAntiforgery()
    {
        using var anonymous = new AccessTemplateTests.Fixture();
        using (var unauthenticated = await Send(anonymous, HttpMethod.Get, ""))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        // A Manager's requests.submit grant does not authorize the unscoped employee records API.
        foreach (var role in new[] { 2, 3, 4, 6, 7 })
        {
            using var fixture = new AccessTemplateTests.Fixture(role);
            await fixture.SignIn();
            foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Get, "", null), (HttpMethod.Get, "/1", null), (HttpMethod.Post, "", Person("forbidden")),
                (HttpMethod.Put, "/1", Person("forbidden")), (HttpMethod.Post, "/1/departments", new { id = 1 }),
                (HttpMethod.Delete, "/1/locations/1", null), (HttpMethod.Patch, "/1/job-titles/1/primary", null)
            })
            {
                using var response = await Send(fixture, method, route, body);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
        using var hr = new AccessTemplateTests.Fixture(1);
        await hr.SignIn();
        await Json(hr, HttpMethod.Post, "", Person("synthetic.hr-created"), HttpStatusCode.Created);
        await Json(hr, HttpMethod.Get, "", null, HttpStatusCode.OK);
        using var admin = new AccessTemplateTests.Fixture();
        await admin.SignIn();
        using (var noCsrf = await Send(admin, HttpMethod.Post, "", Person("no-proof"), csrf: false))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        admin.Change(database => Assert.Empty(database.Employees));
    }

    [Fact]
    public async Task UsernamePreviewChecksExistingEmployeesWithoutWriting()
    {
        const string route = "/preview-username?firstName=John&lastName=Doe";
        using var anonymous = new AccessTemplateTests.Fixture();
        using (var response = await Send(anonymous, HttpMethod.Get, route))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        using var manager = new AccessTemplateTests.Fixture(3);
        await manager.SignIn();
        using (var response = await Send(manager, HttpMethod.Get, route))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var hr = new AccessTemplateTests.Fixture(1);
        await hr.SignIn();
        await Json(hr, HttpMethod.Post, "", Person("JDOE"), HttpStatusCode.Created);
        var preview = await Json(hr, HttpMethod.Get, route, null, HttpStatusCode.OK);
        Assert.Equal("jodoe", preview.GetProperty("username").GetString());
        var accented = await Json(hr, HttpMethod.Get, "/preview-username?firstName=L%C3%A9a&lastName=D%E2%80%99%C3%81vila", null, HttpStatusCode.OK);
        Assert.Equal("ldavila", accented.GetProperty("username").GetString());
        await Json(hr, HttpMethod.Get, "/preview-username?firstName=---&lastName=Doe", null, HttpStatusCode.BadRequest);
        await Json(hr, HttpMethod.Get, "/preview-username?firstName=%E6%9D%8E&lastName=Doe", null, HttpStatusCode.BadRequest);
        await Json(hr, HttpMethod.Get, "/preview-username?firstName=%EF%BF%BE&lastName=Doe", null, HttpStatusCode.BadRequest);
        await Json(hr, HttpMethod.Get, "/preview-username?lastName=Doe", null, HttpStatusCode.BadRequest);
        hr.Change(database => Assert.Single(database.Employees));
        Assert.Single(EmployeeAudit(hr));
    }

    [Fact]
    public async Task UsernamePreviewReportsAnExhaustedSequence()
    {
        using var hr = new AccessTemplateTests.Fixture(1);
        await hr.SignIn();
        // "J Doe" has one prefix form and 999 numeric forms.
        hr.Change(database => database.Employees.AddRange(
            new[] { "jdoe" }.Concat(Enumerable.Range(2, 999).Select(n => $"jdoe{n}")).Select(username => new Employee
            {
                LegalFirstName = "Synthetic",
                LegalLastName = "Taken",
                Username = username,
                Email = username + "@example.test",
                EmploymentType = "FT"
            })));

        using var response = await Send(hr, HttpMethod.Get, "/preview-username?firstName=J&lastName=Doe");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("username-unavailable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        hr.Change(database => Assert.Equal(1000, database.Employees.Count()));
    }

    [Fact]
    public async Task CreatesReadsAndEditsPendingEmployeesWithAudit()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        var manager = await Json(fixture, HttpMethod.Post, "", Person("synthetic.manager", first: "Morgan", last: "Lead"), HttpStatusCode.Created);
        var created = await Json(fixture, HttpMethod.Post, "",
            Person("synthetic.nurse", manager: Id(manager), type: "Contractor", end: "2027-06-30"), HttpStatusCode.Created);
        var id = Id(created);
        Assert.Equal("PendingOnboard", created.GetProperty("status").GetString());
        Assert.Equal("PendingHR", created.GetProperty("verificationStatus").GetString());
        Assert.Equal(Id(manager), created.GetProperty("managerId").GetInt32());
        Assert.Equal("2027-06-30", created.GetProperty("endDate").GetString());
        Assert.Equal(0, created.GetProperty("departments").GetArrayLength());
        Assert.False(created.TryGetProperty("adObjectGuid", out _));

        var read = await Json(fixture, HttpMethod.Get, $"/{id}", null, HttpStatusCode.OK);
        Assert.Equal("synthetic.nurse", read.GetProperty("username").GetString());
        await Json(fixture, HttpMethod.Get, "/999", null, HttpStatusCode.NotFound);

        var edited = await Json(fixture, HttpMethod.Put, $"/{id}",
            new
            {
                legalFirstName = "Synthetic",
                legalLastName = "Renamed",
                preferredName = "Sam",
                username = "synthetic.nurse",
                email = "synthetic.nurse@example.test",
                employmentType = "PT",
                managerId = (int?)null,
                startDate = "2027-01-04"
            },
            HttpStatusCode.OK);
        Assert.Equal("Renamed", edited.GetProperty("legalLastName").GetString());
        Assert.Equal("Sam", edited.GetProperty("preferredName").GetString());
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("managerId").ValueKind);
        // An unchanged save writes no audit event.
        await Json(fixture, HttpMethod.Put, $"/{id}",
            new
            {
                legalFirstName = "Synthetic",
                legalLastName = "Renamed",
                preferredName = "Sam",
                username = "synthetic.nurse",
                email = "synthetic.nurse@example.test",
                employmentType = "PT",
                startDate = "2027-01-04"
            }, HttpStatusCode.OK);
        await Json(fixture, HttpMethod.Put, "/999", Person("missing"), HttpStatusCode.NotFound);

        var audit = EmployeeAudit(fixture);
        Assert.Equal(["EmployeeCreated", "EmployeeCreated", "EmployeeUpdated"], audit.Select(x => x.ActionType));
        Assert.All(audit, x => Assert.Equal(1, x.ActorUserId));
        Assert.DoesNotContain(audit, x => x.NewValueJson!.Contains("synthetic", StringComparison.OrdinalIgnoreCase));
        Assert.Equal($$"""{"EmployeeId":{{id}}}""", audit[2].NewValueJson);
    }

    [Fact]
    public async Task RejectsDuplicatesInvalidInputAndBadManagers()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        var first = Id(await Json(fixture, HttpMethod.Post, "", Person("synthetic.one"), HttpStatusCode.Created));
        Assert.Equal("urn:dahub:employee:duplicate-username",
            await Problem(fixture, HttpMethod.Post, "", Person("SYNTHETIC.ONE", "other@example.test"), HttpStatusCode.Conflict));
        Assert.Equal("urn:dahub:employee:duplicate-email",
            await Problem(fixture, HttpMethod.Post, "", Person("synthetic.two", "Synthetic.One@Example.test"), HttpStatusCode.Conflict));
        Assert.Equal("urn:dahub:employee:invalid",
            await Problem(fixture, HttpMethod.Post, "", Person("synthetic.three", manager: 999), HttpStatusCode.BadRequest));
        Assert.Equal("urn:dahub:employee:invalid",
            await Problem(fixture, HttpMethod.Put, $"/{first}", Person("synthetic.one", manager: first), HttpStatusCode.BadRequest));
        foreach (var body in new object[]
        {
            "null", Person("bad.type", type: "Intern"), Person(" padded"), Person("bad.email", "two@@example.test"),
            Person("bad.dates", start: "2027-02-01", end: "2027-01-31"), Person(new string('x', 101)),
            Person("blank.name", first: " ")
        })
            Assert.Equal("urn:dahub:employee:invalid", await Problem(fixture, HttpMethod.Post, "", body, HttpStatusCode.BadRequest));
        fixture.Change(database => Assert.Equal(1, database.Employees.Count()));
        Assert.Single(EmployeeAudit(fixture));
    }

    [Fact]
    public async Task SearchesByNameAndStatusWithPaging()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        foreach (var (user, first, last) in new[] { ("a.lee", "Avery", "Lee"), ("b.lee", "Blake", "Lee"), ("c.kim", "Casey", "Kim") })
            await Json(fixture, HttpMethod.Post, "", Person(user, first: first, last: last), HttpStatusCode.Created);
        fixture.Change(database => database.Employees.Single(x => x.Username == "b.lee").Status = "Active");

        var lees = await Json(fixture, HttpMethod.Get, "?search=Lee&pageSize=1", null, HttpStatusCode.OK);
        Assert.Equal(2, lees.GetProperty("total").GetInt32());
        Assert.Equal("a.lee", lees.GetProperty("items")[0].GetProperty("username").GetString());
        var second = await Json(fixture, HttpMethod.Get, "?search=Lee&pageSize=1&page=2", null, HttpStatusCode.OK);
        Assert.Equal("b.lee", second.GetProperty("items")[0].GetProperty("username").GetString());
        var fullName = await Json(fixture, HttpMethod.Get, "?search=Casey%20Kim", null, HttpStatusCode.OK);
        Assert.Equal(1, fullName.GetProperty("total").GetInt32());
        var active = await Json(fixture, HttpMethod.Get, "?status=Active", null, HttpStatusCode.OK);
        Assert.Equal(["b.lee"], active.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("username").GetString()));
        var all = await Json(fixture, HttpMethod.Get, "", null, HttpStatusCode.OK);
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        Assert.Equal(25, all.GetProperty("pageSize").GetInt32());
        var distantPage = await Json(fixture, HttpMethod.Get, "?page=2147483647&pageSize=100", null, HttpStatusCode.OK);
        Assert.Empty(distantPage.GetProperty("items").EnumerateArray());
        foreach (var query in new[] { "?status=Unknown", "?pageSize=0", "?pageSize=101", "?page=0" })
            await Json(fixture, HttpMethod.Get, query, null, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ManagesAssignmentsWithOnePrimaryPerTable()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        var id = Id(await Json(fixture, HttpMethod.Post, "", Person("synthetic.assign"), HttpStatusCode.Created));

        var added = await Json(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 1, isPrimary = true }, HttpStatusCode.Created);
        Assert.Equal([(1, true)], added.GetProperty("departments").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetInt32(), x.GetProperty("isPrimary").GetBoolean())));
        var second = await Json(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 2 }, HttpStatusCode.Created);
        Assert.Equal([(1, true), (2, false)], second.GetProperty("departments").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetInt32(), x.GetProperty("isPrimary").GetBoolean())));
        Assert.Equal("urn:dahub:employee:duplicate-assignment",
            await Problem(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 1 }, HttpStatusCode.Conflict));
        await Json(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 3 }, HttpStatusCode.BadRequest);
        await Json(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 99 }, HttpStatusCode.BadRequest);
        await Json(fixture, HttpMethod.Post, $"/{id}/departments", "null", HttpStatusCode.BadRequest);

        var moved = await Json(fixture, HttpMethod.Patch, $"/{id}/departments/2/primary", null, HttpStatusCode.OK);
        Assert.Equal([(1, false), (2, true)], moved.GetProperty("departments").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetInt32(), x.GetProperty("isPrimary").GetBoolean())));
        await Json(fixture, HttpMethod.Patch, $"/{id}/departments/2/primary", null, HttpStatusCode.OK);
        await Json(fixture, HttpMethod.Patch, $"/{id}/departments/9/primary", null, HttpStatusCode.NotFound);

        // A primary added alongside an existing primary replaces it.
        await Json(fixture, HttpMethod.Post, $"/{id}/locations", new { id = 1, isPrimary = true }, HttpStatusCode.Created);
        var location = await Json(fixture, HttpMethod.Post, $"/{id}/locations", new { id = 2, isPrimary = true }, HttpStatusCode.Created);
        Assert.Equal([(1, false), (2, true)], location.GetProperty("locations").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetInt32(), x.GetProperty("isPrimary").GetBoolean())));
        await Json(fixture, HttpMethod.Post, $"/{id}/job-titles", new { id = 1, isPrimary = true }, HttpStatusCode.Created);
        await Json(fixture, HttpMethod.Post, $"/{id}/specialties", new { id = 1 }, HttpStatusCode.Created);

        await Json(fixture, HttpMethod.Delete, $"/{id}/departments/1", null, HttpStatusCode.NoContent);
        await Json(fixture, HttpMethod.Delete, $"/{id}/departments/1", null, HttpStatusCode.NotFound);
        await Json(fixture, HttpMethod.Post, "/999/departments", new { id = 1 }, HttpStatusCode.NotFound);
        var view = await Json(fixture, HttpMethod.Get, $"/{id}", null, HttpStatusCode.OK);
        Assert.Equal(1, view.GetProperty("departments").GetArrayLength());
        Assert.Equal(1, view.GetProperty("jobTitles").GetArrayLength());
        Assert.False(view.GetProperty("specialties")[0].GetProperty("isPrimary").GetBoolean());
        fixture.Change(database =>
        {
            Assert.Equal("AppUser:1", database.EmployeeJobTitles.Single().AssignedBy);
            Assert.Single(database.EmployeeLocations, x => x.IsPrimary);
        });

        var audit = EmployeeAudit(fixture);
        Assert.Contains(audit, x => x.ActionType == "EmployeePrimaryChanged"
            && x.NewValueJson == $$"""{"EmployeeId":{{id}},"Assignment":"departments","LookupId":2,"IsPrimary":true}""");
        Assert.Equal(1, audit.Count(x => x.ActionType == "EmployeePrimaryChanged"));
        Assert.Contains(audit, x => x.ActionType == "EmployeeAssignmentRemoved");
    }

    [Fact]
    public async Task VerifiedEmployeesCannotBeEditedHere()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        var id = Id(await Json(fixture, HttpMethod.Post, "", Person("synthetic.verified"), HttpStatusCode.Created));
        foreach (var (assign, lookup) in new[] { ("departments", 1), ("locations", 1), ("job-titles", 1) })
            await Json(fixture, HttpMethod.Post, $"/{id}/{assign}", new { id = lookup, isPrimary = true }, HttpStatusCode.Created);
        await Json(fixture, HttpMethod.Post, $"/{id}/departments", new { id = 2 }, HttpStatusCode.Created);
        fixture.Change(database =>
        {
            var employee = database.Employees.Single(x => x.Id == id);
            employee.VerificationStatus = "Verified";
            employee.VerifiedByUPN = "AppUser:1";
            employee.VerifiedAt = DateTime.UtcNow;
        });
        var before = EmployeeAudit(fixture).Length;
        foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Put, $"/{id}", Person("synthetic.verified", manager: null, last: "Changed")),
            (HttpMethod.Post, $"/{id}/specialties", new { id = 1 }),
            (HttpMethod.Delete, $"/{id}/departments/2", null),
            (HttpMethod.Patch, $"/{id}/departments/2/primary", null)
        })
            Assert.Equal("urn:dahub:employee:verified", await Problem(fixture, method, route, body, HttpStatusCode.Conflict));
        var view = await Json(fixture, HttpMethod.Get, $"/{id}", null, HttpStatusCode.OK);
        Assert.Equal("Worker", view.GetProperty("legalLastName").GetString());
        Assert.Equal(before, EmployeeAudit(fixture).Length);
    }
}
