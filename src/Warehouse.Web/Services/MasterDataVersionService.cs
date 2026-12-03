using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Warehouse.Web.Data;
using Warehouse.Web.Domain;
using Warehouse.Web.Security;

namespace Warehouse.Web.Services;

public sealed class MasterDataVersionService : IMasterDataVersionService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    private readonly WarehouseDbContext _dbContext;
    private readonly IUserContext _userContext;

    public MasterDataVersionService(WarehouseDbContext dbContext, IUserContext userContext)
    {
        _dbContext = dbContext;
        _userContext = userContext;
    }

    public async Task AcquireEntityLockAsync(
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.CurrentTransaction == null || !_dbContext.Database.IsNpgsql())
        {
            return;
        }

        var (key1, key2) = ComputeLockKeys(entityType, entityId);
        await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({key1}, {key2});",
            cancellationToken);
    }

    public async Task RecordVersionAsync(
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
        CancellationToken cancellationToken = default)
    {
        var actor = await _userContext.GetRequiredUserAsync(cancellationToken);

        await AcquireEntityLockAsync(entityType, entityId, cancellationToken);

        var maxVersion = await _dbContext.MasterDataVersions
            .Where(v => v.EntityType == entityType && v.EntityId == entityId)
            .MaxAsync(v => (int?)v.VersionNumber, cancellationToken);

        var version = new MasterDataVersion
        {
            Id = Guid.NewGuid(),
            EntityType = entityType,
            EntityId = entityId,
            VersionNumber = (maxVersion ?? 0) + 1,
            OrganizationId = organizationId,
            InventoryOwnerId = inventoryOwnerId,
            WarehouseId = warehouseId,
            Operation = operation,
            BusinessKey = businessKey,
            BusinessLabel = businessLabel,
            PreviousStateJson = previousState == null
                ? null
                : JsonSerializer.Serialize(previousState, SerializerOptions),
            NewStateJson = newState == null
                ? null
                : JsonSerializer.Serialize(newState, SerializerOptions),
            ActorId = actor.Id,
            ActorUsername = actor.Username,
            TimestampUtc = DateTimeOffset.UtcNow,
            Reason = reason
        };

        _dbContext.MasterDataVersions.Add(version);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static (int key1, int key2) ComputeLockKeys(string entityType, string entityId)
    {
        var input = Encoding.UTF8.GetBytes($"{entityType}:{entityId}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        int key1 = BinaryPrimitives.ReadInt32LittleEndian(hash[..4]);
        int key2 = BinaryPrimitives.ReadInt32LittleEndian(hash.Slice(4, 4));
        return (key1, key2);
    }
}
