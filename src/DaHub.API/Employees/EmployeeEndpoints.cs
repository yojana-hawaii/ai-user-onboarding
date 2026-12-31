using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.Core.Employees;
using DaHub.Core.Entities;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Employees;

public sealed record EmployeeInput(string LegalFirstName, string LegalLastName, string Username, string Email,
    string EmploymentType, string? PreferredName = null, int? ManagerId = null, DateOnly? StartDate = null,
    DateOnly? EndDate = null);
public sealed record AssignmentInput(int Id, bool IsPrimary = false);

public sealed record AssignmentView(int Id, bool IsPrimary);
public sealed record EmployeeView(int Id, string LegalFirstName, string LegalLastName, string? PreferredName,
    string Username, string Email, int? ManagerId, string EmploymentType, DateOnly? StartDate, DateOnly? EndDate,
    string VerificationStatus, string Status, DateTime CreatedAt, DateTime UpdatedAt, AssignmentView[] Departments,
    AssignmentView[] Locations, AssignmentView[] JobTitles, AssignmentView[] Specialties);
public sealed record EmployeeSummary(int Id, string LegalFirstName, string LegalLastName, string? PreferredName,
    string Username, string Email, string EmploymentType, string VerificationStatus, string Status);
public sealed record EmployeePage(EmployeeSummary[] Items, int Page, int PageSize, int Total);

/// <summary>
/// ONB-01/ONB-01b employee records and assignments for the onboarding wizard. Records are created pending HR
/// verification; status and verification are never set here, and HR-verified records change only through workflows.
/// </summary>
public static class EmployeeEndpoints
{
    public const int MaxPageSize = 100;
    private static readonly string[] EmploymentTypes = ["FT", "PT", "Contractor", "Volunteer", "Student", "Temporary"];
    private static readonly string[] Statuses = ["Active", "PendingOnboard", "Offboarded", "Disabled", "OnLeave"];

    private sealed class EmployeeInputException(string message) : Exception(message);
    private sealed class DuplicateException(string field) : Exception(field);
    private sealed class VerifiedException : Exception;
    private sealed class NotFoundException : Exception;

    /// <summary>One junction table: its route, lookup foreign key and how to create a row.</summary>
    private sealed record Junction(string Path, string LookupKey,
        Func<DaHubDbContext, IQueryable<object>> Rows,
        Func<DaHubDbContext, int, CancellationToken, Task<bool?>> LookupActive,
        Func<int, int, string, DateTime, object> Create);

    private static readonly Junction[] Junctions =
    [
        new("departments", "DepartmentId", db => db.EmployeeDepartments,
            (db, id, ct) => db.Departments.Where(x => x.Id == id).Select(x => (bool?)x.IsActive).SingleOrDefaultAsync(ct),
            (employee, lookup, _, now) => new EmployeeDepartment { EmployeeId = employee, DepartmentId = lookup, CreatedAt = now }),
        new("locations", "LocationId", db => db.EmployeeLocations,
            (db, id, ct) => db.Locations.Where(x => x.Id == id).Select(x => (bool?)x.IsActive).SingleOrDefaultAsync(ct),
            (employee, lookup, _, now) => new EmployeeLocation { EmployeeId = employee, LocationId = lookup, CreatedAt = now }),
        new("job-titles", "JobTitleId", db => db.EmployeeJobTitles,
            (db, id, ct) => db.JobTitles.Where(x => x.Id == id).Select(x => (bool?)x.IsActive).SingleOrDefaultAsync(ct),
            (employee, lookup, actor, now) => new EmployeeJobTitle { EmployeeId = employee, JobTitleId = lookup, AssignedBy = actor, AssignedAt = now }),
        new("specialties", "SpecialtyId", db => db.EmployeeSpecialties,
            (db, id, ct) => db.Specialties.Where(x => x.Id == id).Select(x => (bool?)x.IsActive).SingleOrDefaultAsync(ct),
            (employee, lookup, actor, now) => new EmployeeSpecialty { EmployeeId = employee, SpecialtyId = lookup, AssignedBy = actor, AssignedAt = now })
    ];

    public static void MapEmployees(this WebApplication app)
    {
        var group = app.MapGroup("/api/employees").RequireAuthorization("EmployeeRecords");

        group.MapGet("", (string? search, string? status, int? page, int? pageSize, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var size = pageSize ?? 25;
                var number = page ?? 1;
                if (size is < 1 or > MaxPageSize || number < 1)
                    throw new EmployeeInputException($"Page must be at least 1 and page size between 1 and {MaxPageSize}.");
                if (status is not null && !Statuses.Contains(status, StringComparer.Ordinal))
                    throw new EmployeeInputException("Status must be Active, PendingOnboard, Offboarded, Disabled or OnLeave.");
                var query = database.Employees.AsNoTracking();
                if (status is not null) query = query.Where(x => x.Status == status);
                var term = search?.Trim();
                if (!string.IsNullOrEmpty(term))
                    query = query.Where(x => x.LegalFirstName.Contains(term) || x.LegalLastName.Contains(term)
                        || (x.PreferredName != null && x.PreferredName.Contains(term))
                        || (x.LegalFirstName + " " + x.LegalLastName).Contains(term));
                var total = await query.CountAsync(context.RequestAborted);
                var offset = (number - 1L) * size;
                if (offset >= total) return Results.Ok(new EmployeePage([], number, size, total));
                var items = await query.OrderBy(x => x.LegalLastName).ThenBy(x => x.LegalFirstName).ThenBy(x => x.Id)
                    .Skip((int)offset).Take(size)
                    .Select(x => new EmployeeSummary(x.Id, x.LegalFirstName, x.LegalLastName, x.PreferredName, x.Username,
                        x.Email, x.EmploymentType, x.VerificationStatus, x.Status))
                    .ToArrayAsync(context.RequestAborted);
                return Results.Ok(new EmployeePage(items, number, size, total));
            }));

        group.MapGet("/preview-username", (string? firstName, string? lastName, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                Text(firstName, 100, "First name");
                Text(lastName, 100, "Last name");
                var first = UsernameGenerator.Normalize(firstName!);
                var last = UsernameGenerator.Normalize(lastName!);
                if (first.Length == 0 || last.Length == 0)
                    throw new EmployeeInputException("First and last names must each contain an ASCII letter or digit after accents are removed.");

                var username = await UsernameGenerator.FindAvailableAsync(first, last,
                    (candidate, cancellationToken) => database.Employees.AnyAsync(
                        employee => employee.Username.ToLower() == candidate, cancellationToken),
                    context.RequestAborted);

                return username is null
                    ? Results.Problem(statusCode: 409, type: "urn:dahub:employee:username-unavailable",
                        title: "No username is available in the automatic sequence")
                    : Results.Ok(new { username });
            }));

        group.MapGet("/{id:int}", (int id, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
                Results.Ok(await ViewAsync(database, await FindAsync(database, id, context.RequestAborted), context.RequestAborted))));

        group.MapPost("", (EmployeeInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, async () =>
            {
                var employee = new Employee { LegalFirstName = "", LegalLastName = "", Username = "", Email = "", EmploymentType = "" };
                await ApplyAsync(database, employee, input, context.RequestAborted);
                employee.CreatedAt = employee.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                database.Employees.Add(employee);
                await database.SaveChangesAsync(context.RequestAborted);
                Audit(database, context, clock, "EmployeeCreated", employee.Id);
                await database.SaveChangesAsync(context.RequestAborted);
                return Results.Created($"/api/employees/{employee.Id}", await ViewAsync(database, employee, context.RequestAborted));
            }));

        group.MapPut("/{id:int}", (int id, EmployeeInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, async () =>
            {
                var employee = await EditableAsync(database, id, context.RequestAborted);
                await ApplyAsync(database, employee, input, context.RequestAborted);
                if (database.Entry(employee).Properties.Any(x => x.IsModified))
                {
                    employee.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                    Audit(database, context, clock, "EmployeeUpdated", id);
                    await database.SaveChangesAsync(context.RequestAborted);
                }
                return Results.Ok(await ViewAsync(database, employee, context.RequestAborted));
            }));

        foreach (var junction in Junctions)
        {
            group.MapPost("/{id:int}/" + junction.Path, (int id, AssignmentInput? input, HttpContext context, DaHubDbContext database,
                TimeProvider clock) =>
                WriteAsync(context, database, async () =>
                {
                    var cancellationToken = context.RequestAborted;
                    if (input is null) throw new EmployeeInputException("An assignment is required.");
                    var employee = await EditableAsync(database, id, cancellationToken);
                    var active = await junction.LookupActive(database, input.Id, cancellationToken);
                    if (active is null) throw new EmployeeInputException("The selected entry does not exist.");
                    if (active == false) throw new EmployeeInputException("Choose an active entry.");
                    if (await FindAssignmentAsync(database, junction, id, input.Id, cancellationToken) is not null)
                        throw new DuplicateException("assignment");
                    var now = clock.GetUtcNow().UtcDateTime;
                    database.Add(junction.Create(id, input.Id, Actor(context).Upn, now));
                    await database.SaveChangesAsync(cancellationToken);
                    if (input.IsPrimary) await SetPrimaryAsync(database, junction, id, input.Id, cancellationToken);
                    Audit(database, context, clock, "EmployeeAssignmentAdded", id, junction.Path, input.Id, input.IsPrimary);
                    await database.SaveChangesAsync(cancellationToken);
                    return Results.Created($"/api/employees/{id}", await ViewAsync(database, employee, cancellationToken));
                }));

            group.MapDelete("/{id:int}/" + junction.Path + "/{lookupId:int}", (int id, int lookupId, HttpContext context,
                DaHubDbContext database, TimeProvider clock) =>
                WriteAsync(context, database, async () =>
                {
                    var cancellationToken = context.RequestAborted;
                    await EditableAsync(database, id, cancellationToken);
                    var row = await FindAssignmentAsync(database, junction, id, lookupId, cancellationToken) ?? throw new NotFoundException();
                    database.Remove(row);
                    Audit(database, context, clock, "EmployeeAssignmentRemoved", id, junction.Path, lookupId);
                    await database.SaveChangesAsync(cancellationToken);
                    return Results.NoContent();
                }));

            group.MapPatch("/{id:int}/" + junction.Path + "/{lookupId:int}/primary", (int id, int lookupId, HttpContext context,
                DaHubDbContext database, TimeProvider clock) =>
                WriteAsync(context, database, async () =>
                {
                    var cancellationToken = context.RequestAborted;
                    var employee = await EditableAsync(database, id, cancellationToken);
                    if (await FindAssignmentAsync(database, junction, id, lookupId, cancellationToken) is null) throw new NotFoundException();
                    if (await SetPrimaryAsync(database, junction, id, lookupId, cancellationToken))
                    {
                        Audit(database, context, clock, "EmployeePrimaryChanged", id, junction.Path, lookupId, true);
                        await database.SaveChangesAsync(cancellationToken);
                    }
                    return Results.Ok(await ViewAsync(database, employee, cancellationToken));
                }));
        }
    }

    /// <summary>
    /// Makes one assignment the only primary row. The old primary is cleared and saved first so the filtered
    /// one-primary index never sees two primary rows; the caller's serializable transaction keeps both steps atomic.
    /// </summary>
    private static async Task<bool> SetPrimaryAsync(DaHubDbContext database, Junction junction, int employeeId, int lookupId,
        CancellationToken cancellationToken)
    {
        var rows = await junction.Rows(database).Where(x => EF.Property<int>(x, "EmployeeId") == employeeId).ToListAsync(cancellationToken);
        var target = rows.Single(x => (int)database.Entry(x).Property(junction.LookupKey).CurrentValue! == lookupId);
        var others = rows.Where(x => x != target && (bool)database.Entry(x).Property("IsPrimary").CurrentValue!).ToList();
        if (others.Count == 0 && (bool)database.Entry(target).Property("IsPrimary").CurrentValue!) return false;
        foreach (var row in others) database.Entry(row).Property("IsPrimary").CurrentValue = false;
        await database.SaveChangesAsync(cancellationToken);
        database.Entry(target).Property("IsPrimary").CurrentValue = true;
        await database.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static Task<object?> FindAssignmentAsync(DaHubDbContext database, Junction junction, int employeeId, int lookupId,
        CancellationToken cancellationToken) =>
        junction.Rows(database).Where(x => EF.Property<int>(x, "EmployeeId") == employeeId
            && EF.Property<int>(x, junction.LookupKey) == lookupId).SingleOrDefaultAsync(cancellationToken)!;

    private static async Task ApplyAsync(DaHubDbContext database, Employee employee, EmployeeInput? input,
        CancellationToken cancellationToken)
    {
        if (input is null) throw new EmployeeInputException("An employee is required.");
        Text(input.LegalFirstName, 100, "Legal first name");
        Text(input.LegalLastName, 100, "Legal last name");
        Text(input.PreferredName, 100, "Preferred name", true);
        Text(input.Username, 100, "Username");
        Text(input.Email, 200, "Email");
        if (input.Email.Count(x => x == '@') != 1 || input.Email.StartsWith('@') || input.Email.EndsWith('@')
            || input.Email.Any(char.IsWhiteSpace))
            throw new EmployeeInputException("Email must be a single address.");
        if (!EmploymentTypes.Contains(input.EmploymentType, StringComparer.Ordinal))
            throw new EmployeeInputException("Employment type must be FT, PT, Contractor, Volunteer, Student or Temporary.");
        if (input.EndDate < input.StartDate) throw new EmployeeInputException("End date cannot be before the start date.");
        if (input.ManagerId is { } manager)
        {
            if (manager == employee.Id) throw new EmployeeInputException("An employee cannot be their own manager.");
            if (!await database.Employees.AnyAsync(x => x.Id == manager, cancellationToken))
                throw new EmployeeInputException("The selected manager does not exist.");
        }
        // Usernames and emails are unique ignoring case, matching the database collation.
        var others = database.Employees.Where(x => x.Id != employee.Id);
        if (await others.AnyAsync(x => x.Username.ToLower() == input.Username.ToLower(), cancellationToken))
            throw new DuplicateException("username");
        if (await others.AnyAsync(x => x.Email.ToLower() == input.Email.ToLower(), cancellationToken))
            throw new DuplicateException("email");

        employee.LegalFirstName = input.LegalFirstName;
        employee.LegalLastName = input.LegalLastName;
        employee.PreferredName = input.PreferredName;
        employee.Username = input.Username;
        employee.Email = input.Email;
        employee.EmploymentType = input.EmploymentType;
        employee.ManagerId = input.ManagerId;
        employee.StartDate = input.StartDate;
        employee.EndDate = input.EndDate;
    }

    private static async Task<Employee> FindAsync(DaHubDbContext database, int id, CancellationToken cancellationToken) =>
        await database.Employees.SingleOrDefaultAsync(x => x.Id == id, cancellationToken) ?? throw new NotFoundException();

    private static async Task<Employee> EditableAsync(DaHubDbContext database, int id, CancellationToken cancellationToken)
    {
        var employee = await FindAsync(database, id, cancellationToken);
        return employee.VerificationStatus == "PendingHR" ? employee : throw new VerifiedException();
    }

    private static async Task<EmployeeView> ViewAsync(DaHubDbContext database, Employee x, CancellationToken cancellationToken)
    {
        async Task<AssignmentView[]> Read(Junction junction) =>
            (await junction.Rows(database).AsNoTracking().Where(r => EF.Property<int>(r, "EmployeeId") == x.Id)
                .Select(r => new AssignmentView(EF.Property<int>(r, junction.LookupKey), EF.Property<bool>(r, "IsPrimary")))
                .ToListAsync(cancellationToken)).OrderBy(r => r.Id).ToArray();
        return new(x.Id, x.LegalFirstName, x.LegalLastName, x.PreferredName, x.Username, x.Email, x.ManagerId,
            x.EmploymentType, x.StartDate, x.EndDate, x.VerificationStatus, x.Status, x.CreatedAt, x.UpdatedAt,
            await Read(Junctions[0]), await Read(Junctions[1]), await Read(Junctions[2]), await Read(Junctions[3]));
    }

    private static void Text(string? value, int maximum, string label, bool optional = false)
    {
        if (optional && value is null) return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value != value.Trim() || value.Any(char.IsControl))
            throw new EmployeeInputException($"{label} must be nonblank, at most {maximum} characters, without surrounding whitespace or control characters.");
    }

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

    private static void Audit(DaHubDbContext database, HttpContext context, TimeProvider clock, string action, int employeeId,
        string? assignment = null, int? lookupId = null, bool? isPrimary = null)
    {
        var (actor, upn) = Actor(context);
        database.AuditLog.Add(new AuditLogEntry
        {
            ActorUserId = actor,
            ActorUPN = upn,
            ActionType = action,
            AffectedSystem = "App",
            Result = "Success",
            // Record identifiers only; names, usernames and emails stay in the employee tables.
            NewValueJson = assignment is null
                ? JsonSerializer.Serialize(new { EmployeeId = employeeId })
                : JsonSerializer.Serialize(new { EmployeeId = employeeId, Assignment = assignment, LookupId = lookupId, IsPrimary = isPrimary }),
            TimestampUTC = clock.GetUtcNow().UtcDateTime
        });
    }

    /// <summary>Runs one employee write in a serializable transaction; the profile guard adds a savepoint inside it.</summary>
    private static Task<IResult> WriteAsync(HttpContext context, DaHubDbContext database, Func<Task<IResult>> operation) =>
        HandleAsync(context, async () =>
        {
            await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
            var result = await operation();
            await transaction.CommitAsync(context.RequestAborted);
            return result;
        });

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (EmployeeInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:employee:invalid", title: "Invalid employee", detail: exception.Message);
        }
        catch (NotFoundException)
        {
            return Results.Problem(statusCode: 404, title: "Employee or assignment not found");
        }
        catch (VerifiedException)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:employee:verified",
                title: "HR-verified employees change through lifecycle requests",
                detail: "This record is HR-verified. Submit a transfer, name change or access request instead.");
        }
        catch (Exception exception) when (Duplicate(exception) is { } field)
        {
            return Results.Problem(statusCode: 409, type: $"urn:dahub:employee:duplicate-{field}",
                title: field == "assignment" ? "The employee already has this assignment" : $"Another employee already uses this {field}");
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException sql && (sql.Number == 1205
            || (sql.Number == 2601 && sql.Message.Contains("OnePrimary", StringComparison.Ordinal))))
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:employee:concurrent-change",
                title: "Concurrent employee change; reload and retry");
        }
    }

    // Concurrent writers can pass the pre-checks together; the unique indexes and composite keys decide.
    private static string? Duplicate(Exception exception) => exception switch
    {
        DuplicateException duplicate => duplicate.Message,
        _ when exception.GetBaseException() is SqlException { Number: 2601 or 2627 } sql
            && !sql.Message.Contains("OnePrimary", StringComparison.Ordinal) =>
            sql.Message.Contains("UX_Employees_Username", StringComparison.Ordinal) ? "username"
            : sql.Message.Contains("UX_Employees_Email", StringComparison.Ordinal) ? "email"
            : "assignment",
        _ => null
    };
}
