using MobyGuard.Database.Models;
using MobyGuard.Helpers;

namespace MobyGuard.Tests;

public class RetentionRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<RetentionImage> Images(List<string> protectedPatterns, params (string Tag, string Digest, DateTime? CreatedAt)[] tags)
        => RetentionRules.GroupIntoImages(tags.Select(t => (t.Tag, t.Digest, t.CreatedAt, NoReferences)), protectedPatterns);

    private static readonly IReadOnlyCollection<string> NoReferences = [];

    [Fact]
    public void Decide_KeepsProtectedImagesWithAllTheirTags_AndTheNewestN_AndExpiresTheRest()
    {
        var policy = new RetentionPolicy { KeepLastCount = 1 };
        var images = Images(
            ["prod*"],
            ("prod-1", "sha256:a", Now.AddDays(-30)),
            ("v1", "sha256:a", Now.AddDays(-30)),
            ("v3", "sha256:c", Now.AddDays(-1)),
            ("v2", "sha256:b", Now.AddDays(-10)));

        var verdicts = RetentionRules.Decide(policy, images, Now);

        Assert.Collection(
            verdicts,
            v => Assert.Equal((RetentionOutcome.Protected, "prod-1", "Protected by pattern 'prod*'"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal((RetentionOutcome.SharedWithProtected, "v1"), (v.Outcome, v.Tag)),
            v => Assert.Equal((RetentionOutcome.Kept, "v3", "Among the newest 1 image(s)"), (v.Outcome, v.Tag, v.Reason)),
            v =>
            {
                Assert.Equal(RetentionOutcome.Expired, v.Outcome);
                Assert.Null(v.Tag);
                Assert.Equal("sha256:b", v.Image.Digest);
            });
    }

    [Fact]
    public void Decide_NeverExpiresImagesWithoutARealCreationDate()
    {
        var policy = new RetentionPolicy { KeepLastCount = 0, MaxAgeDays = 1 };
        var images = Images(
            [],
            ("reproducible", "sha256:a", new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            ("undated", "sha256:b", null));

        var verdicts = RetentionRules.Decide(policy, images, Now);

        Assert.All(verdicts, v => Assert.Equal(RetentionOutcome.Kept, v.Outcome));
        Assert.Contains(verdicts, v => v.Tag == "reproducible" && v.Reason.StartsWith("Placeholder creation date 1980-01-01"));
        Assert.Contains(verdicts, v => v.Tag == "undated" && v.Reason == "Image has no creation date; never deleted automatically");
    }

    [Theory]
    [InlineData("1.0", true)]    // the multi-platform tag is protected
    [InlineData("other", false)] // the multi-platform tag expires as well
    public void Decide_KeepsAPlatformImage_OnlyWhileAMultiPlatformImageUsingItIsKept(string protectedPattern, bool kept)
    {
        var policy = new RetentionPolicy { MaxAgeDays = 7 };
        var old = Now.AddDays(-30);
        var images = RetentionRules.GroupIntoImages(
            [
                ("1.0", "sha256:index", old, ["sha256:AMD64", "sha256:arm64"]),
                ("1.0-amd64", "sha256:amd64", old, NoReferences),
                ("unrelated", "sha256:other", old, NoReferences)
            ],
            [protectedPattern]);

        var verdicts = RetentionRules.Decide(policy, images, Now);

        var platform = Assert.Single(verdicts, v => v.Image.Digest == "sha256:amd64");
        Assert.Equal(kept ? RetentionOutcome.PartOfKeptImage : RetentionOutcome.Expired, platform.Outcome);
        Assert.Equal(RetentionOutcome.Expired, Assert.Single(verdicts, v => v.Image.Digest == "sha256:other").Outcome);
        if (kept)
        {
            Assert.Equal(("1.0-amd64", "Part of multi-platform tag '1.0', which is kept"), (platform.Tag, platform.Reason));
        }
    }

    [Fact]
    public void Decide_KeepsPlatformImagesOfAnImageKeptForItsUnknownAge()
    {
        var policy = new RetentionPolicy { MaxAgeDays = 7 };
        var images = RetentionRules.GroupIntoImages(
            [
                ("undated", "sha256:index", null, ["sha256:amd64"]),
                ("old", "sha256:amd64", Now.AddDays(-30), NoReferences)
            ],
            []);

        Assert.DoesNotContain(RetentionRules.Decide(policy, images, Now), v => v.Outcome == RetentionOutcome.Expired);
    }

    [Fact]
    public void Decide_WithATagFilter_GivesTheNewestPlacesOnlyToImagesWithACountedTag()
    {
        // Releases are v tags. A newer release candidate or branch build must not push a release out of the newest 2.
        var policy = new RetentionPolicy { KeepLastCount = 2, CountedTagPatterns = "v*", UncountedTagPatterns = "*.rc.*" };
        var images = Images(
            [],
            ("v1.3.0.rc.1", "sha256:a", Now.AddDays(-1)),
            ("main", "sha256:b", Now.AddDays(-2)),
            ("v1.2.0", "sha256:c", Now.AddDays(-5)),
            ("v1.1.0.1", "sha256:d", Now.AddDays(-10)),
            ("v1.1.0", "sha256:e", Now.AddDays(-20)));

        var verdicts = RetentionRules.Decide(policy, images, Now);

        Assert.Collection(
            verdicts,
            v => Assert.Equal((RetentionOutcome.Expired, "sha256:a", "Not counted toward the newest 2 (tag matches '*.rc.*')"), (v.Outcome, v.Image.Digest, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Expired, "sha256:b", "Not counted toward the newest 2 (no tag matches 'v*')"), (v.Outcome, v.Image.Digest, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Kept, "v1.2.0", "Among the newest 2 counted image(s)"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Kept, "v1.1.0.1", "Among the newest 2 counted image(s)"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Expired, "sha256:e", "Beyond the newest 2 counted image(s)"), (v.Outcome, v.Image.Digest, v.Reason)));
    }

    [Fact]
    public void Decide_CountsAnImage_WhenAnyOfItsTagsCounts()
    {
        // v1.2.0 was released by tagging the second release candidate's image, so the two tags are one image.
        var policy = new RetentionPolicy { KeepLastCount = 1, CountedTagPatterns = "v*", UncountedTagPatterns = "*.rc.*" };
        var images = Images(
            [],
            ("v1.3.0.rc.1", "sha256:a", Now.AddDays(-1)),
            ("v1.2.0.rc.2", "sha256:b", Now.AddDays(-5)),
            ("v1.2.0", "sha256:b", Now.AddDays(-5)),
            ("v1.1.0", "sha256:c", Now.AddDays(-9)));

        var verdicts = RetentionRules.Decide(policy, images, Now);

        Assert.Equal(["v1.2.0", "v1.2.0.rc.2"], verdicts.Where(v => v.Outcome == RetentionOutcome.Kept).Select(v => v.Tag));
        Assert.Equal(["sha256:a", "sha256:c"], verdicts.Where(v => v.Outcome == RetentionOutcome.Expired).Select(v => v.Image.Digest));
    }

    [Fact]
    public void Decide_WithATagFilterAndMaxAge_KeepsRecentImages_CountedOrNot()
    {
        var policy = new RetentionPolicy { KeepLastCount = 1, CountedTagPatterns = "v*", UncountedTagPatterns = "*.rc.*", MaxAgeDays = 7 };
        var images = Images(
            [],
            ("v1.3.0.rc.2", "sha256:a", Now.AddDays(-2)),
            ("v1.2.0", "sha256:b", Now.AddDays(-4)),
            ("v1.1.0", "sha256:c", Now.AddDays(-6)),
            ("v1.1.0.rc.1", "sha256:d", Now.AddDays(-30)),
            ("v1.0.0", "sha256:e", Now.AddDays(-40)));

        var verdicts = RetentionRules.Decide(policy, images, Now);

        Assert.Collection(
            verdicts,
            v => Assert.Equal((RetentionOutcome.Kept, "v1.3.0.rc.2", "Not older than 7 day(s)"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Kept, "v1.2.0", "Among the newest 1 counted image(s)"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal((RetentionOutcome.Kept, "v1.1.0", "Not older than 7 day(s)"), (v.Outcome, v.Tag, v.Reason)),
            v => Assert.Equal(
                (RetentionOutcome.Expired, "sha256:d", "Not counted toward the newest 1 (tag matches '*.rc.*') and older than 7 day(s)"),
                (v.Outcome, v.Image.Digest, v.Reason)),
            v => Assert.Equal(
                (RetentionOutcome.Expired, "sha256:e", "Beyond the newest 1 counted image(s) and older than 7 day(s)"),
                (v.Outcome, v.Image.Digest, v.Reason)));
    }

    [Theory]
    [InlineData("v*", "*.rc.*", "v1.4.2", true)]
    [InlineData("v*", "*.rc.*", "v1.4.2.1", true)]
    [InlineData("v*", "*.rc.*", "v1.4.2.rc.1", false)]
    [InlineData("v*", "*.rc.*", "V1.4.2", true)] // like protected tags, patterns ignore case
    [InlineData("v*", "", "main", false)]
    [InlineData("", "*.rc.*", "main", true)] // with only tags not to count, every other tag counts
    [InlineData("v* release-*", "", "release-7", true)]
    public void TagCounting_CountsATag_ThatMatchesACountedPatternAndNoUncountedOne(string counted, string uncounted, string tag, bool expected)
    {
        var counting = TagCounting.Of(new RetentionPolicy { CountedTagPatterns = counted, UncountedTagPatterns = uncounted });

        Assert.Equal(expected, counting.Counts(tag));
    }

    [Fact]
    public void GroupIntoImages_TreatsTagsOfOneDigestAsOneImage_WithTagsInOrdinalOrder()
    {
        var images = Images([], ("b", "sha256:A", Now), ("a", "sha256:a", Now), ("c", "sha256:z", Now));

        Assert.Equal(2, images.Count);
        Assert.Equal(["a", "b"], images[0].Tags.Select(t => t.Tag));
    }
}
