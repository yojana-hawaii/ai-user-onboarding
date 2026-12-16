using DaHub.Core.Entities;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.AccessTemplates;

public sealed record TemplateReference(int Id, string Name);

/// <summary>Raised when an active template already uses the same four criteria.</summary>
public sealed class DuplicateTemplateCriteriaException(TemplateReference conflict) : Exception
{
    public TemplateReference Conflict { get; } = conflict;
}

/// <summary>Rules shared by template admin, CSV import and the ORG-01 seed importer.</summary>
public static class TemplateRules
{
    public const int LockBusyError = 51010;

    /// <summary>
    /// Serializes every access-template writer for the current transaction. The duplicate rule reads
    /// all active templates, so concurrent writers must not interleave between that read and commit.
    /// </summary>
    public static async Task LockAsync(DaHubDbContext database, CancellationToken cancellationToken)
    {
        if (!database.Database.IsRelational()) return;
        await database.Database.ExecuteSqlRawAsync("""
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = N'DaHub.AccessTemplates', @LockMode = N'Exclusive',
                @LockOwner = N'Transaction', @LockTimeout = 15000;
            IF @result < 0 THROW 51010, N'Access template changes are busy.', 1;
            """, cancellationToken);
    }

    /// <summary>Null criteria are wildcards, so an exact duplicate compares nulls as equal values.</summary>
    public static bool SameCriteria(AccessTemplate left, AccessTemplate right) =>
        left.DepartmentId == right.DepartmentId && left.LocationId == right.LocationId
        && left.JobTitleId == right.JobTitleId && left.SpecialtyId == right.SpecialtyId;

    /// <summary>Two templates overlap when some employee profile could match both.</summary>
    public static bool Overlaps(AccessTemplate left, AccessTemplate right) =>
        Match(left.DepartmentId, right.DepartmentId) && Match(left.LocationId, right.LocationId)
        && Match(left.JobTitleId, right.JobTitleId) && Match(left.SpecialtyId, right.SpecialtyId);

    /// <summary>
    /// Blocks an active exact duplicate and returns other active templates that partially overlap.
    /// The candidate's own row and inactive templates never conflict.
    /// </summary>
    public static async Task<TemplateReference[]> CheckAsync(DaHubDbContext database, AccessTemplate candidate,
        CancellationToken cancellationToken)
    {
        var others = await database.AccessTemplates.AsNoTracking()
            .Where(x => x.IsActive && x.Id != candidate.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var duplicate = others.FirstOrDefault(x => SameCriteria(x, candidate));
        if (candidate.IsActive && duplicate is not null)
            throw new DuplicateTemplateCriteriaException(new TemplateReference(duplicate.Id, duplicate.Name));
        return others.Where(x => Overlaps(x, candidate)).Select(x => new TemplateReference(x.Id, x.Name)).ToArray();
    }

    private static bool Match(int? left, int? right) => left is null || right is null || left == right;
}
