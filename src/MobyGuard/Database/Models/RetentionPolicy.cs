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

    /// <summary>
    /// Which tags Keep Last counts: a tag counts when it matches one of these patterns (every tag does when there
    /// are none) and none of <see cref="UncountedTagPatterns"/>. An image takes one of the newest places only when
    /// one of its tags counts; the others are judged by Max Age alone, or deleted when there is no Max Age.
    /// </summary>
    [MaxLength(500)]
    public string CountedTagPatterns { get; set; } = string.Empty;

    /// <summary>Tags Keep Last never counts, such as release candidates. See <see cref="CountedTagPatterns"/>.</summary>
    [MaxLength(500)]
    public string UncountedTagPatterns { get; set; } = string.Empty;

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
