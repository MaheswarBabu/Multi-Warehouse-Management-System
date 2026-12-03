using Warehouse.Web.Domain;

namespace Warehouse.Web.Security;

public interface IScopeAuthorizationService
{
    Task<OrganizationMembership> AuthorizeOrganizationAccessAsync(
        Guid organizationId,
        string? requiredRole = null,
        CancellationToken cancellationToken = default);

    Task<(global::Warehouse.Web.Domain.Warehouse Warehouse, WarehouseAccessGrant Grant)> AuthorizeWarehouseAccessAsync(
        Guid warehouseId,
        string? requiredRole = null,
        CancellationToken cancellationToken = default);

    Task<InventoryOwner> AuthorizeInventoryOwnerAccessAsync(
        Guid inventoryOwnerId,
        CancellationToken cancellationToken = default)
        => AuthorizeInventoryOwnerAccessAsync(inventoryOwnerId, null, cancellationToken);

    Task<InventoryOwner> AuthorizeInventoryOwnerAccessAsync(
        Guid inventoryOwnerId,
        string? requiredRole,
        CancellationToken cancellationToken = default);

    Task ValidateWarehouseInventoryOwnerAssignmentAsync(
        Guid warehouseId,
        Guid inventoryOwnerId,
        CancellationToken cancellationToken = default);
}
