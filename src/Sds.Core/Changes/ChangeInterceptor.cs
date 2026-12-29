using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Sds.Core.Changes;

/// <summary>
/// Tells <see cref="ChangeFeed"/> which tables the database commands of SDS write to. It looks
/// at the commands instead of the tracked entities because bulk updates and deletes
/// (ExecuteUpdate, ExecuteDelete) never pass through SaveChanges. Writes of a transaction are
/// reported when it commits, and forgotten when it is rolled back.
/// </summary>
public sealed partial class ChangeInterceptor(ChangeFeed feed) : IDbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly ConditionalWeakTable<DbTransaction, HashSet<string>> _uncommitted = [];

    [GeneratedRegex("""\b(?:INSERT(?:\s+OR\s+\w+)?\s+INTO|UPDATE|DELETE\s+FROM)\s+"(\w+)"(?=\s|\()""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Writes();

    /// <summary>The topics of the tables a command writes to.</summary>
    internal static HashSet<string> TopicsOf(string sql)
    {
        // Nearly all commands are queries: do not search those.
        if (sql.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return [.. Writes().Matches(sql).SelectMany(m => ChangeTopics.OfTable(m.Groups[1].Value))];
    }

    private void Note(DbCommand command)
    {
        var topics = TopicsOf(command.CommandText);
        if (topics.Count == 0)
        {
            return;
        }

        if (command.Transaction is { } transaction)
        {
            var pending = _uncommitted.GetOrCreateValue(transaction);
            lock (pending)
            {
                pending.UnionWith(topics);
            }

            return;
        }

        feed.Publish(topics);
    }

    private void Committed(DbTransaction transaction)
    {
        if (_uncommitted.TryGetValue(transaction, out var topics))
        {
            _uncommitted.Remove(transaction);
            feed.Publish(topics);
        }
    }

    /// <inheritdoc />
    public int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Note(command);
        return result;
    }

    /// <inheritdoc />
    public ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Note(command);
        return ValueTask.FromResult(result);
    }

    // SaveChanges reads back generated values, so its commands run as readers. The write is
    // complete once the reader is closed.

    /// <inheritdoc />
    public InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        Note(command);
        return result;
    }

    /// <inheritdoc />
    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed(transaction);

    /// <inheritdoc />
    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Committed(transaction);
        return Task.CompletedTask;
    }
}
