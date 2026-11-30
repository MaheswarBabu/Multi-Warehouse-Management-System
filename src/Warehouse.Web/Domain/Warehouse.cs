
namespace Warehouse.Web.Domain;

public sealed class Warehouse
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OperatingOrganizationId { get; set; }

    public required string Code { get; set; }

    public required string Name { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public Organization? OperatingOrganization { get; set; }
}
