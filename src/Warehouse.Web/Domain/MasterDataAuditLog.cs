namespace Warehouse.Web.Domain;

public sealed class MasterDataAuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrganizationId { get; set; }

    public Guid? WarehouseId { get; set; }

    public required string EntityType { get; set; }

    public required string EntityId { get; set; }

    public required string Action { get; set; }

    public Guid? ActorId { get; set; }

    public required string ActorUsername { get; set; }

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;

    public required string ChangeDetailsJson { get; set; }

    public string? Reason { get; set; }
}
