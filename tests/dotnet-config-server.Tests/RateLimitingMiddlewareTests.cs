#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DotnetConfigServer.Common;
using DotnetConfigServer.Middleware;
using DotnetConfigServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Unit tests for <see cref="RateLimitingMiddleware"/> covering:
///   • Requests under the limit are allowed.
///   • Requests over the limit receive a 429 response with the expected JSON shape.
///   • Rate‑limit buckets are isolated per client IP address.
/// </summary>
public sealed class RateLimitingMiddlewareTests
{
    private readonly Mock<ILogger<RateLimitingMiddleware>> _loggerMock;
    private readonly IOptions<DotnetConfigServerOptions> _options;

    public RateLimitingMiddlewareTests()
    {
        _loggerMock = new Mock<ILogger<RateLimitingMiddleware>>();

        // Configure a tiny limit (2 requests per minute) for fast testing.
        var configOptions = new DotnetConfigServerOptions
        {
            RateLimit = new RateLimitOptions
            {
                RequestsPerMinute = 2,
                RetryAfterSeconds = 5
            }
        };
        _options = Options.Create(configOptions);
    }

    private static HttpContext CreateContext(string ipAddress)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ipAddress);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpResponse response)
    {
        response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(response.Body);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task UnderLimit_AllowsRequest()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(UnderLimit_AllowsRequest));
        // Arrange
        var nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new RateLimitingMiddleware(next, _options, _loggerMock.Object);
        var context = CreateContext("127.0.0.1");

        // Act
        await middleware.InvokeAsync(context);

        // Assert
        Assert.True(nextCalled, "Next delegate should have been invoked for a request under the limit.");
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(UnderLimit_AllowsRequest));
    }

    [Fact]
    public async Task OverLimit_Returns429WithErrorPayload()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(OverLimit_Returns429WithErrorPayload));
        // Arrange
        RequestDelegate next = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new RateLimitingMiddleware(next, _options, _loggerMock.Object);
        var context = CreateContext("10.0.0.1");

        // Exhaust the bucket (2 allowed requests)
        await middleware.InvokeAsync(context);
        await middleware.InvokeAsync(context);

        // Third request should be blocked
        _loggerMock.Object.LogWarning("Testing blocked request for IP {IpAddress} (degraded path)", "10.0.0.1");
        var blockedContext = CreateContext("10.0.0.1");
        await middleware.InvokeAsync(blockedContext);

        // Assert status code
        Assert.Equal(StatusCodes.Status429TooManyRequests, blockedContext.Response.StatusCode);

        // Assert JSON shape { error: "Rate limit exceeded" }
        var body = await ReadResponseBodyAsync(blockedContext.Response);
        var json = JsonDocument.Parse(body);
        Assert.True(json.RootElement.TryGetProperty("error", out var errorProp), "Response should contain an 'error' property.");
        Assert.Equal("Rate limit exceeded", errorProp.GetString());
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(OverLimit_Returns429WithErrorPayload));
    }

    [Fact]
    public async Task PerClient_Isolation_SeparateBuckets()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(PerClient_Isolation_SeparateBuckets));
        // Arrange
        RequestDelegate next = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new RateLimitingMiddleware(next, _options, _loggerMock.Object);

        // Client A makes two allowed requests
        var clientA1 = CreateContext("192.168.0.1");
        var clientA2 = CreateContext("192.168.0.1");
        await middleware.InvokeAsync(clientA1);
        await middleware.InvokeAsync(clientA2);
        Assert.Equal(StatusCodes.Status200OK, clientA2.Response.StatusCode);

        // Client B should still have a full bucket
        var clientB1 = CreateContext("192.168.0.2");
        await middleware.InvokeAsync(clientB1);
        Assert.Equal(StatusCodes.Status200OK, clientB1.Response.StatusCode);

        // Client A third request -> blocked
        _loggerMock.Object.LogWarning("Testing blocked request for IP {IpAddress} (degraded path)", "192.168.0.1");
        var clientA3 = CreateContext("192.168.0.1");
        await middleware.InvokeAsync(clientA3);
        Assert.Equal(StatusCodes.Status429TooManyRequests, clientA3.Response.StatusCode);

        // Client B second request -> allowed (still within its limit)
        var clientB2 = CreateContext("192.168.0.2");
        await middleware.InvokeAsync(clientB2);
        Assert.Equal(StatusCodes.Status200OK, clientB2.Response.StatusCode);
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(PerClient_Isolation_SeparateBuckets));
    }

    [Fact]
    public async Task ApiKey_IsNeverWrittenToLogs()
    {
        // Arrange
        const string rawApiKey = "test-api-key-do-not-log-7f3a9c";
        var logger = new CapturingLogger<RateLimitingMiddleware>();
        RequestDelegate next = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new RateLimitingMiddleware(next, _options, logger);

        // Two allowed requests plus one rejected request, so both the success and 429 log paths run.
        for (var i = 0; i < 3; i++)
            await middleware.InvokeAsync(CreateApiKeyContext(rawApiKey));

        // Assert
        Assert.Contains(logger.Messages, m => m.Contains("Rate limit exceeded", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(rawApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DifferentApiKeys_GetSeparateBuckets()
    {
        // Arrange
        RequestDelegate next = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new RateLimitingMiddleware(next, _options, _loggerMock.Object);

        // Key A exhausts its bucket (limit is 2 per minute)
        await middleware.InvokeAsync(CreateApiKeyContext("key-alpha"));
        await middleware.InvokeAsync(CreateApiKeyContext("key-alpha"));
        var keyAThird = CreateApiKeyContext("key-alpha");
        await middleware.InvokeAsync(keyAThird);
        Assert.Equal(StatusCodes.Status429TooManyRequests, keyAThird.Response.StatusCode);

        // Key B, sent from the same IP, still has a full bucket
        var keyB1 = CreateApiKeyContext("key-beta");
        var keyB2 = CreateApiKeyContext("key-beta");
        await middleware.InvokeAsync(keyB1);
        await middleware.InvokeAsync(keyB2);
        Assert.Equal(StatusCodes.Status200OK, keyB1.Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, keyB2.Response.StatusCode);
    }

    private static HttpContext CreateApiKeyContext(string apiKey)
    {
        var context = CreateContext("203.0.113.10");
        context.Request.Headers[AppConstants.Api.ApiKeyHeader] = apiKey;
        return context;
    }

    /// <summary>
    /// Logger that keeps every rendered message and every structured state value so tests can
    /// assert on exactly what would have been written.
    /// </summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => new NoopScope();

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));

            object? boxed = state;
            if (boxed is IEnumerable<KeyValuePair<string, object?>> values)
                Messages.AddRange(values.Select(v => Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? string.Empty));
        }

        private sealed class NoopScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}