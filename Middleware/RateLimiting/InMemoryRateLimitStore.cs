#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;

namespace DotnetConfigServer.Middleware.RateLimiting;

/// <summary>
/// Process-local fixed-window rate limit store. Counters live in an in-memory
/// dictionary, so this implementation only enforces the configured limit
/// per application instance - behind a load balancer with N instances the
/// effective limit is N * configured value. Use
/// <see cref="DistributedRateLimitStore"/> when running more than one instance.
/// Counters whose window expired more than one window ago are evicted by a
/// periodic sweep, so memory is bounded by the number of recently active clients
/// rather than by every key ever seen.
/// </summary>
public sealed class InMemoryRateLimitStore : IRateLimitStore
{
    private const int SweepEveryNCalls = 1024;

    private readonly ConcurrentDictionary<string, FixedWindowCounter> _counters = new();
    private long _evaluations;

    /// <summary>
    /// Registers one request attempt for <paramref name="clientKey"/> against an
    /// in-process fixed window counter.
    /// </summary>
    /// <param name="clientKey">Stable identifier for the caller.</param>
    /// <param name="limit">Maximum number of requests allowed within <paramref name="window"/>.</param>
    /// <param name="window">Duration of the fixed rate-limit window.</param>
    /// <param name="cancellationToken">Token used to cancel the operation (unused - the operation is synchronous and non-blocking).</param>
    /// <returns>A <see cref="RateLimitDecision"/> describing whether the request is allowed.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="clientKey"/> is null/empty or <paramref name="limit"/> is not positive.</exception>
    public Task<RateLimitDecision> EvaluateAsync(string clientKey, int limit, TimeSpan window, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clientKey);
        ArgumentException.ThrowIfNullOrEmpty(clientKey);
        if (limit <= 0)
            throw new ArgumentException("Limit must be a positive number.", nameof(limit));

        RateLimitDecision? decision = null;
        while (decision is null)
        {
            var counter = _counters.GetOrAdd(clientKey, _ => new FixedWindowCounter());
            decision = counter.RegisterAttempt(limit, window);

            // The sweep retired this counter after we looked it up. Remove that instance
            // (only if it is still the mapped one) so the next lookup creates a fresh counter.
            if (decision is null)
                _counters.TryRemove(new KeyValuePair<string, FixedWindowCounter>(clientKey, counter));
        }

        if (Interlocked.Increment(ref _evaluations) % SweepEveryNCalls == 0)
            Sweep(window);

        return Task.FromResult(decision.Value);
    }

    /// <summary>
    /// Removes counters whose window ended more than one <paramref name="window"/> ago.
    /// Such a counter would be reset to zero on its next use anyway, so dropping it does not
    /// change any decision. Counters that are still in use are left in place.
    /// </summary>
    private void Sweep(TimeSpan window)
    {
        var now = DateTimeOffset.UtcNow;

        foreach (var entry in _counters)
        {
            if (entry.Value.TryRetire(now, window))
                _counters.TryRemove(entry);
        }
    }

    /// <summary>
    /// Thread-safe fixed-window request counter for a single client key.
    /// </summary>
    private sealed class FixedWindowCounter
    {
        private readonly object _lock = new();
        private int _count;
        private DateTimeOffset _windowStart = DateTimeOffset.UtcNow;
        private bool _retired;

        /// <summary>
        /// Registers one attempt. Returns <c>null</c> when this counter has been retired by a sweep,
        /// in which case the caller must obtain a fresh counter and try again.
        /// </summary>
        public RateLimitDecision? RegisterAttempt(int limit, TimeSpan window)
        {
            lock (_lock)
            {
                if (_retired)
                    return null;

                var now = DateTimeOffset.UtcNow;

                if (now - _windowStart >= window)
                {
                    _windowStart = now;
                    _count = 0;
                }

                var resetsAt = _windowStart + window;

                if (_count >= limit)
                    return new RateLimitDecision(false, limit, 0, resetsAt);

                _count++;
                return new RateLimitDecision(true, limit, Math.Max(0, limit - _count), resetsAt);
            }
        }

        /// <summary>
        /// Marks the counter as retired when its window expired more than one <paramref name="window"/> before
        /// <paramref name="now"/>. Once retired, <see cref="RegisterAttempt"/> refuses to count.
        /// </summary>
        /// <returns><c>true</c> if the counter is (now) retired and may be removed from the map.</returns>
        public bool TryRetire(DateTimeOffset now, TimeSpan window)
        {
            lock (_lock)
            {
                if (!_retired && now - _windowStart > window * 2)
                    _retired = true;

                return _retired;
            }
        }
    }
}
