#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections;
using System.Reflection;
using System.Threading.Tasks;
using DotnetConfigServer.Middleware.RateLimiting;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Unit tests for <see cref="InMemoryRateLimitStore"/> covering counter eviction.
/// </summary>
public sealed class InMemoryRateLimitStoreTests
{
    [Fact]
    public async Task EvaluateAsync_EvictsCountersWhoseWindowExpiredMoreThanOneWindowAgo()
    {
        // Arrange
        var window = TimeSpan.FromMilliseconds(100);
        var store = new InMemoryRateLimitStore();
        await store.EvaluateAsync("stale-client", 5, window);

        // Let the stale client's window end well over one window ago.
        await Task.Delay(window * 3);

        // Enough calls for at least one periodic sweep to run, all for a different, active client.
        for (var i = 0; i < 2048; i++)
            await store.EvaluateAsync("active-client", 5, window);

        // Assert: only the active client's counter remains.
        Assert.Equal(1, CountTrackedClients(store));
    }

    private static int CountTrackedClients(InMemoryRateLimitStore store)
    {
        var field = typeof(InMemoryRateLimitStore).GetField("_counters", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return ((ICollection)field!.GetValue(store)!).Count;
    }
}
