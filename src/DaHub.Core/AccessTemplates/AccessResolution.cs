namespace DaHub.Core.AccessTemplates;

public sealed record MatchedGroup(string GroupType, string GroupName, string GroupIdentifier, bool IsRequired);

public sealed record MatchedTemplate(int Id, string Name, int Version, string M365LicenseSku, bool EHRAccessRequired,
    string MatchedOn, IReadOnlyList<MatchedGroup> Groups);

public sealed record ResolvedGroup(string GroupType, string GroupName, string GroupIdentifier, bool IsRequired,
    IReadOnlyList<int> TemplateIds);

/// <summary>
/// Effective access for every matched template. <see cref="M365LicenseSku"/> is null when nothing matched or when
/// the candidates cannot be ranked; <see cref="LicenseRequiresReview"/> then tells IT to choose during ONB-03.
/// </summary>
public sealed record ResolvedAccess(IReadOnlyList<MatchedTemplate> Templates, IReadOnlyList<ResolvedGroup> Groups,
    string? M365LicenseSku, IReadOnlyList<string> CandidateLicenseSkus, bool LicenseRequiresReview, bool EHRAccessRequired);

public static class AccessResolution
{
    public const int MaxMatchedOnLength = 300;

    // Data Model §7.3 tier order, low to high. F1 (DESKLESSPACK) is a frontline exception and is not ranked.
    private static readonly string[] LicenseTiers = ["O365_BUSINESS_ESSENTIALS", "O365_BUSINESS_PREMIUM", "ENTERPRISEPACK"];

    public static int? LicenseTier(string sku)
    {
        var index = Array.FindIndex(LicenseTiers, x => string.Equals(x, sku.Trim(), StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : index + 1;
    }

    public static ResolvedAccess Resolve(IEnumerable<MatchedTemplate> matches)
    {
        var templates = matches.OrderBy(x => x.Id).ToList();
        var candidates = templates.Select(x => x.M365LicenseSku.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        string? license = null;
        var review = false;
        if (candidates.Count == 1) license = candidates[0];
        else if (candidates.Count > 1)
        {
            if (candidates.All(x => LicenseTier(x) is not null)) license = candidates.MaxBy(x => LicenseTier(x));
            else review = true;
        }

        // Groups are never suppressed: union by type and identifier, keeping required if any template requires it.
        var groups = templates
            .SelectMany(t => t.Groups.Select(g => (Template: t.Id, Group: g)))
            .GroupBy(x => (Type: x.Group.GroupType.ToUpperInvariant(), Identifier: x.Group.GroupIdentifier.ToUpperInvariant()))
            .Select(x => new ResolvedGroup(x.First().Group.GroupType, x.First().Group.GroupName, x.First().Group.GroupIdentifier,
                x.Any(g => g.Group.IsRequired), x.Select(g => g.Template).Distinct().ToList()))
            .OrderBy(x => x.GroupType, StringComparer.Ordinal).ThenBy(x => x.GroupName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.GroupIdentifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new(templates, groups, license, candidates, review, templates.Any(x => x.EHRAccessRequired));
    }

    public static string MatchedOn(string? department, string? location, string? jobTitle, string? specialty)
    {
        var parts = new[] { ("Department", department), ("Location", location), ("JobTitle", jobTitle), ("Specialty", specialty) }
            .Where(x => x.Item2 is not null).Select(x => $"{x.Item1}: {x.Item2}").ToList();
        var text = parts.Count == 0 ? "All employees (no criteria)" : string.Join(", ", parts);
        return text.Length <= MaxMatchedOnLength ? text : string.Concat(text.AsSpan(0, MaxMatchedOnLength - 1), "…");
    }
}
