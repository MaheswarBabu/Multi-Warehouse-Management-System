using System.Text.Json;
using System.Text.Json.Serialization;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Security;

namespace Warehouse.Web.Services;

public sealed class PlatformIdentityAuditService : IPlatformIdentityAuditService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    private readonly WarehouseDbContext _dbContext;
    private readonly IUserContext _userContext;

    public PlatformIdentityAuditService(WarehouseDbContext dbContext, IUserContext userContext)
    {
        _dbContext = dbContext;
        _userContext = userContext;
    }

    public async Task LogUserEventAsync(
        Guid targetUserId,
        string targetUsername,
        string operation,
        object? beforeState,
        object? afterState,
        string? source = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var actor = await _userContext.GetRequiredUserAsync(cancellationToken);

        var entry = new PlatformIdentityAuditLog
        {
            Id = Guid.NewGuid(),
            ActorId = actor.Id,
            ActorUsername = actor.Username,
            TargetUserId = targetUserId,
            TargetUsername = targetUsername,
            Operation = operation,
            TimestampUtc = DateTimeOffset.UtcNow,
            BeforeStateJson = beforeState == null
                ? null
                : JsonSerializer.Serialize(beforeState, SerializerOptions),
            AfterStateJson = JsonSerializer.Serialize(afterState, SerializerOptions),
            Source = source,
            Reason = reason
        };

        _dbContext.PlatformIdentityAuditLogs.Add(entry);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
