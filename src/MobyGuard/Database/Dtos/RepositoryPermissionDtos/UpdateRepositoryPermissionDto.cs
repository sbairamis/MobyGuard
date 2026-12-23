namespace MobyGuard.Database.Dtos.RepositoryPermissionDtos;

public class UpdateRepositoryPermissionDto
{
    public string? RepositoryPattern { get; set; }

    public List<string>? RepositoryPatterns { get; set; }

    public bool CanPull { get; set; }

    public bool CanPush { get; set; }

    public bool CanDelete { get; set; }
}
