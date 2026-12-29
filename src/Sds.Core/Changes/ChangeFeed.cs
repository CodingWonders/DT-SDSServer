namespace Sds.Core.Changes;

/// <summary>What changed since the token a client sent.</summary>
/// <param name="Token">To send with the next request.</param>
/// <param name="All">True when the server cannot tell (first request, or the server was restarted): anything may have changed.</param>
/// <param name="Changed">The topics that changed, see <see cref="ChangeTopics"/>.</param>
public sealed record ChangeSet(string Token, bool All, IReadOnlyList<string> Changed);

/// <summary>
/// Remembers when each kind of data last changed, so that clients can wait for changes instead
/// of reading their lists again and again. Nothing runs while nothing changes: a waiting
/// client only holds a pending task. Filled by <see cref="ChangeInterceptor"/>.
/// </summary>
public sealed class ChangeFeed
{
    /// <summary>Changes that come in quick succession are answered together.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(200);

    private readonly Lock _lock = new();

    // Tells the tokens of this run of the server from those of an earlier one.
    private readonly string _run = Guid.NewGuid().ToString("N")[..12];
    private readonly Dictionary<string, long> _topics = [];
    private long _version;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Notes that topics changed and wakes the clients that wait.</summary>
    public void Publish(IEnumerable<string> topics)
    {
        TaskCompletionSource waiting;
        lock (_lock)
        {
            var version = _version + 1;
            foreach (var topic in topics)
            {
                _topics[topic] = version;
                _version = version;
            }

            if (_version != version)
            {
                return;
            }

            waiting = _next;
            _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        waiting.SetResult();
    }

    /// <summary>
    /// Returns what changed since <paramref name="since"/>, waiting up to <paramref name="wait"/>
    /// for a change when there is none yet. An unknown token is answered at once.
    /// </summary>
    public async Task<ChangeSet> WaitAsync(string? since, TimeSpan wait, CancellationToken ct)
    {
        var (changes, next) = Read(since);
        if (changes.All)
        {
            return changes;
        }

        if (changes.Changed.Count == 0)
        {
            try
            {
                await next.WaitAsync(wait, ct);
            }
            catch (TimeoutException)
            {
                return changes;
            }
        }

        await Task.Delay(Settle, ct);
        return Read(since).Changes;
    }

    private (ChangeSet Changes, Task Next) Read(string? since)
    {
        lock (_lock)
        {
            var token = $"{_run}-{_version}";
            var known = since is not null
                && since.StartsWith(_run + "-", StringComparison.Ordinal)
                && long.TryParse(since.AsSpan(_run.Length + 1), out var version)
                    ? version
                    : -1;
            return known < 0
                ? (new ChangeSet(token, true, []), _next.Task)
                : (new ChangeSet(token, false, [.. _topics.Where(t => t.Value > known).Select(t => t.Key).Order(StringComparer.Ordinal)]), _next.Task);
        }
    }
}
