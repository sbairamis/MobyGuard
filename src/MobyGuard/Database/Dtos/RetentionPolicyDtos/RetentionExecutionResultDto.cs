namespace MobyGuard.Database.Dtos.RetentionPolicyDtos;

public class RetentionExecutionResultDto
{
    public int PolicyId { get; set; }
    public string PolicyName { get; set; } = string.Empty;
    public bool DryRun { get; set; }
    public int MatchedRepositoriesCount { get; set; }
    public int EvaluatedTagsCount { get; set; }
    public int ProtectedTagsCount { get; set; }
    public int DeletedDigestsCount { get; set; }
    public int DeletedTagsCount { get; set; }
    public int SkippedSharedDigestTagsCount { get; set; }

    /// <summary>Repositories left untouched because the registry could not be read completely.</summary>
    public int SkippedRepositoriesCount { get; set; }

    /// <summary>Deletions the registry rejected or failed to perform.</summary>
    public int FailedDeletionsCount { get; set; }
    public List<RetentionTagActionDto> Items { get; set; } = [];
}

public class RetentionTagActionDto
{
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public DateTime? CreatedAt { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A retention run started from the dashboard. <see cref="Result"/> is set once it has completed.</summary>
public class RetentionRunDto
{
    public string RunId { get; set; } = string.Empty;
    public int PolicyId { get; set; }
    public string PolicyName { get; set; } = string.Empty;
    public bool DryRun { get; set; }

    /// <summary>Running, Completed or Failed.</summary>
    public string Status { get; set; } = string.Empty;
    public string StartedBy { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int RepositoriesTotal { get; set; }
    public int RepositoriesProcessed { get; set; }

    /// <summary>Error code when <see cref="Status"/> is Failed, such as _registryUpstreamError.</summary>
    public string? Error { get; set; }
    public RetentionExecutionResultDto? Result { get; set; }
}
