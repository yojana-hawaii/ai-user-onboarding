using DaHub.Infrastructure.Directory;
using Xunit;

namespace DaHub.Tests.Unit;

public sealed class MockDirectoryReaderTests
{
    [Fact]
    public void SameSeedGeneratesTheSameSyntheticUsers()
    {
        var first = new MockDirectoryReader();
        Assert.Equal(first.All, new MockDirectoryReader().All);
        Assert.NotEqual(first.All, new MockDirectoryReader(seed: 7).All);
        Assert.Equal(MockDirectoryReader.DefaultCount, first.All.Count);
        Assert.Equal(first.All.Count, first.All.Select(x => x.ObjectGuid).Distinct().Count());
        Assert.Equal(first.All.Count, first.All.Select(x => x.SamAccountName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(first.All.Where(x => x.Mail is not null), x => Assert.EndsWith("@example.test", x.Mail, StringComparison.Ordinal));
        Assert.All(first.All, x => Assert.Matches("^[a-z0-9-]+$", x.SamAccountName));
    }

    [Theory]
    [InlineData(MockDirectoryReader.DefaultSeed)]
    [InlineData(1)]
    [InlineData(99)]
    public void EverySeedIncludesEachReviewCase(int seed)
    {
        var users = new MockDirectoryReader(seed).All;
        Assert.Null(users[3].EntraObjectId);
        Assert.False(users[5].Enabled);
        Assert.Null(users[7].Mail);
        Assert.Equal("Intern", users[9].EmployeeType);
        Assert.Equal(users[11].Mail, users[12].Mail);
        Assert.Equal(users.Count - 1, users.Count(x => x.Enabled));
        Assert.Contains(users, x => x.Enabled && x.Mail is not null && x.EntraObjectId is not null
            && x.EmployeeType is "FT" or "PT" or "Contractor" or "Volunteer" or "Student" or "Temporary");
    }

    [Fact]
    public async Task SearchAndGetReadTheGeneratedDirectory()
    {
        var reader = new MockDirectoryReader();
        var all = await reader.SearchAsync(null, 100, CancellationToken.None);
        Assert.Equal(reader.All.Count, all.Count);
        Assert.Equal(all.OrderBy(x => x.Surname, StringComparer.Ordinal).ThenBy(x => x.GivenName, StringComparer.Ordinal)
            .ThenBy(x => x.ObjectGuid), all);
        Assert.Equal(5, (await reader.SearchAsync("  ", 5, CancellationToken.None)).Count);

        var target = reader.All[20];
        Assert.Contains(target, await reader.SearchAsync(target.SamAccountName!.ToUpperInvariant(), 100, CancellationToken.None));
        Assert.Contains(target, await reader.SearchAsync($"{target.GivenName} {target.Surname}", 100, CancellationToken.None));
        Assert.Empty(await reader.SearchAsync("no-such-person", 100, CancellationToken.None));

        var found = await reader.GetAsync([target.ObjectGuid, Guid.NewGuid()], CancellationToken.None);
        Assert.Equal([target], found);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.SearchAsync(null, 1, new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.GetAsync([], new CancellationToken(true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MockDirectoryReader(count: 12));
    }
}
