using System.Text.Json;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Security;

namespace Warehouse.Web.Services;

public sealed class AuditLogService : IAuditLogService
{
    private readonly WarehouseDbContext _dbContext;
    private readonly IUserContext _userContext;

    public AuditLogService(WarehouseDbContext dbContext, IUserContext userContext)
    {
        _dbContext = dbContext;
        _userContext = userContext;
    }

    public async Task LogChangeAsync(
        Guid organizationId,
        Guid? warehouseId,
        string entityType,
        string entityId,
        string action,
        object? beforeState,
        object? afterState,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        // Always resolve actor identity from the authenticated server-side context.
        // GetRequiredUserAsync validates the user against PlatformUsers (cached after
        // the first call per request). This guarantees the actor ID and username
        // originate from a trusted, database-validated identity — never from request
        // body fields or client-supplied headers.
        var actor = await _userContext.GetRequiredUserAsync(cancellationToken);

        var details = new
        {
            before = beforeState,
            after = afterState,
            action,
            recordedAt = DateTimeOffset.UtcNow
        };

        var serializerOptions = new JsonSerializerOptions
        {
            ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles,
            WriteIndented = false
        };

        var auditLog = new MasterDataAuditLog
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            WarehouseId = warehouseId,
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            ActorId = actor.Id,
            ActorUsername = actor.Username,
            TimestampUtc = DateTimeOffset.UtcNow,
            ChangeDetailsJson = JsonSerializer.Serialize(details, serializerOptions),
            Reason = reason
        };

        _dbContext.MasterDataAuditLogs.Add(auditLog);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
