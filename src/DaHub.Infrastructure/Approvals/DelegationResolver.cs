using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DaHub.Infrastructure.Approvals;

/// <summary>Who may decide for a manager at an instant, and in which capacity. Never an approval in itself.</summary>
public sealed record ApproverResolution(bool Allowed, string? ApproverRole, int? DelegationId, string? Reason)
{
    public static ApproverResolution Denied(string reason) => new(false, null, null, reason);
}

/// <summary>
/// APR-01 delegation resolution. Eligibility is re-read at decision time: a delegation counts only while it is
/// unrevoked and its half-open [StartsAt, EndsAt) window contains the instant, and only for an active app user who
/// still holds approvals.action and is not the request subject. Routing deadlines and the original manager's
/// escalation hierarchy are owned by the approval row and are never read or changed here.
/// </summary>
public sealed class DelegationResolver(DaHubDbContext database)
{
    public const string ApprovePermission = "approvals.action";

    /// <summary>An active app user whose active role grants an active approvals.action permission.</summary>
    public Task<bool> IsEligibleAsync(int userId, CancellationToken cancellationToken) =>
        (from user in database.AppUsers.AsNoTracking()
         join assignment in database.AppUserRoles on user.Id equals assignment.UserId
         join role in database.AppRoles on assignment.RoleId equals role.Id
         join grant in database.AppRolePermissions on role.Id equals grant.RoleId
         join permission in database.AppPermissions on grant.PermissionId equals permission.Id
         where user.Id == userId && user.IsActive && role.IsActive && permission.IsActive && permission.Name == ApprovePermission
         select user.Id).AnyAsync(cancellationToken);

    /// <summary>The delegation in force for a manager at an instant whose delegate is still eligible, if any.</summary>
    public async Task<(int DelegationId, int DelegateUserId)?> CurrentAsync(int managerEmployeeId, DateTime atUtc,
        CancellationToken cancellationToken)
    {
        var delegation = await database.ApprovalDelegations.AsNoTracking()
            .Where(x => x.ManagerEmployeeId == managerEmployeeId && x.RevokedAt == null && x.StartsAt <= atUtc && atUtc < x.EndsAt)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.DelegateUserId })
            .FirstOrDefaultAsync(cancellationToken);
        if (delegation is null || !await IsEligibleAsync(delegation.DelegateUserId, cancellationToken))
            return null;
        var delegateEmployee = await database.AppUsers.AsNoTracking()
            .Where(x => x.Id == delegation.DelegateUserId).Select(x => x.EmployeeId).SingleAsync(cancellationToken);
        return delegateEmployee == managerEmployeeId ? null : (delegation.Id, delegation.DelegateUserId);
    }

    /// <summary>
    /// Whether an app user may decide an approval routed to a manager for a request about a subject employee.
    /// The request subject can never decide their own request, as the manager or as a delegate.
    /// </summary>
    public async Task<ApproverResolution> ResolveAsync(int actorUserId, int managerEmployeeId, int subjectEmployeeId,
        DateTime atUtc, CancellationToken cancellationToken)
    {
        var actor = await database.AppUsers.AsNoTracking()
            .Where(x => x.Id == actorUserId).Select(x => new { x.EmployeeId }).SingleOrDefaultAsync(cancellationToken);
        if (actor is null || !await IsEligibleAsync(actorUserId, cancellationToken))
            return ApproverResolution.Denied("ineligible");
        if (actor.EmployeeId == subjectEmployeeId)
            return ApproverResolution.Denied("self-approval");
        if (actor.EmployeeId == managerEmployeeId)
            return new(true, "Manager", null, null);
        var current = await CurrentAsync(managerEmployeeId, atUtc, cancellationToken);
        return current?.DelegateUserId == actorUserId
            ? new(true, "Delegate", current.Value.DelegationId, null)
            : ApproverResolution.Denied("not-assigned");
    }
}
