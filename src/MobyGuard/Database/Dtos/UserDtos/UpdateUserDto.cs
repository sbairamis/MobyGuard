using System.ComponentModel.DataAnnotations;

namespace MobyGuard.Database.Dtos.UserDtos;

public class UpdateUserDto
{
    [Required]
    public string Username { get; set; } = string.Empty;

    public int UserTypeId { get; set; }

    public bool IsActive { get; set; }

    /// <summary>Optional, at most 500 characters. Null leaves it unchanged; an empty string clears it.</summary>
    public string? Description { get; set; }
}
