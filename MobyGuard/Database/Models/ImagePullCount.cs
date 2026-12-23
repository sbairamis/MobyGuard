namespace MobyGuard.Database.Models;

/// <summary>
/// How many times an image was pulled, per repository and the reference it was pulled by: a tag, or a digest for
/// pulls by digest. Counted from the registry's notifications; see <c>RegistryEventRepository.PullCounting</c>.
/// </summary>
public class ImagePullCount
{
    public int Id { get; set; }
    public string Repository { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;

    /// <summary>
    /// The image <see cref="PullCount"/> counts. A tag can point to another image after each push: the count then
    /// starts again for the new one. Empty for counts made before images were told apart.
    /// </summary>
    public string Digest { get; set; } = string.Empty;

    /// <summary>Pulls of the image <see cref="Digest"/> names, by <see cref="Reference"/>.</summary>
    public long PullCount { get; set; }

    /// <summary>Pulls of the images the tag pointed to before. Part of the repository's total, not the tag's.</summary>
    public long EarlierImagesPullCount { get; set; }

    public DateTime LastPulledAt { get; set; }
}
