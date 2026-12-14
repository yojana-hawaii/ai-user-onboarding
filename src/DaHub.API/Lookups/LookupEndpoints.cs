using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.Lookups;

public sealed record LocationInput(string SiteCode, string Name, string? Address = null, string? Phone = null);
public sealed record DepartmentInput(string Name, string OUPath);
public sealed record JobTitleInput(string Title, bool EHRAccessDefault = false);
public sealed record SpecialtyInput(string Name, string? Description = null);

public static class LookupEndpoints
{
    private sealed record LookupOption(int Id, string Label);
    private sealed class LookupConflictException : Exception;
    private sealed class InvalidLookupInputException : Exception;

    public static void MapLookups(this WebApplication app)
    {
        app.MapGet("/api/onboarding/lookups", GetOnboardingLookupsAsync)
            .RequireAuthorization("Permission:requests.submit");

        var group = app.MapGroup("/api/admin").RequireAuthorization("Permission:templates.manage");
        // Catalog keys match the seed importer: SiteCode, department name, job title and specialty name.
        Map<Location, LocationInput>(group, "locations", database => database.Locations,
            x => Text(x.SiteCode, 20) && Text(x.Name, 150) && Text(x.Address, 300, true) && Text(x.Phone, 30, true),
            row => row.SiteCode, x => x.SiteCode, row => row.Name,
            x => new Location { SiteCode = x.SiteCode, Name = x.Name, Address = x.Address, Phone = x.Phone },
            (row, x) => { row.SiteCode = x.SiteCode; row.Name = x.Name; row.Address = x.Address; row.Phone = x.Phone; });
        Map<Department, DepartmentInput>(group, "departments", database => database.Departments,
            x => Text(x.Name, 100) && Text(x.OUPath, 500),
            row => row.Name, x => x.Name, row => row.Name,
            x => new Department { Name = x.Name, OUPath = x.OUPath },
            (row, x) => { row.Name = x.Name; row.OUPath = x.OUPath; });
        Map<JobTitle, JobTitleInput>(group, "job-titles", database => database.JobTitles,
            x => Text(x.Title, 150),
            row => row.Title, x => x.Title, row => row.Title,
            x => new JobTitle { Title = x.Title, EHRAccessDefault = x.EHRAccessDefault },
            (row, x) => { row.Title = x.Title; row.EHRAccessDefault = x.EHRAccessDefault; });
        Map<Specialty, SpecialtyInput>(group, "specialties", database => database.Specialties,
            x => Text(x.Name, 150) && Text(x.Description, 500, true),
            row => row.Name, x => x.Name, row => row.Name,
            x => new Specialty { Name = x.Name, Description = x.Description },
            (row, x) => { row.Name = x.Name; row.Description = x.Description; });
    }

    private static async Task<IResult> GetOnboardingLookupsAsync(HttpContext context, DaHubDbContext database)
    {
        context.Response.Headers.CacheControl = "no-store";
        var cancellationToken = context.RequestAborted;

        // Keep the workflow response limited to option IDs and labels. The admin endpoints return catalog details.
        return Results.Ok(new
        {
            Locations = await ReadOptionsAsync(database.Locations.Where(x => x.IsActive)
                .Select(x => new LookupOption(x.Id, x.Name)), cancellationToken),
            Departments = await ReadOptionsAsync(database.Departments.Where(x => x.IsActive)
                .Select(x => new LookupOption(x.Id, x.Name)), cancellationToken),
            JobTitles = await ReadOptionsAsync(database.JobTitles.Where(x => x.IsActive)
                .Select(x => new LookupOption(x.Id, x.Title)), cancellationToken),
            Specialties = await ReadOptionsAsync(database.Specialties.Where(x => x.IsActive)
                .Select(x => new LookupOption(x.Id, x.Name)), cancellationToken)
        });
    }

    private static async Task<LookupOption[]> ReadOptionsAsync(IQueryable<LookupOption> query, CancellationToken cancellationToken)
    {
        var options = await query.ToListAsync(cancellationToken);
        return options.OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id).ToArray();
    }

    private static void Map<TEntity, TInput>(RouteGroupBuilder group, string path,
        Func<DaHubDbContext, DbSet<TEntity>> set, Func<TInput, bool> valid,
        Func<TEntity, string> rowKey, Func<TInput, string> inputKey, Func<TEntity, string> sort,
        Func<TInput, TEntity> create, Action<TEntity, TInput> update)
        where TEntity : class, ILookupEntity
        where TInput : class
    {
        group.MapGet("/" + path, async (bool? includeInactive, HttpContext context, DaHubDbContext database) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var rows = await set(database).AsNoTracking().Where(x => x.IsActive || includeInactive == true).ToListAsync(context.RequestAborted);
            return Results.Ok(rows.OrderBy(sort, StringComparer.OrdinalIgnoreCase).ToArray());
        });

        group.MapPost("/" + path, (TInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                if (input is null || !valid(input)) throw new InvalidLookupInputException();
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
                await EnsureUniqueAsync(set(database), rowKey, inputKey(input), null, context.RequestAborted);
                var entity = create(input);
                entity.CreatedAt = entity.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                set(database).Add(entity);
                await database.SaveChangesAsync(context.RequestAborted);
                Audit(database, context, clock, "LookupCreated", path, entity.Id);
                await database.SaveChangesAsync(context.RequestAborted);
                await transaction.CommitAsync(context.RequestAborted);
                return Results.Created($"/api/admin/{path}/{entity.Id}", entity);
            }));

        group.MapPut("/" + path + "/{id:int}", (int id, TInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            HandleAsync(context, async () =>
            {
                if (input is null || !valid(input)) throw new InvalidLookupInputException();
                await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
                var entity = await set(database).SingleOrDefaultAsync(x => x.Id == id, context.RequestAborted);
                if (entity is null) return Results.Problem(statusCode: 404, title: "Catalog entry not found");
                await EnsureUniqueAsync(set(database), rowKey, inputKey(input), id, context.RequestAborted);
                update(entity, input);
                entity.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                Audit(database, context, clock, "LookupUpdated", path, id);
                await database.SaveChangesAsync(context.RequestAborted);
                await transaction.CommitAsync(context.RequestAborted);
                return Results.Ok(entity);
            }));

        foreach (var (action, active) in new[] { ("deactivate", false), ("activate", true) })
            group.MapPatch("/" + path + "/{id:int}/" + action, (int id, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
                HandleAsync(context, async () =>
                {
                    // Soft delete only: employee history and templates keep their foreign keys.
                    var entity = await set(database).SingleOrDefaultAsync(x => x.Id == id, context.RequestAborted);
                    if (entity is null) return Results.Problem(statusCode: 404, title: "Catalog entry not found");
                    if (entity.IsActive != active)
                    {
                        entity.IsActive = active;
                        entity.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                        Audit(database, context, clock, active ? "LookupActivated" : "LookupDeactivated", path, id);
                        await database.SaveChangesAsync(context.RequestAborted);
                    }
                    return Results.NoContent();
                }));
    }

    private static async Task EnsureUniqueAsync<TEntity>(DbSet<TEntity> set, Func<TEntity, string> rowKey, string key,
        int? excludeId, CancellationToken cancellationToken) where TEntity : class, ILookupEntity
    {
        // Lookup tables are small. Reading them under the serializable transaction blocks concurrent duplicate inserts,
        // and the comparison matches the case-insensitive database collation and seed importer keys.
        var rows = await set.ToListAsync(cancellationToken);
        if (rows.Any(x => x.Id != excludeId && string.Equals(rowKey(x), key, StringComparison.OrdinalIgnoreCase)))
            throw new LookupConflictException();
    }

    private static bool Text(string? value, int maximum, bool optional = false) =>
        (optional && value is null) || (!string.IsNullOrWhiteSpace(value) && value.Length <= maximum
            && value == value.Trim() && !value.Any(char.IsControl));

    private static void Audit(DaHubDbContext database, HttpContext context, TimeProvider clock, string action, string catalog, int id)
    {
        var actor = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        database.AuditLog.Add(new AuditLogEntry
        {
            ActorUserId = actor,
            ActorUPN = $"AppUser:{actor}",
            ActionType = action,
            AffectedSystem = "App",
            Result = "Success",
            // Record the catalog row only; directory paths and other values stay in the catalog table.
            NewValueJson = JsonSerializer.Serialize(new { Catalog = catalog, Id = id }),
            TimestampUTC = clock.GetUtcNow().UtcDateTime
        });
    }

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (InvalidLookupInputException)
        {
            return Results.Problem(statusCode: 400, title: "Invalid catalog entry",
                detail: "Required text must be nonblank, within its length limit, without surrounding whitespace or control characters.");
        }
        catch (Exception exception) when (exception is LookupConflictException ||
            exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:lookup:duplicate-key",
                title: "Catalog key already exists");
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:lookup:concurrent-change",
                title: "Concurrent catalog change; reload and retry");
        }
    }
}
