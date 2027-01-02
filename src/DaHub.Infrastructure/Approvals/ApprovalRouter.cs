using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Notifications;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace DaHub.Infrastructure.Approvals;

/// <summary>ONB-05 elapsed-hour deadlines per approval level: ordinary 48/72 hours, urgent 4/8 hours.</summary>
public static class ApprovalTiming
{
    public static (TimeSpan Reminder, TimeSpan Escalation) For(bool urgent) => urgent
        ? (TimeSpan.FromHours(4), TimeSpan.FromHours(8))
        : (TimeSpan.FromHours(48), TimeSpan.FromHours(72));
}

/// <summary>Job payload for an approval reminder or escalation: references only, never authority.</summary>
public sealed record ApprovalJobPayload(int ApprovalId, int RequestId, int Revision);

/// <summary>Who caused a routing change: a signed-in app user, or the worker service identity.</summary>
public sealed record ApprovalActor(int? UserId, string Upn)
{
    public static readonly ApprovalActor Worker = new(null, "DaHub.Worker");
}

public sealed record ApproverAssignment(int UserId, string Role, int? DelegationId, string? Email);

/// <summary>
/// Approved HR and IT destinations for approvals nobody can decide (no manager, top of organization, no eligible
/// approver) and for rejection after execution. Configured under Notifications:ApprovalFallback:{HR|IT}:{Channel}.
/// Empty means audit only.
/// </summary>
public sealed class ApprovalFallback(IReadOnlyList<(string Audience, string Channel, string Recipient)> destinations)
{
    internal const string NotificationType = "ApprovalFallback";
    public IReadOnlyList<(string Audience, string Channel, string Recipient)> Destinations { get; } = destinations;

    public static ApprovalFallback From(IConfiguration configuration)
    {
        var destinations = new List<(string, string, string)>();
        foreach (var audience in configuration.GetSection("Notifications:ApprovalFallback").GetChildren())
        {
            if (audience.Key is not ("HR" or "IT"))
                throw new InvalidOperationException("Approval fallback audiences are HR and IT.");
            foreach (var destination in audience.GetChildren())
            {
                var recipient = destination.Value;
                var valid = destination.Key switch
                {
                    "Email" => !string.IsNullOrWhiteSpace(recipient) && recipient.Length <= 200 && !recipient.Any(char.IsControl)
                        && MailAddress.TryCreate(recipient, out var address) && address.Address == recipient,
                    "Teams" or "Slack" => !string.IsNullOrWhiteSpace(recipient) && recipient.Length <= 200
                        && recipient.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_'),
                    _ => throw new InvalidOperationException("Unsupported approval fallback channel.")
                };
                if (!valid) throw new InvalidOperationException("Invalid approval fallback destination.");
                destinations.Add((audience.Key, destination.Key, recipient!));
            }
        }
        return new(destinations);
    }
}

/// <summary>
/// ONB-04/05 and APR-01 routing. Each level is bound to one request revision and records the original manager, the
/// assigned approver (the manager, or their dated delegate in force at routing), route time and deadlines. Escalation
/// walks the original manager's reporting line, never the delegate's. When nobody can approve, HR and IT are
/// notified for manual resolution and the approval stays pending: routing never implies approval.
/// Callers own the serializable transaction; this service saves only to obtain row identities.
/// </summary>
public sealed class ApprovalRouter(DaHubDbContext database, DelegationResolver resolver, ApprovalFallback fallback)
{
    /// <summary>Bounds a malformed reporting line; reaching it is treated like the top of the organization.</summary>
    public const int MaxLevels = 20;

    /// <summary>Whether an approval row can still be decided: pending, unsuperseded and for the current revision.</summary>
    public static bool IsCurrent(RequestApproval approval, WorkflowRequest request) =>
        approval.Decision is null && approval.SupersededAt is null && approval.Revision == request.Revision
        && request.ApprovalStatus == "Pending" && request.Status is not ("Cancelled" or "Rejected");

    /// <summary>
    /// Who should receive a manager level at an instant: the eligible delegate in force, else the manager's own
    /// eligible app user. Null when the manager is inactive, is the request subject, or has nobody who can approve.
    /// </summary>
    public async Task<ApproverAssignment?> AssigneeAsync(int managerEmployeeId, int subjectEmployeeId, DateTime now,
        CancellationToken cancellationToken)
    {
        if (managerEmployeeId == subjectEmployeeId
            || !await database.Employees.AnyAsync(x => x.Id == managerEmployeeId && x.Status == "Active", cancellationToken))
            return null;
        if (await resolver.CurrentAsync(managerEmployeeId, now, cancellationToken) is { } delegation)
        {
            var assignee = await AssignmentAsync(delegation.DelegateUserId, "Delegate", delegation.DelegationId, cancellationToken);
            if (assignee.EmployeeId != subjectEmployeeId) return assignee.Assignment;
        }
        var managers = await database.AppUsers.AsNoTracking()
            .Where(x => x.EmployeeId == managerEmployeeId && x.IsActive).OrderBy(x => x.Id).Select(x => x.Id)
            .ToListAsync(cancellationToken);
        foreach (var user in managers)
            if (await resolver.IsEligibleAsync(user, cancellationToken))
                return (await AssignmentAsync(user, "Manager", null, cancellationToken)).Assignment;
        return null;
    }

    /// <summary>
    /// Routes the request's current revision to a manager level. With a prior level, the prior assignment is
    /// superseded only when the next level has an approver; otherwise it stays decidable and HR/IT are alerted.
    /// </summary>
    public async Task<RequestApproval?> RouteAsync(WorkflowRequest request, int? managerEmployeeId, RequestApproval? prior,
        DateTime now, ApprovalActor actor, CancellationToken cancellationToken)
    {
        var level = prior is null ? 0 : prior.EscalationLevel + 1;
        string? reason = managerEmployeeId is null ? (prior is null ? "no-manager" : "top-of-org")
            : level >= MaxLevels ? "top-of-org" : null;
        ApproverAssignment? assignee = null;
        if (reason is null)
        {
            // A manager who already held a level of this revision means the reporting line loops.
            var repeated = await database.RequestApprovals.AnyAsync(x => x.RequestId == request.Id
                && x.Revision == request.Revision && x.OriginalManagerEmployeeId == managerEmployeeId, cancellationToken);
            assignee = repeated ? null : await AssigneeAsync(managerEmployeeId!.Value, request.EmployeeId, now, cancellationToken);
            reason = repeated ? "top-of-org" : assignee is null ? "no-approver" : null;
        }
        if (assignee is null)
        {
            Fallback(request, reason!, level, actor, now);
            return null;
        }

        var (reminder, escalation) = ApprovalTiming.For(request.IsUrgent);
        if (prior is not null) prior.SupersededAt = now;
        var approval = new RequestApproval
        {
            RequestId = request.Id,
            Revision = request.Revision,
            DelegatedFromId = prior?.Id,
            OriginalManagerEmployeeId = managerEmployeeId,
            DelegationId = assignee.DelegationId,
            ApproverUserId = assignee.UserId,
            // Contact snapshot only; authority always uses ApproverUserId.
            ApproverUPN = assignee.Email ?? FormattableString.Invariant($"AppUser:{assignee.UserId}"),
            ApproverRole = assignee.Role,
            EscalationLevel = level,
            RoutedAt = now,
            ReminderAt = now + reminder,
            ExpiresAt = now + escalation
        };
        database.RequestApprovals.Add(approval);
        await database.SaveChangesAsync(cancellationToken);

        var payload = JsonSerializer.Serialize(new ApprovalJobPayload(approval.Id, request.Id, request.Revision));
        foreach (var (type, at) in new[] { ("ApprovalReminder", approval.ReminderAt.Value), ("ApprovalEscalation", approval.ExpiresAt.Value) })
            database.BackgroundJobs.Add(new BackgroundJob { JobType = type, RequestId = request.Id, Payload = payload, ScheduledAt = at, CreatedAt = now });
        Notify(assignee, request, "ApprovalRequested", "DaHub approval requested",
            "is waiting for your approval. Sign in to DaHub to review it.", now);
        Audit(actor, now, "ApprovalRouted", request.Id, new
        {
            ApprovalId = approval.Id,
            RequestId = request.Id,
            request.Revision,
            EscalationLevel = level,
            OriginalManagerEmployeeId = managerEmployeeId,
            assignee.UserId,
            assignee.Role,
            assignee.DelegationId,
            PriorApprovalId = prior?.Id
        });
        return approval;
    }

    /// <summary>Queues a plain-text notice to an approver. Notices carry no approval authority or link token.</summary>
    public void Notify(ApproverAssignment assignee, WorkflowRequest request, string type, string subject, string text, DateTime now)
    {
        if (assignee.Email is null) return;
        database.BackgroundJobs.Add(NotificationService.CreateJob(new("Email", assignee.Email, type, subject,
            string.Create(CultureInfo.InvariantCulture, $"{request.RequestType} request {request.Id} (revision {request.Revision}) {text}"),
            request.Id), now));
    }

    /// <summary>Alerts HR and IT that a person must resolve the approval; nothing is approved or closed.</summary>
    public void Fallback(WorkflowRequest request, string reason, int level, ApprovalActor actor, DateTime now)
    {
        var body = string.Create(CultureInfo.InvariantCulture,
            $"{request.RequestType} request {request.Id} (revision {request.Revision}) has no available approver ({reason}). Approval stays pending; resolve it manually in DaHub.");
        foreach (var (_, channel, recipient) in fallback.Destinations)
            database.BackgroundJobs.Add(NotificationService.CreateJob(
                new(channel, recipient, ApprovalFallback.NotificationType, "DaHub approval needs HR and IT", body, request.Id), now));
        Audit(actor, now, "ApprovalTopOfOrgReached", request.Id, new
        {
            RequestId = request.Id,
            request.Revision,
            EscalationLevel = level,
            Reason = reason,
            Notified = fallback.Destinations.Count
        });
    }

    /// <summary>Alerts HR and IT after a rejection of work that already executed (APR-03).</summary>
    public void PostExecutionRejected(WorkflowRequest request, DateTime now)
    {
        var body = string.Create(CultureInfo.InvariantCulture,
            $"{request.RequestType} request {request.Id} (revision {request.Revision}) was rejected after execution began. Record a manual resolution in DaHub; nothing is undone automatically.");
        foreach (var (_, channel, recipient) in fallback.Destinations)
            database.BackgroundJobs.Add(NotificationService.CreateJob(
                new(channel, recipient, ApprovalFallback.NotificationType, "DaHub rejected request needs resolution", body, request.Id), now));
    }

    public void Audit(ApprovalActor actor, DateTime now, string action, int requestId, object detail) =>
        database.AuditLog.Add(new AuditLogEntry
        {
            RequestId = requestId,
            ActorUserId = actor.UserId,
            ActorUPN = actor.Upn,
            ActionType = action,
            AffectedSystem = "App",
            Result = "Info",
            NewValueJson = JsonSerializer.Serialize(detail),
            TimestampUTC = now
        });

    private async Task<(ApproverAssignment Assignment, int? EmployeeId)> AssignmentAsync(int userId, string role, int? delegationId,
        CancellationToken cancellationToken)
    {
        var user = await database.AppUsers.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => new { x.UPN, x.EmployeeId }).SingleAsync(cancellationToken);
        // Prefer the linked employee's address; fall back to a UPN that is itself an email address.
        var email = user.EmployeeId is { } employee
            ? await database.Employees.AsNoTracking().Where(x => x.Id == employee).Select(x => x.Email).SingleOrDefaultAsync(cancellationToken)
            : null;
        email ??= user.UPN;
        if (email is null || email.Length > 200 || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            email = null;
        return (new(userId, role, delegationId, email), user.EmployeeId);
    }
}
