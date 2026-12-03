namespace Warehouse.Web.Domain;

/// <summary>
/// Append-only audit record for platform-scoped identity administration events
/// (such as platform user creation, which exists independently of tenant/org membership).
/// </summary>
public sealed class PlatformIdentityAuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ActorId { get; set; }

    public required string ActorUsername { get; set; }

    public Guid TargetUserId { get; set; }

    public required string TargetUsername { get; set; }

    public required string Operation { get; set; }

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;

    public string? BeforeStateJson { get; set; }

    public required string AfterStateJson { get; set; }

    public string? Source { get; set; }

    public string? Reason { get; set; }
}
