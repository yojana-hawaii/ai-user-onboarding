using System.Data;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.AccessTemplates;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DaHub.Tests.Integration;

/// <summary>Proves the TPL-05 matching query translates and runs on SQL Server under the runtime login.</summary>
internal static class TemplateMatcherSqlAssertions
{
    public static async Task VerifyAsync(string runtimeConnection)
    {
        await using var db = new DaHubDbContext(new DbContextOptionsBuilder<DaHubDbContext>().UseSqlServer(runtimeConnection).Options);
        // Roll back the fixtures so later migration assertions keep their own data.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        Department medical = new() { Name = "Matcher Medical", OUPath = "OU=MatcherMedical,DC=example,DC=test" };
        Department dental = new() { Name = "Matcher Dental", OUPath = "OU=MatcherDental,DC=example,DC=test" };
        JobTitle physician = new() { Title = "Matcher Physician" };
        Specialty pediatrics = new() { Name = "Matcher Pediatrics" };
        db.AddRange(medical, dental, physician, pediatrics);
        await db.SaveChangesAsync();
        // Existing templates on this database must not be confused with the fixtures.
        await db.AccessTemplates.ExecuteUpdateAsync(x => x.SetProperty(t => t.IsActive, false));

        AccessTemplate Template(string name, string sku, int? department = null, int? jobTitle = null, int? specialty = null,
            bool ehr = false, bool active = true) => new()
            {
                Name = name,
                M365LicenseSku = sku,
                DepartmentId = department,
                JobTitleId = jobTitle,
                SpecialtyId = specialty,
                EHRAccessRequired = ehr,
                IsActive = active,
                CreatedByUPN = "synthetic.admin@example.test"
            };
        var everyone = Template("Matcher everyone", "O365_BUSINESS_ESSENTIALS");
        var medicalPhysician = Template("Matcher medical physician", "ENTERPRISEPACK", medical.Id, physician.Id, ehr: true);
        var dentalOnly = Template("Matcher dental", "O365_BUSINESS_PREMIUM", dental.Id);
        var specialist = Template("Matcher pediatrics", "O365_BUSINESS_PREMIUM", specialty: pediatrics.Id);
        var inactive = Template("Matcher inactive", "ENTERPRISEPACK", active: false);
        db.AccessTemplates.AddRange(everyone, medicalPhysician, dentalOnly, specialist, inactive);
        await db.SaveChangesAsync();
        db.AccessTemplateGroups.AddRange(
            new AccessTemplateGroup { TemplateId = everyone.Id, GroupType = "AD_Security", GroupName = "Matcher staff", GroupIdentifier = "matcher-staff", IsRequired = true },
            new AccessTemplateGroup { TemplateId = medicalPhysician.Id, GroupType = "AD_Security", GroupName = "Matcher staff", GroupIdentifier = "MATCHER-STAFF" },
            new AccessTemplateGroup { TemplateId = medicalPhysician.Id, GroupType = "Entra_Group", GroupName = "Matcher clinical", GroupIdentifier = "matcher-clinical" },
            new AccessTemplateGroup { TemplateId = inactive.Id, GroupType = "AD_Security", GroupName = "Matcher inactive", GroupIdentifier = "matcher-inactive" });
        await db.SaveChangesAsync();

        var employee = new Employee
        {
            LegalFirstName = "Synthetic",
            LegalLastName = "Matcher",
            Username = "synthetic-template-matcher",
            Email = "synthetic-template-matcher@example.test",
            EmploymentType = "FT"
        };
        db.Employees.Add(employee);
        await db.SaveChangesAsync();
        db.AddRange(new EmployeeDepartment { EmployeeId = employee.Id, DepartmentId = medical.Id, IsPrimary = true },
            new EmployeeJobTitle { EmployeeId = employee.Id, JobTitleId = physician.Id, IsPrimary = true, AssignedBy = "synthetic.hr@example.test" });
        await db.SaveChangesAsync();

        var access = await TemplateMatcher.MatchEmployeeAsync(db, employee.Id);
        Assert.Equal([everyone.Id, medicalPhysician.Id], access.Templates.Select(x => x.Id));
        Assert.Equal("Department: Matcher Medical, JobTitle: Matcher Physician", access.Templates[1].MatchedOn);
        Assert.Equal("ENTERPRISEPACK", access.M365LicenseSku);
        Assert.True(access.EHRAccessRequired);
        Assert.Equal(2, access.Groups.Count);
        Assert.Equal([everyone.Id, medicalPhysician.Id], Assert.Single(access.Groups, x => x.GroupType == "AD_Security").TemplateIds);

        var hypothetical = await TemplateMatcher.MatchAsync(db, new([dental.Id, medical.Id], [], [], [pediatrics.Id]));
        Assert.Equal([everyone.Id, dentalOnly.Id, specialist.Id], hypothetical.Templates.Select(x => x.Id));
        Assert.Equal("O365_BUSINESS_PREMIUM", hypothetical.M365LicenseSku);
        Assert.False(hypothetical.EHRAccessRequired);

        await transaction.RollbackAsync();
    }
}
