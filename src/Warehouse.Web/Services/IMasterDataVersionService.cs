namespace Warehouse.Web.Services;

/// <summary>
/// Records append-only historical snapshots of master-data records within the
/// active database transaction so previous labels, definitions, and scopes remain queryable.
/// </summary>
public interface IMasterDataVersionService
{
    Task AcquireEntityLockAsync(
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default);

    Task RecordVersionAsync(
        string entityType,
        string entityId,
        Guid? organizationId,
        Guid? inventoryOwnerId,
        Guid? warehouseId,
        string operation,
        string? businessKey,
        string? businessLabel,
        object? previousState,
        object? newState,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
