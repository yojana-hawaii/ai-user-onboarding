using System.Net;
using System.Text.Json;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>TPL-08 preview endpoint. Matching rules themselves are covered by the TemplateMatcher tests.</summary>
public sealed class TemplatePreviewTests
{
    private static object Template(string name, int? department = null, int? location = null, int? jobTitle = null,
        string sku = "O365_BUSINESS_ESSENTIALS", bool ehr = false, params object[] groups) => new
        {
            name,
            departmentId = department,
            locationId = location,
            jobTitleId = jobTitle,
            m365LicenseSku = sku,
            ehrAccessRequired = ehr,
            groups
        };

    private static object Group(string identifier, bool required = false) =>
        new { groupType = "AD_Security", groupName = "Group " + identifier, groupIdentifier = identifier, isRequired = required };

    private static async Task<JsonElement> Preview(AccessTemplateTests.Fixture fixture, object body) =>
        await fixture.Json(HttpMethod.Post, "/preview", body, HttpStatusCode.OK);

    private static string[] Names(JsonElement result) =>
        result.GetProperty("templates").EnumerateArray().Select(x => x.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task PreviewsMatchedTemplatesAndCumulativeAccessWithoutChanges()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        await fixture.Create(Template("Everyone", groups: Group("all-staff")));
        await fixture.Create(Template("Medical", department: 1, sku: "ENTERPRISEPACK", ehr: true,
            groups: [Group("medical", required: true), Group("all-staff")]));
        await fixture.Create(Template("Medical nurses at clinic", department: 1, location: 1, jobTitle: 1,
            sku: "O365_BUSINESS_PREMIUM", groups: Group("clinic-nurses")));
        await fixture.Create(Template("Dental", department: 2, groups: Group("dental")));
        var retired = await fixture.Create(Template("Retired medical", department: 1, location: 2, groups: Group("retired")));
        await fixture.Json(HttpMethod.Patch, $"/{retired.GetProperty("id").GetInt32()}/deactivate", null, HttpStatusCode.OK);
        var auditBefore = fixture.TemplateAudit().Length;

        var medical = await Preview(fixture, new { departmentId = 1 });
        Assert.Equal(["Everyone", "Medical"], Names(medical));
        Assert.Equal("Department: Synthetic medical", medical.GetProperty("templates")[1].GetProperty("matchedOn").GetString());
        Assert.Equal("ENTERPRISEPACK", medical.GetProperty("m365LicenseSku").GetString());
        Assert.True(medical.GetProperty("ehrAccessRequired").GetBoolean());
        Assert.False(medical.GetProperty("licenseRequiresReview").GetBoolean());
        var groups = medical.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(["all-staff", "medical"], groups.Select(x => x.GetProperty("groupIdentifier").GetString()));
        Assert.Equal(2, groups[0].GetProperty("templateIds").GetArrayLength());
        Assert.True(groups[1].GetProperty("isRequired").GetBoolean());

        // Every criterion a template sets must be in the profile; the inactive template never matches.
        var nurse = await Preview(fixture, new { departmentId = 1, locationId = 1, jobTitleId = 1, specialtyId = 1 });
        Assert.Equal(["Everyone", "Medical", "Medical nurses at clinic"], Names(nurse));
        Assert.Equal("ENTERPRISEPACK", nurse.GetProperty("m365LicenseSku").GetString());
        Assert.Equal(3, nurse.GetProperty("groups").GetArrayLength());
        Assert.Equal(["Everyone"], Names(await Preview(fixture, new { locationId = 2 })));
        Assert.Equal(["Everyone"], Names(await Preview(fixture, new { })));

        Assert.Equal(auditBefore, fixture.TemplateAudit().Length);
        fixture.Change(database => Assert.Equal(5, database.AccessTemplates.Count()));
    }

    [Fact]
    public async Task PreviewWithNoMatchesReturnsEmptyAccess()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        await fixture.Create(Template("Dental", department: 2, groups: Group("dental")));
        var result = await Preview(fixture, new { departmentId = 1 });
        Assert.Empty(Names(result));
        Assert.Equal(0, result.GetProperty("groups").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("m365LicenseSku").ValueKind);
        Assert.False(result.GetProperty("ehrAccessRequired").GetBoolean());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"departmentId":99}""")]
    [InlineData("""{"departmentId":3}""")]
    public async Task RejectsMissingProfilesAndUnknownOrInactiveLookups(string body)
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        using var response = await fixture.Send(HttpMethod.Post, "/preview", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task RequiresAntiforgeryProof()
    {
        using var fixture = new AccessTemplateTests.Fixture();
        await fixture.SignIn();
        using var response = await fixture.Send(HttpMethod.Post, "/preview", new { departmentId = 1 }, csrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
