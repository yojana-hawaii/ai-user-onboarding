using System.Globalization;
using System.Text;

namespace DaHub.Core.Employees;

/// <summary>
/// ONB-06 flastname usernames: jdoe, then jodoe, johdoe and johndoe, then jdoe2, jdoe3 and so on.
/// </summary>
public static class UsernameGenerator
{
    // AD sAMAccountName limit.
    public const int MaxLength = 20;
    private const int LastSuffix = 1000;

    /// <summary>Lowercase ASCII letters and digits with internal hyphens, or an empty result for an unusable name.</summary>
    public static string Normalize(string name)
    {
        string decomposed;
        try
        {
            decomposed = name.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // Some Unicode input cannot be normalized and is unsuitable for automatic generation.
            return string.Empty;
        }

        var normalized = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-')
                normalized.Append(char.ToLowerInvariant(c));
        }

        return normalized.ToString().Trim('-');
    }

    /// <summary>Returns the first candidate that <paramref name="isTaken"/> reports free, or null when the bounded sequence is exhausted.</summary>
    public static async Task<string?> FindAvailableAsync(string firstName, string lastName,
        Func<string, CancellationToken, Task<bool>> isTaken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(firstName);
        ArgumentException.ThrowIfNullOrEmpty(lastName);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in Candidates(firstName, lastName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Add(candidate) && !await isTaken(candidate, cancellationToken).ConfigureAwait(false))
                return candidate;
        }

        return null;
    }

    private static IEnumerable<string> Candidates(string firstName, string lastName)
    {
        // Longer given-name prefixes, keeping at least the surname initial.
        for (var length = 1; length <= Math.Min(firstName.Length, MaxLength - 1); length++)
            yield return Join(firstName[..length], lastName, MaxLength);

        for (var number = 2; number <= LastSuffix; number++)
        {
            var suffix = number.ToString(CultureInfo.InvariantCulture);
            yield return Join(firstName[..1], lastName, MaxLength - suffix.Length) + suffix;
        }
    }

    private static string Join(string prefix, string lastName, int length) =>
        prefix + lastName[..Math.Min(lastName.Length, length - prefix.Length)].TrimEnd('-');
}
