using System.Data;
using System.Text.Json;
using DaHub.Core.AccessTemplates;
using DaHub.Core.Entities;
using DaHub.Infrastructure.AccessTemplates;
using DaHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Workers;

public sealed record RehireInput(string EmploymentType, DateOnly? StartDate, int DepartmentId, int LocationId, int JobTitleId,
    DateOnly? EndDate = null, int? ManagerId = null, bool NoManager = false, int? SpecialtyId = null);
public sealed record AccountDecisionInput(string Decision, int? AccountId, string Reason);

public sealed record RehireCandidate(int Id, string LegalFirstName, string LegalLastName, string? PreferredName, string Username,
    string Status, int? PendingPeriodId);
public sealed record PeriodView(int Id, string EmploymentType, DateOnly? StartDate, DateTime? EndAt, int? AccountId, bool Rehire,
    string? AccountDecision, string? AccountDecisionByUPN, DateTime? AccountDecisionAt, string? AccountDecisionReason, DateTime CreatedAt);
public sealed record AccountView(int Id, string Username, string Email, Guid? ADObjectGuid, string? EntraObjectId, DateTime LinkedAt,
    DateTime? RetiredAt);
public sealed record WorkerHistory(int Id, string LegalFirstName, string LegalLastName, string? PreferredName, string Username,
    string EmploymentType, string Status, string VerificationStatus, int? PendingPeriodId, PeriodView[] Periods, AccountView[] Accounts,
    ResolvedAccess ProposedAccess);

/// <summary>
/// WRK-01/WRK-03 rehire. HR opens a new employment period for a separated, verified worker and confirms the period's
/// type, dates, manager and primary assignments; IT then records whether the period reuses one of the person's own
/// accounts or needs a replacement. Earlier periods and accounts are never changed, and proposed access is always
/// evaluated afresh from the current assignments rather than restored from an earlier period.
/// </summary>
public static partial class WorkerEndpoints
{
    public const int MaxReason = 500;
    private const string DecisionAudit = "RehireAccountDecided";
    private const string PendingRehireStatus = "PendingOnboard";
    private static readonly string[] Separated = ["Offboarded", "Disabled"];

    private static void MapRehire(WebApplication app)
    {
        var history = app.MapGroup("/api/workers").RequireAuthorization("WorkerHistory");

        // Separated workers HR may rehire, and rehired workers still waiting for IT's account decision.
        history.MapGet("/rehires", (string? search, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var term = search?.Trim();
                if (term?.Length > 100 || term?.Any(char.IsControl) == true)
                    throw new WorkerInputException("Search must be at most 100 characters without control characters.");
                var pending = PendingPeriods(database);
                var query = database.Employees.AsNoTracking().Where(x => x.VerificationStatus == "Verified"
                    && (Separated.Contains(x.Status) || pending.Any(p => p.EmployeeId == x.Id)));
                if (!string.IsNullOrEmpty(term))
                    query = query.Where(x => x.LegalFirstName.Contains(term) || x.LegalLastName.Contains(term)
                        || (x.PreferredName != null && x.PreferredName.Contains(term)) || x.Username.Contains(term));
                return Results.Ok(await query.OrderBy(x => x.LegalLastName).ThenBy(x => x.LegalFirstName).ThenBy(x => x.Id)
                    .Take(MaxSelection)
                    .Select(x => new RehireCandidate(x.Id, x.LegalFirstName, x.LegalLastName, x.PreferredName, x.Username, x.Status,
                        pending.Where(p => p.EmployeeId == x.Id).Select(p => (int?)p.Id).FirstOrDefault()))
                    .ToArrayAsync(context.RequestAborted));
            }));

        history.MapGet("/{id:int}/history", (int id, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () => Results.Ok(await HistoryAsync(database, id, context.RequestAborted))));

        app.MapPost("/api/workers/{id:int}/rehire", (int id, RehireInput? input, HttpContext context, DaHubDbContext database,
            TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                if (input is null) throw new WorkerInputException("Rehire details are required.");
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var employee = await database.Employees.SingleOrDefaultAsync(x => x.Id == id, cancellationToken) ?? throw new NotFoundException();
                if (employee.VerificationStatus != "Verified")
                    throw new WorkerConflictException("not-verified", "Only HR-verified workers can be rehired");
                if (!Separated.Contains(employee.Status))
                    throw new WorkerConflictException("not-separated", "Only offboarded or disabled workers can be rehired");
                if (!await database.EmploymentPeriods.AnyAsync(x => x.EmployeeId == id, cancellationToken))
                    throw new WorkerConflictException("no-history", "This worker has no earlier employment period to follow");
                await ValidateEmploymentAsync(database, id, input.EmploymentType, input.StartDate, input.EndDate, input.ManagerId,
                    input.NoManager, input.DepartmentId, input.LocationId, input.JobTitleId, input.SpecialtyId, cancellationToken);

                var (actor, upn) = Actor(context);
                var now = clock.GetUtcNow().UtcDateTime;
                // A new period only: earlier periods, accounts and their audit trail stay as they were.
                var period = new EmploymentPeriod { EmployeeId = id, EmploymentType = input.EmploymentType, StartDate = input.StartDate, CreatedAt = now };
                database.EmploymentPeriods.Add(period);
                await SwapAssignmentsAsync(database, id, input, upn, now, cancellationToken);
                employee.EmploymentType = input.EmploymentType;
                employee.StartDate = input.StartDate;
                employee.EndDate = input.EndDate;
                employee.ManagerId = input.ManagerId;
                employee.Status = PendingRehireStatus;
                employee.UpdatedAt = now;
                await database.SaveChangesAsync(cancellationToken);
                Audit(database, actor, upn, now, "EmploymentPeriodCreated",
                    new { EmploymentPeriodId = period.Id, EmployeeId = id, period.EmploymentType, Rehire = true });
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Created($"/api/workers/{id}/history", await HistoryAsync(database, id, cancellationToken));
            })).RequireAuthorization("Permission:workers.verify");

        app.MapPost("/api/workers/periods/{periodId:int}/account-decision", (int periodId, AccountDecisionInput? input,
            HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                if (input is null || input.Decision is not ("Reuse" or "Replace"))
                    throw new WorkerInputException("Decision must be Reuse or Replace.");
                if (input.Decision == "Reuse" != input.AccountId.HasValue)
                    throw new WorkerInputException("Choose one of the worker's accounts to reuse, and no account for a replacement.");
                Text(input.Reason, MaxReason, "Reason");

                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var period = await database.EmploymentPeriods.SingleOrDefaultAsync(x => x.Id == periodId, cancellationToken)
                    ?? throw new NotFoundException();
                var siblings = database.EmploymentPeriods.Where(x => x.EmployeeId == period.EmployeeId);
                if (!await siblings.AnyAsync(x => x.Id < periodId, cancellationToken))
                    throw new WorkerConflictException("not-rehire", "Account decisions apply only to a rehire period");
                if (period.AccountDecision is not null)
                    throw new WorkerConflictException("decided", "IT already recorded the account decision for this period");
                if (await siblings.AnyAsync(x => x.Id > periodId, cancellationToken))
                    throw new WorkerConflictException("superseded", "A newer employment period exists for this worker");

                var employee = await database.Employees.SingleAsync(x => x.Id == period.EmployeeId, cancellationToken);
                if (!CanDecideRehireAccount(employee))
                    throw new WorkerConflictException("not-pending-rehire", "The worker is no longer awaiting a rehire account decision");
                if (input.AccountId is { } accountId)
                {
                    // Only the person's own, unretired account; the composite foreign key enforces ownership as well.
                    var account = await database.EmployeeAccounts.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Id == accountId && x.EmployeeId == employee.Id, cancellationToken)
                        ?? throw new WorkerInputException("The selected account does not belong to this worker.");
                    if (account.RetiredAt is not null) throw new WorkerInputException("A retired account cannot be reused.");
                    if (await database.Employees.AnyAsync(x => x.Id != employee.Id && (x.Username.ToLower() == account.Username.ToLower()
                        || x.Email.ToLower() == account.Email.ToLower()
                        || (account.ADObjectGuid != null && x.ADObjectGuid == account.ADObjectGuid)
                        || (account.EntraObjectId != null && x.EntraObjectId == account.EntraObjectId)), cancellationToken))
                        throw new WorkerConflictException("account-in-use", "Another worker now uses this account's username, email or directory ID");
                    period.AccountId = accountId;
                    // Employees holds the current-account cache; history stays in EmployeeAccounts.
                    employee.Username = account.Username;
                    employee.Email = account.Email;
                    employee.ADObjectGuid = account.ADObjectGuid;
                    employee.EntraObjectId = account.EntraObjectId;
                }

                var (actor, upn) = Actor(context);
                var now = clock.GetUtcNow().UtcDateTime;
                period.AccountDecision = input.Decision;
                period.AccountDecisionByUPN = upn;
                period.AccountDecisionAt = now;
                employee.UpdatedAt = now;
                // EmploymentPeriodId leads the JSON so history can find this period's reason.
                Audit(database, actor, upn, now, DecisionAudit, new
                {
                    EmploymentPeriodId = periodId,
                    EmployeeId = employee.Id,
                    input.Decision,
                    input.AccountId,
                    input.Reason
                });
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Ok(await HistoryAsync(database, employee.Id, cancellationToken));
            })).RequireAuthorization("Permission:workers.import");
    }

    /// <summary>
    /// Moves a verified worker to the confirmed primary set. The profile guard validates after every save, so a verified
    /// worker never loses a primary: non-primary rows go first, then each changed primary is deleted and its replacement
    /// inserted in the caller's next save, which EF orders delete-first on the one-primary index.
    /// </summary>
    private static async Task SwapAssignmentsAsync(DaHubDbContext database, int id, RehireInput input, string upn, DateTime now,
        CancellationToken cancellationToken)
    {
        var departments = await database.EmployeeDepartments.Where(x => x.EmployeeId == id).ToListAsync(cancellationToken);
        var locations = await database.EmployeeLocations.Where(x => x.EmployeeId == id).ToListAsync(cancellationToken);
        var jobTitles = await database.EmployeeJobTitles.Where(x => x.EmployeeId == id).ToListAsync(cancellationToken);
        var specialties = await database.EmployeeSpecialties.Where(x => x.EmployeeId == id).ToListAsync(cancellationToken);
        database.RemoveRange(departments.Where(x => !x.IsPrimary));
        database.RemoveRange(locations.Where(x => !x.IsPrimary));
        database.RemoveRange(jobTitles.Where(x => !x.IsPrimary));
        database.RemoveRange(specialties.Where(x => !x.IsPrimary));
        await database.SaveChangesAsync(cancellationToken);

        var department = departments.SingleOrDefault(x => x.IsPrimary);
        if (department?.DepartmentId != input.DepartmentId)
        {
            if (department is not null) database.Remove(department);
            database.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = id, DepartmentId = input.DepartmentId, IsPrimary = true, CreatedAt = now });
        }
        var location = locations.SingleOrDefault(x => x.IsPrimary);
        if (location?.LocationId != input.LocationId)
        {
            if (location is not null) database.Remove(location);
            database.EmployeeLocations.Add(new EmployeeLocation { EmployeeId = id, LocationId = input.LocationId, IsPrimary = true, CreatedAt = now });
        }
        var jobTitle = jobTitles.SingleOrDefault(x => x.IsPrimary);
        if (jobTitle?.JobTitleId != input.JobTitleId)
        {
            if (jobTitle is not null) database.Remove(jobTitle);
            database.EmployeeJobTitles.Add(new EmployeeJobTitle { EmployeeId = id, JobTitleId = input.JobTitleId, IsPrimary = true, AssignedBy = upn, AssignedAt = now });
        }
        var specialty = specialties.SingleOrDefault(x => x.IsPrimary);
        if (specialty?.SpecialtyId != input.SpecialtyId)
        {
            if (specialty is not null) database.Remove(specialty);
            if (input.SpecialtyId is { } specialtyId)
                database.EmployeeSpecialties.Add(new EmployeeSpecialty { EmployeeId = id, SpecialtyId = specialtyId, IsPrimary = true, AssignedBy = upn, AssignedAt = now });
        }
    }

    /// <summary>Rehire periods (any period after a worker's first) still waiting for IT's account decision.</summary>
    private static IQueryable<EmploymentPeriod> PendingPeriods(DaHubDbContext database) =>
        database.EmploymentPeriods.Where(p => p.AccountDecision == null
            && database.Employees.Any(e => e.Id == p.EmployeeId && e.Status == PendingRehireStatus && e.VerificationStatus == "Verified")
            && database.EmploymentPeriods.Any(earlier => earlier.EmployeeId == p.EmployeeId && earlier.Id < p.Id)
            && !database.EmploymentPeriods.Any(later => later.EmployeeId == p.EmployeeId && later.Id > p.Id));

    private static async Task<WorkerHistory> HistoryAsync(DaHubDbContext database, int id, CancellationToken cancellationToken)
    {
        var employee = await database.Employees.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException();
        var periods = await database.EmploymentPeriods.AsNoTracking().Where(x => x.EmployeeId == id)
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var accounts = await database.EmployeeAccounts.AsNoTracking().Where(x => x.EmployeeId == id)
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var views = new List<PeriodView>();
        foreach (var period in periods)
        {
            string? reason = null;
            if (period.AccountDecision is not null)
            {
                var marker = $"{{\"EmploymentPeriodId\":{period.Id},";
                var json = await database.AuditLog.AsNoTracking()
                    .Where(x => x.ActionType == DecisionAudit && x.NewValueJson!.StartsWith(marker))
                    .Select(x => x.NewValueJson).FirstOrDefaultAsync(cancellationToken);
                if (json is not null)
                {
                    using var document = JsonDocument.Parse(json);
                    reason = document.RootElement.GetProperty("Reason").GetString();
                }
            }
            views.Add(new(period.Id, period.EmploymentType, period.StartDate, Utc(period.EndAt), period.AccountId, period.Id != periods[0].Id,
                period.AccountDecision, period.AccountDecisionByUPN, Utc(period.AccountDecisionAt), reason, Utc(period.CreatedAt)!.Value));
        }
        var latest = views.LastOrDefault();
        return new(employee.Id, employee.LegalFirstName, employee.LegalLastName, employee.PreferredName, employee.Username,
            employee.EmploymentType, employee.Status, employee.VerificationStatus,
            CanDecideRehireAccount(employee) && latest is { Rehire: true, AccountDecision: null } ? latest.Id : null, [.. views],
            [.. accounts.Select(x => new AccountView(x.Id, x.Username, x.Email, x.ADObjectGuid, x.EntraObjectId, Utc(x.LinkedAt)!.Value, Utc(x.RetiredAt)))],
            // Fresh evaluation from the current assignments; nothing is copied from an earlier period.
            await TemplateMatcher.MatchEmployeeAsync(database, id, cancellationToken));
    }

    private static bool CanDecideRehireAccount(Employee employee) =>
        employee.Status == PendingRehireStatus && employee.VerificationStatus == "Verified";

    // SQL datetime2 values come back unspecified; they are stored as UTC.
    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
