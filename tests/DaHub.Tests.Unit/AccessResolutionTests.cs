using DaHub.Core.AccessTemplates;
using Xunit;

namespace DaHub.Tests.Unit;

public sealed class AccessResolutionTests
{
    private static MatchedTemplate Template(int id, string sku, bool ehr = false, params MatchedGroup[] groups) =>
        new(id, $"Template {id}", 1, sku, ehr, "All employees (no criteria)", groups);

    private static MatchedGroup Group(string identifier, bool required = false, string type = "AD_Security") =>
        new(type, $"Group {identifier}", identifier, required);

    [Fact]
    public void NoMatchResolvesToEmptyAccess()
    {
        var access = AccessResolution.Resolve([]);
        Assert.Empty(access.Templates);
        Assert.Empty(access.Groups);
        Assert.Null(access.M365LicenseSku);
        Assert.Empty(access.CandidateLicenseSkus);
        Assert.False(access.LicenseRequiresReview);
        Assert.False(access.EHRAccessRequired);
    }

    [Fact]
    public void BusinessBasicAndE3ResolveToE3()
    {
        var access = AccessResolution.Resolve([Template(1, "O365_BUSINESS_ESSENTIALS"), Template(2, "ENTERPRISEPACK")]);
        Assert.Equal("ENTERPRISEPACK", access.M365LicenseSku);
        Assert.False(access.LicenseRequiresReview);
        Assert.Equal(["ENTERPRISEPACK", "O365_BUSINESS_ESSENTIALS"], access.CandidateLicenseSkus);
    }

    [Theory]
    [InlineData("O365_BUSINESS_ESSENTIALS", "O365_BUSINESS_PREMIUM", "O365_BUSINESS_PREMIUM")]
    [InlineData("O365_BUSINESS_PREMIUM", "ENTERPRISEPACK", "ENTERPRISEPACK")]
    [InlineData("enterprisepack", "O365_BUSINESS_ESSENTIALS", "enterprisepack")]
    public void HighestRankedTierWins(string first, string second, string expected)
    {
        Assert.Equal(expected, AccessResolution.Resolve([Template(1, first), Template(2, second)]).M365LicenseSku);
        Assert.Equal(expected, AccessResolution.Resolve([Template(2, first), Template(1, second)]).M365LicenseSku);
    }

    [Fact]
    public void TierOrderFollowsTheDataModel()
    {
        Assert.Equal(1, AccessResolution.LicenseTier("O365_BUSINESS_ESSENTIALS"));
        Assert.Equal(2, AccessResolution.LicenseTier(" o365_business_premium "));
        Assert.Equal(3, AccessResolution.LicenseTier("ENTERPRISEPACK"));
        Assert.Null(AccessResolution.LicenseTier("DESKLESSPACK"));
        Assert.Null(AccessResolution.LicenseTier("synthetic-sku"));
    }

    [Fact]
    public void SameSkuOnEveryTemplateResolvesEvenWhenUnranked()
    {
        var access = AccessResolution.Resolve([Template(1, "DESKLESSPACK"), Template(2, "desklesspack")]);
        Assert.Equal("DESKLESSPACK", access.M365LicenseSku);
        Assert.False(access.LicenseRequiresReview);
    }

    [Theory]
    [InlineData("DESKLESSPACK")]
    [InlineData("synthetic-sku")]
    public void UnrankedSkuMixedWithAnotherRequiresItReview(string unranked)
    {
        var access = AccessResolution.Resolve([Template(1, "ENTERPRISEPACK"), Template(2, unranked)]);
        Assert.Null(access.M365LicenseSku);
        Assert.True(access.LicenseRequiresReview);
        Assert.Equal(2, access.CandidateLicenseSkus.Count);
    }

    [Fact]
    public void EhrFlagIsTrueWhenAnyTemplateSetsIt()
    {
        Assert.True(AccessResolution.Resolve([Template(1, "ENTERPRISEPACK"), Template(2, "ENTERPRISEPACK", ehr: true)]).EHRAccessRequired);
        Assert.True(AccessResolution.Resolve([Template(1, "ENTERPRISEPACK", ehr: true)]).EHRAccessRequired);
        Assert.False(AccessResolution.Resolve([Template(1, "ENTERPRISEPACK"), Template(2, "ENTERPRISEPACK")]).EHRAccessRequired);
    }

    [Fact]
    public void GroupsAreUnionedAndDeduplicatedWithoutSuppression()
    {
        var access = AccessResolution.Resolve([
            Template(2, "ENTERPRISEPACK", false, Group("shared"), Group("second-only")),
            Template(1, "ENTERPRISEPACK", false, Group("SHARED", required: true), Group("first-only"),
                Group("shared", type: "Entra_Group"))
        ]);

        Assert.Equal([1, 2], access.Templates.Select(x => x.Id));
        Assert.Equal(4, access.Groups.Count);
        var shared = Assert.Single(access.Groups, x => x.GroupType == "AD_Security" && x.GroupIdentifier == "SHARED");
        Assert.True(shared.IsRequired);
        Assert.Equal([1, 2], shared.TemplateIds);
        Assert.Single(access.Groups, x => x.GroupType == "Entra_Group");
        Assert.Contains(access.Groups, x => x.GroupIdentifier == "first-only" && x.TemplateIds.SequenceEqual([1]));
        Assert.Contains(access.Groups, x => x.GroupIdentifier == "second-only" && x.TemplateIds.SequenceEqual([2]));
    }

    [Fact]
    public void MatchedOnNamesEachSetCriterion()
    {
        Assert.Equal("All employees (no criteria)", AccessResolution.MatchedOn(null, null, null, null));
        Assert.Equal("Department: Medical", AccessResolution.MatchedOn("Medical", null, null, null));
        Assert.Equal("Department: Medical, Location: Main, JobTitle: Physician, Specialty: Pediatrics",
            AccessResolution.MatchedOn("Medical", "Main", "Physician", "Pediatrics"));
        Assert.Equal("Location: Main, Specialty: Pediatrics", AccessResolution.MatchedOn(null, "Main", null, "Pediatrics"));
    }

    [Fact]
    public void MatchedOnFitsTheStoredColumn()
    {
        var text = AccessResolution.MatchedOn(new string('d', 100), new string('l', 150), new string('j', 150), new string('s', 150));
        Assert.Equal(AccessResolution.MaxMatchedOnLength, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }
}
