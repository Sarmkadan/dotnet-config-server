#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using DotnetConfigServer.Authentication;
using DotnetConfigServer.Common;
using DotnetConfigServer.Infrastructure;
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Tests for API-key authentication: the handler in isolation, and the anonymous/protected split of a
/// minimal host that uses the same registration as <c>Program.cs</c>.
/// </summary>
public sealed class ApiKeyAuthenticationTests
{
    private static string NewApiKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static Application NewApplication(string apiKey, bool isActive = true) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Orders",
        Slug = "orders",
        ApiKey = apiKey,
        IsActive = isActive,
        CreatedBy = "test"
    };

    private static async Task<ApiKeyAuthenticationHandler> CreateHandlerAsync(
        IApplicationRepository repository,
        string? presentedKey)
    {
        var options = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Setup(o => o.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());

        var handler = new ApiKeyAuthenticationHandler(options.Object, NullLoggerFactory.Instance, UrlEncoder.Default, repository);

        var context = new DefaultHttpContext();
        if (presentedKey is not null)
        {
            context.Request.Headers[AppConstants.Api.ApiKeyHeader] = presentedKey;
        }

        var scheme = new AuthenticationScheme(ApiKeyAuthenticationHandler.SchemeName, null, typeof(ApiKeyAuthenticationHandler));
        await handler.InitializeAsync(scheme, context);
        return handler;
    }

    [Fact]
    public async Task MissingKey_ProducesNoResult_AndDoesNotQueryRepository()
    {
        var repository = new Mock<IApplicationRepository>();

        var handler = await CreateHandlerAsync(repository.Object, presentedKey: null);
        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
        repository.Verify(r => r.GetByApiKeyAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task WrongKey_Fails()
    {
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(It.IsAny<string>())).ReturnsAsync((Application?)null);

        var handler = await CreateHandlerAsync(repository.Object, NewApiKey());
        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.Failure.Should().NotBeNull();
    }

    [Fact]
    public async Task DeactivatedApplication_Fails()
    {
        var key = NewApiKey();
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(key)).ReturnsAsync(NewApplication(key, isActive: false));

        var handler = await CreateHandlerAsync(repository.Object, key);
        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task SoftDeletedApplication_Fails()
    {
        var key = NewApiKey();
        var application = NewApplication(key);
        application.DeletedAt = DateTime.UtcNow;
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(key)).ReturnsAsync(application);

        var handler = await CreateHandlerAsync(repository.Object, key);
        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task LookupReturningDifferentKey_Fails()
    {
        // Defence in depth: the constant-time check rejects a stored key that does not equal the presented key.
        var presentedKey = NewApiKey();
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(presentedKey)).ReturnsAsync(NewApplication(NewApiKey()));

        var handler = await CreateHandlerAsync(repository.Object, presentedKey);
        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task ValidKey_Succeeds_WithApplicationIdClaim()
    {
        var key = NewApiKey();
        var application = NewApplication(key);
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(key)).ReturnsAsync(application);

        var handler = await CreateHandlerAsync(repository.Object, key);
        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        result.Principal.Should().NotBeNull();
        result.Principal!.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be(application.Id.ToString());
        result.Principal.Identity!.Name.Should().Be(application.Id.ToString());
    }

    /// <summary>
    /// Minimal host with the same authentication registration as <c>Program.cs</c>. Routes mirror the real app:
    /// health checks are opted out with <c>AllowAnonymous()</c>, and <c>/protected</c> relies on the fallback policy.
    /// The host listens on an ephemeral loopback port and is disposed at the end of each test.
    /// </summary>
    private static WebApplication BuildHost(bool requireApiKey, IApplicationRepository repository)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(repository);
        builder.Services.AddApiKeyAuthentication(requireApiKey);
        builder.Services.AddHealthChecks();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapHealthChecks("/health/live").AllowAnonymous();
        app.MapGet("/protected", () => Results.Ok("ok"));
        return app;
    }

    [Fact]
    public async Task Host_MissingKey_Returns401()
    {
        var repository = new Mock<IApplicationRepository>();
        await using var app = BuildHost(requireApiKey: true, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var response = await client.GetAsync("/protected");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Host_WrongKey_Returns401()
    {
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(It.IsAny<string>())).ReturnsAsync((Application?)null);
        await using var app = BuildHost(requireApiKey: true, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Add(AppConstants.Api.ApiKeyHeader, NewApiKey());
        var response = await client.GetAsync("/protected");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Host_DeactivatedApplicationKey_Returns401()
    {
        var key = NewApiKey();
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(key)).ReturnsAsync(NewApplication(key, isActive: false));
        await using var app = BuildHost(requireApiKey: true, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Add(AppConstants.Api.ApiKeyHeader, key);
        var response = await client.GetAsync("/protected");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Host_ValidKey_Returns200()
    {
        var key = NewApiKey();
        var repository = new Mock<IApplicationRepository>();
        repository.Setup(r => r.GetByApiKeyAsync(key)).ReturnsAsync(NewApplication(key));
        await using var app = BuildHost(requireApiKey: true, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Add(AppConstants.Api.ApiKeyHeader, key);
        var response = await client.GetAsync("/protected");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/live")]
    public async Task Host_HealthEndpoints_StayAnonymous(string path)
    {
        var repository = new Mock<IApplicationRepository>();
        await using var app = BuildHost(requireApiKey: true, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Host_RequireApiKeyFalse_LeavesEndpointsAnonymous()
    {
        var repository = new Mock<IApplicationRepository>();
        await using var app = BuildHost(requireApiKey: false, repository.Object);
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        var response = await client.GetAsync("/protected");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
