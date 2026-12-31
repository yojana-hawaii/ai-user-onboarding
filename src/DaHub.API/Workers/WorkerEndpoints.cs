using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.Core.Directory;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Directory;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Workers;

public sealed class DirectoryImportSettings
{
    public string Mode { get; set; } = "Unconfigured";
    public int MockSeed { get; set; } = MockDirectoryReader.DefaultSeed;

    public void Validate(bool development)
    {
        if (Mode is not ("Unconfigured" or "Mock") || (!development && Mode == "Mock"))
            throw new InvalidOperationException("DirectoryImport:Mode must be Unconfigured outside Development; Mock is Development-only.");
    }
}

public sealed record ImportInput(Guid[]? ObjectGuids);
public sealed record VerificationInput(string LegalFirstName, string LegalLastName, string EmploymentType,
    int DepartmentId, int LocationId, int JobTitleId, string? PreferredName = null, int? ManagerId = null,
    bool NoManager = false, DateOnly? StartDate = null, DateOnly? EndDate = null, int? SpecialtyId = null);

/// <summary>A directory account with the app record it would create, or why it needs review.</summary>
public sealed record WorkerCandidate(Guid ObjectGuid, string? EntraObjectId, string? GivenName, string? Surname,
    string? Username, string? Email, string? EmploymentType, bool Enabled, string Outcome, string[] Reasons, int? EmployeeId);
public sealed record ImportResult(Guid ObjectGuid, string Outcome, string[] Reasons, int? EmployeeId);
public sealed record PendingWorker(int Id, string LegalFirstName, string LegalLastName, string? PreferredName, string Username,
    string Email, string EmploymentType, int? ManagerId, DateOnly? StartDate, DateOnly? EndDate, DateTime? ImportedAt);

/// <summary>
/// WRK-02 existing-worker import. IT previews and imports selected directory accounts as PendingHR records linked by
/// stable AD/Entra IDs; HR then verifies them. Nothing here writes to a directory, account, group or license.
/// </summary>
public static partial class WorkerEndpoints
{
    public const int MaxSelection = 50;
    private static readonly string[] EmploymentTypes = ["FT", "PT", "Contractor", "Volunteer", "Student", "Temporary"];

    private sealed class WorkerInputException(string message) : Exception(message);
    private sealed class WorkerConflictException(string type, string title) : Exception(title)
    {
        public string Type { get; } = type;
    }
    private sealed class NotFoundException : Exception;

    public static void MapWorkers(this WebApplication app)
    {
        var import = app.MapGroup("/api/workers").RequireAuthorization("Permission:workers.import");

        // Read-only: classify directory matches against app records without writing anything.
        import.MapGet("/directory", (string? search, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var term = search?.Trim();
                if (term?.Length > 100 || term?.Any(char.IsControl) == true)
                    throw new WorkerInputException("Search must be at most 100 characters without control characters.");
                var users = await Reader(context).SearchAsync(term, MaxSelection, context.RequestAborted);
                return Results.Ok(await ClassifyAsync(database, users, context.RequestAborted));
            }));

        import.MapPost("/import", (ImportInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                var guids = input?.ObjectGuids;
                if (guids is null || guids.Length is 0 or > MaxSelection || guids.Contains(Guid.Empty) || guids.Distinct().Count() != guids.Length)
                    throw new WorkerInputException($"Select between 1 and {MaxSelection} distinct directory accounts.");

                // Re-read the directory rather than trusting the browser, before holding database locks.
                var users = await Reader(context).GetAsync(guids, cancellationToken);
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var candidates = (await ClassifyAsync(database, users, cancellationToken)).ToDictionary(x => x.ObjectGuid);
                var (actor, upn) = Actor(context);
                var now = clock.GetUtcNow().UtcDateTime;
                var results = new List<ImportResult>();
                foreach (var guid in guids)
                {
                    if (!candidates.TryGetValue(guid, out var candidate))
                    {
                        results.Add(new(guid, "NotFound", [], null));
                        continue;
                    }
                    if (candidate.Outcome != "New")
                    {
                        results.Add(new(guid, candidate.Outcome, candidate.Reasons, candidate.EmployeeId));
                        continue;
                    }

                    var employee = new Employee
                    {
                        LegalFirstName = candidate.GivenName!,
                        LegalLastName = candidate.Surname!,
                        Username = candidate.Username!,
                        Email = candidate.Email!,
                        EmploymentType = candidate.EmploymentType!,
                        VerificationStatus = "PendingHR",
                        // The account already exists and is enabled; import records it without changing it.
                        Status = "Active",
                        ImportedAt = now,
                        ADObjectGuid = candidate.ObjectGuid,
                        EntraObjectId = candidate.EntraObjectId,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    database.Employees.Add(employee);
                    await database.SaveChangesAsync(cancellationToken);
                    var account = new EmployeeAccount
                    {
                        EmployeeId = employee.Id,
                        ADObjectGuid = candidate.ObjectGuid,
                        EntraObjectId = candidate.EntraObjectId,
                        Username = employee.Username,
                        Email = employee.Email,
                        LinkedAt = now
                    };
                    database.EmployeeAccounts.Add(account);
                    await database.SaveChangesAsync(cancellationToken);
                    database.EmploymentPeriods.Add(new EmploymentPeriod
                    {
                        EmployeeId = employee.Id,
                        AccountId = account.Id,
                        EmploymentType = employee.EmploymentType,
                        CreatedAt = now
                    });
                    Audit(database, actor, upn, now, "WorkerImported", new { EmployeeId = employee.Id, AccountId = account.Id });
                    await database.SaveChangesAsync(cancellationToken);
                    results.Add(new(guid, "Created", [], employee.Id));
                }
                await transaction.CommitAsync(cancellationToken);
                return Results.Ok(results);
            }));

        var verify = app.MapGroup("/api/workers").RequireAuthorization("Permission:workers.verify");

        verify.MapGet("/pending", (HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () => Results.Ok(await database.Employees.AsNoTracking()
                .Where(x => x.ImportedAt != null && x.VerificationStatus == "PendingHR")
                .OrderBy(x => x.LegalLastName).ThenBy(x => x.LegalFirstName).ThenBy(x => x.Id)
                .Select(x => new PendingWorker(x.Id, x.LegalFirstName, x.LegalLastName, x.PreferredName, x.Username, x.Email,
                    x.EmploymentType, x.ManagerId, x.StartDate, x.EndDate, x.ImportedAt))
                .ToArrayAsync(context.RequestAborted))));

        verify.MapPost("/{id:int}/verify", (int id, VerificationInput? input, HttpContext context, DaHubDbContext database,
            TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var employee = await database.Employees.SingleOrDefaultAsync(x => x.Id == id, cancellationToken) ?? throw new NotFoundException();
                if (employee.ImportedAt is null)
                    throw new WorkerConflictException("not-imported", "Only imported workers are verified here; new hires are verified through onboarding");
                if (employee.VerificationStatus != "PendingHR")
                    throw new WorkerConflictException("verified", "This worker is already HR-verified");
                await ValidateAsync(database, employee, input, cancellationToken);

                // Replace any provisional assignments with the confirmed primary set; clear them first so the
                // filtered one-primary indexes never see two primary rows.
                database.EmployeeDepartments.RemoveRange(database.EmployeeDepartments.Where(x => x.EmployeeId == id));
                database.EmployeeLocations.RemoveRange(database.EmployeeLocations.Where(x => x.EmployeeId == id));
                database.EmployeeJobTitles.RemoveRange(database.EmployeeJobTitles.Where(x => x.EmployeeId == id));
                database.EmployeeSpecialties.RemoveRange(database.EmployeeSpecialties.Where(x => x.EmployeeId == id));
                await database.SaveChangesAsync(cancellationToken);

                var (actor, upn) = Actor(context);
                var now = clock.GetUtcNow().UtcDateTime;
                database.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = id, DepartmentId = input!.DepartmentId, IsPrimary = true, CreatedAt = now });
                database.EmployeeLocations.Add(new EmployeeLocation { EmployeeId = id, LocationId = input.LocationId, IsPrimary = true, CreatedAt = now });
                database.EmployeeJobTitles.Add(new EmployeeJobTitle { EmployeeId = id, JobTitleId = input.JobTitleId, IsPrimary = true, AssignedBy = upn, AssignedAt = now });
                if (input.SpecialtyId is { } specialty)
                    database.EmployeeSpecialties.Add(new EmployeeSpecialty { EmployeeId = id, SpecialtyId = specialty, IsPrimary = true, AssignedBy = upn, AssignedAt = now });

                employee.LegalFirstName = input.LegalFirstName;
                employee.LegalLastName = input.LegalLastName;
                employee.PreferredName = input.PreferredName;
                employee.EmploymentType = input.EmploymentType;
                employee.ManagerId = input.ManagerId;
                employee.StartDate = input.StartDate;
                employee.EndDate = input.EndDate;
                employee.VerificationStatus = "Verified";
                employee.VerifiedByUPN = upn;
                employee.VerifiedAt = now;
                employee.UpdatedAt = now;
                // The import's employment period carries the confirmed type and start date.
                foreach (var period in await database.EmploymentPeriods.Where(x => x.EmployeeId == id && x.EndAt == null).ToListAsync(cancellationToken))
                {
                    period.EmploymentType = input.EmploymentType;
                    period.StartDate = input.StartDate;
                }
                Audit(database, actor, upn, now, "WorkerVerified", new { EmployeeId = id });
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Ok(new { id, verificationStatus = employee.VerificationStatus, verifiedAt = employee.VerifiedAt });
            }));

        MapRehire(app);
    }

    /// <summary>
    /// Classifies each directory account. Stable AD/Entra IDs decide whether it is already imported. Username or email
    /// matches never link automatically; they, conflicting IDs and unusable attributes stay in review.
    /// </summary>
    private static async Task<WorkerCandidate[]> ClassifyAsync(DaHubDbContext database, IReadOnlyList<DirectoryUser> users,
        CancellationToken cancellationToken)
    {
        var guids = users.Select(x => x.ObjectGuid).ToArray();
        var entras = users.Select(x => EntraId(x.EntraObjectId)).OfType<string>().ToArray();
        var names = users.Select(x => x.SamAccountName?.ToLowerInvariant()).OfType<string>().ToArray();
        var emails = users.Select(x => x.Mail?.ToLowerInvariant()).OfType<string>().ToArray();
        var accounts = await database.EmployeeAccounts.AsNoTracking()
            .Where(x => (x.ADObjectGuid != null && guids.Contains(x.ADObjectGuid.Value))
                || (x.EntraObjectId != null && entras.Contains(x.EntraObjectId)))
            .ToListAsync(cancellationToken);
        var employees = await database.Employees.AsNoTracking()
            .Where(x => (x.ADObjectGuid != null && guids.Contains(x.ADObjectGuid.Value))
                || (x.EntraObjectId != null && entras.Contains(x.EntraObjectId))
                || names.Contains(x.Username.ToLower()) || emails.Contains(x.Email.ToLower()))
            .Select(x => new { x.Id, x.ADObjectGuid, x.EntraObjectId, x.Username, x.Email })
            .ToListAsync(cancellationToken);

        return users.Select(user =>
        {
            var entra = EntraId(user.EntraObjectId);
            var account = accounts.FirstOrDefault(x => x.ADObjectGuid == user.ObjectGuid);
            var entraAccount = entra is null ? null : accounts.FirstOrDefault(x => Same(x.EntraObjectId, entra));
            WorkerCandidate Result(string outcome, string[] reasons, int? employeeId) => new(user.ObjectGuid, entra ?? user.EntraObjectId,
                user.GivenName, user.Surname, user.SamAccountName, user.Mail, user.EmployeeType, user.Enabled, outcome, reasons, employeeId);

            if (account is not null)
                return (entraAccount is not null && entraAccount.Id != account.Id) || (entra is not null && account.EntraObjectId is not null && !Same(account.EntraObjectId, entra))
                    ? Result("Review", ["entra-conflict"], account.EmployeeId)
                    : Result("AlreadyImported", [], account.EmployeeId);
            if (entraAccount is not null) return Result("Review", ["entra-conflict"], entraAccount.EmployeeId);

            var reasons = new List<string>();
            if (!user.Enabled) reasons.Add("disabled");
            if (!Valid(user.GivenName, 100)) reasons.Add("given-name");
            if (!Valid(user.Surname, 100)) reasons.Add("surname");
            if (!Valid(user.SamAccountName, 100)) reasons.Add("username");
            if (!Valid(user.Mail, 200) || user.Mail.Count(x => x == '@') != 1 || user.Mail.StartsWith('@') || user.Mail.EndsWith('@')
                || user.Mail.Any(char.IsWhiteSpace)) reasons.Add("email");
            if (!EmploymentTypes.Contains(user.EmployeeType, StringComparer.Ordinal)) reasons.Add("worker-type");
            if (user.EntraObjectId is not null && entra is null) reasons.Add("entra-id");
            var person = employees.FirstOrDefault(x => x.ADObjectGuid == user.ObjectGuid || Same(x.EntraObjectId, entra)
                || Same(x.Username, user.SamAccountName) || Same(x.Email, user.Mail));
            if (person is not null) reasons.Add("person-match");
            if (users.Any(other => other.ObjectGuid != user.ObjectGuid
                && (Same(other.SamAccountName, user.SamAccountName) || Same(other.Mail, user.Mail)
                    || Same(EntraId(other.EntraObjectId), entra))))
                reasons.Add("duplicate-in-selection");
            return reasons.Count == 0 ? Result("New", [], null) : Result("Review", [.. reasons], person?.Id);
        }).ToArray();
    }

    private static async Task ValidateAsync(DaHubDbContext database, Employee employee, VerificationInput? input,
        CancellationToken cancellationToken)
    {
        if (input is null) throw new WorkerInputException("Verification details are required.");
        Text(input.LegalFirstName, 100, "Legal first name");
        Text(input.LegalLastName, 100, "Legal last name");
        if (input.PreferredName is not null) Text(input.PreferredName, 100, "Preferred name");
        await ValidateEmploymentAsync(database, employee.Id, input.EmploymentType, input.StartDate, input.EndDate,
            input.ManagerId, input.NoManager, input.DepartmentId, input.LocationId, input.JobTitleId, input.SpecialtyId,
            cancellationToken);
    }

    /// <summary>Worker type, dates, manager and primary assignments HR confirms for an employment period.</summary>
    private static async Task ValidateEmploymentAsync(DaHubDbContext database, int employeeId, string? employmentType,
        DateOnly? startDate, DateOnly? endDate, int? managerId, bool noManager, int departmentId, int locationId, int jobTitleId,
        int? specialtyId, CancellationToken cancellationToken)
    {
        if (!EmploymentTypes.Contains(employmentType, StringComparer.Ordinal))
            throw new WorkerInputException("Employment type must be FT, PT, Contractor, Volunteer, Student or Temporary.");
        if (startDate is null) throw new WorkerInputException("Start date is required.");
        if (endDate < startDate) throw new WorkerInputException("End date cannot be before the start date.");
        if (managerId is null != noManager)
            throw new WorkerInputException("Select a manager or confirm that the worker has none.");
        if (managerId is { } manager)
        {
            if (manager == employeeId) throw new WorkerInputException("A worker cannot be their own manager.");
            if (!await database.Employees.AnyAsync(x => x.Id == manager, cancellationToken))
                throw new WorkerInputException("The selected manager does not exist.");
        }
        if (!await database.Departments.AnyAsync(x => x.Id == departmentId && x.IsActive, cancellationToken)
            || !await database.Locations.AnyAsync(x => x.Id == locationId && x.IsActive, cancellationToken)
            || !await database.JobTitles.AnyAsync(x => x.Id == jobTitleId && x.IsActive, cancellationToken)
            || (specialtyId is { } specialty && !await database.Specialties.AnyAsync(x => x.Id == specialty && x.IsActive, cancellationToken)))
            throw new WorkerInputException("Choose an active department, location, job title and, optionally, specialty.");
    }


    private static string? EntraId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Valid([NotNullWhen(true)] string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && value == value.Trim() && !value.Any(char.IsControl);

    private static void Text(string? value, int maximum, string label)
    {
        if (!Valid(value, maximum))
            throw new WorkerInputException($"{label} must be nonblank, at most {maximum} characters, without surrounding whitespace or control characters.");
    }

    private static IDirectoryReader Reader(HttpContext context) =>
        context.RequestServices.GetService<IDirectoryReader>()
            ?? throw new WorkerConflictException("directory-unconfigured", "No directory reader is configured");

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

    // Identifiers only; names, usernames, emails and directory attributes stay out of the audit log.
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
        catch (WorkerInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:worker:invalid", title: "Invalid worker request", detail: exception.Message);
        }
        catch (NotFoundException)
        {
            return Results.Problem(statusCode: 404, title: "Worker not found");
        }
        catch (WorkerConflictException exception)
        {
            return Results.Problem(statusCode: exception.Type == "directory-unconfigured" ? 503 : 409,
                type: "urn:dahub:worker:" + exception.Type, title: exception.Message);
        }
        // Concurrent imports or verifications can pass the checks together; unique indexes and serializable
        // locks decide, and the loser retries against the committed state.
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 or 2601 or 2627 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:worker:concurrent-change",
                title: "Concurrent worker change; reload and retry");
        }
    }
}
