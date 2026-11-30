using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Warehouse.Web.Data;

namespace Warehouse.Web.Security;

/// <summary>
/// Development-only authentication handler.
/// Resolves the caller identity exclusively from server-side configuration key
/// <c>DevIdentity:TestUserId</c>. The HTTP client cannot influence which user
/// is authenticated: request headers, query parameters, and cookies are
/// completely ignored by this handler.
///
/// IMPORTANT: This handler is registered only when
/// <c>IWebHostEnvironment.IsDevelopment()</c> is true. It MUST NOT be
/// registered or reachable in Production.
/// </summary>
public sealed class DevIdentityAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "DevIdentity";

    private readonly WarehouseDbContext _db;
    private readonly IConfiguration _configuration;

    public DevIdentityAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        WarehouseDbContext db,
        IConfiguration configuration)
        : base(options, logger, encoder)
    {
        _db = db;
        _configuration = configuration;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Read the configured test-user ID from server configuration only.
        // If it is missing, authentication fails – callers are NOT given a default.
        var rawId = _configuration["DevIdentity:TestUserId"];
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return AuthenticateResult.Fail(
                "DevIdentity:TestUserId is not configured. " +
                "Set it in appsettings.Development.json or user secrets.");
        }

        if (!Guid.TryParse(rawId, out var userId))
        {
            return AuthenticateResult.Fail(
                $"DevIdentity:TestUserId '{rawId}' is not a valid GUID.");
        }

        // Validate the configured user against the database.
        var user = await _db.PlatformUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
        {
            return AuthenticateResult.Fail(
                $"Configured DevIdentity user '{userId}' does not exist in the database.");
        }

        // Build the authenticated principal using trusted server-side values only.
        // Account active/inactive status is enforced consistently at the authorization
        // layer (UserContext / ScopeAuthorizationService -> 403 Forbidden).
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("sub",                     user.Id.ToString()),
            new Claim(ClaimTypes.Name,           user.Username),
        };

        var identity  = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket    = new AuthenticationTicket(principal, SchemeName);

        return AuthenticateResult.Success(ticket);
    }
}
