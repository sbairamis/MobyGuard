namespace MobyGuard.Database.Dtos.RepositoryPermissionDtos;

public class AddRepositoryPermissionDto
{
    public int? UserId { get; set; }

    public string? UsernamePattern { get; set; }

    public string? RepositoryPattern { get; set; }

    public List<string>? RepositoryPatterns { get; set; }

    public bool CanPull { get; set; }

    public bool CanPush { get; set; }

    public bool CanDelete { get; set; }
}
