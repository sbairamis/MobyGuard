using MobyGuard.Database.Models;
using MobyGuard.Helpers;

namespace Tests;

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
    public void GroupIntoImages_TreatsTagsOfOneDigestAsOneImage_WithTagsInOrdinalOrder()
    {
        var images = Images([], ("b", "sha256:A", Now), ("a", "sha256:a", Now), ("c", "sha256:z", Now));

        Assert.Equal(2, images.Count);
        Assert.Equal(["a", "b"], images[0].Tags.Select(t => t.Tag));
    }
}
