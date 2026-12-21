using System.Globalization;
using DaHub.Core.Directory;
using DaHub.Core.Employees;

namespace DaHub.Infrastructure.Directory;

/// <summary>
/// Development-only synthetic directory. A fixed seed generates the same random users on every run, plus records
/// that exercise import review: no Entra link, a disabled account, missing email, an unsupported worker type and two
/// accounts sharing one email address.
/// </summary>
public sealed class MockDirectoryReader : IDirectoryReader
{
    public const int DefaultSeed = 2026;
    public const int DefaultCount = 60;

    private static readonly string[] GivenNames =
    [
        "Avery", "Blake", "Casey", "Dana", "Emery", "Finley", "Gray", "Harper", "Indra", "Jordan", "Kai", "Lena",
        "Marlo", "Noa", "Oakley", "Parker", "Quinn", "Rowan", "Sage", "Tatum", "Uma", "Valen", "Wren", "Xia",
        "Yuki", "Zion", "José", "Léa", "Malia", "Keoni"
    ];

    private static readonly string[] Surnames =
    [
        "Synthwood", "Testfield", "Mockridge", "Samplebrook", "Fictionale", "Demohill", "Placeholm", "Stubbard",
        "Fakhoury", "Vanexample", "O'Testa", "Nguyen-Sample", "Kealoha-Mock", "Ávila-Demo", "Lindqvist-Test",
        "Okafor-Stub", "Brightmock", "Faketon", "Pseudoman", "Imaginaro"
    ];

    private static readonly string[] EmployeeTypes = ["FT", "FT", "FT", "PT", "Contractor", "Volunteer", "Student", "Temporary"];

    private readonly DirectoryUser[] users;

    public MockDirectoryReader(int seed = DefaultSeed, int count = DefaultCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 13);
        // Repeatable synthetic test data, not a security use of randomness.
        var random = new Random(seed);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        users = new DirectoryUser[count];
        for (var i = 0; i < count; i++)
        {
            var given = GivenNames[random.Next(GivenNames.Length)];
            var surname = Surnames[random.Next(Surnames.Length)];
            var baseName = UsernameGenerator.Normalize(given)[..1] + UsernameGenerator.Normalize(surname);
            var username = baseName;
            for (var suffix = 2; !taken.Add(username); suffix++)
                username = baseName + suffix.ToString(CultureInfo.InvariantCulture);
            users[i] = new DirectoryUser(NextGuid(random), NextGuid(random).ToString("D"), given, surname, username,
                username + "@example.test", EmployeeTypes[random.Next(EmployeeTypes.Length)], Enabled: true);
        }

        // Fixed review cases so every seed still covers each import outcome.
        users[3] = users[3] with { EntraObjectId = null };
        users[5] = users[5] with { Enabled = false };
        users[7] = users[7] with { Mail = null };
        users[9] = users[9] with { EmployeeType = "Intern" };
        users[12] = users[12] with { Mail = users[11].Mail };
    }

    public IReadOnlyList<DirectoryUser> All => users;

    public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string? term, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = term?.Trim() ?? "";
        IReadOnlyList<DirectoryUser> result = users
            .Where(user => text.Length == 0 || new[] { user.GivenName, user.Surname, $"{user.GivenName} {user.Surname}",
                user.SamAccountName, user.Mail }.Any(value => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true))
            .OrderBy(user => user.Surname, StringComparer.Ordinal).ThenBy(user => user.GivenName, StringComparer.Ordinal)
            .ThenBy(user => user.ObjectGuid)
            .Take(limit).ToArray();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<DirectoryUser>> GetAsync(IReadOnlyCollection<Guid> objectGuids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DirectoryUser> result = users.Where(user => objectGuids.Contains(user.ObjectGuid)).ToArray();
        return Task.FromResult(result);
    }

    private static Guid NextGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }
}
