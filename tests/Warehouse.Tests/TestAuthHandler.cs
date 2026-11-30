using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Warehouse.Tests;

/// <summary>
/// Test-only authentication handler used exclusively inside
/// <see cref="WebApplicationFactory{TProgram}"/> integration tests.
///
/// ISOLATION GUARANTEE: This class lives in the <c>Warehouse.Tests</c>
/// assembly and is NEVER compiled into <c>Warehouse.Web</c>. It cannot
/// be activated in a Production deployment because:
///   1. The Production application binary does not contain this type.
///   2. <c>Program.cs</c> registers <see cref="DevIdentityAuthHandler"/>
///      only when <c>IWebHostEnvironment.IsDevelopment()</c> is true; it
///      does not register this test handler at all.
///   3. <c>WebApplicationFactory</c> exists only in test assemblies; it
///      has no surface in a deployed process.
///
/// The handler resolves the authenticated identity from the request header
/// <c>X-Test-User-Id</c>. This header name is deliberately different from
/// the production headers (<c>X-User-Id</c>, <c>X-User-Name</c>) that
/// were removed from <see cref="Warehouse.Web.Security.UserContext"/>.
/// Production code does not read either header; this handler only reads
/// the header when explicitly wired in by a test factory override.
/// </summary>
public sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "TestAuth";

    /// <summary>
    /// Header sent by test clients to designate the authenticated user ID.
    /// Must be a valid GUID that exists in the test database.
    /// </summary>
    public const string UserIdHeader = "X-Test-User-Id";

    public TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // If the test client sends no identity header, authentication fails.
        var raw = Request.Headers[UserIdHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var userId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim("sub",                     userId.ToString()),
            new Claim(ClaimTypes.Name,           userId.ToString()),
        };

        var identity  = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket    = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
