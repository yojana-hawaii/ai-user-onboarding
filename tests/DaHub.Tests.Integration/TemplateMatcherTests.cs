using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.AccessTemplates;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace DaHub.Tests.Integration;

public sealed class TemplateMatcherTests
{
    private sealed record Catalog(int Medical, int Dental, int Main, int North, int Physician, int Assistant, int Pediatrics);

    private static DaHubDbContext Open() => new(new DbContextOptionsBuilder<DaHubDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static async Task<Catalog> SeedLookupsAsync(DaHubDbContext db)
    {
        Department medical = new() { Name = "Synthetic Medical", OUPath = "OU=Medical,DC=example,DC=test" };
        Department dental = new() { Name = "Synthetic Dental", OUPath = "OU=Dental,DC=example,DC=test" };
        Location main = new() { Name = "Synthetic Main", SiteCode = "SYN-MAIN" };
        Location north = new() { Name = "Synthetic North", SiteCode = "SYN-NORTH" };
        JobTitle physician = new() { Title = "Synthetic Physician" };
        JobTitle assistant = new() { Title = "Synthetic Assistant" };
        Specialty pediatrics = new() { Name = "Synthetic Pediatrics" };
        db.AddRange(medical, dental, main, north, physician, assistant, pediatrics);
        await db.SaveChangesAsync();
        return new(medical.Id, dental.Id, main.Id, north.Id, physician.Id, assistant.Id, pediatrics.Id);
    }

    private static AccessTemplate Template(string name, string sku = "O365_BUSINESS_ESSENTIALS", int? department = null,
        int? location = null, int? jobTitle = null, int? specialty = null, bool ehr = false, bool active = true) => new()
        {
            Name = name,
            M365LicenseSku = sku,
            DepartmentId = department,
            LocationId = location,
            JobTitleId = jobTitle,
            SpecialtyId = specialty,
            EHRAccessRequired = ehr,
            IsActive = active,
            CreatedByUPN = "synthetic.admin@example.test"
        };

    private static async Task<int> EmployeeAsync(DaHubDbContext db, string username, int[] departments, int[] locations,
        int[] jobTitles, int[] specialties)
    {
        var employee = new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = username,
            Username = username,
            Email = $"{username}@example.test",
            EmploymentType = "FT"
        };
        db.Employees.Add(employee);
        await db.SaveChangesAsync();
        db.AddRange(departments.Select((x, i) => new EmployeeDepartment { EmployeeId = employee.Id, DepartmentId = x, IsPrimary = i == 0 }));
        db.AddRange(locations.Select((x, i) => new EmployeeLocation { EmployeeId = employee.Id, LocationId = x, IsPrimary = i == 0 }));
        db.AddRange(jobTitles.Select((x, i) => new EmployeeJobTitle
        { EmployeeId = employee.Id, JobTitleId = x, IsPrimary = i == 0, AssignedBy = "synthetic.hr@example.test" }));
        db.AddRange(specialties.Select((x, i) => new EmployeeSpecialty
        { EmployeeId = employee.Id, SpecialtyId = x, IsPrimary = i == 0, AssignedBy = "synthetic.hr@example.test" }));
        await db.SaveChangesAsync();
        return employee.Id;
    }

    [Fact]
    public async Task NullDepartmentMatchesMedicalAndDentalWhileSpecificDepartmentMatchesOnlyMedical()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        var anyDepartment = Template("Any department");
        var medicalOnly = Template("Medical only", department: c.Medical);
        db.AccessTemplates.AddRange(anyDepartment, medicalOnly);
        await db.SaveChangesAsync();
        var medical = await EmployeeAsync(db, "medical", [c.Medical], [c.Main], [c.Physician], []);
        var dental = await EmployeeAsync(db, "dental", [c.Dental], [c.Main], [c.Physician], []);

        var medicalAccess = await TemplateMatcher.MatchEmployeeAsync(db, medical);
        var dentalAccess = await TemplateMatcher.MatchEmployeeAsync(db, dental);

        Assert.Equal([anyDepartment.Id, medicalOnly.Id], medicalAccess.Templates.Select(x => x.Id));
        Assert.Equal("All employees (no criteria)", medicalAccess.Templates[0].MatchedOn);
        Assert.Equal("Department: Synthetic Medical", medicalAccess.Templates[1].MatchedOn);
        Assert.Equal([anyDepartment.Id], dentalAccess.Templates.Select(x => x.Id));
    }

    [Fact]
    public async Task NoMatchReturnsAnEmptyList()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        db.AccessTemplates.Add(Template("Dental", department: c.Dental));
        await db.SaveChangesAsync();
        var employee = await EmployeeAsync(db, "nomatch", [c.Medical], [c.Main], [c.Physician], []);

        var access = await TemplateMatcher.MatchEmployeeAsync(db, employee);

        Assert.Empty(access.Templates);
        Assert.Empty(access.Groups);
        Assert.Null(access.M365LicenseSku);
        Assert.False(access.EHRAccessRequired);
    }

    [Fact]
    public async Task EveryNonNullCriterionMustMatch()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        var exact = Template("Medical physician at main with pediatrics", department: c.Medical, location: c.Main,
            jobTitle: c.Physician, specialty: c.Pediatrics);
        var wrongLocation = Template("Medical at north", department: c.Medical, location: c.North);
        var needsSpecialty = Template("Assistant with pediatrics", jobTitle: c.Assistant, specialty: c.Pediatrics);
        db.AccessTemplates.AddRange(exact, wrongLocation, needsSpecialty);
        await db.SaveChangesAsync();
        var withSpecialty = await EmployeeAsync(db, "specialist", [c.Medical], [c.Main], [c.Physician], [c.Pediatrics]);
        var withoutSpecialty = await EmployeeAsync(db, "generalist", [c.Medical], [c.Main], [c.Physician, c.Assistant], []);

        var first = await TemplateMatcher.MatchEmployeeAsync(db, withSpecialty);
        var second = await TemplateMatcher.MatchEmployeeAsync(db, withoutSpecialty);

        var match = Assert.Single(first.Templates);
        Assert.Equal(exact.Id, match.Id);
        Assert.Equal("Department: Synthetic Medical, Location: Synthetic Main, JobTitle: Synthetic Physician, Specialty: Synthetic Pediatrics",
            match.MatchedOn);
        Assert.Empty(second.Templates);
    }

    [Fact]
    public async Task ThreeMatchesAreAllReturnedWithResolvedAccess()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        var allStaff = Template("All staff");
        var medical = Template("Medical", "ENTERPRISEPACK", department: c.Medical, ehr: true);
        var dentalTemplate = Template("Dental", "O365_BUSINESS_PREMIUM", department: c.Dental);
        var inactive = Template("Inactive all staff", "ENTERPRISEPACK", active: false);
        db.AccessTemplates.AddRange(allStaff, medical, dentalTemplate, inactive);
        await db.SaveChangesAsync();
        db.AccessTemplateGroups.AddRange(
            new AccessTemplateGroup { TemplateId = allStaff.Id, GroupType = "AD_Security", GroupName = "All staff", GroupIdentifier = "all-staff", IsRequired = true },
            new AccessTemplateGroup { TemplateId = medical.Id, GroupType = "AD_Security", GroupName = "All staff", GroupIdentifier = "ALL-STAFF" },
            new AccessTemplateGroup { TemplateId = medical.Id, GroupType = "Entra_Group", GroupName = "Medical", GroupIdentifier = "medical" },
            new AccessTemplateGroup { TemplateId = dentalTemplate.Id, GroupType = "AD_Security", GroupName = "Dental", GroupIdentifier = "dental" },
            new AccessTemplateGroup { TemplateId = inactive.Id, GroupType = "AD_Security", GroupName = "Inactive", GroupIdentifier = "inactive" });
        await db.SaveChangesAsync();
        var employee = await EmployeeAsync(db, "twodepartments", [c.Medical, c.Dental], [c.Main], [c.Physician], []);

        var access = await TemplateMatcher.MatchEmployeeAsync(db, employee);

        Assert.Equal([allStaff.Id, medical.Id, dentalTemplate.Id], access.Templates.Select(x => x.Id));
        Assert.Equal("ENTERPRISEPACK", access.M365LicenseSku);
        Assert.True(access.EHRAccessRequired);
        Assert.Equal(["all-staff", "dental", "medical"], access.Groups.Select(x => x.GroupIdentifier).Order(StringComparer.Ordinal));
        var shared = Assert.Single(access.Groups, x => x.GroupIdentifier == "all-staff");
        Assert.True(shared.IsRequired);
        Assert.Equal([allStaff.Id, medical.Id], shared.TemplateIds);
        Assert.DoesNotContain(access.Groups, x => x.GroupIdentifier == "inactive");
    }

    [Fact]
    public async Task AllNullTemplateMatchesAnEmployeeWithoutAssignments()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        var allStaff = Template("All staff");
        db.AccessTemplates.AddRange(allStaff, Template("Medical", department: c.Medical));
        await db.SaveChangesAsync();
        var employee = await EmployeeAsync(db, "unassigned", [], [], [], []);

        var access = await TemplateMatcher.MatchEmployeeAsync(db, employee);

        Assert.Equal([allStaff.Id], access.Templates.Select(x => x.Id));
        Assert.Equal("O365_BUSINESS_ESSENTIALS", access.M365LicenseSku);
    }

    [Fact]
    public async Task ProfileMatchingAcceptsHypotheticalIdsAndUnknownEmployeeIsRejected()
    {
        await using var db = Open();
        var c = await SeedLookupsAsync(db);
        var north = Template("North", location: c.North);
        db.AccessTemplates.Add(north);
        await db.SaveChangesAsync();

        var access = await TemplateMatcher.MatchAsync(db, new([], [c.North, c.North], [], []));

        Assert.Equal([north.Id], access.Templates.Select(x => x.Id));
        Assert.Equal("Location: Synthetic North", access.Templates[0].MatchedOn);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => TemplateMatcher.MatchEmployeeAsync(db, 9999));
    }
}
