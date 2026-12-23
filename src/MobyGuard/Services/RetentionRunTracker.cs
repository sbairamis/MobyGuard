using System.Collections.Concurrent;
using MobyGuard.Database.Dtos.RetentionPolicyDtos;

namespace MobyGuard.Services;

/// <summary>
/// Remembers retention runs started from the dashboard, which now run in the background instead of inside the HTTP
/// request. A run on a large registry used to outlast reverse-proxy timeouts: the browser showed an error while the
/// server went on deleting. Runs are kept in memory for an hour after they finish; the audit log keeps the record.
/// </summary>
public sealed class RetentionRunTracker(TimeProvider timeProvider)
{
    internal static readonly TimeSpan FinishedRunRetention = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, RetentionRun> _runs = new(StringComparer.Ordinal);

    public RetentionRun Start(int policyId, string policyName, bool dryRun, string startedBy)
    {
        Prune();
        var run = new RetentionRun(policyId, policyName, dryRun, startedBy, timeProvider);
        _runs[run.Id] = run;
        return run;
    }

    public RetentionRun? Get(string runId)
    {
        Prune();
        return _runs.TryGetValue(runId, out var run) ? run : null;
    }

    public List<RetentionRunDto> List()
    {
        Prune();
        return _runs.Values
            .Select(run => run.ToDto())
            .OrderByDescending(run => run.StartedAt)
            .ToList();
    }

    private void Prune()
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime - FinishedRunRetention;
        foreach (var (id, run) in _runs)
        {
            if (run.FinishedAt is { } finishedAt && finishedAt < cutoff)
            {
                _runs.TryRemove(id, out _);
            }
        }
    }
}

public sealed class RetentionRun(int policyId, string policyName, bool dryRun, string startedBy, TimeProvider timeProvider)
{
    public const string StatusRunning = "Running";
    public const string StatusCompleted = "Completed";
    public const string StatusFailed = "Failed";

    private readonly Lock _lock = new();
    private string _status = StatusRunning;
    private int _repositoriesTotal;
    private int _repositoriesProcessed;
    private DateTime? _finishedAt;
    private string? _error;
    private RetentionExecutionResultDto? _result;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public DateTime StartedAt { get; } = timeProvider.GetUtcNow().UtcDateTime;

    public DateTime? FinishedAt
    {
        get
        {
            lock (_lock)
            {
                return _finishedAt;
            }
        }
    }

    public void ReportProgress(int processed, int total)
    {
        lock (_lock)
        {
            _repositoriesProcessed = processed;
            _repositoriesTotal = total;
        }
    }

    public void Complete(RetentionExecutionResultDto result)
    {
        lock (_lock)
        {
            _result = result;
            _status = StatusCompleted;
            _finishedAt = timeProvider.GetUtcNow().UtcDateTime;
        }
    }

    public void Fail(string error)
    {
        lock (_lock)
        {
            _error = error;
            _status = StatusFailed;
            _finishedAt = timeProvider.GetUtcNow().UtcDateTime;
        }
    }

    public RetentionRunDto ToDto()
    {
        lock (_lock)
        {
            return new RetentionRunDto
            {
                RunId = Id,
                PolicyId = policyId,
                PolicyName = policyName,
                DryRun = dryRun,
                StartedBy = startedBy,
                StartedAt = StartedAt,
                Status = _status,
                FinishedAt = _finishedAt,
                RepositoriesTotal = _repositoriesTotal,
                RepositoriesProcessed = _repositoriesProcessed,
                Error = _error,
                Result = _result
            };
        }
    }
}
