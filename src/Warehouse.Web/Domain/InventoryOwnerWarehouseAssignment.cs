namespace Warehouse.Web.Domain;

public sealed class InventoryOwnerWarehouseAssignment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid InventoryOwnerId { get; set; }

    public Guid WarehouseId { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public InventoryOwner? InventoryOwner { get; set; }

    public Warehouse? Warehouse { get; set; }
}
