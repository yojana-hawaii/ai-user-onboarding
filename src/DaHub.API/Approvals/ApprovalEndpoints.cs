using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Approvals;

public sealed record ApprovalDecisionInput(string? Decision, string? Comments);
public sealed record PendingApproval(int Id, int RequestId, int Revision, string RequestType, bool IsUrgent, int EscalationLevel,
    string ActingAs, DateTime RoutedAt, DateTime? ReminderAt, DateTime? ExpiresAt, JsonElement Snapshot);

/// <summary>
/// ONB-04 decisions. An approver sees and decides only pending, unsuperseded approvals of a request's current
/// revision that they may decide right now: as the original manager for that level, or as that manager's dated
/// delegate in force at decision time. The actual decider is recorded; the request subject can never decide.
/// </summary>
public static class ApprovalEndpoints
{
    public const int MaxComment = 1000;
    private const int MaxPending = 100;

    private sealed class ApprovalInputException(string message) : Exception(message);
    private sealed class ApprovalConflictException(string type, string title) : Exception(title)
    {
        public string Type { get; } = type;
    }
    private sealed class NotFoundException : Exception;
    private sealed class ForbiddenException : Exception;

    public static void MapApprovals(this WebApplication app)
    {
        var group = app.MapGroup("/api/approvals").RequireAuthorization("Permission:" + DelegationResolver.ApprovePermission);

        group.MapGet("", (HttpContext context, DaHubDbContext database, DelegationResolver resolver, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                var actor = Actor(context).Id;
                var now = clock.GetUtcNow().UtcDateTime;
                var actorEmployee = await database.AppUsers.AsNoTracking().Where(x => x.Id == actor)
                    .Select(x => x.EmployeeId).SingleAsync(cancellationToken);
                var delegatedManagers = await database.ApprovalDelegations.AsNoTracking()
                    .Where(x => x.DelegateUserId == actor && x.RevokedAt == null && x.StartsAt <= now && now < x.EndsAt)
                    .Select(x => (int?)x.ManagerEmployeeId).ToListAsync(cancellationToken);
                var candidates = await (from approval in database.RequestApprovals.AsNoTracking()
                                        join request in database.Requests on approval.RequestId equals request.Id
                                        where approval.Decision == null && approval.SupersededAt == null
                                            && approval.Revision == request.Revision && request.ApprovalStatus == "Pending"
                                            && request.Status != "Cancelled" && request.Status != "Rejected"
                                            && (approval.ApproverUserId == actor
                                                || (actorEmployee != null && approval.OriginalManagerEmployeeId == actorEmployee)
                                                || delegatedManagers.Contains(approval.OriginalManagerEmployeeId))
                                        orderby approval.ExpiresAt, approval.Id
                                        select new { approval, request.RequestType, request.IsUrgent, request.EmployeeId })
                    .Take(MaxPending).ToListAsync(cancellationToken);

                var pending = new List<PendingApproval>();
                foreach (var row in candidates)
                {
                    // The list shows exactly what the decision endpoint would accept now.
                    var resolution = await resolver.ResolveAsync(actor, row.approval.OriginalManagerEmployeeId!.Value,
                        row.EmployeeId, now, cancellationToken);
                    if (!resolution.Allowed) continue;
                    var snapshot = await database.RequestRevisions.AsNoTracking()
                        .Where(x => x.RequestId == row.approval.RequestId && x.Revision == row.approval.Revision)
                        .Select(x => x.SnapshotJson).SingleAsync(cancellationToken);
                    pending.Add(new(row.approval.Id, row.approval.RequestId, row.approval.Revision, row.RequestType, row.IsUrgent,
                        row.approval.EscalationLevel, resolution.ApproverRole!, AsUtc(row.approval.RoutedAt),
                        row.approval.ReminderAt is { } reminder ? AsUtc(reminder) : null,
                        row.approval.ExpiresAt is { } expires ? AsUtc(expires) : null,
                        JsonSerializer.Deserialize<JsonElement>(snapshot)));
                }
                return Results.Ok(pending);
            }));

        group.MapPost("/{id:int}/decision", (int id, ApprovalDecisionInput? input, HttpContext context, DaHubDbContext database,
            DelegationResolver resolver, ApprovalRouter router, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                if (input?.Decision is not ("Approved" or "Rejected"))
                    throw new ApprovalInputException("Decision must be Approved or Rejected.");
                var comments = string.IsNullOrWhiteSpace(input.Comments) ? null : input.Comments.Trim();
                if (comments is not null && (comments.Length > MaxComment
                    || comments.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))))
                    throw new ApprovalInputException($"Comments must be at most {MaxComment} characters without control characters.");

                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var approval = await database.RequestApprovals.SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
                    ?? throw new NotFoundException();
                var request = await database.Requests.SingleAsync(x => x.Id == approval.RequestId, cancellationToken);
                var now = clock.GetUtcNow().UtcDateTime;
                var (actor, upn) = Actor(context);
                // Authority is re-read now: a revoked or expired delegation, or a changed role, no longer decides.
                var resolution = await resolver.ResolveAsync(actor, approval.OriginalManagerEmployeeId!.Value,
                    request.EmployeeId, now, cancellationToken);
                if (!resolution.Allowed) throw new ForbiddenException();
                if (approval.Decision is not null)
                    throw new ApprovalConflictException("decided", "This approval was already decided");
                if (approval.SupersededAt is not null)
                    throw new ApprovalConflictException("superseded", "This approval moved to another approver");
                if (!ApprovalRouter.IsCurrent(approval, request))
                    throw new ApprovalConflictException("stale-revision", "The request changed; review the current revision");

                approval.Decision = input.Decision;
                approval.Comments = comments;
                approval.DecidedAt = now;
                approval.ActedByUserId = actor;
                approval.ActedByUPN = upn;
                request.ApprovalStatus = input.Decision;
                request.UpdatedAt = now;
                var actorRef = new ApprovalActor(actor, upn);
                var detail = new
                {
                    ApprovalId = id,
                    RequestId = request.Id,
                    request.Revision,
                    approval.EscalationLevel,
                    ActingAs = resolution.ApproverRole,
                    resolution.DelegationId
                };
                if (input.Decision == "Approved")
                {
                    request.Status = "Approved";
                    // WRK-01: the requested end time becomes the period's approved end only now.
                    if (await RequestedEndAsync(database, request.Id, request.Revision, cancellationToken) is { } endAt
                        && request.EmploymentPeriodId is { } periodId)
                    {
                        var period = await database.EmploymentPeriods.SingleAsync(x => x.Id == periodId, cancellationToken);
                        period.EndAt = endAt;
                        period.ApprovedEndAt = endAt;
                        period.EndApprovedByUPN = upn;
                        period.EndApprovedAt = now;
                    }
                    router.Audit(actorRef, now, "RequestApproved", request.Id, detail);
                }
                else if (request.ExecutionStatus == "NotStarted")
                {
                    request.Status = "Rejected";
                    router.Audit(actorRef, now, "RequestRejected", request.Id, detail);
                }
                else
                {
                    // APR-03: executed work stays visible and is never undone automatically.
                    request.Status = "NeedsResolution";
                    request.ResolutionStatus = "Required";
                    router.PostExecutionRejected(request, now);
                    router.Audit(actorRef, now, "RequestRejected", request.Id, detail);
                    router.Audit(actorRef, now, "PostExecutionRejected", request.Id, detail);
                }
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Ok(new { id, requestId = request.Id, decision = approval.Decision, request.ApprovalStatus, request.Status });
            }));
    }

    private static async Task<DateTime?> RequestedEndAsync(DaHubDbContext database, int requestId, int revision,
        CancellationToken cancellationToken)
    {
        var snapshot = await database.RequestRevisions.AsNoTracking()
            .Where(x => x.RequestId == requestId && x.Revision == revision).Select(x => x.SnapshotJson).SingleAsync(cancellationToken);
        using var document = JsonDocument.Parse(snapshot);
        return document.RootElement.TryGetProperty("worker", out var worker)
            && worker.TryGetProperty("requestedEndAt", out var end) && end.ValueKind == JsonValueKind.String
            ? end.GetDateTime().ToUniversalTime() : null;
    }

    // SQL Server returns datetime2 without a kind; stored values are UTC and must serialize with "Z".
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (ApprovalInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:approval:invalid", title: "Invalid approval decision",
                detail: exception.Message);
        }
        catch (ForbiddenException)
        {
            return Results.Problem(statusCode: 403, title: "Forbidden");
        }
        catch (NotFoundException)
        {
            return Results.Problem(statusCode: 404, title: "Not found");
        }
        catch (ApprovalConflictException exception)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:approval:" + exception.Type, title: exception.Message);
        }
        // A decision racing an escalation or another decision: serializable locks let one win.
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:approval:concurrent-change",
                title: "The approval changed; reload and try again");
        }
    }
}
