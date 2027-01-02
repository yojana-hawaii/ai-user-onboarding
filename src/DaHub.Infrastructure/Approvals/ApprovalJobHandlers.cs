using System.Data;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Jobs;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DaHub.Infrastructure.Approvals;

public static class ApprovalRegistration
{
    /// <summary>Routing used when requests are submitted and escalated.</summary>
    public static IServiceCollection AddApprovalRouting(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<DelegationResolver>();
        services.AddSingleton(ApprovalFallback.From(configuration));
        return services.AddScoped<ApprovalRouter>();
    }

    /// <summary>Worker handlers for ONB-05 reminders and escalation.</summary>
    public static IServiceCollection AddApprovalJobs(this IServiceCollection services, IConfiguration configuration) =>
        services.AddApprovalRouting(configuration)
            .AddScoped<IJobHandler, ApprovalReminderHandler>()
            .AddScoped<IJobHandler, ApprovalEscalationHandler>();
}

/// <summary>
/// Shared job contract: the payload only names an approval row. Each run re-reads that row and its request inside a
/// serializable transaction and acts only while the row is still pending, unsuperseded and for the current revision.
/// </summary>
public abstract class ApprovalJobHandler(DaHubDbContext database, TimeProvider clock) : IJobHandler
{
    public abstract string JobType { get; }

    protected abstract Task ActAsync(RequestApproval approval, WorkflowRequest request, DateTime now,
        CancellationToken cancellationToken);

    public async Task<JobResult> ExecuteAsync(BackgroundJob job, CancellationToken cancellationToken)
    {
        ApprovalJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<ApprovalJobPayload>(job.Payload ?? ""); }
        catch (JsonException) { payload = null; }
        if (payload is null || payload.RequestId != job.RequestId) return new(JobOutcome.Failed, "PermanentFailure");
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var approval = await database.RequestApprovals.SingleOrDefaultAsync(x => x.Id == payload.ApprovalId
                && x.RequestId == payload.RequestId && x.Revision == payload.Revision, cancellationToken);
            var request = approval is null ? null
                : await database.Requests.SingleOrDefaultAsync(x => x.Id == approval.RequestId, cancellationToken);
            if (approval is null || request is null) return new(JobOutcome.Failed, "PermanentFailure");
            // A decided, superseded or older-revision assignment must not remind or escalate the current approval.
            if (!ApprovalRouter.IsCurrent(approval, request)) return new(JobOutcome.Cancelled, "StaleExecution");
            await ActAsync(approval, request, clock.GetUtcNow().UtcDateTime, cancellationToken);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return JobResult.Success;
        }
        // A deadlock with a concurrent decision rolls back everything, so retrying has no external effect.
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return new(JobOutcome.Retry, "TransientFailure");
        }
    }
}

/// <summary>ONB-05 reminder at ordinary +48h or urgent +4h: once per level, to whoever can decide it now.</summary>
public sealed class ApprovalReminderHandler(DaHubDbContext database, ApprovalRouter router, TimeProvider clock)
    : ApprovalJobHandler(database, clock)
{
    public override string JobType => "ApprovalReminder";

    protected override async Task ActAsync(RequestApproval approval, WorkflowRequest request, DateTime now,
        CancellationToken cancellationToken)
    {
        if (approval.RemindersSent > 0) return;
        // The current valid delegate may differ from the one assigned at routing; the deadlines do not move.
        var assignee = await router.AssigneeAsync(approval.OriginalManagerEmployeeId!.Value, request.EmployeeId, now, cancellationToken);
        if (assignee is null) router.Fallback(request, "no-approver", approval.EscalationLevel, ApprovalActor.Worker, now);
        else router.Notify(assignee, request, "ApprovalReminder", "DaHub approval reminder",
            "is still waiting for your approval. Sign in to DaHub to review it.", now);
        approval.RemindersSent++;
        router.Audit(ApprovalActor.Worker, now, "ApprovalReminderSent", request.Id, new
        {
            ApprovalId = approval.Id,
            RequestId = request.Id,
            approval.Revision,
            approval.EscalationLevel,
            RecipientUserId = assignee?.UserId
        });
    }
}

/// <summary>
/// ONB-05 escalation at ordinary +72h or urgent +8h to the original manager's own manager, with fresh deadlines.
/// At the top of the organization the current level stays decidable and HR and IT are alerted instead.
/// </summary>
public sealed class ApprovalEscalationHandler(DaHubDbContext database, ApprovalRouter router, TimeProvider clock)
    : ApprovalJobHandler(database, clock)
{
    private readonly DaHubDbContext database = database;

    public override string JobType => "ApprovalEscalation";

    protected override async Task ActAsync(RequestApproval approval, WorkflowRequest request, DateTime now,
        CancellationToken cancellationToken)
    {
        var next = await database.Employees.AsNoTracking().Where(x => x.Id == approval.OriginalManagerEmployeeId)
            .Select(x => x.ManagerId).SingleAsync(cancellationToken);
        var routed = await router.RouteAsync(request, next, approval, now, ApprovalActor.Worker, cancellationToken);
        if (routed is not null)
            router.Audit(ApprovalActor.Worker, now, "ApprovalEscalated", request.Id, new
            {
                FromApprovalId = approval.Id,
                ToApprovalId = routed.Id,
                RequestId = request.Id,
                approval.Revision,
                routed.EscalationLevel
            });
    }
}
