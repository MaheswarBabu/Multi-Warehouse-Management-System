namespace Warehouse.Web.Domain;

/// <summary>
/// Append-only historical master-data version snapshot preserving original
/// internal identity, business labels/keys, ownership/warehouse scope, and
/// complete entity state across creates, updates, revocations, and deletions.
/// </summary>
public sealed class MasterDataVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string EntityType { get; set; }

    public required string EntityId { get; set; }

    public int VersionNumber { get; set; }

    public Guid? OrganizationId { get; set; }

    public Guid? InventoryOwnerId { get; set; }

    public Guid? WarehouseId { get; set; }

    public required string Operation { get; set; }

    public string? BusinessKey { get; set; }

    public string? BusinessLabel { get; set; }

    public string? PreviousStateJson { get; set; }

    public string? NewStateJson { get; set; }

    public Guid ActorId { get; set; }

    public required string ActorUsername { get; set; }

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;

    public string? Reason { get; set; }
}
