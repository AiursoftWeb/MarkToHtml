namespace Aiursoft.MarkToHtml.Services.Agent;

public sealed record AgentRateLimitResult(bool Allowed, TimeSpan? RetryAfter = null);

/// <summary>
/// Process-local sliding-window rate limiter for authenticated AI workspace assistant messages.
/// Authenticated users may send up to 20 messages per 15 minutes.
/// </summary>
public sealed class AgentRequestLimiter(TimeProvider? timeProvider = null)
{
    public const int AuthenticatedRateLimit = 20;
    public static readonly TimeSpan AuthenticatedWindow = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _userStarts = new(StringComparer.Ordinal);

    public AgentRateLimitResult TryAcquire(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            Prune(now);

            if (_userStarts.TryGetValue(userId, out var starts) &&
                starts.Count >= AuthenticatedRateLimit)
            {
                return new AgentRateLimitResult(
                    Allowed: false,
                    RetryAfter: ComputeRetryAfter(now, starts.Peek(), AuthenticatedWindow));
            }

            if (starts is null)
            {
                starts = new Queue<DateTimeOffset>();
                _userStarts[userId] = starts;
            }

            starts.Enqueue(now);
            return new AgentRateLimitResult(Allowed: true);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _userStarts.ToArray())
        {
            while (pair.Value.TryPeek(out var started) && now - started >= AuthenticatedWindow)
            {
                pair.Value.Dequeue();
            }

            if (pair.Value.Count == 0)
            {
                _userStarts.Remove(pair.Key);
            }
        }
    }

    private static TimeSpan ComputeRetryAfter(DateTimeOffset now, DateTimeOffset oldestStart, TimeSpan window)
    {
        var remaining = window - (now - oldestStart);
        return remaining > TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1);
    }
}
