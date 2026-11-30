namespace Warehouse.Web.Domain;

public sealed class WarehouseAccessGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid WarehouseId { get; set; }

    public Guid UserId { get; set; }

    public required string GrantedRole { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset GrantedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ExpiresAtUtc { get; set; }

    public Warehouse? Warehouse { get; set; }

    public PlatformUser? User { get; set; }
}
