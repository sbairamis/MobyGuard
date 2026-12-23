using MobyGuard.Auth;
using MobyGuard.Database.Models;
using MobyGuard.Helpers;

namespace MobyGuard.Tests;

public class RepositoryPatternsTests
{
    [Theory]
    [InlineData("*", "team-b/api", true)]
    [InlineData("team-a/*", "team-a/api", true)]
    [InlineData("team-a/*", "team-a/tools/builder", true)]
    [InlineData("team-a/*", "team-a", false)]
    [InlineData("team-a/*", "team-b/api", false)]
    [InlineData("team-a/api", "team-a/api", true)]
    [InlineData("team-a/api", "team-a/api-v2", false)]
    [InlineData("team-a/*,shared/base", "shared/base", true)]
    [InlineData("TEAM-A/*", "team-a/api", true)]
    public void PatternMatchesRepository_FollowsTheDocumentedRules(string patterns, string repository, bool expected)
        => Assert.Equal(expected, RepositoryPatterns.PatternMatchesRepository(patterns, repository));

    [Theory]
    [InlineData("team-*/app")]
    [InlineData("*-prod")]
    [InlineData("team-a/*/x")]
    public void IsValidPattern_RejectsWildcardsAnywhereButTheEnd(string pattern)
        => Assert.False(RepositoryPatterns.IsValidPattern(pattern));

    [Theory]
    [InlineData("rpi-*", "rpi-kiosk-01", true)]
    [InlineData("rpi-*", "RPI-lab", true)]
    [InlineData("rpi-*", "kiosk-rpi", false)]
    [InlineData("ci-deployer", "CI-Deployer", true)]
    [InlineData("ci-deployer", "ci-deployer2", false)]
    public void MatchesUsernamePattern_IsAnExactNameOrAPrefix(string pattern, string username, bool expected)
        => Assert.Equal(expected, RepositoryPatterns.MatchesUsernamePattern(pattern, username));

    [Fact]
    public void RepositoryAccess_CombinesEveryMatchingPermission_AndIgnoresTheRest()
    {
        RepositoryPermission[] permissions =
        [
            new() { RepositoryPattern = "team-a/*", CanPull = true, CanPush = true },
            new() { RepositoryPattern = "team-a/api", CanDelete = true },
            new() { RepositoryPattern = "team-b/*", CanPull = true, CanPush = true, CanDelete = true },
        ];

        Assert.Equal(new RepositoryAccess(true, true, true), RepositoryAccess.For("team-a/api", permissions));
        Assert.Equal(new RepositoryAccess(true, true, false), RepositoryAccess.For("team-a/web", permissions));
        Assert.Equal(new RepositoryAccess(false, false, false), RepositoryAccess.For("team-c/x", permissions));
    }
}
