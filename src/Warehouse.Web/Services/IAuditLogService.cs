namespace Warehouse.Web.Services;

public interface IAuditLogService
{
    Task LogChangeAsync(
        Guid organizationId,
        Guid? warehouseId,
        string entityType,
        string entityId,
        string action,
        object? beforeState,
        object? afterState,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
