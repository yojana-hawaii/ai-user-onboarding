using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DaHub.Core.Entities;
using DaHub.Core.Lookups;
using DaHub.Infrastructure.AccessTemplates;
using DaHub.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DaHub.API.AccessTemplates;

public sealed record TemplateGroupInput(string GroupType, string GroupName, string GroupIdentifier,
    bool IsRequired = false, int? Id = null);
public sealed record TemplateInput(string Name, string M365LicenseSku, string? Description = null,
    int? DepartmentId = null, int? LocationId = null, int? JobTitleId = null, int? SpecialtyId = null,
    bool EHRAccessRequired = false, TemplateGroupInput[]? Groups = null, int? Version = null);

public sealed record TemplateGroupView(int Id, string GroupType, string GroupName, string GroupIdentifier, bool IsRequired);
public sealed record TemplateView(int Id, string Name, string? Description, int? DepartmentId, int? LocationId,
    int? JobTitleId, int? SpecialtyId, string M365LicenseSku, bool EHRAccessRequired, int Version, bool IsActive,
    DateTime CreatedAt, DateTime UpdatedAt, TemplateGroupView[] Groups);
/// <summary>A committed template plus informational partial overlaps with other active templates.</summary>
public sealed record TemplateResult(TemplateView Template, TemplateReference[] Overlaps);
public sealed record ImportedRow(int Line, int Id, string Name, TemplateReference[] Overlaps);
public sealed record RejectedRow(int Line, string Message, TemplateReference? ConflictingTemplate = null);
public sealed record ImportResult(ImportedRow[] Imported, RejectedRow[] Rejected);
/// <summary>A hypothetical profile. An unset field is a profile with no value there, as for a real employee.</summary>
public sealed record TemplatePreviewInput(int? DepartmentId = null, int? LocationId = null, int? JobTitleId = null,
    int? SpecialtyId = null);

public static class AccessTemplateEndpoints
{
    public const int MaxImportBytes = 524288;
    public const int MaxImportRows = 1000;
    public const int MaxGroups = 100;
    private static readonly string[] GroupTypes = ["AD_Security", "AD_Distribution", "Entra_Group"];
    private static readonly JsonSerializerOptions GroupJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private sealed class TemplateInputException(string message) : Exception(message);
    private sealed class RequiredGroupException : Exception;
    private sealed class DuplicateNameException : Exception;
    private sealed class StaleVersionException : Exception;
    private sealed class NotFoundException : Exception;
    private sealed record CsvGroup(string GroupType, string GroupName, string GroupIdentifier, bool IsRequired = false);

    public static void MapAccessTemplates(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/access-templates").RequireAuthorization("Permission:templates.manage");

        group.MapGet("", async (bool? includeInactive, HttpContext context, DaHubDbContext database) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var templates = await database.AccessTemplates.AsNoTracking()
                .Where(x => x.IsActive || includeInactive == true).ToListAsync(context.RequestAborted);
            var ids = templates.Select(x => x.Id).ToArray();
            var groups = await database.AccessTemplateGroups.AsNoTracking()
                .Where(x => ids.Contains(x.TemplateId)).ToListAsync(context.RequestAborted);
            return Results.Ok(templates.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id)
                .Select(x => View(x, groups.Where(g => g.TemplateId == x.Id))).ToArray());
        });

        group.MapGet("/{id:int}", (int id, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                var (template, groups) = await LoadAsync(database, id, true, context.RequestAborted);
                return Results.Ok(View(template, groups));
            }));

        group.MapGet("/export", async (bool? includeInactive, HttpContext context, DaHubDbContext database) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var csv = await ExportAsync(database, includeInactive == true, context.RequestAborted);
            return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", "access-templates.csv");
        });

        group.MapPost("", (TemplateInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, async () =>
            {
                if (input is null) throw new TemplateInputException("A template is required.");
                var template = new AccessTemplate { Name = "", M365LicenseSku = "", CreatedByUPN = Actor(context).Upn };
                await ApplyFieldsAsync(database, template, input, null, context.RequestAborted);
                await EnsureUniqueNameAsync(database, template.Name, null, context.RequestAborted);
                var groups = new List<AccessTemplateGroup>();
                ApplyGroups(groups, input.Groups ?? [], null);
                var overlaps = await TemplateRules.CheckAsync(database, template, context.RequestAborted);
                template.CreatedAt = template.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                database.AccessTemplates.Add(template);
                await database.SaveChangesAsync(context.RequestAborted);
                AddGroups(database, template.Id, groups, template.CreatedAt);
                Audit(database, context, clock, "AccessTemplateCreated", template);
                await database.SaveChangesAsync(context.RequestAborted);
                return Results.Created($"/api/admin/access-templates/{template.Id}",
                    new TemplateResult(View(template, groups), overlaps));
            }));

        group.MapPut("/{id:int}", (int id, TemplateInput? input, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, async () =>
            {
                if (input is null) throw new TemplateInputException("A template is required.");
                if (input.Version is null) throw new TemplateInputException("The template version you edited is required.");
                return await EditAsync(context, database, clock, id, input.Version.Value,
                    groups => input.Groups is null ? null : input.Groups, input);
            }));

        group.MapPost("/{id:int}/groups", (int id, int? version, TemplateGroupInput? input, HttpContext context,
            DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, () => EditGroupsAsync(context, database, clock, id, version, groups =>
            {
                if (input is null) throw new TemplateInputException("A group is required.");
                return [.. groups, input with { Id = null }];
            })));

        group.MapPut("/{id:int}/groups/{groupId:int}", (int id, int groupId, int? version, TemplateGroupInput? input,
            HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, () => EditGroupsAsync(context, database, clock, id, version, groups =>
            {
                if (input is null) throw new TemplateInputException("A group is required.");
                if (groups.All(x => x.Id != groupId)) throw new NotFoundException();
                return groups.Select(x => x.Id == groupId ? input with { Id = groupId } : x).ToArray();
            })));

        group.MapDelete("/{id:int}/groups/{groupId:int}", (int id, int groupId, int? version, HttpContext context,
            DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, () => EditGroupsAsync(context, database, clock, id, version, groups =>
            {
                if (groups.All(x => x.Id != groupId)) throw new NotFoundException();
                return groups.Where(x => x.Id != groupId).ToArray();
            })));

        group.MapPost("/{id:int}/clone", (int id, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            WriteAsync(context, database, async () =>
            {
                var (source, sourceGroups) = await LoadAsync(database, id, true, context.RequestAborted);
                var names = (await database.AccessTemplates.Select(x => x.Name).ToListAsync(context.RequestAborted))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Clones start inactive so the admin can change criteria before activation.
                var clone = new AccessTemplate
                {
                    Name = CloneName(source.Name, names),
                    Description = source.Description,
                    DepartmentId = source.DepartmentId,
                    LocationId = source.LocationId,
                    JobTitleId = source.JobTitleId,
                    SpecialtyId = source.SpecialtyId,
                    M365LicenseSku = source.M365LicenseSku,
                    EHRAccessRequired = source.EHRAccessRequired,
                    IsActive = false,
                    Version = 1,
                    CreatedByUPN = Actor(context).Upn
                };
                var overlaps = await TemplateRules.CheckAsync(database, clone, context.RequestAborted);
                clone.CreatedAt = clone.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                database.AccessTemplates.Add(clone);
                await database.SaveChangesAsync(context.RequestAborted);
                var groups = sourceGroups.Select(x => new AccessTemplateGroup
                {
                    GroupType = x.GroupType,
                    GroupName = x.GroupName,
                    GroupIdentifier = x.GroupIdentifier,
                    IsRequired = x.IsRequired
                }).ToList();
                AddGroups(database, clone.Id, groups, clone.CreatedAt);
                Audit(database, context, clock, "AccessTemplateCloned", clone, source.Id);
                await database.SaveChangesAsync(context.RequestAborted);
                return Results.Created($"/api/admin/access-templates/{clone.Id}", new TemplateResult(View(clone, groups), overlaps));
            }));

        foreach (var (action, active) in new[] { ("deactivate", false), ("activate", true) })
            group.MapPatch("/{id:int}/" + action, (int id, HttpContext context, DaHubDbContext database, TimeProvider clock) =>
                WriteAsync(context, database, async () =>
                {
                    // Soft state change only: requests keep their template references and stored revisions.
                    var (template, groups) = await LoadAsync(database, id, false, context.RequestAborted);
                    var overlaps = Array.Empty<TemplateReference>();
                    if (template.IsActive != active)
                    {
                        template.IsActive = active;
                        if (active) overlaps = await TemplateRules.CheckAsync(database, template, context.RequestAborted);
                        template.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                        Audit(database, context, clock, active ? "AccessTemplateActivated" : "AccessTemplateDeactivated", template);
                        await database.SaveChangesAsync(context.RequestAborted);
                    }
                    else if (active) overlaps = await TemplateRules.CheckAsync(database, template, context.RequestAborted);
                    return Results.Ok(new TemplateResult(View(template, groups), overlaps));
                }));

        group.MapPost("/import", (HttpContext context, DaHubDbContext database, TimeProvider clock) =>
            ImportAsync(context, database, clock));

        // TPL-08: read-only preview of the TPL-05/06 result for a hypothetical profile; nothing is stored or audited.
        group.MapPost("/preview", (TemplatePreviewInput? input, HttpContext context, DaHubDbContext database) =>
            HandleAsync(context, async () =>
            {
                if (input is null) throw new TemplateInputException("A profile is required.");
                var cancellationToken = context.RequestAborted;
                await ReferenceAsync(database.Departments, input.DepartmentId, null, cancellationToken);
                await ReferenceAsync(database.Locations, input.LocationId, null, cancellationToken);
                await ReferenceAsync(database.JobTitles, input.JobTitleId, null, cancellationToken);
                await ReferenceAsync(database.Specialties, input.SpecialtyId, null, cancellationToken);
                static int[] Ids(int? id) => id is { } value ? [value] : [];
                var profile = new TemplateProfile(Ids(input.DepartmentId), Ids(input.LocationId), Ids(input.JobTitleId),
                    Ids(input.SpecialtyId));
                return Results.Ok(await TemplateMatcher.MatchAsync(database, profile, cancellationToken));
            }));
    }

    private static async Task<IResult> EditGroupsAsync(HttpContext context, DaHubDbContext database, TimeProvider clock,
        int id, int? version, Func<TemplateGroupInput[], TemplateGroupInput[]> change)
    {
        if (version is null) throw new TemplateInputException("The template version you edited is required.");
        return await EditAsync(context, database, clock, id, version.Value, change, null);
    }

    /// <summary>
    /// Commits one template edit. A changed field or group set increments Version once; a save
    /// without changes leaves the version and audit trail untouched.
    /// </summary>
    private static async Task<IResult> EditAsync(HttpContext context, DaHubDbContext database, TimeProvider clock,
        int id, int version, Func<TemplateGroupInput[], TemplateGroupInput[]?> changeGroups, TemplateInput? input)
    {
        var (template, groups) = await LoadAsync(database, id, false, context.RequestAborted);
        if (template.Version != version) throw new StaleVersionException();
        var before = Snapshot(template, groups);
        if (input is not null)
        {
            await ApplyFieldsAsync(database, template, input, template, context.RequestAborted);
            await EnsureUniqueNameAsync(database, template.Name, template.Id, context.RequestAborted);
        }
        var current = groups.Select(x => new TemplateGroupInput(x.GroupType, x.GroupName, x.GroupIdentifier, x.IsRequired, x.Id)).ToArray();
        var desired = changeGroups(current);
        var removed = desired is null ? [] : ApplyGroups(groups, desired, template.Id);
        var overlaps = await TemplateRules.CheckAsync(database, template, context.RequestAborted);
        if (Snapshot(template, groups) != before)
        {
            template.Version++;
            template.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            database.AccessTemplateGroups.RemoveRange(removed);
            AddGroups(database, template.Id, groups.Where(x => x.Id == 0).ToList(), template.UpdatedAt);
            Audit(database, context, clock, "AccessTemplateUpdated", template);
            await database.SaveChangesAsync(context.RequestAborted);
        }
        return Results.Ok(new TemplateResult(View(template, groups), overlaps));
    }

    private static async Task ApplyFieldsAsync(DaHubDbContext database, AccessTemplate template, TemplateInput input,
        AccessTemplate? stored, CancellationToken cancellationToken)
    {
        Text(input.Name, 150, "Name");
        Text(input.M365LicenseSku, 100, "M365 license SKU");
        Text(input.Description, 500, "Description", true);
        // Existing references may stay after a lookup is retired; new references must be active.
        await ReferenceAsync(database.Departments, input.DepartmentId, stored?.DepartmentId, cancellationToken);
        await ReferenceAsync(database.Locations, input.LocationId, stored?.LocationId, cancellationToken);
        await ReferenceAsync(database.JobTitles, input.JobTitleId, stored?.JobTitleId, cancellationToken);
        await ReferenceAsync(database.Specialties, input.SpecialtyId, stored?.SpecialtyId, cancellationToken);
        template.Name = input.Name;
        template.Description = input.Description;
        template.M365LicenseSku = input.M365LicenseSku;
        template.EHRAccessRequired = input.EHRAccessRequired;
        template.DepartmentId = input.DepartmentId;
        template.LocationId = input.LocationId;
        template.JobTitleId = input.JobTitleId;
        template.SpecialtyId = input.SpecialtyId;
    }

    private static async Task ReferenceAsync<T>(DbSet<T> set, int? id, int? stored, CancellationToken cancellationToken)
        where T : class, ILookupEntity
    {
        if (id is null) return;
        var active = await set.Where(x => x.Id == id).Select(x => (bool?)x.IsActive).SingleOrDefaultAsync(cancellationToken);
        if (active is null) throw new TemplateInputException("A selected location, department, job title or specialty does not exist.");
        if (active == false && id != stored)
            throw new TemplateInputException("Choose an active location, department, job title and specialty.");
    }

    /// <summary>
    /// Applies the desired group set to <paramref name="groups"/> and returns the removed rows.
    /// Groups match by ID, or by type and identifier when the caller omits the ID.
    /// </summary>
    private static List<AccessTemplateGroup> ApplyGroups(List<AccessTemplateGroup> groups, TemplateGroupInput[] desired, int? templateId)
    {
        if (desired.Length > MaxGroups) throw new TemplateInputException($"A template allows at most {MaxGroups} groups.");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new HashSet<AccessTemplateGroup>();
        var result = new List<AccessTemplateGroup>();
        foreach (var item in desired)
        {
            if (item is null) throw new TemplateInputException("Groups cannot be null.");
            if (!GroupTypes.Contains(item.GroupType, StringComparer.Ordinal))
                throw new TemplateInputException("Group type must be AD_Security, AD_Distribution or Entra_Group.");
            Text(item.GroupName, 300, "Group name");
            Text(item.GroupIdentifier, 500, "Group identifier");
            if (!keys.Add(item.GroupType + ":" + item.GroupIdentifier))
                throw new TemplateInputException("Each group type and identifier can appear once per template.");
            var existing = item.Id is { } id
                ? groups.SingleOrDefault(x => x.Id == id) ?? throw new TemplateInputException("A group does not belong to this template.")
                : groups.FirstOrDefault(x => !kept.Contains(x) && x.GroupType == item.GroupType
                    && string.Equals(x.GroupIdentifier, item.GroupIdentifier, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                result.Add(new AccessTemplateGroup
                {
                    TemplateId = templateId ?? 0,
                    GroupType = item.GroupType,
                    GroupName = item.GroupName,
                    GroupIdentifier = item.GroupIdentifier,
                    IsRequired = item.IsRequired
                });
                continue;
            }
            if (!kept.Add(existing)) throw new TemplateInputException("A group can appear once per template.");
            // Required assignments stay on the template: they cannot be retyped, repointed or made optional.
            if (existing.IsRequired && (!item.IsRequired || existing.GroupType != item.GroupType
                || existing.GroupIdentifier != item.GroupIdentifier))
                throw new RequiredGroupException();
            existing.GroupType = item.GroupType;
            existing.GroupName = item.GroupName;
            existing.GroupIdentifier = item.GroupIdentifier;
            existing.IsRequired = item.IsRequired;
            result.Add(existing);
        }
        var removed = groups.Where(x => !kept.Contains(x)).ToList();
        if (removed.Any(x => x.IsRequired)) throw new RequiredGroupException();
        groups.Clear();
        groups.AddRange(result);
        return removed;
    }

    private static void AddGroups(DaHubDbContext database, int templateId, List<AccessTemplateGroup> groups, DateTime now)
    {
        foreach (var group in groups.Where(x => x.Id == 0))
        {
            group.TemplateId = templateId;
            group.CreatedAt = now;
            database.AccessTemplateGroups.Add(group);
        }
    }

    private static async Task EnsureUniqueNameAsync(DaHubDbContext database, string name, int? excludeId,
        CancellationToken cancellationToken)
    {
        // Names are the ORG-01 seed key, so they stay unique across inactive templates too.
        var names = await database.AccessTemplates.Where(x => x.Id != excludeId).Select(x => x.Name).ToListAsync(cancellationToken);
        if (names.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new DuplicateNameException();
    }

    private static string CloneName(string name, HashSet<string> names)
    {
        for (var copy = 1; ; copy++)
        {
            var suffix = copy == 1 ? " (copy)" : $" (copy {copy})";
            var candidate = (name.Length + suffix.Length > 150 ? name[..(150 - suffix.Length)].TrimEnd() : name) + suffix;
            if (!names.Contains(candidate)) return candidate;
        }
    }

    private static async Task<(AccessTemplate Template, List<AccessTemplateGroup> Groups)> LoadAsync(DaHubDbContext database,
        int id, bool readOnly, CancellationToken cancellationToken)
    {
        var templates = readOnly ? database.AccessTemplates.AsNoTracking() : database.AccessTemplates;
        var template = await templates.SingleOrDefaultAsync(x => x.Id == id, cancellationToken) ?? throw new NotFoundException();
        var groupRows = readOnly ? database.AccessTemplateGroups.AsNoTracking() : database.AccessTemplateGroups;
        var groups = await groupRows.Where(x => x.TemplateId == id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        return (template, groups);
    }

    private static async Task<string> ExportAsync(DaHubDbContext database, bool includeInactive, CancellationToken cancellationToken)
    {
        var templates = await database.AccessTemplates.AsNoTracking().Where(x => x.IsActive || includeInactive)
            .ToListAsync(cancellationToken);
        var groups = await database.AccessTemplateGroups.AsNoTracking().ToListAsync(cancellationToken);
        var departments = await database.Departments.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var locations = await database.Locations.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.SiteCode, cancellationToken);
        var titles = await database.JobTitles.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken);
        var specialties = await database.Specialties.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        // Lookups export by catalog key, matching the seed importer, so files move between environments.
        return TemplateCsv.Write(templates.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new[]
        {
            x.Name,
            x.Description,
            x.DepartmentId is { } department ? departments[department] : null,
            x.LocationId is { } location ? locations[location] : null,
            x.JobTitleId is { } title ? titles[title] : null,
            x.SpecialtyId is { } specialty ? specialties[specialty] : null,
            x.M365LicenseSku,
            x.EHRAccessRequired ? "true" : "false",
            x.IsActive ? "true" : "false",
            JsonSerializer.Serialize(groups.Where(g => g.TemplateId == x.Id).OrderBy(g => g.Id)
                .Select(g => new CsvGroup(g.GroupType, g.GroupName, g.GroupIdentifier, g.IsRequired)), GroupJson)
        }));
    }

    private static async Task<IResult> ImportAsync(HttpContext context, DaHubDbContext database, TimeProvider clock)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!string.Equals(context.Request.ContentType?.Split(';')[0].Trim(), "text/csv", StringComparison.OrdinalIgnoreCase))
            return Results.Problem(statusCode: 415, title: "Unsupported Media Type", detail: "Upload a text/csv file.");
        if (context.Request.ContentLength > MaxImportBytes) return Results.Problem(statusCode: 413, title: "Content Too Large");
        var bytes = new byte[MaxImportBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await context.Request.Body.ReadAsync(bytes.AsMemory(length), context.RequestAborted);
            if (read == 0) break;
            length += read;
        }
        if (length > MaxImportBytes) return Results.Problem(statusCode: 413, title: "Content Too Large");
        List<(int Line, string[] Fields)> records;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes, 0, length);
            records = TemplateCsv.Read(text.StartsWith('﻿') ? text[1..] : text);
            if (records.Count == 0 || !records[0].Fields.SequenceEqual(TemplateCsv.Header, StringComparer.OrdinalIgnoreCase))
                throw new TemplateCsvFormatException("The first line must be the template export header.");
            if (records.Count == 1 || records.Count - 1 > MaxImportRows)
                throw new TemplateCsvFormatException($"Provide between 1 and {MaxImportRows} template rows.");
        }
        catch (DecoderFallbackException)
        {
            return Results.Problem(statusCode: 400, title: "Invalid template file", detail: "UTF-8 CSV is required.");
        }
        catch (TemplateCsvFormatException exception)
        {
            return Results.Problem(statusCode: 400, title: "Invalid template file", detail: exception.Message);
        }

        return await WriteAsync(context, database, async () =>
        {
            var cancellationToken = context.RequestAborted;
            var departments = await database.Departments.AsNoTracking().ToListAsync(cancellationToken);
            var locations = await database.Locations.AsNoTracking().ToListAsync(cancellationToken);
            var titles = await database.JobTitles.AsNoTracking().ToListAsync(cancellationToken);
            var specialties = await database.Specialties.AsNoTracking().ToListAsync(cancellationToken);
            var imported = new List<ImportedRow>();
            var rejected = new List<RejectedRow>();
            var actor = Actor(context);
            foreach (var (line, fields) in records.Skip(1))
            {
                try
                {
                    if (fields.Length != TemplateCsv.Header.Length)
                        throw new TemplateInputException($"Expected {TemplateCsv.Header.Length} fields.");
                    var values = fields.Select(TemplateCsv.Unescape).ToArray();
                    string? Optional(int index) => values[index].Length == 0 ? null : values[index];
                    var template = new AccessTemplate
                    {
                        Name = values[0],
                        Description = Optional(1),
                        DepartmentId = Resolve(departments, Optional(2), x => x.Name, "Department"),
                        LocationId = Resolve(locations, Optional(3), x => x.SiteCode, "Location"),
                        JobTitleId = Resolve(titles, Optional(4), x => x.Title, "Job title"),
                        SpecialtyId = Resolve(specialties, Optional(5), x => x.Name, "Specialty"),
                        M365LicenseSku = values[6],
                        EHRAccessRequired = Flag(values[7], "EHRAccessRequired", false),
                        IsActive = Flag(values[8], "IsActive", true),
                        Version = 1,
                        CreatedByUPN = actor.Upn
                    };
                    Text(template.Name, 150, "Name");
                    Text(template.Description, 500, "Description", true);
                    Text(template.M365LicenseSku, 100, "M365 license SKU");
                    CsvGroup[]? csvGroups;
                    try { csvGroups = values[9].Length == 0 ? [] : JsonSerializer.Deserialize<CsvGroup[]>(values[9], GroupJson); }
                    catch (JsonException) { throw new TemplateInputException("Groups must be the exported JSON group list."); }
                    var groups = new List<AccessTemplateGroup>();
                    ApplyGroups(groups, (csvGroups ?? throw new TemplateInputException("Groups must be a JSON list."))
                        .Select(x => x is null ? null! : new TemplateGroupInput(x.GroupType, x.GroupName, x.GroupIdentifier, x.IsRequired)).ToArray(), null);
                    await EnsureUniqueNameAsync(database, template.Name, null, cancellationToken);
                    var overlaps = await TemplateRules.CheckAsync(database, template, cancellationToken);
                    template.CreatedAt = template.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                    database.AccessTemplates.Add(template);
                    await database.SaveChangesAsync(cancellationToken);
                    AddGroups(database, template.Id, groups, template.CreatedAt);
                    Audit(database, context, clock, "AccessTemplateImported", template);
                    await database.SaveChangesAsync(cancellationToken);
                    imported.Add(new ImportedRow(line, template.Id, template.Name, overlaps));
                }
                catch (TemplateInputException exception) { rejected.Add(new RejectedRow(line, exception.Message)); }
                catch (RequiredGroupException) { rejected.Add(new RejectedRow(line, "Required groups cannot be removed.")); }
                catch (DuplicateNameException) { rejected.Add(new RejectedRow(line, "A template with this name already exists.")); }
                catch (DuplicateTemplateCriteriaException exception)
                {
                    rejected.Add(new RejectedRow(line, $"Active template '{exception.Conflict.Name}' already uses these criteria.", exception.Conflict));
                }
            }
            return Results.Ok(new ImportResult(imported.ToArray(), rejected.ToArray()));
        });
    }

    private static int? Resolve<T>(List<T> rows, string? key, Func<T, string> rowKey, string label) where T : ILookupEntity
    {
        if (key is null) return null;
        var row = rows.SingleOrDefault(x => string.Equals(rowKey(x), key, StringComparison.OrdinalIgnoreCase))
            ?? throw new TemplateInputException($"{label} '{key}' does not exist.");
        return row.IsActive ? row.Id : throw new TemplateInputException($"{label} '{key}' is inactive.");
    }

    private static bool Flag(string value, string column, bool empty) =>
        value.Length == 0 ? empty
        : bool.TryParse(value, out var flag) ? flag
        : throw new TemplateInputException($"{column} must be true or false.");

    private static void Text(string? value, int maximum, string label, bool optional = false)
    {
        if (optional && value is null) return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value != value.Trim() || value.Any(char.IsControl))
            throw new TemplateInputException($"{label} must be nonblank, at most {maximum} characters, without surrounding whitespace or control characters.");
    }

    private static string Snapshot(AccessTemplate template, IEnumerable<AccessTemplateGroup> groups) => JsonSerializer.Serialize(new
    {
        template.Name,
        template.Description,
        template.DepartmentId,
        template.LocationId,
        template.JobTitleId,
        template.SpecialtyId,
        template.M365LicenseSku,
        template.EHRAccessRequired,
        Groups = groups.OrderBy(x => x.Id).ThenBy(x => x.GroupType, StringComparer.Ordinal)
            .ThenBy(x => x.GroupIdentifier, StringComparer.Ordinal)
            .Select(x => new { x.Id, x.GroupType, x.GroupName, x.GroupIdentifier, x.IsRequired })
    });

    private static TemplateView View(AccessTemplate x, IEnumerable<AccessTemplateGroup> groups) =>
        new(x.Id, x.Name, x.Description, x.DepartmentId, x.LocationId, x.JobTitleId, x.SpecialtyId, x.M365LicenseSku,
            x.EHRAccessRequired, x.Version, x.IsActive, x.CreatedAt, x.UpdatedAt,
            groups.Select(g => new TemplateGroupView(g.Id, g.GroupType, g.GroupName, g.GroupIdentifier, g.IsRequired)).ToArray());

    private static (int Id, string Upn) Actor(HttpContext context)
    {
        var id = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        return (id, $"AppUser:{id}");
    }

    private static void Audit(DaHubDbContext database, HttpContext context, TimeProvider clock, string action,
        AccessTemplate template, int? sourceTemplateId = null)
    {
        var (actor, upn) = Actor(context);
        database.AuditLog.Add(new AuditLogEntry
        {
            ActorUserId = actor,
            ActorUPN = upn,
            ActionType = action,
            AffectedSystem = "App",
            Result = "Success",
            // Record the template identity only; directory group identifiers stay in the template tables.
            NewValueJson = sourceTemplateId is null
                ? JsonSerializer.Serialize(new { TemplateId = template.Id, template.Version, template.IsActive })
                : JsonSerializer.Serialize(new { TemplateId = template.Id, template.Version, template.IsActive, SourceTemplateId = sourceTemplateId }),
            TimestampUTC = clock.GetUtcNow().UtcDateTime
        });
    }

    /// <summary>Runs one template write in a serializable transaction under the shared template lock.</summary>
    private static Task<IResult> WriteAsync(HttpContext context, DaHubDbContext database, Func<Task<IResult>> operation) =>
        HandleAsync(context, async () =>
        {
            await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
            await TemplateRules.LockAsync(database, context.RequestAborted);
            var result = await operation();
            await transaction.CommitAsync(context.RequestAborted);
            return result;
        });

    private static async Task<IResult> HandleAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (TemplateInputException exception)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:template:invalid", title: "Invalid access template", detail: exception.Message);
        }
        catch (RequiredGroupException)
        {
            return Results.Problem(statusCode: 400, type: "urn:dahub:template:required-group",
                title: "Required groups cannot be removed",
                detail: "Required group assignments cannot be removed, retyped, repointed or made optional.");
        }
        catch (NotFoundException)
        {
            return Results.Problem(statusCode: 404, title: "Access template or group not found");
        }
        catch (DuplicateTemplateCriteriaException exception)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:template:duplicate-criteria",
                title: "An active template already uses these criteria",
                detail: $"Active template '{exception.Conflict.Name}' already uses the same department, location, job title and specialty. Change the criteria or deactivate that template.",
                extensions: new Dictionary<string, object?> { ["conflictingTemplate"] = exception.Conflict });
        }
        catch (DuplicateNameException)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:template:duplicate-name",
                title: "A template with this name already exists", detail: "Template names are unique, including inactive templates.");
        }
        catch (StaleVersionException)
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:template:stale-version",
                title: "The template changed since you opened it", detail: "Reload the template and apply your changes again.");
        }
        catch (Exception exception) when (exception.GetBaseException() is SqlException { Number: 1205 or TemplateRules.LockBusyError })
        {
            return Results.Problem(statusCode: 409, type: "urn:dahub:template:concurrent-change",
                title: "Concurrent template change; reload and retry");
        }
    }
}
