using DaHub.Core.AccessTemplates;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DaHub.Infrastructure.AccessTemplates;

/// <summary>Department, location, job title and specialty IDs that templates are matched against.</summary>
public sealed record TemplateProfile(IReadOnlyCollection<int> DepartmentIds, IReadOnlyCollection<int> LocationIds,
    IReadOnlyCollection<int> JobTitleIds, IReadOnlyCollection<int> SpecialtyIds);

/// <summary>
/// TPL-05 additive matching: every active template whose non-null criteria all match the profile applies.
/// A null criterion matches any value, including a profile with no assignment for that dimension.
/// </summary>
public static class TemplateMatcher
{
    public static async Task<TemplateProfile> ProfileAsync(DaHubDbContext db, int employeeId, CancellationToken cancellationToken = default)
    {
        if (!await db.Employees.AnyAsync(x => x.Id == employeeId, cancellationToken).ConfigureAwait(false))
            throw new KeyNotFoundException($"Employee {employeeId} does not exist.");
        return new(
            await db.EmployeeDepartments.Where(x => x.EmployeeId == employeeId).Select(x => x.DepartmentId).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.EmployeeLocations.Where(x => x.EmployeeId == employeeId).Select(x => x.LocationId).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.EmployeeJobTitles.Where(x => x.EmployeeId == employeeId).Select(x => x.JobTitleId).ToListAsync(cancellationToken).ConfigureAwait(false),
            await db.EmployeeSpecialties.Where(x => x.EmployeeId == employeeId).Select(x => x.SpecialtyId).ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public static async Task<ResolvedAccess> MatchEmployeeAsync(DaHubDbContext db, int employeeId, CancellationToken cancellationToken = default) =>
        await MatchAsync(db, await ProfileAsync(db, employeeId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public static async Task<ResolvedAccess> MatchAsync(DaHubDbContext db, TemplateProfile profile, CancellationToken cancellationToken = default)
    {
        var departments = profile.DepartmentIds.Distinct().ToList();
        var locations = profile.LocationIds.Distinct().ToList();
        var jobTitles = profile.JobTitleIds.Distinct().ToList();
        var specialties = profile.SpecialtyIds.Distinct().ToList();

        var templates = await db.AccessTemplates.AsNoTracking()
            .Where(t => t.IsActive
                && (t.DepartmentId == null || departments.Contains(t.DepartmentId.Value))
                && (t.LocationId == null || locations.Contains(t.LocationId.Value))
                && (t.JobTitleId == null || jobTitles.Contains(t.JobTitleId.Value))
                && (t.SpecialtyId == null || specialties.Contains(t.SpecialtyId.Value)))
            .OrderBy(t => t.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (templates.Count == 0) return AccessResolution.Resolve([]);

        var ids = templates.Select(x => x.Id).ToList();
        var groups = (await db.AccessTemplateGroups.AsNoTracking().Where(x => ids.Contains(x.TemplateId))
                .OrderBy(x => x.Id).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(x => x.TemplateId);

        var departmentIds = templates.Where(x => x.DepartmentId != null).Select(x => x.DepartmentId!.Value).Distinct().ToList();
        var locationIds = templates.Where(x => x.LocationId != null).Select(x => x.LocationId!.Value).Distinct().ToList();
        var jobTitleIds = templates.Where(x => x.JobTitleId != null).Select(x => x.JobTitleId!.Value).Distinct().ToList();
        var specialtyIds = templates.Where(x => x.SpecialtyId != null).Select(x => x.SpecialtyId!.Value).Distinct().ToList();
        var departmentNames = await db.Departments.AsNoTracking().Where(x => departmentIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken).ConfigureAwait(false);
        var locationNames = await db.Locations.AsNoTracking().Where(x => locationIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken).ConfigureAwait(false);
        var jobTitleNames = await db.JobTitles.AsNoTracking().Where(x => jobTitleIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken).ConfigureAwait(false);
        var specialtyNames = await db.Specialties.AsNoTracking().Where(x => specialtyIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken).ConfigureAwait(false);

        return AccessResolution.Resolve(templates.Select(t => new MatchedTemplate(t.Id, t.Name, t.Version, t.M365LicenseSku,
            t.EHRAccessRequired,
            AccessResolution.MatchedOn(Name(departmentNames, t.DepartmentId), Name(locationNames, t.LocationId),
                Name(jobTitleNames, t.JobTitleId), Name(specialtyNames, t.SpecialtyId)),
            groups[t.Id].Select(g => new MatchedGroup(g.GroupType, g.GroupName, g.GroupIdentifier, g.IsRequired)).ToList())));
    }

    // Foreign keys guarantee the lookup row exists, so a missing name can only come from a concurrent delete.
    private static string? Name(Dictionary<int, string> names, int? id) =>
        id is null ? null : names.TryGetValue(id.Value, out var name) ? name : $"#{id.Value}";
}
