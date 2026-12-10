using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MobyGuard.Database.Models;

public class RetentionPolicy
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    [Required]
    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [MaxLength(255)]
    public string RepositoryPattern { get; set; } = "*";

    public int? KeepLastCount { get; set; }

    public int? MaxAgeDays { get; set; }

    [MaxLength(500)]
    public string ProtectedTagPatterns { get; set; } = "latest";

    public bool IsEnabled { get; set; } = true;

    public int? RunIntervalHours { get; set; }

    public DateTime? LastRunAt { get; set; }

    /// <summary>
    /// When the scheduler runs this policy next; null when it is disabled or manual-only. Set one interval ahead
    /// on creation, on enabling or rescheduling, and after every live run, so a new policy never deletes before
    /// the time the UI shows.
    /// </summary>
    public DateTime? NextRunAt { get; set; }

    public int LastDeletedTagsCount { get; set; }

    [Required]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [Required]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
