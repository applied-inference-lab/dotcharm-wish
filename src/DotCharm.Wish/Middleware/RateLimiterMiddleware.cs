using System.Net;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish.Middleware;

/// <summary>
/// Exception thrown when a client exceeds the configured connection rate limit.
/// </summary>
public sealed class RateLimitExceededException()
    : Exception("rate limit exceeded, please try again later");

/// <summary>
/// Determines whether an incoming SSH session is allowed to proceed.
/// </summary>
public interface IRateLimiter
{
    bool TryAllow(ISshSession session, out string? errorMessage);
}

/// <summary>
/// Connection rate-limiting middleware.
/// </summary>
public static class RateLimiterMiddleware
{
    public static WishMiddleware Middleware(IRateLimiter limiter) =>
        next => async session =>
        {
            if (!limiter.TryAllow(session, out var error))
            {
                await Wish.FatalAsync(session, error ?? "rate limit exceeded, please try again later").ConfigureAwait(false);
                return;
            }

            await next(session).ConfigureAwait(false);
        };

    /// <summary>
    /// Creates an LRU-backed per-IP token bucket rate limiter matching Go's <c>ratelimiter.NewRateLimiter</c>.
    /// </summary>
    public static IRateLimiter NewRateLimiter(double permitsPerSecond, int burst, int maxEntries) =>
        new TokenBucketRateLimiter(permitsPerSecond, burst, maxEntries);
}

/// <summary>
/// Per-IP token bucket rate limiter with bounded LRU eviction.
/// </summary>
public sealed class TokenBucketRateLimiter : IRateLimiter
{
    private readonly double _rate;
    private readonly int _burst;
    private readonly int _maxEntries;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, Bucket Bucket)>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, Bucket Bucket)> _lru = [];

    public TokenBucketRateLimiter(double permitsPerSecond, int burst, int maxEntries, TimeProvider? timeProvider = null)
    {
        _rate = Math.Max(0, permitsPerSecond);
        _burst = Math.Max(1, burst);
        _maxEntries = Math.Max(1, maxEntries);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryAllow(ISshSession session, out string? errorMessage)
    {
        var key = session.RemoteEndPoint is IPEndPoint ip
            ? ip.Address.ToString()
            : session.RemoteEndPoint.ToString() ?? "unknown";

        long nowTicks = _timeProvider.GetTimestamp();
        double freq = _timeProvider.TimestampFrequency;

        lock (_lock)
        {
            Bucket bucket;
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                bucket = node.Value.Bucket;
            }
            else
            {
                if (_map.Count >= _maxEntries && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                bucket = new Bucket(_burst, nowTicks);
                var newNode = new LinkedListNode<(string, Bucket)>((key, bucket));
                _lru.AddFirst(newNode);
                _map[key] = newNode;
            }

            if (bucket.TryConsume(_rate, _burst, nowTicks, freq))
            {
                errorMessage = null;
                return true;
            }

            errorMessage = "rate limit exceeded, please try again later";
            return false;
        }
    }

    private sealed class Bucket(double tokens, long lastTicks)
    {
        public double Tokens { get; private set; } = tokens;
        public long LastTicks { get; private set; } = lastTicks;

        public bool TryConsume(double rate, int burst, long nowTicks, double freq)
        {
            double elapsedSeconds = Math.Max(0, (nowTicks - LastTicks) / freq);
            Tokens = Math.Min(burst, Tokens + elapsedSeconds * rate);
            LastTicks = nowTicks;

            if (Tokens >= 1.0)
            {
                Tokens -= 1.0;
                return true;
            }

            return false;
        }
    }
}
