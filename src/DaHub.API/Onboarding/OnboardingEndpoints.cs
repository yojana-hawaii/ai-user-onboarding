using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.Core.AccessTemplates;
using DaHub.Core.Employees;
using DaHub.Core.Entities;
using DaHub.Infrastructure.AccessTemplates;
using DaHub.Infrastructure.Approvals;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Onboarding;

/// <summary>Domain for derived new-hire email addresses (SRS OQ: email follows the username, flastname@domain).</summary>
public sealed class OnboardingSettings
{
    public string? EmailDomain { get; set; }

    public void Validate()
    {
        if (EmailDomain is null) return;
        var labels = EmailDomain.Split('.');
        if (EmailDomain.Length > 150 || labels.Length < 2 || labels.Any(label => label.Length is 0 or > 63
            || label.StartsWith('-') || label.EndsWith('-') || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidOperationException("Onboarding:EmailDomain must be a DNS domain such as example.org.");
    }
}

public sealed record ProfileAssignment(int Id, bool IsPrimary = false);
public sealed record OnboardingProfileInput(ProfileAssignment[]? Departments, ProfileAssignment[]? Locations,
    ProfileAssignment[]? JobTitles, ProfileAssignment[]? Specialties);
public sealed record ReviewedTemplate(int Id, int Version);
public sealed record OnboardingSubmission(string LegalFirstName, string LegalLastName, string EmploymentType,
    DateOnly? StartDate, ProfileAssignment[]? Departments, ProfileAssignment[]? Locations, ProfileAssignment[]? JobTitles,
    ProfileAssignment[]? Specialties, ReviewedTemplate[]? ReviewedTemplates, string? PreferredName = null,
    int? ManagerId = null, bool NoManager = false, DateTimeOffset? EndAt = null);
public sealed record OnboardingSubmitted(int RequestId, int EmployeeId, int Revision, string Username, string Email,
    string Status, string ApprovalStatus);

/// <summary>
/// ONB-01/01b/01c new-hire wizard. HR previews the TPL-05 access for a profile, then submits: one serializable
/// transaction creates the HR-verified worker, primary assignments, employment period, the Submitted request, its
/// immutable revision 1 snapshot, matched templates and the first approval routing. Nothing here touches AD, Entra ID, M365 or a helpdesk.
/// </summary>
public static class OnboardingEndpoints
{
    public const int MaxAssignments = 20;
    private static readonly string[] EmploymentTypes = ["FT", "PT", "Contractor", "Volunteer", "Student", "Temporary"];
    // Honolulu has no daylight saving time, so its fixed offset converts requested end times exactly.
    private static readonly TimeSpan Honolulu = TimeSpan.FromHours(-10);
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private sealed class OnboardingInputException(string message) : Exception(message);
    private sealed class OnboardingConflictException(string type, string title) : Exception(title)
    {
        public string Type { get; } = type;
    }

    private sealed record Dimension(string Label, bool Required);
    private static readonly Dimension DepartmentDimension = new("department", true);
    private static readonly Dimension LocationDimension = new("location", true);
    private static readonly Dimension JobTitleDimension = new("job title", true);
    private static readonly Dimension SpecialtyDimension = new("specialty", false);

    private sealed record NamedAssignment(int Id, string Name, bool IsPrimary);
    private sealed record Profile(NamedAssignment[] Departments, NamedAssignment[] Locations, NamedAssignment[] JobTitles,
        NamedAssignment[] Specialties)
    {
        public TemplateProfile Matching => new([.. Departments.Select(x => x.Id)], [.. Locations.Select(x => x.Id)],
            [.. JobTitles.Select(x => x.Id)], [.. Specialties.Select(x => x.Id)]);
    }

    public static void MapOnboarding(this WebApplication app)
    {
        // HR verification authority is required because submission records the submitter as the worker's verifier.
        var group = app.MapGroup("/api/onboarding")
            .RequireAuthorization("Permission:requests.submit", "Permission:workers.verify");

        // TPL-05 preview for the wizard's step 3; read-only, nothing is stored or audited.
        group.MapPost("/preview", (OnboardingProfileInput? input, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                if (input is null) throw new OnboardingInputException("A role and access profile is required.");
                var profile = await ProfileAsync(database, input.Departments, input.Locations, input.JobTitles,
                    input.Specialties, context.RequestAborted);
                return Results.Ok(await TemplateMatcher.MatchAsync(database, profile.Matching, context.RequestAborted));
            }));

        group.MapPost("/requests", (OnboardingSubmission? input, HttpContext context, DaHubDbContext database,
            OnboardingSettings settings, ApprovalRouter router, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                var cancellationToken = context.RequestAborted;
                if (input is null) throw new OnboardingInputException("A new-hire request is required.");
                var domain = settings.EmailDomain
                    ?? throw new OnboardingConflictException("email-domain-unconfigured", "No new-hire email domain is configured");
                var now = clock.GetUtcNow().UtcDateTime;
                ValidateDetails(input, now);
                var first = UsernameGenerator.Normalize(input.LegalFirstName);
                var last = UsernameGenerator.Normalize(input.LegalLastName);
                if (first.Length == 0 || last.Length == 0)
                    throw new OnboardingInputException("Legal names must each contain an ASCII letter or digit after accents are removed.");

                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                if (input.ManagerId is { } managerId
                    && !await database.Employees.AnyAsync(x => x.Id == managerId && x.Status == "Active", cancellationToken))
                    throw new OnboardingInputException("Choose an active employee as manager.");
                var profile = await ProfileAsync(database, input.Departments, input.Locations, input.JobTitles,
                    input.Specialties, cancellationToken);

                // HR reviewed a specific template set; any change since the preview needs another review.
                var access = await TemplateMatcher.MatchAsync(database, profile.Matching, cancellationToken);
                var reviewed = (input.ReviewedTemplates ?? throw new OnboardingInputException("The reviewed template list is required."))
                    .OrderBy(x => x.Id).ThenBy(x => x.Version).ToArray();
                if (!reviewed.SequenceEqual(access.Templates.Select(x => new ReviewedTemplate(x.Id, x.Version))))
                    throw new OnboardingConflictException("access-changed", "Matched access changed since your review; preview it again");

                // ONB-06 suggestion only: IT rechecks the app and directory before creating the account.
                var username = await UsernameGenerator.FindAvailableAsync(first, last, (candidate, token) =>
                    database.Employees.AnyAsync(x => x.Username.ToLower() == candidate
                        || x.Email.ToLower() == candidate + "@" + domain.ToLower(), token), cancellationToken)
                    ?? throw new OnboardingConflictException("username-unavailable", "No username is available in the automatic sequence");
                var email = $"{username}@{domain.ToLowerInvariant()}";

                var (actor, upn) = Actor(context);
                var employee = new Employee
                {
                    LegalFirstName = input.LegalFirstName,
                    LegalLastName = input.LegalLastName,
                    PreferredName = input.PreferredName,
                    Username = username,
                    Email = email,
                    EmploymentType = input.EmploymentType,
                    ManagerId = input.ManagerId,
                    StartDate = input.StartDate,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                database.Employees.Add(employee);
                await database.SaveChangesAsync(cancellationToken);

                foreach (var x in profile.Departments)
                    database.EmployeeDepartments.Add(new EmployeeDepartment { EmployeeId = employee.Id, DepartmentId = x.Id, IsPrimary = x.IsPrimary, CreatedAt = now });
                foreach (var x in profile.Locations)
                    database.EmployeeLocations.Add(new EmployeeLocation { EmployeeId = employee.Id, LocationId = x.Id, IsPrimary = x.IsPrimary, CreatedAt = now });
                foreach (var x in profile.JobTitles)
                    database.EmployeeJobTitles.Add(new EmployeeJobTitle { EmployeeId = employee.Id, JobTitleId = x.Id, IsPrimary = x.IsPrimary, AssignedBy = upn, AssignedAt = now });
                foreach (var x in profile.Specialties)
                    database.EmployeeSpecialties.Add(new EmployeeSpecialty { EmployeeId = employee.Id, SpecialtyId = x.Id, IsPrimary = x.IsPrimary, AssignedBy = upn, AssignedAt = now });
                // The requested end time waits in the revision until the manager approves it (APR/WRK-01).
                var period = new EmploymentPeriod { EmployeeId = employee.Id, EmploymentType = input.EmploymentType, StartDate = input.StartDate, CreatedAt = now };
                database.EmploymentPeriods.Add(period);
                await database.SaveChangesAsync(cancellationToken);

                var snapshot = JsonSerializer.Serialize(new
                {
                    SchemaVersion = 1,
                    Worker = new
                    {
                        employee.Id,
                        employee.LegalFirstName,
                        employee.LegalLastName,
                        employee.PreferredName,
                        Username = username,
                        Email = email,
                        employee.EmploymentType,
                        employee.StartDate,
                        RequestedEndAt = input.EndAt?.UtcDateTime,
                        employee.ManagerId,
                        input.NoManager,
                        EmploymentPeriodId = period.Id
                    },
                    Assignments = new { profile.Departments, profile.Locations, profile.JobTitles, profile.Specialties },
                    Access = access,
                    Templates = await TemplateContentsAsync(database, access, cancellationToken)
                }, SnapshotJson);

                // Verification and the request are one save so the profile guard sees a verified worker.
                employee.VerificationStatus = "Verified";
                employee.VerifiedByUPN = upn;
                employee.VerifiedAt = now;
                var request = new WorkflowRequest
                {
                    RequestType = "Onboarding",
                    EmployeeId = employee.Id,
                    EmploymentPeriodId = period.Id,
                    SubmittedByUPN = upn,
                    Status = "Submitted",
                    Revision = 1,
                    ApprovalStatus = "Pending",
                    ExecutionStatus = "NotStarted",
                    ResolutionStatus = "None",
                    EHRRequired = access.EHRAccessRequired,
                    SnapshotJson = snapshot,
                    SubmittedAt = now,
                    UpdatedAt = now
                };
                database.Requests.Add(request);
                await database.SaveChangesAsync(cancellationToken);

                database.RequestRevisions.Add(new RequestRevision
                {
                    RequestId = request.Id,
                    Revision = 1,
                    SnapshotJson = snapshot,
                    CreatedByUPN = upn,
                    CreatedAt = now,
                    ChangeReason = "Submitted"
                });
                foreach (var template in access.Templates)
                    database.RequestAccessTemplates.Add(new RequestAccessTemplate
                    {
                        RequestId = request.Id,
                        TemplateId = template.Id,
                        MatchedOn = template.MatchedOn,
                        CreatedAt = now
                    });
                // Identifiers only; names, usernames and emails stay in the employee and revision rows.
                Audit(database, actor, upn, now, "WorkerVerified", new { EmployeeId = employee.Id });
                Audit(database, actor, upn, now, "OnboardingSubmitted", new
                {
                    RequestId = request.Id,
                    EmployeeId = employee.Id,
                    EmploymentPeriodId = period.Id,
                    Revision = 1,
                    Templates = access.Templates.Select(x => new { x.Id, x.Version })
                });
                await database.SaveChangesAsync(cancellationToken);
                // ONB-04: route revision 1 to the manager or their delegate; no manager alerts HR and IT instead.
                await router.RouteAsync(request, input.ManagerId, null, now, new ApprovalActor(actor, upn), cancellationToken);
                await database.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return Results.Created($"/api/requests/{request.Id}", new OnboardingSubmitted(request.Id, employee.Id, 1, username,
                    email, request.Status, request.ApprovalStatus));
            }));
    }

    private static void ValidateDetails(OnboardingSubmission input, DateTime now)
    {
        Text(input.LegalFirstName, 100, "Legal first name");
        Text(input.LegalLastName, 100, "Legal last name");
        if (input.PreferredName is not null) Text(input.PreferredName, 100, "Preferred name");
        if (!EmploymentTypes.Contains(input.EmploymentType, StringComparer.Ordinal))
            throw new OnboardingInputException("Worker type must be FT, PT, Contractor, Volunteer, Student or Temporary.");
        if (input.StartDate is null) throw new OnboardingInputException("A start date is required.");
        if (input.ManagerId is null == !input.NoManager)
            throw new OnboardingInputException("Select a manager or confirm that the worker has none.");
        if (input.EndAt is { } end)
        {
            if (end.UtcDateTime <= now) throw new OnboardingInputException("The end time must be in the future.");
            if (DateOnly.FromDateTime(end.ToOffset(Honolulu).DateTime) < input.StartDate)
                throw new OnboardingInputException("The end time cannot be before the start date.");
        }
    }

    /// <summary>ONB-01b: one or more departments, locations and job titles and any specialties, each with one primary.</summary>
    private static async Task<Profile> ProfileAsync(DaHubDbContext database, ProfileAssignment[]? departments,
        ProfileAssignment[]? locations, ProfileAssignment[]? jobTitles, ProfileAssignment[]? specialties,
        CancellationToken cancellationToken) => new(
        await ResolveAsync(departments, DepartmentDimension, ids => database.Departments.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.IsActive).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken)),
        await ResolveAsync(locations, LocationDimension, ids => database.Locations.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.IsActive).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken)),
        await ResolveAsync(jobTitles, JobTitleDimension, ids => database.JobTitles.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.IsActive).ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken)),
        await ResolveAsync(specialties, SpecialtyDimension, ids => database.Specialties.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.IsActive).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken)));

    private static async Task<NamedAssignment[]> ResolveAsync(ProfileAssignment[]? input, Dimension dimension,
        Func<List<int>, Task<Dictionary<int, string>>> activeNames)
    {
        var rows = input ?? [];
        if (rows.Length == 0)
            return dimension.Required ? throw new OnboardingInputException($"Choose at least one {dimension.Label}.") : [];
        if (rows.Length > MaxAssignments) throw new OnboardingInputException($"Choose at most {MaxAssignments} of each assignment.");
        if (rows.Select(x => x.Id).Distinct().Count() != rows.Length)
            throw new OnboardingInputException($"Choose each {dimension.Label} once.");
        if (rows.Count(x => x.IsPrimary) != 1)
            throw new OnboardingInputException($"Mark exactly one {dimension.Label} as primary.");
        var names = await activeNames([.. rows.Select(x => x.Id)]);
        if (names.Count != rows.Length) throw new OnboardingInputException($"Choose an active {dimension.Label}.");
        return [.. rows.Select(x => new NamedAssignment(x.Id, names[x.Id], x.IsPrimary))];
    }

    /// <summary>TPL-03: the exact template rows and groups behind the match, so later edits leave this revision unchanged.</summary>
    private static async Task<object[]> TemplateContentsAsync(DaHubDbContext database, ResolvedAccess access,
        CancellationToken cancellationToken)
    {
        var ids = access.Templates.Select(x => x.Id).ToList();
        var rows = await database.AccessTemplates.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        return [.. access.Templates.Select(t => (object)new
        {
            t.Id,
            t.Name,
            rows[t.Id].Description,
            t.Version,
            rows[t.Id].DepartmentId,
            rows[t.Id].LocationId,
            rows[t.Id].JobTitleId,
            rows[t.Id].SpecialtyId,
            t.M365LicenseSku,
            t.EHRAccessRequired,
            t.MatchedOn,
            t.Groups
        })];
    }

    private static void Text(string? value, int maximum, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value != value.Trim() || value.Any(char.IsControl))
            throw new OnboardingInputException($"{label} must be nonblank, at most {maximum} characters, without surrounding whitespace or control characters.");
    }

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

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
        catch (OnboardingInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:onboarding:invalid", title: "Invalid new-hire request",
                detail: exception.Message);
        }
        catch (OnboardingConflictException exception)
        {
            return Results.Problem(statusCode: exception.Type == "email-domain-unconfigured" ? 503 : 409,
                type: "urn:dahub:onboarding:" + exception.Type, title: exception.Message);
        }
        // Concurrent submissions can pass the checks together; serializable locks and unique indexes decide.
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 or 2601 or 2627 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:onboarding:concurrent-change",
                title: "Concurrent change; review the request and submit again");
        }
    }
}
