using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;

namespace Warehouse.Web.Security;

public sealed class ScopeAuthorizationService : IScopeAuthorizationService
{
    private readonly WarehouseDbContext _dbContext;
    private readonly IUserContext _userContext;

    public ScopeAuthorizationService(WarehouseDbContext dbContext, IUserContext userContext)
    {
        _dbContext = dbContext;
        _userContext = userContext;
    }

    public async Task<OrganizationMembership> AuthorizeOrganizationAccessAsync(
        Guid organizationId,
        string? requiredRole = null,
        CancellationToken cancellationToken = default)
    {
        var user = await _userContext.GetRequiredUserAsync(cancellationToken);

        var org = await _dbContext.Organizations
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == organizationId, cancellationToken);

        if (org == null)
        {
            throw new ScopeSecurityException($"Organization '{organizationId}' not found.", 404, "ORGANIZATION_NOT_FOUND");
        }

        if (!org.IsActive)
        {
            throw new ScopeSecurityException($"Organization '{org.Name}' is inactive.", 403, "ORGANIZATION_INACTIVE");
        }

        var membership = await _dbContext.OrganizationMemberships
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.OrganizationId == organizationId && m.UserId == user.Id, cancellationToken);

        if (membership == null || !membership.IsActive)
        {
            throw new ScopeSecurityException($"User '{user.Username}' does not have an active membership in organization '{org.Name}'.", 403, "ORGANIZATION_ACCESS_DENIED");
        }

        if (!string.IsNullOrWhiteSpace(requiredRole))
        {
            if (!HasRole(membership.Role, requiredRole))
            {
                throw new ScopeSecurityException($"User requires role '{requiredRole}' in organization '{org.Name}' (current role: '{membership.Role}').", 403, "ROLE_INSUFFICIENT");
            }
        }

        return membership;
    }

    public async Task<(global::Warehouse.Web.Domain.Warehouse Warehouse, WarehouseAccessGrant Grant)> AuthorizeWarehouseAccessAsync(
        Guid warehouseId,
        string? requiredRole = null,
        CancellationToken cancellationToken = default)
    {
        var user = await _userContext.GetRequiredUserAsync(cancellationToken);

        var warehouse = await _dbContext.Warehouses
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

        if (warehouse == null)
        {
            throw new ScopeSecurityException($"Warehouse '{warehouseId}' not found.", 404, "WAREHOUSE_NOT_FOUND");
        }

        if (!warehouse.IsActive)
        {
            throw new ScopeSecurityException($"Warehouse '{warehouse.Code}' is inactive.", 403, "WAREHOUSE_INACTIVE");
        }

        // Verify organization membership in operating organization
        var membership = await AuthorizeOrganizationAccessAsync(warehouse.OperatingOrganizationId, null, cancellationToken);

        // Check explicit warehouse access grant
        var grant = await _dbContext.WarehouseAccessGrants
            .AsNoTracking()
            .FirstOrDefaultAsync(g => g.WarehouseId == warehouseId && g.UserId == user.Id, cancellationToken);

        if (grant == null || !grant.IsActive)
        {
            throw new ScopeSecurityException($"Explicit warehouse grant missing or inactive for user '{user.Username}' on warehouse '{warehouse.Code}'.", 403, "WAREHOUSE_GRANT_DENIED");
        }

        if (grant.ExpiresAtUtc.HasValue && grant.ExpiresAtUtc.Value <= DateTimeOffset.UtcNow)
        {
            throw new ScopeSecurityException($"Warehouse access grant for user '{user.Username}' on warehouse '{warehouse.Code}' has expired.", 403, "WAREHOUSE_GRANT_EXPIRED");
        }

        if (!string.IsNullOrWhiteSpace(requiredRole))
        {
            // Administrator on organization level can bypass specific warehouse role
            bool isAdmin = membership.Role.Equals("Administrator", StringComparison.OrdinalIgnoreCase);
            if (!isAdmin && !HasRole(grant.GrantedRole, requiredRole))
            {
                throw new ScopeSecurityException($"User requires warehouse role '{requiredRole}' on warehouse '{warehouse.Code}'.", 403, "WAREHOUSE_ROLE_INSUFFICIENT");
            }
        }

        return (warehouse, grant);
    }

    public async Task<InventoryOwner> AuthorizeInventoryOwnerAccessAsync(
        Guid inventoryOwnerId,
        string? requiredRole,
        CancellationToken cancellationToken = default)
    {
        var owner = await _dbContext.InventoryOwners
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == inventoryOwnerId, cancellationToken);

        if (owner == null)
        {
            throw new ScopeSecurityException($"Inventory owner '{inventoryOwnerId}' not found.", 404, "INVENTORY_OWNER_NOT_FOUND");
        }

        if (!owner.IsActive)
        {
            throw new ScopeSecurityException($"Inventory owner '{owner.Code}' is inactive.", 403, "INVENTORY_OWNER_INACTIVE");
        }

        await AuthorizeOrganizationAccessAsync(owner.OrganizationId, requiredRole, cancellationToken);

        return owner;
    }

    public async Task ValidateWarehouseInventoryOwnerAssignmentAsync(
        Guid warehouseId,
        Guid inventoryOwnerId,
        CancellationToken cancellationToken = default)
    {
        var warehouse = await _dbContext.Warehouses
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

        if (warehouse == null)
        {
            throw new ScopeSecurityException($"Warehouse '{warehouseId}' not found.", 404, "WAREHOUSE_NOT_FOUND");
        }

        if (!warehouse.IsActive)
        {
            throw new ScopeSecurityException($"Warehouse '{warehouse.Code}' is inactive.", 403, "WAREHOUSE_INACTIVE");
        }

        var owner = await _dbContext.InventoryOwners
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == inventoryOwnerId, cancellationToken);

        if (owner == null)
        {
            throw new ScopeSecurityException($"Inventory owner '{inventoryOwnerId}' not found.", 404, "INVENTORY_OWNER_NOT_FOUND");
        }

        if (!owner.IsActive)
        {
            throw new ScopeSecurityException($"Inventory owner '{owner.Code}' is inactive.", 403, "INVENTORY_OWNER_INACTIVE");
        }

        // If inventory owner belongs directly to the warehouse operating organization, it's inherently assigned
        if (owner.OrganizationId == warehouse.OperatingOrganizationId)
        {
            return;
        }

        // Otherwise check explicit assignment
        var assignment = await _dbContext.InventoryOwnerWarehouseAssignments
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.InventoryOwnerId == inventoryOwnerId && a.WarehouseId == warehouseId && a.IsActive, cancellationToken);

        if (assignment == null)
        {
            throw new ScopeSecurityException($"Inventory owner '{owner.Code}' is not assigned or authorized for warehouse '{warehouse.Code}'.", 403, "OWNER_WAREHOUSE_UNASSIGNED");
        }
    }

    private static bool HasRole(string currentRole, string requiredRole)
    {
        if (currentRole.Equals(requiredRole, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (currentRole.Equals("Administrator", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (requiredRole.Equals("Operator", StringComparison.OrdinalIgnoreCase) &&
            (currentRole.Equals("WarehouseAdmin", StringComparison.OrdinalIgnoreCase) || currentRole.Equals("InventoryManager", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }
}
