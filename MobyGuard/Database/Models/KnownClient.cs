namespace MobyGuard.Database.Models;

/// <summary>
/// A browser or network from which an account signed in. Somebody who guesses the account's password elsewhere does not
/// lock it out; see <see cref="Auth.KnownClientService"/>.
/// </summary>
public class KnownClient
{
    public int UserId { get; set; }
    public User? User { get; set; }

    /// <summary>"device:" and the hash of the browser's cookie, or "network:" and an address range.</summary>
    public string Client { get; set; } = string.Empty;
    public DateTime LastSignInAt { get; set; }
}
