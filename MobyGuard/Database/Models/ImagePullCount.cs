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
    public long PullCount { get; set; }
    public DateTime LastPulledAt { get; set; }
}
