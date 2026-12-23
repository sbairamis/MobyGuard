using System.Text.Json.Serialization;

namespace MobyGuard.Database.Models;

public class User
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;

    /// <summary>The password hash, with its salt and parameters; see <see cref="Helpers.PasswordHash"/>.</summary>
    [JsonIgnore]
    public string Password { get; set; } = string.Empty;
    public DateTime LastLogin { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>Optional note on who or what the account is for, such as "CI deployer for team-a".</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>The salt of a hash from before the PHC format. Emptied when the hash is converted at the next start.</summary>
    [JsonIgnore]
    public string Salt { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public int UserTypeId { get; set; }
    public UserType? UserType { get; set; }
}
