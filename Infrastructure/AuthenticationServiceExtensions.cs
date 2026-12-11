#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotnetConfigServer.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetConfigServer.Infrastructure;

/// <summary>
/// Registration helpers for API-key authentication.
/// </summary>
public static class AuthenticationServiceExtensions
{
    /// <summary>
    /// Registers <see cref="ApiKeyAuthenticationHandler"/> as the default authentication scheme.
    /// When <paramref name="requireApiKey"/> is true, a fallback policy requires an authenticated caller on every
    /// endpoint that has no explicit authorization metadata. Endpoints that must stay public opt out with
    /// <c>AllowAnonymous()</c>. When false, the scheme is still registered so <c>[Authorize]</c> works, but no
    /// endpoint is protected by default.
    /// </summary>
    /// <param name="services">Service collection to register into.</param>
    /// <param name="requireApiKey">Whether endpoints without explicit metadata require a valid API key.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
    public static IServiceCollection AddApiKeyAuthentication(this IServiceCollection services, bool requireApiKey)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName,
                _ => { });

        services.AddAuthorization(options =>
        {
            if (requireApiKey)
            {
                options.FallbackPolicy = new AuthorizationPolicyBuilder(ApiKeyAuthenticationHandler.SchemeName)
                    .RequireAuthenticatedUser()
                    .Build();
            }
        });

        return services;
    }
}
