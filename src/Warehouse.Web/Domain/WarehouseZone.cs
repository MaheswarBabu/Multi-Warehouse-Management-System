namespace Warehouse.Web.Domain;

public sealed class WarehouseZone
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid WarehouseId { get; set; }

    public required string Code { get; set; }

    public required string Name { get; set; }

    public required string ZoneType { get; set; } = "Standard";

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public Warehouse? Warehouse { get; set; }
}
