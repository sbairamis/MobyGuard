namespace MobyGuard.Database.Models;

/// <summary>
/// A repository an account pinned to the top of its repository list in the dashboard. Only the account itself sees
/// its pins, and only for repositories it may still pull.
/// </summary>
public class PinnedRepository
{
    public int UserId { get; set; }
    public User? User { get; set; }
    public string Repository { get; set; } = string.Empty;
}
