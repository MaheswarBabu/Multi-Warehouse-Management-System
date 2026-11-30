namespace Warehouse.Web.Domain;

public sealed class ItemIdentifier
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ItemId { get; set; }

    public required string IdentifierType { get; set; }

    public required string Value { get; set; }

    public string? Uom { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public Item? Item { get; set; }
}
