namespace Warehouse.Web.Contracts;

public record PagedResult<T>(List<T> Items, int TotalCount, int Page, int PageSize);

public record OrganizationDto(Guid Id, string Name, bool IsActive, DateTimeOffset CreatedAtUtc);
public record CreateOrganizationRequest(string Name);

public record PlatformUserDto(Guid Id, string Username, string DisplayName, string? Email, bool IsActive, DateTimeOffset CreatedAtUtc);
public record CreatePlatformUserRequest(string Username, string DisplayName, string? Email, string? Reason = null);

public record OrganizationMembershipDto(
    Guid Id,
    Guid OrganizationId,
    Guid UserId,
    string Username,
    string DisplayName,
    string Role,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateMembershipRequest(Guid UserId, string Role);
public record UpdateMembershipRequest(string? Role, bool? IsActive);

public record WarehouseDto(
    Guid Id,
    Guid OperatingOrganizationId,
    string Code,
    string Name,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateWarehouseRequest(string Code, string Name);

public record WarehouseAccessGrantDto(
    Guid Id,
    Guid WarehouseId,
    Guid UserId,
    string Username,
    string DisplayName,
    string GrantedRole,
    bool IsActive,
    DateTimeOffset GrantedAtUtc,
    DateTimeOffset? ExpiresAtUtc);
public record CreateWarehouseAccessGrantRequest(Guid UserId, string GrantedRole, DateTimeOffset? ExpiresAtUtc);

public record WarehouseZoneDto(
    Guid Id,
    Guid WarehouseId,
    string Code,
    string Name,
    string ZoneType,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateZoneRequest(string Code, string Name, string ZoneType);

public record WarehouseBinDto(
    Guid Id,
    Guid WarehouseId,
    Guid? ZoneId,
    string? ZoneCode,
    string Code,
    string? Aisle,
    string? Rack,
    string? Shelf,
    string? Position,
    string BinType,
    decimal? CapacityMaxVolume,
    decimal? CapacityMaxWeight,
    bool IsActive,
    bool IsLocked,
    DateTimeOffset CreatedAtUtc);
public record CreateBinRequest(
    Guid? ZoneId,
    string Code,
    string? Aisle,
    string? Rack,
    string? Shelf,
    string? Position,
    string BinType,
    decimal? CapacityMaxVolume,
    decimal? CapacityMaxWeight);
public record UpdateBinRequest(
    string? Aisle,
    string? Rack,
    string? Shelf,
    string? Position,
    string? BinType,
    decimal? CapacityMaxVolume,
    decimal? CapacityMaxWeight,
    bool? IsActive,
    bool? IsLocked,
    string? Reason);

public record InventoryOwnerDto(
    Guid Id,
    Guid OrganizationId,
    string Code,
    string Name,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateInventoryOwnerRequest(string Code, string Name);

public record InventoryOwnerWarehouseAssignmentDto(
    Guid Id,
    Guid InventoryOwnerId,
    Guid WarehouseId,
    string WarehouseCode,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record AssignOwnerWarehouseRequest(Guid WarehouseId);

public record ItemDto(
    Guid Id,
    Guid InventoryOwnerId,
    string Sku,
    string Name,
    string? Description,
    string BaseUom,
    string LotTrackingPolicy,
    string SerialTrackingPolicy,
    string ExpiryTrackingPolicy,
    int? ShelfLifeDays,
    bool IsActive,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    List<ItemUomConversionDto> Conversions,
    List<ItemIdentifierDto> Identifiers);
public record CreateItemRequest(
    string Sku,
    string Name,
    string? Description,
    string BaseUom,
    string? LotTrackingPolicy,
    string? SerialTrackingPolicy,
    string? ExpiryTrackingPolicy,
    int? ShelfLifeDays);
public record UpdateItemRequest(
    string? Name,
    string? Description,
    string? LotTrackingPolicy,
    string? SerialTrackingPolicy,
    string? ExpiryTrackingPolicy,
    int? ShelfLifeDays,
    bool? IsActive,
    string? Reason);

public record ItemUomConversionDto(
    Guid Id,
    Guid ItemId,
    string FromUom,
    string ToUom,
    decimal Multiplier,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateItemUomConversionRequest(string FromUom, string ToUom, decimal Multiplier);
public record UpdateItemUomConversionRequest(decimal? Multiplier, bool? IsActive, string? Reason = null);

public record ConvertQuantityRequest(decimal Quantity, string FromUom, string ToUom);
public record ConvertQuantityResponse(
    decimal InputQuantity,
    string FromUom,
    decimal ConvertedQuantity,
    string ToUom,
    int PrecisionScale = 6,
    bool WasRounded = false,
    bool IsExact = true,
    string RoundingMode = "Exact",
    decimal RemainderOrDifference = 0m,
    string? RemainderUnit = null);

public record ItemIdentifierDto(
    Guid Id,
    Guid ItemId,
    string IdentifierType,
    string Value,
    string? Uom,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);
public record CreateItemIdentifierRequest(string IdentifierType, string Value, string? Uom);

public record MasterDataAuditLogDto(
    Guid Id,
    Guid OrganizationId,
    Guid? WarehouseId,
    string EntityType,
    string EntityId,
    string Action,
    Guid? ActorId,
    string ActorUsername,
    DateTimeOffset TimestampUtc,
    string ChangeDetailsJson,
    string? Reason);

public record MasterDataVersionDto(
    Guid Id,
    string EntityType,
    string EntityId,
    int VersionNumber,
    Guid? OrganizationId,
    Guid? InventoryOwnerId,
    Guid? WarehouseId,
    string Operation,
    string? BusinessKey,
    string? BusinessLabel,
    string? PreviousStateJson,
    string? NewStateJson,
    Guid ActorId,
    string ActorUsername,
    DateTimeOffset TimestampUtc,
    string? Reason);

public record PlatformIdentityAuditLogDto(
    Guid Id,
    Guid ActorId,
    string ActorUsername,
    Guid TargetUserId,
    string TargetUsername,
    string Operation,
    DateTimeOffset TimestampUtc,
    string? BeforeStateJson,
    string AfterStateJson,
    string? Source,
    string? Reason);
