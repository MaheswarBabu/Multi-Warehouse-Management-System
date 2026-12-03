namespace Warehouse.Web.Domain;

public sealed class PlatformUser
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Username { get; set; }

    public required string DisplayName { get; set; }

    public string? Email { get; set; }

    public bool IsActive { get; set; } = true;

    public bool IsPlatformAdmin { get; set; } = false;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
