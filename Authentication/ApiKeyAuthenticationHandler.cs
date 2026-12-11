#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using DotnetConfigServer.Common;
using DotnetConfigServer.Repositories;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace DotnetConfigServer.Authentication;

/// <summary>
/// Authenticates requests by the <c>X-API-Key</c> header. The presented key must match the API key
/// of an active, non-deleted application. On success the principal's <see cref="ClaimTypes.NameIdentifier"/>
/// is the application id.
/// </summary>
/// <remarks>
/// A missing or blank header produces no result; an unknown, inactive, deleted or mismatched key produces a failure.
/// The authorization pipeline turns both into a 401 response. The key and the resulting claims are never logged.
/// The repository lookup is an exact-match query; <see cref="KeysMatch"/> then verifies the match in constant time.
/// </remarks>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>
    /// Name of the authentication scheme, used in <c>AddAuthentication</c> and in authorization policies.
    /// </summary>
    public const string SchemeName = "ApiKey";

    private readonly IApplicationRepository _applications;

    /// <summary>
    /// Creates a new <see cref="ApiKeyAuthenticationHandler"/>.
    /// </summary>
    /// <param name="options">Scheme options monitor supplied by the authentication infrastructure.</param>
    /// <param name="logger">Logger factory supplied by the authentication infrastructure.</param>
    /// <param name="encoder">URL encoder supplied by the authentication infrastructure.</param>
    /// <param name="applications">Repository used to find the application that owns the presented key.</param>
    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApplicationRepository applications)
        : base(options, logger, encoder)
    {
        _applications = applications;
    }

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AppConstants.Api.ApiKeyHeader, out var headerValues))
        {
            return AuthenticateResult.NoResult();
        }

        var presentedKey = headerValues.ToString();
        if (string.IsNullOrWhiteSpace(presentedKey))
        {
            return AuthenticateResult.NoResult();
        }

        var application = await _applications.GetByApiKeyAsync(presentedKey);
        if (application is null || !application.IsActive || application.DeletedAt is not null)
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        if (!KeysMatch(presentedKey, application.ApiKey))
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        // Controllers and the change-request self-approval guard read User.Identity.Name as the acting user,
        // so it carries the unique application id; without it every caller would appear as the same actor.
        var applicationId = application.Id.ToString();
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, applicationId), new Claim(ClaimTypes.Name, applicationId)],
            Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

    /// <summary>
    /// Compares SHA-256 digests of the presented and stored keys with a fixed-time comparison, so the time taken
    /// does not depend on how many leading characters match.
    /// </summary>
    private static bool KeysMatch(string presentedKey, string storedKey)
    {
        var presentedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        var storedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(storedKey));
        return CryptographicOperations.FixedTimeEquals(presentedDigest, storedDigest);
    }
}
