namespace Warehouse.Web.Domain;

public sealed class ItemUomConversion
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ItemId { get; set; }

    public required string FromUom { get; set; }

    public required string ToUom { get; set; }

    public decimal Multiplier { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public Item? Item { get; set; }
}
