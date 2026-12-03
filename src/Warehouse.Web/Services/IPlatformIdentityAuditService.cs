namespace Warehouse.Web.Services;

/// <summary>
/// Records append-only audit events for platform-level identity administration.
/// </summary>
public interface IPlatformIdentityAuditService
{
    Task LogUserEventAsync(
        Guid targetUserId,
        string targetUsername,
        string operation,
        object? beforeState,
        object? afterState,
        string? source = null,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
