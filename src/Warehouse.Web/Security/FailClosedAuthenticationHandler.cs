using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Warehouse.Web.Security;

/// <summary>
/// Production fail-closed authentication handler.
/// When no trusted external authentication provider (such as JWT bearer or OIDC)
/// is configured in Production, this handler ensures that protected endpoints fail closed
/// by rejecting unauthenticated requests with HTTP 401 Unauthorized instead of throwing
/// unhandled configuration exceptions.
/// </summary>
public sealed class FailClosedAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ProductionFailClosed";

    public FailClosedAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        return Task.FromResult(AuthenticateResult.NoResult());
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }
}
