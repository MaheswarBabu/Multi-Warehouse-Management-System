using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;

namespace Warehouse.Web.Security;

/// <summary>
/// Resolves the authenticated caller identity exclusively from the
/// <see cref="ClaimsPrincipal"/> established by the authentication middleware.
/// Request headers (X-User-Id, X-User-Name) and query parameters are
/// never consulted. Callers cannot influence their own identity.
/// </summary>
public sealed class UserContext : IUserContext
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly WarehouseDbContext _dbContext;
    private PlatformUser? _cachedUser;
    private bool _evaluated;

    public UserContext(IHttpContextAccessor httpContextAccessor, WarehouseDbContext dbContext)
    {
        _httpContextAccessor = httpContextAccessor;
        _dbContext = dbContext;
    }

    /// <summary>
    /// Returns the stable user identifier extracted from the authenticated
    /// <see cref="ClaimsPrincipal"/>. Never reads X-User-Id.
    /// </summary>
    public Guid? UserId
    {
        get
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal == null) return null;

            var claim = principal.FindFirst("sub")?.Value
                        ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!string.IsNullOrWhiteSpace(claim) && Guid.TryParse(claim, out var id))
            {
                return id;
            }

            return null;
        }
    }

    /// <summary>
    /// Returns the username from the authenticated <see cref="ClaimsPrincipal"/>.
    /// Never reads X-User-Name.
    /// </summary>
    public string? Username =>
        _httpContextAccessor.HttpContext?.User.Identity?.Name;

    public PlatformUser? User => _cachedUser;

    public async Task<PlatformUser> GetRequiredUserAsync(CancellationToken cancellationToken = default)
    {
        if (_evaluated && _cachedUser != null)
        {
            return _cachedUser;
        }

        var userId = UserId;

        if (!userId.HasValue)
        {
            _evaluated = true;
            throw new ScopeSecurityException(
                "Authentication required: no authenticated identity is present.",
                401, "UNAUTHORIZED");
        }

        var user = await _dbContext.PlatformUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId.Value, cancellationToken);

        _evaluated = true;

        if (user == null)
        {
            throw new ScopeSecurityException(
                $"Authenticated identity '{userId}' does not correspond to a known user.",
                401, "UNAUTHORIZED");
        }

        if (!user.IsActive)
        {
            throw new ScopeSecurityException(
                $"User '{user.Username}' is deactivated.",
                403, "USER_INACTIVE");
        }

        _cachedUser = user;
        return user;
    }
}
