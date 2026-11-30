using Warehouse.Web.Domain;

namespace Warehouse.Web.Security;

public interface IUserContext
{
    Guid? UserId { get; }
    string? Username { get; }
    PlatformUser? User { get; }
    Task<PlatformUser> GetRequiredUserAsync(CancellationToken cancellationToken = default);
}
