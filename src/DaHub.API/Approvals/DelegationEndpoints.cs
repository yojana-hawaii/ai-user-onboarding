using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.API.Authorization;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Approvals;

public sealed record AssignDelegationInput(int? ManagerEmployeeId, int DelegateUserId, DateTime StartsAt, DateTime EndsAt);
public sealed record DelegationView(int Id, int DelegateUserId, string DelegateName, string AssignedByUPN, DateTime StartsAt,
    DateTime EndsAt, DateTime CreatedAt, DateTime? RevokedAt, string? RevokedByUPN, string Status);
public sealed record DelegationList(int ManagerEmployeeId, string ManagerName, DelegationView[] Delegations);
public sealed record DelegateOption(int Id, string DisplayName);
public sealed record ManagerOption(int Id, string Name, string Username);

/// <summary>
/// APR-01 dated approval delegation. A manager manages their own delegations (approvals.delegate.own); HR and Admin
/// assign backups for any manager (approvals.delegate.manage). Saved delegations are never edited: change dates by
/// revoking and assigning again. Assignment and revocation are audited with the assigning or revoking actor.
/// </summary>
public static class DelegationEndpoints
{
    /// <summary>Clock skew allowed for a start time entered as "now"; anything earlier would backdate authority.</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromMinutes(5);

    private sealed class DelegationInputException(string message) : Exception(message);
    private sealed class DelegationConflictException(string type, string title) : Exception(title)
    {
        public string Type { get; } = type;
    }
    private sealed class NotFoundException : Exception;
    private sealed class ForbiddenException : Exception;

    public static void MapDelegations(this WebApplication app)
    {
        var group = app.MapGroup("/api/delegations");

        group.MapGet("", (int? managerId, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var manager = await ManagerAsync(context, database, managerId);
                var now = clock.GetUtcNow().UtcDateTime;
                var name = await database.Employees.AsNoTracking().Where(x => x.Id == manager)
                    .Select(x => (x.PreferredName ?? x.LegalFirstName) + " " + x.LegalLastName).SingleAsync(context.RequestAborted);
                var rows = await (from delegation in database.ApprovalDelegations.AsNoTracking()
                                  join user in database.AppUsers on delegation.DelegateUserId equals user.Id
                                  where delegation.ManagerEmployeeId == manager
                                  orderby delegation.StartsAt descending, delegation.Id descending
                                  select new { delegation, user.DisplayName }).ToListAsync(context.RequestAborted);
                return Results.Ok(new DelegationList(manager, name, [.. rows.Select(x => new DelegationView(x.delegation.Id,
                    x.delegation.DelegateUserId, x.DisplayName, x.delegation.AssignedByUPN, AsUtc(x.delegation.StartsAt),
                    AsUtc(x.delegation.EndsAt), AsUtc(x.delegation.CreatedAt),
                    x.delegation.RevokedAt is { } revokedAt ? AsUtc(revokedAt) : null, x.delegation.RevokedByUPN,
                    Status(x.delegation, now)))]));
            }));

        group.MapGet("/delegates", (int? managerId, string? search, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var manager = await ManagerAsync(context, database, managerId);
                var term = Search(search);
                var options = await (from user in database.AppUsers.AsNoTracking()
                                     join assignment in database.AppUserRoles on user.Id equals assignment.UserId
                                     join role in database.AppRoles on assignment.RoleId equals role.Id
                                     join grant in database.AppRolePermissions on role.Id equals grant.RoleId
                                     join permission in database.AppPermissions on grant.PermissionId equals permission.Id
                                     where user.IsActive && role.IsActive && permission.IsActive
                                         && permission.Name == DelegationResolver.ApprovePermission
                                         && (user.EmployeeId == null || user.EmployeeId != manager)
                                         && (term == null || user.DisplayName.Contains(term))
                                     select new { user.Id, user.DisplayName })
                    .Distinct().OrderBy(x => x.DisplayName).ThenBy(x => x.Id).Take(25).ToListAsync(context.RequestAborted);
                return Results.Ok(options.Select(x => new DelegateOption(x.Id, x.DisplayName)));
            }));

        group.MapGet("/managers", (string? search, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var term = Search(search);
                return Results.Ok(await database.Employees.AsNoTracking()
                    .Where(x => term == null || x.LegalFirstName.Contains(term) || x.LegalLastName.Contains(term)
                        || (x.PreferredName != null && x.PreferredName.Contains(term)) || x.Username.Contains(term))
                    .OrderBy(x => x.LegalLastName).ThenBy(x => x.LegalFirstName).ThenBy(x => x.Id).Take(25)
                    .Select(x => new ManagerOption(x.Id, (x.PreferredName ?? x.LegalFirstName) + " " + x.LegalLastName, x.Username))
                    .ToArrayAsync(context.RequestAborted));
            })).RequireAuthorization("Permission:approvals.delegate.manage");

        group.MapPost("", (AssignDelegationInput? input, HttpContext context, DaHubDbContext database,
            DelegationResolver resolver, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                if (input is null) throw new DelegationInputException("Delegation details are required.");
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var manager = await ManagerAsync(context, database, input.ManagerEmployeeId);
                var now = clock.GetUtcNow().UtcDateTime;
                var (startsAt, endsAt) = (Utc(input.StartsAt), Utc(input.EndsAt));
                if (endsAt <= startsAt) throw new DelegationInputException("The end must be after the start.");
                if (endsAt <= now) throw new DelegationInputException("The end must be in the future.");
                if (startsAt < now - StartTolerance) throw new DelegationInputException("The start cannot be in the past.");

                var delegateEmployee = await database.AppUsers.Where(x => x.Id == input.DelegateUserId)
                    .Select(x => new { x.EmployeeId }).SingleOrDefaultAsync(cancellationToken);
                if (delegateEmployee is null || !await resolver.IsEligibleAsync(input.DelegateUserId, cancellationToken))
                    throw new DelegationInputException("The delegate must be an active app user who can approve requests.");
                if (delegateEmployee.EmployeeId == manager)
                    throw new DelegationInputException("A manager cannot delegate to themselves.");
                // Half-open windows: one delegation may end exactly when the next starts.
                if (await database.ApprovalDelegations.AnyAsync(x => x.ManagerEmployeeId == manager && x.RevokedAt == null
                    && x.StartsAt < endsAt && startsAt < x.EndsAt, cancellationToken))
                    throw new DelegationConflictException("overlap", "This manager already has a delegation in that period");

                var (actor, upn) = Actor(context);
                var delegation = new ApprovalDelegation
                {
                    ManagerEmployeeId = manager,
                    DelegateUserId = input.DelegateUserId,
                    AssignedByUPN = upn,
                    StartsAt = startsAt,
                    EndsAt = endsAt,
                    CreatedAt = now
                };
                database.ApprovalDelegations.Add(delegation);
                await database.SaveChangesAsync(cancellationToken);
                Audit(database, actor, upn, now, "ApprovalDelegateAssigned", new
                {
                    DelegationId = delegation.Id,
                    ManagerEmployeeId = manager,
                    input.DelegateUserId,
                    StartsAt = startsAt,
                    EndsAt = endsAt
                });
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Created($"/api/delegations?managerId={manager}", new { id = delegation.Id });
            }));

        group.MapPost("/{id:int}/revoke", (int id, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var delegation = await database.ApprovalDelegations.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
                    ?? throw new NotFoundException();
                await AuthorizeAsync(context, delegation.ManagerEmployeeId);
                var now = clock.GetUtcNow().UtcDateTime;
                if (delegation.RevokedAt is not null)
                    throw new DelegationConflictException("revoked", "This delegation is already revoked");
                if (delegation.EndsAt <= now)
                    throw new DelegationConflictException("expired", "This delegation has already ended");
                var (actor, upn) = Actor(context);
                delegation.RevokedAt = now;
                delegation.RevokedByUPN = upn;
                Audit(database, actor, upn, now, "ApprovalDelegateRevoked", new
                {
                    DelegationId = id,
                    delegation.ManagerEmployeeId,
                    delegation.DelegateUserId
                });
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Ok(new { id, revokedAt = AsUtc(now) });
            }));
    }

    public static string Status(ApprovalDelegation delegation, DateTime now) =>
        delegation.RevokedAt is not null ? "Revoked"
        : delegation.EndsAt <= now ? "Expired"
        : delegation.StartsAt > now ? "Scheduled"
        : "Active";

    /// <summary>The manager the caller acts for: the requested one, or their own linked employee record.</summary>
    private static async Task<int> ManagerAsync(HttpContext context, DaHubDbContext database, int? managerId)
    {
        var manager = managerId ?? await database.AppUsers.AsNoTracking()
            .Where(x => x.Id == Actor(context).Id).Select(x => x.EmployeeId).SingleOrDefaultAsync(context.RequestAborted);
        if (manager is null)
        {
            // No employee has ID 0, so only HR/Admin backup authority passes; others learn nothing more.
            await AuthorizeAsync(context, 0);
            throw new DelegationInputException("Choose a manager; your account is not linked to an employee record.");
        }
        await AuthorizeAsync(context, manager.Value);
        if (!await database.Employees.AnyAsync(x => x.Id == manager, context.RequestAborted))
            throw new NotFoundException();
        return manager.Value;
    }

    private static async Task AuthorizeAsync(HttpContext context, int manager)
    {
        var result = await context.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(context.User, new DelegateAssignment(manager), "Delegation");
        if (!result.Succeeded) throw new ForbiddenException();
    }

    // SQL Server returns datetime2 without a kind; stored values are UTC and must serialize with "Z".
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => throw new DelegationInputException("Times must include a UTC offset.")
    };

    private static string? Search(string? search)
    {
        var term = search?.Trim();
        if (term?.Length > 100 || term?.Any(char.IsControl) == true)
            throw new DelegationInputException("Search must be at most 100 characters without control characters.");
        return string.IsNullOrEmpty(term) ? null : term;
    }

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

    // Identifiers and the validity window only.
    private static void Audit(DaHubDbContext database, int actor, string upn, DateTime now, string action, object detail) =>
        database.AuditLog.Add(new AuditLogEntry
        {
            ActorUserId = actor,
            ActorUPN = upn,
            ActionType = action,
            AffectedSystem = "App",
            Result = "Success",
            NewValueJson = JsonSerializer.Serialize(detail),
            TimestampUTC = now
        });

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (DelegationInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:delegation:invalid", title: "Invalid delegation request", detail: exception.Message);
        }
        catch (ForbiddenException)
        {
            return Results.Problem(statusCode: 403, title: "Forbidden");
        }
        catch (NotFoundException)
        {
            return Results.Problem(statusCode: 404, title: "Not found");
        }
        catch (DelegationConflictException exception)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:delegation:" + exception.Type, title: exception.Message);
        }
        // Concurrent assignments can pass the overlap check together; serializable range locks decide and the
        // loser gets a deadlock, reported as a conflict to retry against the committed state.
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:delegation:concurrent-change",
                title: "Concurrent delegation change; reload and retry");
        }
    }
}
