namespace Warehouse.Web.Domain;

public sealed class Item
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid InventoryOwnerId { get; set; }

    public required string Sku { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    public required string BaseUom { get; set; }

    public string LotTrackingPolicy { get; set; } = "None";

    public string SerialTrackingPolicy { get; set; } = "None";

    public string ExpiryTrackingPolicy { get; set; } = "None";

    public int? ShelfLifeDays { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAtUtc { get; set; }

    public InventoryOwner? InventoryOwner { get; set; }

    public List<ItemUomConversion> UomConversions { get; set; } = [];

    public List<ItemIdentifier> Identifiers { get; set; } = [];
}
