using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MobyGuard.Tests;

/// <summary>
/// Makes database queries against one table fail on demand, to exercise the handling of unexpected errors.
/// It does nothing until <see cref="FailQueriesOn"/> is called.
/// </summary>
public sealed class DatabaseFaultInterceptor : DbCommandInterceptor
{
    private volatile string? _failingTable;

    public IDisposable FailQueriesOn(string table)
    {
        _failingTable = table;
        return new Reset(this);
    }

    public void Clear() => _failingTable = null;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfFailing(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        ThrowIfFailing(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    private void ThrowIfFailing(DbCommand command)
    {
        if (_failingTable is { } table && command.CommandText.Contains($"\"{table}\"", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Simulated database failure on {table}.");
        }
    }

    private sealed class Reset(DatabaseFaultInterceptor owner) : IDisposable
    {
        public void Dispose() => owner.Clear();
    }
}
