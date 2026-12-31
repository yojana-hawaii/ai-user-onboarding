using DaHub.Core.Employees;
using Xunit;

namespace DaHub.Tests.Unit;

public sealed class UsernameGeneratorTests
{
    [Theory]
    [InlineData("John", "Doe", "", "jdoe")]
    [InlineData("John", "Doe", "jdoe", "jodoe")]
    [InlineData("John", "Doe", "jdoe,jodoe,johdoe", "johndoe")]
    [InlineData("John", "Doe", "jdoe,jodoe,johdoe,johndoe", "jdoe2")]
    [InlineData("John", "Doe", "jdoe,jodoe,johdoe,johndoe,jdoe2", "jdoe3")]
    [InlineData("J", "Lee-Smith", "", "jlee-smith")]
    [InlineData("J", "Lee-Smith", "jlee-smith", "jlee-smith2")]
    [InlineData("Léa", "D’Ávila", "", "ldavila")]
    public async Task ResolvesCandidatesInOrder(string first, string last, string taken, string expected)
    {
        var existing = taken.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(expected, await Resolve(first, last, existing.Contains));
    }

    [Theory]
    [InlineData("José", "jose")]
    [InlineData(" Mary-Jane ", "mary-jane")]
    [InlineData("O'Brien", "obrien")]
    [InlineData("-Anne-", "anne")]
    [InlineData("Ngô", "ngo")]
    [InlineData("Øyvind", "yvind")]
    [InlineData("李", "")]
    [InlineData("---", "")]
    public void NormalizesToLowercaseAscii(string name, string expected) =>
        Assert.Equal(expected, UsernameGenerator.Normalize(name));

    [Fact]
    public async Task LongNamesKeepBothPartsAndSuffixWithinTheLimit()
    {
        var checkedNames = new List<string>();
        var result = await Resolve(new string('a', 40), new string('b', 40), name =>
        {
            checkedNames.Add(name);
            return !char.IsAsciiDigit(name[^1]);
        });

        Assert.Equal("a" + new string('b', 18) + "2", result);
        Assert.Equal(19, checkedNames.Count - 1);
        Assert.All(checkedNames, name =>
        {
            Assert.InRange(name.Length, 2, UsernameGenerator.MaxLength);
            Assert.Contains('b', name);
        });
    }

    [Fact]
    public async Task TruncatedSurnamesDoNotEndWithAHyphen()
    {
        var checkedNames = new List<string>();
        await Resolve("Abcdefghijklmnop", "Xyz-Abc", name => { checkedNames.Add(name); return true; });

        Assert.Contains("abcdefghijklmnopxyz", checkedNames);
        Assert.DoesNotContain(checkedNames, name => name.EndsWith('-') || name.Contains("-2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("J", 1000)]
    [InlineData("John", 1003)]
    public async Task ExhaustionWhenAllVariantsAreTakenIsBounded(string first, int expectedChecks)
    {
        var checks = 0;
        var result = await Resolve(first, "Doe", _ => { checks++; return true; });

        Assert.Null(result);
        Assert.Equal(expectedChecks, checks);
    }

    [Fact]
    public async Task RejectsEmptyNamesAndHonorsCancellation()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            UsernameGenerator.FindAvailableAsync("", "doe", (_, _) => Task.FromResult(false), CancellationToken.None));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            UsernameGenerator.FindAvailableAsync("j", "doe", (_, _) => Task.FromResult(true), new CancellationToken(true)));
    }

    private static Task<string?> Resolve(string first, string last, Func<string, bool> isTaken) =>
        UsernameGenerator.FindAvailableAsync(UsernameGenerator.Normalize(first), UsernameGenerator.Normalize(last),
            (name, _) => Task.FromResult(isTaken(name)), CancellationToken.None);
}
