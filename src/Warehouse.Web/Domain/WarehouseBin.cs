namespace Warehouse.Web.Domain;

public sealed class WarehouseBin
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid WarehouseId { get; set; }

    public Guid? ZoneId { get; set; }

    public required string Code { get; set; }

    public string? Aisle { get; set; }

    public string? Rack { get; set; }

    public string? Shelf { get; set; }

    public string? Position { get; set; }

    public required string BinType { get; set; } = "Standard";

    public decimal? CapacityMaxVolume { get; set; }

    public decimal? CapacityMaxWeight { get; set; }

    public bool IsActive { get; set; } = true;

    public bool IsLocked { get; set; } = false;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public Warehouse? Warehouse { get; set; }

    public WarehouseZone? Zone { get; set; }
}
